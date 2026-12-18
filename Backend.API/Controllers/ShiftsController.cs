using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Services;
using Core.Interfaces;
using Core.Helpers;
using Sales.Module.Exceptions;
using System.Threading.Tasks;
using System.Collections.Generic;
using System;
using System.Linq;
using Backend.API.Attributes;

namespace Backend.API.Controllers;

[RequireSecurityStampValidation]
[Authorize]
[ApiController]
[Route("api/shifts")]
public class ShiftsController : ControllerBase
{
    private readonly IDailyClosureService _dailyClosureService;
    private readonly ICurrentUserService _currentUserService;
    // Model A (S3): live close-permission lookups (optional so direct test constructions keep
    // compiling; DI and the request services always supply it in the real pipeline).
    private readonly IUserService? _userService;
    private readonly ISystemSettingsService? _systemSettingsService;
    private readonly Backend.API.Services.IdempotencyRequestResolver _idempotencyResolver;
    private readonly IShiftOperationalLockNotifier? _shiftOperationalLockNotifier;
    private readonly IShiftOperationalLockService? _shiftOperationalLockService;

    // Unified closure control center: exact API messages (contract-tested).
    public const string UnlockAdminOnlyMessage =
        "Solo un Administrador puede desbloquear antes del cierre.";
    public const string UnlockReasonRequiredMessage =
        "Debe indicar un motivo para desbloquear manualmente antes del cierre.";

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public ShiftsController(
        IDailyClosureService dailyClosureService,
        ICurrentUserService currentUserService,
        IIdempotencyService? idempotencyService = null,
        IUserService? userService = null,
        ISystemSettingsService? systemSettingsService = null,
        IShiftOperationalLockNotifier? shiftOperationalLockNotifier = null,
        IShiftOperationalLockService? shiftOperationalLockService = null)
    {
        _dailyClosureService = dailyClosureService;
        _currentUserService = currentUserService;
        _userService = userService;
        _systemSettingsService = systemSettingsService;
        _shiftOperationalLockNotifier = shiftOperationalLockNotifier;
        _shiftOperationalLockService = shiftOperationalLockService;
        _idempotencyResolver = new Backend.API.Services.IdempotencyRequestResolver(idempotencyService, currentUserService);
    }

    // Model A (S3): live check via IUserService at this HTTP boundary only (see the same
    // helper rationale on the daily-closure controller).
    private async Task<bool> CanCloseDailySalesLiveAsync(CancellationToken cancellationToken)
    {
        string? actorId = _currentUserService.UserId
            ?? User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? User?.FindFirst("sub")?.Value;
        if (!int.TryParse(actorId, out int authUserId))
        {
            return true;
        }

        var userService = _userService
            ?? HttpContext?.RequestServices?.GetService(typeof(IUserService)) as IUserService;
        if (userService is null)
        {
            return true;
        }

        var user = await userService.GetUserAsync(authUserId, cancellationToken);
        if (user is null)
        {
            return false;
        }

        return user.IsActive
            && (user.Role == Core.Entities.UserRole.Admin || user.CanCloseDailySales);
    }

    private IUserService? ResolveUserService()
        => _userService
            ?? HttpContext?.RequestServices?.GetService(typeof(IUserService)) as IUserService;

    // S2: blind metadata remains accessible to Admin/Manager and to Cashier with a live active
    // CanCloseDailySales grant. Known Cashier/Cajero roles must prove the live grant; Driver and
    // other non-elevated roles are rejected. Indeterminate legacy constructions keep the role gate.
    private async Task<bool> CanReadShiftPaymentMethodsLiveAsync(CancellationToken cancellationToken)
    {
        var role = ClosureAuthorizationPolicy.Assess(User, _currentUserService.UserRole);
        if (role.IsSupervisor)
        {
            return true;
        }

        string? actorId = ClosureAuthorizationPolicy.ResolveActorId(_currentUserService.UserId, User);
        bool hasActorId = int.TryParse(actorId, out int authUserId);
        var userService = ResolveUserService();

        if (role.HasRoleIdentity && !role.IsElevated)
        {
            if (!role.IsCashier)
            {
                return false;
            }

            // Legacy direct controller constructions without IUserService cannot prove the live
            // grant; the real pipeline always resolves the active user and enforces it below.
            if (!hasActorId || userService is null)
            {
                return true;
            }

            var user = await userService.GetUserAsync(authUserId, cancellationToken);
            if (user is null || !user.IsActive)
            {
                return false;
            }

            if (user.Role is Core.Entities.UserRole.Admin or Core.Entities.UserRole.Manager)
            {
                return true;
            }

            return user.Role == Core.Entities.UserRole.Cashier && user.CanCloseDailySales;
        }

        if (hasActorId && userService is not null)
        {
            var user = await userService.GetUserAsync(authUserId, cancellationToken);
            if (user is null || !user.IsActive)
            {
                return false;
            }

            if (user.Role is Core.Entities.UserRole.Admin or Core.Entities.UserRole.Manager)
            {
                return true;
            }

            return user.Role == Core.Entities.UserRole.Cashier && user.CanCloseDailySales;
        }

        return role.IsElevated || !role.HasRoleIdentity;
    }

