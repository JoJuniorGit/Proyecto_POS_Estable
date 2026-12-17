using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Interfaces;
using Core.Helpers;
using Backend.API.Attributes;
using Backend.API.Services;

namespace Backend.API.Controllers;

[RequireSecurityStampValidation]
[Authorize]
[ApiController]
[Route("api/[controller]")]
public class CashDrawerController : ControllerBase
{
    private readonly ICashDrawerService _cashDrawerService;
    private readonly ISystemSettingsService _settingsService;
    private readonly IInventoryService _inventoryService;
    private readonly IUserService _userService;
    private readonly ICurrentUserService _currentUserService;
    private readonly ITimeZoneProvider _timeZoneProvider;
    private readonly Sales.Module.Services.CashAdvanceCoordinator _cashAdvanceCoordinator;
    // 8.149 (SRE-02): clave obligatoria + replay para POST transaction.
    private readonly IdempotencyRequestResolver _idempotencyResolver;
    // 8.205 (C-01): política de anclaje de tasa compartida con SalesService.
    private readonly Sales.Module.Services.ExchangeRateAnchorService _rateAnchor;
    // 8.212-WU5: post-commit SignalR fan-out for drawer changes.
    private readonly ICashDrawerChangedNotifier? _cashDrawerChangedNotifier;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public CashDrawerController(
        ICashDrawerService cashDrawerService, 
        ISystemSettingsService settingsService, 
        IInventoryService inventoryService,
        IUserService userService,
        ICurrentUserService currentUserService,
        ITimeZoneProvider timeZoneProvider,
        Sales.Module.Services.CashAdvanceCoordinator cashAdvanceCoordinator,
        IIdempotencyService? idempotencyService = null,
        IMonetaryProfileService? monetaryProfileService = null,
        ICurrencyRateService? currencyRateService = null,
        ICashDrawerChangedNotifier? cashDrawerChangedNotifier = null)
    {
        _cashDrawerService = cashDrawerService;
        _settingsService = settingsService;
        _inventoryService = inventoryService;
        _userService = userService;
        _currentUserService = currentUserService;
        _timeZoneProvider = timeZoneProvider;
        _cashAdvanceCoordinator = cashAdvanceCoordinator;
        _cashDrawerChangedNotifier = cashDrawerChangedNotifier;
        _idempotencyResolver = new IdempotencyRequestResolver(idempotencyService, currentUserService);
        // 8.211-T3c3b1 (S4): the injected profile lets Single mode resolve an identity rate.
        // 8.211-T3c3c1 (S4): the pair rate service resolves Dual non-VES manual quotes.
        _rateAnchor = new Sales.Module.Services.ExchangeRateAnchorService(
            inventoryService,
            settingsService,
            monetaryProfileService: monetaryProfileService,
            currencyRateService: currencyRateService);
    }