    // S5/S6: server-side blind classification for /api/shifts/close (same rule as DailyClosure).
    private async Task<bool> IsBlindCashierLiveAsync(CancellationToken cancellationToken)
    {
        var role = ClosureAuthorizationPolicy.Assess(User, _currentUserService.UserRole);
        if (role.IsElevated)
        {
            return false;
        }

        string? actorId = ClosureAuthorizationPolicy.ResolveActorId(_currentUserService.UserId, User);
        if (int.TryParse(actorId, out int authUserId))
        {
            var userService = ResolveUserService();
            if (userService is not null)
            {
                var user = await userService.GetUserAsync(authUserId, cancellationToken);
                if (user is not null)
                {
                    if (!user.IsActive)
                    {
                        return false;
                    }

                    if (user.Role is Core.Entities.UserRole.Admin or Core.Entities.UserRole.Manager)
                    {
                        return false;
                    }

                    return user.Role == Core.Entities.UserRole.Cashier;
                }
            }
        }

        return role.IsCashier;
    }

    [RequireSecurityStampValidation]
    [HttpPost("close")]
    public async Task<ActionResult> CloseShiftAsync([FromBody] CloseShiftRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.DeclaredAmounts);

        if (User.IsInRole("Driver"))
        {
            return this.ApiForbidden("El rol Driver no tiene permisos para cerrar turnos.");
        }

        if (!await CanCloseDailySalesLiveAsync(cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para cerrar el turno.");
        }

        bool isBlindCashier = await IsBlindCashierLiveAsync(cancellationToken);

        if (!isBlindCashier && (request.NextOpeningFundLocal is < 0m || request.NextOpeningFundUsd is < 0m))
        {
            return this.ApiBadRequest("El fondo de apertura del turno siguiente no puede ser negativo.");
        }

        if (!isBlindCashier)
        {
            var duplicatedMethodIds = request.DeclaredAmounts
                .GroupBy(d => d.PaymentMethodId)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();

            if (duplicatedMethodIds.Count > 0)
            {
                return this.ApiBadRequest($"El desglose contiene métodos de pago duplicados: {string.Join(", ", duplicatedMethodIds)}.");
            }
        }

        const string requestPath = "/api/shifts/close";
        string bodyJson = _idempotencyResolver.GetActorUserId() + "|" + System.Text.Json.JsonSerializer.Serialize(request);
        var idempotency = await _idempotencyResolver.ResolveAsync(
            this,
            requestPath,
            bodyJson);
        if (idempotency.ShouldStop)
        {
            return idempotency.BlockingResult!;
        }

        try
        {
            string? userId = _currentUserService.UserId
                ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                ?? User.Identity?.Name;

            var command = new CreateClosureCommand(
                ClosureDateUtc: DateTime.UtcNow,
                UserId: userId ?? "Cajero",
                Observation: request.Notes,
                Declarations: request.DeclaredAmounts
                    .Select(d => new DeclaredPaymentAmount(d.PaymentMethodId, d.Amount))
                    .ToList(),
                ActualClosingBalanceUsd: request.ActualClosingBalanceUsd,
                NextOpeningFundLocal: request.NextOpeningFundLocal,
                NextOpeningFundUsd: request.NextOpeningFundUsd,
                ConfirmDiscrepancy: request.ConfirmDiscrepancy,
                IsBlindCashier: isBlindCashier);

            // Post-cierre: el Reporte Z publica monto sistema y diferencia a cualquier rol.
            // El cierre ciego aplica solo al formulario previo (el servidor no expone esperados
            // antes de registrar el cierre).
            ShiftReportDto report;
            if (idempotency.Key is not null
                && idempotency.PayloadHash is not null
                && _dailyClosureService is IAtomicIdempotentClosureService atomicClosureService)
            {
                var result = await atomicClosureService.CreateClosureFromCommandAtomicAsync(
                    command,
                    idempotency.Key,
                    idempotency.PayloadHash,
                    requestPath,
                    completed => System.Text.Json.JsonSerializer.Serialize(MapShiftReport(completed)),
                    cancellationToken);
                report = MapShiftReport(result);
            }
            else
            {
                var result = await _dailyClosureService.CreateClosureFromCommandAsync(command, cancellationToken);
                report = MapShiftReport(result);
                await _idempotencyResolver.RegisterSuccessAsync(
                    idempotency,
                    requestPath,
                    System.Text.Json.JsonSerializer.Serialize(report),
                    cancellationToken);
            }

            if (HttpContext?.Response?.Headers != null)
            {
                HttpContext.Response.Headers["X-Cache-Lookup"] = "MISS";
            }

            return Ok(report);
        }
        catch (BlindRecountRequiredException ex)
        {
            return this.ApiBlindRecountRequired(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }
        catch (InvalidOperationException ex) when (ex.Message == DailyClosureService.DuplicateClosureDateMessage)
        {
            return this.ApiConflict(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }
        catch (DbUpdateException ex)
        {
            if (Backend.API.Services.IdempotencyRequestResolver.IsIdempotencyUniqueViolation(ex))
            {
                return await _idempotencyResolver.HandleCollisionAsync(this, ex, requestPath, idempotency.Key, idempotency.PayloadHash);
            }
            return this.ApiConflict("Conflicto de concurrencia al registrar el cierre del turno. Es posible que ya se haya ejecutado otro cierre en paralelo.");
        }
    }

    private static ShiftReportDto MapShiftReport(CloseShiftResult result)
    {
        var refundsSummary = result.RefundsSummary ?? RefundsSummaryDto.Empty;
        return new ShiftReportDto
        {
            ShiftId = result.ClosureId,
            CashierName = result.CashierName,
            CashierCedula = result.CashierCedula,
            ClosedAt = result.ClosedAt,
            ExchangeRate = result.ExchangeRate,
            ExpectedClosingBalanceUsd = result.ExpectedClosingBalanceUsd,
            ActualClosingBalanceUsd = result.ActualClosingBalanceUsd,
            DifferenceUsd = result.DifferenceUsd,
            ElectronicRefunds = result.ElectronicRefunds ?? Array.Empty<ElectronicRefundClosureDto>(),
            RefundsSummary = refundsSummary,
            RefundsByMethod = result.RefundsByMethod ?? refundsSummary.ByMethod,
            RefundItems = result.RefundItems ?? refundsSummary.Items,
            Observation = result.Observation,
            ElectronicChangeOutflows = result.ElectronicChangeOutflows,
            GrossInvoiceSalesBsS = result.GrossInvoiceSalesBsS,
            GrossInvoiceSalesUsd = result.GrossInvoiceSalesUsd,
            RoundingGainBsS = result.RoundingGainBsS,
            RoundingGainUsd = result.RoundingGainUsd,
            RoundingShortfallBsS = result.RoundingShortfallBsS,
            RoundingShortfallUsd = result.RoundingShortfallUsd,
            NetRoundingAdjustmentBsS = result.NetRoundingAdjustmentBsS,
            NetRoundingAdjustmentUsd = result.NetRoundingAdjustmentUsd,
            Details = result.Details.Select(d => new ShiftReportDetailDto
            {
                PaymentMethodId = d.PaymentMethodId,
                PaymentMethodName = d.PaymentMethodName,
                Currency = d.Currency,
                DeclaredAmount = d.DeclaredAmount,
                SystemAmount = d.SystemAmount,
                Difference = d.Difference,
                Status = d.Status
            }).ToList()
        };
    }

    [HttpGet("current/report")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult> GetCurrentReportAsync(CancellationToken cancellationToken)
    {
        var latestClosure = await _dailyClosureService.GetLatestClosureAsync(cancellationToken);

        if (latestClosure != null)
        {
            return await GetReportByIdAsync(latestClosure.Id, cancellationToken);
        }

        return this.ApiNotFound("No existe ningún cierre de caja registrado todavía.");
    }

    /// <summary>
    /// Métodos con movimiento en la ventana del turno actual, con el mismo criterio que WPF
    /// (esperado distinto de cero). Devuelve solo identidad y moneda: el formulario previo al
    /// cierre sigue ciego y nunca recibe montos esperados.
    /// </summary>
    [HttpGet("current/payment-methods")]
    [Authorize(Roles = ClosureAuthorizationPolicy.ShiftPaymentMethodsRoles)]
    public async Task<ActionResult> GetCurrentPaymentMethodsAsync(CancellationToken cancellationToken)
    {
        if (!await CanReadShiftPaymentMethodsLiveAsync(cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para consultar los métodos de pago del turno.");
        }

        var methods = await _dailyClosureService.GetBlindPaymentMethodsAsync(
            DateTime.UtcNow,
            cancellationToken);

        return Ok(methods ?? new List<ShiftPaymentMethodDto>());
    }

    [HttpGet("{id}/report")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult> GetReportByIdAsync(int id, CancellationToken cancellationToken)
    {
        var closure = await _dailyClosureService.GetClosureAsync(id, cancellationToken);

        if (closure == null)
        {
            return this.ApiNotFound("El reporte de cierre solicitado no existe.");
        }

        // #5: Preferir el snapshot congelado en DailyClosure antes de consultar Users para que
        // cambios posteriores en Users.Cedula o Users.Name no reescriban reportes Z históricos.
        string cashierName = !string.IsNullOrWhiteSpace(closure.CashierName)
            ? closure.CashierName
            : (closure.UserId ?? "Cajero Activo");
        string? resolvedCedula = !string.IsNullOrWhiteSpace(closure.CashierCedula)
            ? closure.CashierCedula
            : null;
        bool hasResolvedIdentity = !string.IsNullOrWhiteSpace(closure.CashierCedula);

        if ((string.IsNullOrWhiteSpace(closure.CashierName) || string.IsNullOrWhiteSpace(closure.CashierCedula))
            && int.TryParse(closure.UserId, out int parsedId))
        {
            var identity = await _dailyClosureService.GetCashierIdentityAsync(parsedId, cancellationToken);
            if (identity is not null)
            {
                if (!hasResolvedIdentity)
                {
                    hasResolvedIdentity = true;
                    resolvedCedula = identity.Value.Cedula;
                }
                if (string.IsNullOrWhiteSpace(closure.CashierName) && !string.IsNullOrWhiteSpace(identity.Value.Name))
                {
                    cashierName = identity.Value.Name;
                }
            }
            else if (string.IsNullOrWhiteSpace(closure.CashierName))
            {
                var displayName = await _dailyClosureService.GetCashierDisplayNameAsync(parsedId, cancellationToken);
                if (displayName != null)
                {
                    cashierName = displayName;
                }
            }
        }

        bool isElevated = User.IsInRole(nameof(Core.Entities.UserRole.Admin)) || User.IsInRole(nameof(Core.Entities.UserRole.Manager));
        if (!isElevated)
        {
            var identityId = _currentUserService.UserId ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            var identityName = User.Identity?.Name;
            var identityCedula = User.FindFirst(System.Security.Claims.ClaimTypes.SerialNumber)?.Value;
            string? ownerCedula = hasResolvedIdentity
                ? resolvedCedula
                : closure.Observation;
            bool isOwner = (!string.IsNullOrEmpty(closure.UserId) && !string.IsNullOrEmpty(identityId) && closure.UserId == identityId)
                        || (!string.IsNullOrEmpty(closure.UserId) && !string.IsNullOrEmpty(identityName)
                                && string.Equals(closure.UserId, identityName, System.StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrEmpty(ownerCedula) && !string.IsNullOrEmpty(identityCedula)
                                && string.Equals(ownerCedula, identityCedula, System.StringComparison.OrdinalIgnoreCase));

            if (!isOwner)
            {
                return this.ApiForbidden("Acceso denegado: no tiene permisos para consultar este reporte.");
            }
        }

        var settingsService = _systemSettingsService
            ?? HttpContext?.RequestServices?.GetService(typeof(ISystemSettingsService)) as ISystemSettingsService;
        var tolerances = await ClosureTolerancePolicy.ResolveAsync(settingsService, cancellationToken);
        var details = ShiftReportMapper.MapDetails(
            closure.Details,
            closure.ExchangeRate,
            tolerances.UsdTolerance,
            tolerances.BsSTolerance);

        string cashierCedula = hasResolvedIdentity
            ? (resolvedCedula ?? "V-00000000")
            : (closure.Observation ?? "V-00000000");

        var refundsSummary = closure.RefundsSummary ?? RefundsSummaryDto.Empty;
        return Ok(new ShiftReportDto
        {
            ShiftId = closure.Id,
            CashierName = cashierName,
            CashierCedula = cashierCedula,
            ClosedAt = closure.ClosureDate,
            ExchangeRate = closure.ExchangeRate,
            // Post-cierre el Reporte Z publica esperado y diferencia USD a cualquier rol.
            ExpectedClosingBalanceUsd = closure.ExpectedClosingBalanceUsd,
            ActualClosingBalanceUsd = closure.ActualClosingBalanceUsd,
            DifferenceUsd = closure.DifferenceUsd,
            ElectronicRefunds = closure.ElectronicRefunds ?? Array.Empty<ElectronicRefundClosureDto>(),
            RefundsSummary = refundsSummary,
            RefundsByMethod = closure.RefundsByMethod ?? refundsSummary.ByMethod,
            RefundItems = closure.RefundItems ?? refundsSummary.Items,
            Observation = closure.Observation,
            ElectronicChangeOutflows = closure.ElectronicChangeOutflows,
            GrossInvoiceSalesBsS = closure.GrossInvoiceSalesBsS,
            GrossInvoiceSalesUsd = closure.GrossInvoiceSalesUsd,
            RoundingGainBsS = closure.RoundingGainBsS,
            RoundingGainUsd = closure.RoundingGainUsd,
            RoundingShortfallBsS = closure.RoundingShortfallBsS,
            RoundingShortfallUsd = closure.RoundingShortfallUsd,
            NetRoundingAdjustmentBsS = closure.NetRoundingAdjustmentBsS,
            NetRoundingAdjustmentUsd = closure.NetRoundingAdjustmentUsd,
            Details = details
        });
    }

    // ------------------------------------------------------------------ Unified closure control center (S2)

    private sealed record LockActorContext(
        int UserId,
        string UserName,
        Core.DTOs.UserDto? LiveUser,
        bool LiveLookupAvailable);

    private bool IsDriverDenied()
        => User?.IsInRole("Driver") == true
            || _currentUserService.UserRole == Core.Entities.UserRole.Driver;

    private IShiftOperationalLockService? ResolveShiftOperationalLockService()
        => _shiftOperationalLockService
            ?? HttpContext?.RequestServices?.GetService(typeof(IShiftOperationalLockService)) as IShiftOperationalLockService;

    private IShiftOperationalLockNotifier? ResolveShiftOperationalLockNotifier()
        => _shiftOperationalLockNotifier
            ?? HttpContext?.RequestServices?.GetService(typeof(IShiftOperationalLockNotifier)) as IShiftOperationalLockNotifier;

    private static string? NormalizeLockType(string? lockType)
    {
        if (string.IsNullOrWhiteSpace(lockType))
        {
            return null;
        }

        string trimmed = lockType.Trim();
        if (string.Equals(trimmed, "Cash", StringComparison.OrdinalIgnoreCase))
        {
            return "Cash";
        }

        if (string.Equals(trimmed, "Sales", StringComparison.OrdinalIgnoreCase))
        {
            return "Sales";
        }

        return null;
    }

    private async Task<LockActorContext> ResolveLockActorAsync(CancellationToken cancellationToken)
    {
        string? actorId = ClosureAuthorizationPolicy.ResolveActorId(_currentUserService.UserId, User);
        int.TryParse(actorId, out int parsedUserId);
        int userId = parsedUserId > 0 ? parsedUserId : 0;

        string fallbackName = User?.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value
            ?? User?.Identity?.Name
            ?? (userId > 0 ? $"Usuario #{userId}" : "Usuario");

        Core.DTOs.UserDto? liveUser = null;
        bool liveLookupAvailable = false;
        if (userId > 0)
        {
            var userService = ResolveUserService();
            if (userService is not null)
            {
                liveLookupAvailable = true;
                liveUser = await userService.GetUserAsync(userId, cancellationToken);
            }
        }

        string userName = !string.IsNullOrWhiteSpace(liveUser?.Name) ? liveUser!.Name : fallbackName;
        return new LockActorContext(userId, userName, liveUser, liveLookupAvailable);
    }

    private bool CanLockOperationalLive(LockActorContext actor)
    {
        if (IsDriverDenied())
        {
            return false;
        }

        var role = ClosureAuthorizationPolicy.Assess(User, _currentUserService.UserRole);
        if (role.IsSupervisor)
        {
            // Supervisor exists only as a role string claim (enum has no Supervisor member).
            return true;
        }

        if (actor.LiveLookupAvailable)
        {
            var user = actor.LiveUser;
            if (user is null || !user.IsActive)
            {
                return false;
            }

            if (user.Role is Core.Entities.UserRole.Admin or Core.Entities.UserRole.Manager)
            {
                return true;
            }

            return user.Role == Core.Entities.UserRole.Cashier && user.CanCloseDailySales;
        }

        if (role.HasRoleIdentity)
        {
            if (role.IsElevated)
            {
                return true;
            }

            // Legacy direct construction without live user lookup keeps the role-attribute gate.
            return role.IsCashier;
        }

        return true;
    }

    private bool IsAdminLive(LockActorContext actor)
    {
        if (IsDriverDenied())
        {
            return false;
        }

        if (actor.LiveLookupAvailable)
        {
            return actor.LiveUser is not null
                && actor.LiveUser.IsActive
                && actor.LiveUser.Role == Core.Entities.UserRole.Admin;
        }

        return User?.IsInRole("Admin") == true
            || _currentUserService.UserRole == Core.Entities.UserRole.Admin;
    }

    private async Task NotifyShiftOperationalLocksChangedAsync(
        int sessionId,
        bool isCashOperationsLocked,
        bool isSalesLocked,
        CancellationToken cancellationToken)
    {
        var notifier = ResolveShiftOperationalLockNotifier();
        if (notifier is null)
        {
            return;
        }

        try
        {
            await notifier.NotifyShiftOperationalLocksChangedAsync(
                sessionId,
                isCashOperationsLocked,
                isSalesLocked,
                cancellationToken);
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn(
                $"[ShiftOperationalLocks] No se pudo publicar ShiftOperationalLocksChanged para la sesión {sessionId}: {ex.Message}",
                nameof(ShiftsController));
        }
    }

    [HttpGet("current/locks")]
    [Authorize(Roles = "Admin,Manager,Supervisor,Cashier")]
    public async Task<ActionResult<ShiftOperationalLocksDto>> GetCurrentOperationalLocksAsync(CancellationToken cancellationToken)
    {
        var lockService = ResolveShiftOperationalLockService();
        if (lockService is null)
        {
            // Legacy direct constructions without the service keep the empty payload contract.
            return Ok(new ShiftOperationalLocksDto());
        }

        return Ok(await lockService.GetCurrentAsync(cancellationToken));
    }

    [RequireSecurityStampValidation]
    [HttpPost("current/operational-locks")]
    [Authorize(Roles = "Admin,Manager,Supervisor,Cashier")]
    public async Task<ActionResult<ShiftOperationalLocksDto>> SetCurrentOperationalLockAsync(
        [FromBody] SetShiftOperationalLockRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return this.ApiBadRequest("La solicitud de bloqueo operativo es obligatoria.");
        }

        string? lockType = NormalizeLockType(request.LockType);
        if (lockType is null)
        {
            return this.ApiBadRequest("El tipo de bloqueo debe ser 'Cash' o 'Sales'.");
        }

        var actor = await ResolveLockActorAsync(cancellationToken);
        if (request.Locked)
        {
            if (!CanLockOperationalLive(actor))
            {
                return this.ApiForbidden("Acceso denegado: no tiene permisos para bloquear operaciones del turno.");
            }
        }
        else
        {
            if (!IsAdminLive(actor))
            {
                return this.ApiForbidden(UnlockAdminOnlyMessage);
            }

            if (string.IsNullOrWhiteSpace(request.Reason))
            {
                return this.ApiBadRequest(UnlockReasonRequiredMessage);
            }
        }

        var lockService = ResolveShiftOperationalLockService();
        if (lockService is null)
        {
            return this.ApiProblem(
                "No se pudo acceder al contexto de ventas para gestionar los bloqueos operativos del turno.",
                Microsoft.AspNetCore.Http.StatusCodes.Status500InternalServerError,
                "Error");
        }

        ShiftOperationalLockChangeResult? change;
        try
        {
            change = await lockService.SetAsync(
                lockType,
                request.Locked,
                request.Reason,
                actor.UserId,
                actor.UserName,
                cancellationToken);
        }
        catch (ArgumentException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }

        if (change is null)
        {
            return this.ApiConflict("No existe una sesión de caja activa para gestionar los bloqueos operativos del turno.");
        }

        if (change.Changed)
        {
            await NotifyShiftOperationalLocksChangedAsync(
                change.Locks.SessionId ?? 0,
                change.Locks.IsCashOperationsLocked,
                change.Locks.IsSalesLocked,
                cancellationToken);
        }

        return Ok(change.Locks);
    }
}