    [HttpGet("active-session")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult<CashDrawerSessionResponseDto?>> GetActiveSessionAsync(CancellationToken cancellationToken)
    {
        if (IsNonAdminOperator())
        {
            // Model A (S1) + Lote 21 (S6): Manager/Cashier only receive the lean session header
            // (identity, status, timestamps, opening rate); opening funds, totals, summaries,
            // method balances and the ledger stay Admin-only and run no balance queries here.
            var header = await _cashDrawerService.GetActiveSessionHeaderAsync(cancellationToken);
            if (header != null)
            {
                var lean = new CashDrawerSessionResponseDto
                {
                    Id = header.Id,
                    OpenedAt = header.OpenedAt,
                    Status = header.Status,
                    OpeningBalanceLocal = 0m,
                    OpeningBalanceUsd = 0m,
                    OpeningExchangeRate = header.OpeningExchangeRate,
                    ClosingBalanceLocal = null,
                    ClosingBalanceUsd = null,
                    CurrencySummaries = null,
                    PhysicalMethodBalances = null,
                    Transactions = null!
                };
                return Ok(await MapLocalTimesAsync(lean, cancellationToken));
            }

            // Compatibility with implementations/test doubles that only expose the legacy method:
            // with no open session in the database the legacy read is empty and harmless.
            var legacy = await _cashDrawerService.GetActiveSessionWithTransactionsAsync(cancellationToken);
            if (legacy == null)
            {
                return Ok(null);
            }

            return Ok(SanitizeCashierSession(await MapLocalTimesAsync(legacy, cancellationToken)));
        }

        var session = await _cashDrawerService.GetActiveSessionWithTransactionsAsync(cancellationToken);
        if (session == null)
        {
            return Ok(null);
        }

        return Ok(await MapLocalTimesAsync(session, cancellationToken));
    }

    // Model A (S1): full payload only for Admin. Manager/Cashier are positively identified from
    // the JWT role claim or the current-user service; indeterminate legacy test constructions
    // without any role identity keep the historical full read (the [Authorize] roles gate on
    // this action already guarantees a role in the real pipeline).
    private bool IsNonAdminOperator()
    {
        if (User?.IsInRole("Admin") == true
            || _currentUserService.UserRole == Core.Entities.UserRole.Admin)
        {
            return false;
        }

        return User?.IsInRole("Manager") == true
            || User?.IsInRole("Cashier") == true
            || _currentUserService.UserRole is Core.Entities.UserRole.Manager or Core.Entities.UserRole.Cashier;
    }

    private static CashDrawerSessionResponseDto SanitizeCashierSession(CashDrawerSessionResponseDto session)
        => session with
        {
            OpeningBalanceLocal = 0m,
            OpeningBalanceUsd = 0m,
            TotalPhysicalIncomeLocal = 0m,
            TotalPhysicalExpenseLocal = 0m,
            ClosingBalanceLocal = null,
            ClosingBalanceUsd = null,
            CurrencySummaries = null,
            PhysicalMethodBalances = null,
            Transactions = null!
        };

    // Model A (S3) + S1 blind closure: manual drawer close is restricted to Admin/Manager (and
    // claim-only Supervisor/recovery role). A live user row is authoritative and must be active
    // Admin/Manager; Cashier is rejected even when CanCloseCashDrawer is true. Only an
    // indeterminate legacy construction without a resolvable actor keeps the role-attribute gate.
    private async Task<bool> CanCloseCashDrawerLiveAsync(CancellationToken cancellationToken)
    {
        var role = ClosureAuthorizationPolicy.Assess(User, _currentUserService.UserRole);
        if (role.IsSupervisor)
        {
            return true;
        }

        if (role.HasRoleIdentity && !role.IsElevated)
        {
            return false;
        }

        string? actorId = ClosureAuthorizationPolicy.ResolveActorId(_currentUserService.UserId, User);
        if (!int.TryParse(actorId, out int authUserId))
        {
            return true;
        }

        var user = await _userService.GetUserAsync(authUserId, cancellationToken);
        if (user is null || !user.IsActive)
        {
            return false;
        }

        return user.Role is Core.Entities.UserRole.Admin or Core.Entities.UserRole.Manager;
    }

    private bool RequireLifecycleIdempotencyKey()
    {
        var configuration = HttpContext?.RequestServices?.GetService(typeof(IConfiguration)) as IConfiguration;
        return configuration?.GetValue<bool>("Idempotency:RequireCashSessionAndInvoiceStage") == true;
    }

    [HttpGet("history")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<IEnumerable<CashTransactionResponseDto>>> GetHistoryAsync([FromQuery] int limit = 300, CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 300);
        var transactions = await _cashDrawerService.GetHistoryAsync(limit, cancellationToken);
        var tz = await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);

        return Ok(transactions.Select(tx => MapLocalTime(tx, tz)));
    }

    [HttpGet("history/paged")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<PagedResultDto<CashTransactionResponseDto>>> GetHistoryPagedAsync([FromQuery] int page = 1, [FromQuery] int pageSize = 50, CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var paged = await _cashDrawerService.GetHistoryPagedAsync(page, pageSize, cancellationToken);
        var tz = await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);

        var mappedItems = paged.Items.Select(tx => MapLocalTime(tx, tz)).ToList();
        return Ok(new PagedResultDto<CashTransactionResponseDto>(mappedItems, paged.TotalCount, paged.HasMore));
    }

    [RequireSecurityStampValidation]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    [HttpPost("open")]
    [HttpPost("open-session")]
    public async Task<ActionResult<CashDrawerSessionResponseDto>> OpenSessionAsync([FromBody] OpenSessionRequest request, CancellationToken cancellationToken)
    {
        // SRE-10: idempotencia opcional para reintentos de red de la apertura.
        string requestPath = "/api/cashdrawer/open-session";
        string bodyJson = _idempotencyResolver.GetActorUserId() + "|" + System.Text.Json.JsonSerializer.Serialize(request);
        var idempotency = await _idempotencyResolver.ResolveWithPolicyAsync(
            this,
            requestPath,
            bodyJson,
            RequireLifecycleIdempotencyKey());
        if (idempotency.ShouldStop) return idempotency.BlockingResult!;

        try
        {
            // 8.168 (SEC-04-RES): anclar la tasa de apertura al valor oficial BCV cuando existe.
            decimal anchoredRate = await ResolveAnchoredRateAsync(request.CurrentExchangeRate, referenceId: 0, cancellationToken: cancellationToken);
            var tz = await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);
            var sessionIdempotency = BuildSessionIdempotency(idempotency, requestPath, tz);

            var session = await _cashDrawerService.OpenSessionAsync(
                request.OpeningBalanceLocal,
                anchoredRate,
                cancellationToken: cancellationToken,
                openingBalanceUsd: request.OpeningBalanceUsd,
                requestedMethodBalances: request.MethodBalances,
                idempotency: sessionIdempotency);
            var mapped = MapLocalTimes(session, tz);
            await NotifyCashDrawerChangedAsync(mapped.Id, cancellationToken);
            if (sessionIdempotency is not null && HttpContext?.Response?.Headers != null)
            {
                HttpContext.Response.Headers["X-Cache-Lookup"] = "MISS";
            }
            return Ok(mapped);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) when (IdempotencyRequestResolver.IsIdempotencyUniqueViolation(ex))
        {
            return await _idempotencyResolver.HandleCollisionAsync(this, ex, requestPath, idempotency.Key, idempotency.PayloadHash);
        }
    }

    [RequireSecurityStampValidation]
    [Authorize(Roles = ClosureAuthorizationPolicy.ManualCloseRoles)]
    [HttpPost("close")]
    public async Task<ActionResult<CashDrawerSessionResponseDto>> CloseSessionAsync([FromBody] CloseSessionRequest request, CancellationToken cancellationToken)
    {
        // Model A (S3): live per-user permission checked against the database at this HTTP
        // boundary only (never the JWT snapshot, never inside the drawer/closure services).
        if (!await CanCloseCashDrawerLiveAsync(cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para cerrar la caja.");
        }

        if (request.NextOpeningFundLocal is < 0m || request.NextOpeningFundUsd is < 0m)
        {
            return this.ApiBadRequest("El fondo de apertura del turno siguiente no puede ser negativo.");
        }

        // SRE-10: idempotencia opcional para reintentos de red del cierre.
        string requestPath = "/api/cashdrawer/close";
        string bodyJson = _idempotencyResolver.GetActorUserId() + "|" + System.Text.Json.JsonSerializer.Serialize(request);
        var idempotency = await _idempotencyResolver.ResolveWithPolicyAsync(
            this,
            requestPath,
            bodyJson,
            RequireLifecycleIdempotencyKey());
        if (idempotency.ShouldStop) return idempotency.BlockingResult!;

        try
        {
            // 8.168 (SEC-04-RES): anclar la tasa de cierre al valor oficial BCV cuando existe.
            decimal anchoredRate = await ResolveAnchoredRateAsync(request.CurrentExchangeRate, referenceId: 0, cancellationToken: cancellationToken);
            var tz = await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);
            var sessionIdempotency = BuildSessionIdempotency(idempotency, requestPath, tz);

            // Model A (S2): both funds null keeps the legacy overload (and its stay-closed
            // behavior) byte-compatible; either fund present opens the next session clean.
            var session = request.NextOpeningFundLocal.HasValue || request.NextOpeningFundUsd.HasValue
                ? await _cashDrawerService.CloseSessionAsync(
                    request.ActualClosingBalanceLocal,
                    anchoredRate,
                    request.ActualClosingBalanceUsd,
                    request.NextOpeningFundLocal,
                    request.NextOpeningFundUsd,
                    cancellationToken,
                    request.ExpectedSessionId,
                    sessionIdempotency)
                : await _cashDrawerService.CloseSessionAsync(
                    request.ActualClosingBalanceLocal,
                    anchoredRate,
                    actualClosingBalanceUsd: request.ActualClosingBalanceUsd,
                    cancellationToken: cancellationToken,
                    expectedSessionId: request.ExpectedSessionId,
                    idempotency: sessionIdempotency);
            var mapped = MapLocalTimes(session, tz);
            await NotifyCashDrawerChangedAsync(mapped.Id, cancellationToken);
            if (sessionIdempotency is not null && HttpContext?.Response?.Headers != null)
            {
                HttpContext.Response.Headers["X-Cache-Lookup"] = "MISS";
            }
            return Ok(mapped);
        }
        catch (Sales.Module.Exceptions.CashDrawerSessionConflictException ex)
        {
            return this.ApiConflict(ex.Message);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) when (IdempotencyRequestResolver.IsIdempotencyUniqueViolation(ex))
        {
            return await _idempotencyResolver.HandleCollisionAsync(this, ex, requestPath, idempotency.Key, idempotency.PayloadHash);
        }
    }

    private CashDrawerSessionIdempotency? BuildSessionIdempotency(
        IdempotencyResolution resolution,
        string requestPath,
        TimeZoneInfo tz)
        => resolution.Key is not null && resolution.PayloadHash is not null
            ? new CashDrawerSessionIdempotency(
                resolution.Key,
                requestPath,
                resolution.PayloadHash,
                _idempotencyResolver.GetActorUserId(),
                dto => System.Text.Json.JsonSerializer.Serialize(MapLocalTimes(dto, tz)))
            : null;

    [HttpGet("current-balance")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<decimal>> GetCurrentBalanceAsync([FromQuery] int sessionId, CancellationToken cancellationToken)
    {
        var balance = await _cashDrawerService.GetCurrentBalanceLocalAsync(sessionId, cancellationToken);
        return Ok(balance);
    }

    /// <summary>
    /// T4 (Paso 13 / 8.188, S2): saldos físicos del turno por moneda para el panel de caja chica.
    /// Se mantiene bajo el mismo gate de supervisión que el saldo teórico (arqueo ciego).
    /// </summary>
    [HttpGet("physical-balances")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<PettyCashPhysicalBalancesResponseDto>> GetPhysicalBalancesAsync(
        [FromQuery] int sessionId,
        CancellationToken cancellationToken)
    {
        if (sessionId <= 0)
        {
            return this.ApiBadRequest("La sesión de caja es requerida para consultar los saldos físicos.");
        }

        decimal bsS = await _cashDrawerService.GetPhysicalBalanceAsync(
            sessionId,
            Sales.Module.Entities.PettyCashCurrency.BsS,
            cancellationToken);
        decimal usd = await _cashDrawerService.GetPhysicalBalanceAsync(
            sessionId,
            Sales.Module.Entities.PettyCashCurrency.Usd,
            cancellationToken);

        return Ok(new PettyCashPhysicalBalancesResponseDto(bsS, usd));
    }

    /// <summary>
    /// 8.212-WU2 (S6): saldos físicos por método para refresco operativo de la gaveta. Comparte
    /// el contrato de la colección incluida en la sesión activa; el endpoint legacy
    /// <c>/physical-balances</c> permanece disponible.
    /// </summary>
    [HttpGet("physical-method-balances")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<IReadOnlyList<PhysicalMethodBalanceDto>>> GetPhysicalMethodBalancesAsync(
        [FromQuery] int sessionId,
        CancellationToken cancellationToken)
    {
        // Model A (S1): Admin-only (attribute above plus this live check for direct callers).
        bool isAdmin = User?.IsInRole("Admin") == true
            || _currentUserService.UserRole == Core.Entities.UserRole.Admin;
        if (!isAdmin
            && (User?.Identity?.IsAuthenticated == true
                || _currentUserService.UserRole is not null))
        {
            return Forbid();
        }

        if (sessionId <= 0)
        {
            return this.ApiBadRequest("La sesión de caja es requerida para consultar los saldos físicos por método.");
        }

        var balances = await _cashDrawerService.GetPhysicalMethodBalancesAsync(sessionId, cancellationToken);
        return Ok(balances);
    }

    [RequireSecurityStampValidation]
    [Authorize(Roles = "Admin,Manager")]
    [HttpPost("transaction")]
    public async Task<ActionResult<CashTransactionResponseDto>> AddTransactionAsync([FromBody] AddTransactionRequest request, CancellationToken cancellationToken)
    {
        if (request.Source == CashTransactionSource.Closing || request.Source == CashTransactionSource.Opening)
        {
            return this.ApiBadRequest("Acceso denegado: los orígenes Opening y Closing están reservados al proceso interno de apertura y cierre de caja y no pueden usarse en transacciones manuales.");
        }

        if (request.AmountLocal <= 0)
        {
            return this.ApiBadRequest("El monto de la transacción debe ser mayor a cero.");
        }

        if (request.ExchangeRate <= 0)
        {
            return this.ApiBadRequest("La tasa de cambio (ExchangeRate) debe ser mayor a cero.");
        }

        // 8.149 (SRE-02): clave obligatoria + replay/422 antes del anclaje de tasa y del servicio.
        string requestPath = "/api/cashdrawer/transaction";
        string bodyJson = _idempotencyResolver.GetActorUserId() + "|" + System.Text.Json.JsonSerializer.Serialize(request);
        var resolved = await _idempotencyResolver.ResolveAsync(this, requestPath, bodyJson);
        if (resolved.ShouldStop) return resolved.BlockingResult!;

        try
        {
            decimal anchoredRate = await ResolveAnchoredRateAsync(request.ExchangeRate, referenceId: request.SessionId, cancellationToken: cancellationToken);
            decimal amountUsd = Core.Helpers.PricingCalculator.ToUSD(request.AmountLocal, anchoredRate);

            var tz = await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);

            // 8.202-H2 (S4): la respuesta idempotente se persiste dentro de la MISMA transacción
            // que el movimiento. El serializador conserva la hora local del contrato HTTP.
            Sales.Module.DTOs.CashTransactionIdempotency? transactionIdempotency =
                resolved.Key is not null && resolved.PayloadHash is not null
                    ? new Sales.Module.DTOs.CashTransactionIdempotency(
                        resolved.Key,
                        requestPath,
                        resolved.PayloadHash,
                        _idempotencyResolver.GetActorUserId(),
                        dto => System.Text.Json.JsonSerializer.Serialize(MapLocalTime(dto, tz)))
                    : null;

            var transaction = _cashDrawerService is Sales.Module.Services.CashDrawerService referenceAwareDrawer
                && (request.PaymentMethodId.HasValue || request.ReferenceNumber is not null)
                ? await referenceAwareDrawer.AddTransactionWithReferenceAsync(
                    request.SessionId,
                    request.Type,
                    request.Source,
                    request.AmountLocal,
                    amountUsd,
                    anchoredRate,
                    request.Description,
                    request.ReferenceNumber,
                    referenceId: null,
                    isPhysicalCash: true,
                    paymentMethodId: request.PaymentMethodId,
                    cancellationToken: cancellationToken,
                    idempotency: transactionIdempotency)
                : await _cashDrawerService.AddTransactionAsync(
                    request.SessionId,
                    request.Type,
                    request.Source,
                    request.AmountLocal,
                    amountUsd,
                    anchoredRate,
                    request.Description,
                    null,
                    true,
                    request.PaymentMethodId,
                    cancellationToken,
                    transactionIdempotency);

            var mapped = MapLocalTime(transaction, tz);
            await NotifyCashDrawerChangedAsync(request.SessionId, cancellationToken);

            if (Response?.Headers != null)
            {
                Response.Headers["X-Cache-Lookup"] = "MISS";
            }

            return Ok(mapped);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) when (IdempotencyRequestResolver.IsIdempotencyUniqueViolation(ex))
        {
            return await _idempotencyResolver.HandleCollisionAsync(this, ex, requestPath, resolved.Key, resolved.PayloadHash);
        }
    }

    private async Task NotifyCashDrawerChangedAsync(int sessionId, CancellationToken cancellationToken)
    {
        if (_cashDrawerChangedNotifier is null)
        {
            return;
        }

        try
        {
            await _cashDrawerChangedNotifier.NotifyCashDrawerChangedAsync(sessionId, cancellationToken);
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn(
                $"[CashDrawer] No se pudo publicar CashDrawerChanged para la sesión {sessionId}: {ex.Message}",
                nameof(CashDrawerController));
        }
    }

    private async Task<decimal> ResolveAnchoredRateAsync(decimal clientRate, int referenceId, CancellationToken cancellationToken)
    {
        var result = await _rateAnchor.ResolveAsync(clientRate, "CashDrawerController", referenceId, cancellationToken);
        if (result.Outcome == Sales.Module.Services.ExchangeRateAnchorOutcome.Rejected)
        {
            // 8.211-T3c3c1 (S4): name the official source actually used (manual pair or BCV).
            string officialLabel = result.RateSource is Core.Interfaces.CurrencyRateSource.Manual or Core.Interfaces.CurrencyRateSource.ManualInverse
                ? "manual del par"
                : "BCV oficial";
            throw new ArgumentException($"La tasa de cambio {result.ClientRate} fue rechazada: excede ±100% de la tasa {officialLabel} ({result.OfficialRate}). Contacte al supervisor.");
        }

        return result.EffectiveRate;
    }

    private async Task<CashDrawerSessionResponseDto> MapLocalTimesAsync(CashDrawerSessionResponseDto session, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tz = await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);
        return MapLocalTimes(session, tz);
    }

    private static CashDrawerSessionResponseDto MapLocalTimes(CashDrawerSessionResponseDto session, TimeZoneInfo tz)
        => session with
        {
            OpenedAtLocal = System.TimeZoneInfo.ConvertTimeFromUtc(session.OpenedAt, tz),
            ClosedAtLocal = session.ClosedAt.HasValue
                ? System.TimeZoneInfo.ConvertTimeFromUtc(session.ClosedAt.Value, tz)
                : null,
            // Model A (S1): lean non-Admin payloads carry Transactions = null; preserve it.
            Transactions = session.Transactions?.Select(tx => MapLocalTime(tx, tz)).ToList()!
        };

    private static CashTransactionResponseDto MapLocalTime(CashTransactionResponseDto transaction, TimeZoneInfo tz)
    {
        // S3 (1.7): el vuelto conserva su rótulo ("Vuelto - Venta POS - Factura N° ...") aunque la
        // fila tenga InvoiceNumber; el resto mantiene el rótulo histórico de factura.
        bool preserveVueltoDescription = !string.IsNullOrWhiteSpace(transaction.Description)
            && transaction.Description.Contains("Vuelto", StringComparison.OrdinalIgnoreCase);
        string description = !preserveVueltoDescription && transaction.InvoiceNumber.HasValue
            ? $"Factura N° {transaction.InvoiceNumber.Value}"
            : transaction.Description;

        return transaction with
        {
            TransactionTimeLocal = System.TimeZoneInfo.ConvertTimeFromUtc(transaction.TransactionTime, tz),
            Description = description
        };
    }

    /// <summary>
    /// 8.202-H2: aplica la hora local del contrato a ambos movimientos del adelanto. Es idempotente
    /// (siempre recalcula desde <c>TransactionTime</c> UTC), por lo que también se usa al serializar
    /// la respuesta que se persiste para un replay.
    /// </summary>
    private static Sales.Module.Interfaces.CashAdvanceResultDto MapCashAdvanceLocalTimes(
        Sales.Module.Interfaces.CashAdvanceResultDto result,
        TimeZoneInfo tz)
    {
        result.ExpenseTransaction = MapLocalTime(result.ExpenseTransaction, tz);
        result.IncomeTransaction = MapLocalTime(result.IncomeTransaction, tz);
        return result;
    }

    [HttpGet("advance-commission")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult<CashAdvanceCommissionDto>> GetAdvanceCommissionAsync([FromQuery] bool isTransfer, CancellationToken cancellationToken)
    {
        var percentage = await _cashAdvanceCoordinator.TryGetCommissionPercentageAsync(isTransfer, cancellationToken);

        if (!percentage.HasValue)
        {
            return this.ApiUnprocessableEntity("La comisión de adelanto de efectivo no está configurada o es inválida. Configure la comisión del canal en SystemSettings antes de procesar adelantos.");
        }

        return Ok(new CashAdvanceCommissionDto(isTransfer, percentage.Value));
    }

    [RequireSecurityStampValidation]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    [HttpPost("cash-advance")]
    public async Task<ActionResult<CashAdvanceResultDto>> ProcessCashAdvanceAsync([FromBody] CashAdvanceRequest request, CancellationToken cancellationToken)
    {
        if (_currentUserService.UserId == null || !int.TryParse(_currentUserService.UserId, out int authUserId))
        {
            return this.ApiUnauthorized("Sesión inválida.");
        }

        const string requestPath = "/api/cashdrawer/cash-advance";
        var idempotency = await _idempotencyResolver.ResolveAsync(
            this,
            requestPath,
            System.Text.Json.JsonSerializer.Serialize(request),
            missingKeyMessage: "El encabezado Idempotency-Key es obligatorio para procesar adelantos de efectivo.");
        if (idempotency.ShouldStop)
        {
            return idempotency.BlockingResult!;
        }

        var user = await _userService.GetUserAsync(authUserId, cancellationToken)
            ?? throw new UnauthorizedAccessException("Usuario no encontrado.");
        int cashierId = user.Id;
        string userName = user.Name;

        // 8.154 (SEC-04): anclar la tasa antes del coordinador para que comisión y movimientos usen la tasa anclada.
        decimal anchoredRate = await ResolveAnchoredRateAsync(request.ExchangeRate, referenceId: request.SessionId, cancellationToken: cancellationToken);

        try
        {
            var tz = await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);

            // 8.202-H2 (S4): la respuesta idempotente se persiste dentro de la MISMA transacción
            // que la venta y los dos movimientos de gaveta. El serializador congela la hora local.
            Sales.Module.DTOs.CashAdvanceIdempotency? advanceIdempotency =
                idempotency.Key is not null && idempotency.PayloadHash is not null
                    ? new Sales.Module.DTOs.CashAdvanceIdempotency(
                        idempotency.Key,
                        requestPath,
                        idempotency.PayloadHash,
                        _idempotencyResolver.GetActorUserId(),
                        advance => System.Text.Json.JsonSerializer.Serialize(MapCashAdvanceLocalTimes(advance, tz)))
                    : null;

            var result = await _cashAdvanceCoordinator.ProcessAsync(
                request.SessionId,
                request.RequestedAmountLocal,
                request.PaymentMethodId,
                request.PaymentMethodName,
                request.IsTransfer,
                anchoredRate,
                cashierId,
                userName,
                cancellationToken,
                advanceIdempotency,
                dispensedCashPaymentMethodId: request.DispensedCashPaymentMethodId,
                dispensedAmount: request.DispensedAmount,
                receivedPaymentMethodId: request.ReceivedPaymentMethodId,
                referenceNumber: request.ReferenceNumber);

            result = MapCashAdvanceLocalTimes(result, tz);
            await NotifyCashDrawerChangedAsync(request.SessionId, cancellationToken);

            return Ok(result);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) when (IdempotencyRequestResolver.IsIdempotencyUniqueViolation(ex))
        {
            return await _idempotencyResolver.HandleCollisionAsync(this, ex, requestPath, idempotency.Key, idempotency.PayloadHash);
        }
    }
}
