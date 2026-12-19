using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using Core.Interfaces;
using Core.Helpers;
using Sales.Module.Exceptions;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Backend.API.Attributes;
using Backend.API.Services;

namespace Backend.API.Controllers;

[RequireSecurityStampValidation]
[Authorize]
[ApiController]
[Route("api/[controller]")]
public class DailyClosureController : ControllerBase
{
    private readonly IDailyClosureService _closureService;
    private readonly ICurrentUserService _currentUserService;
    // Model A (S3): live close-permission lookups. Optional trailing parameter so historical
    // direct test constructions keep compiling; DI (and the request services) always supply it.
    private readonly IUserService? _userService;
    // 8.149 (SRE-02): clave obligatoria + replay para POST /api/dailyclosure.
    private readonly IdempotencyRequestResolver _idempotencyResolver;

    public DailyClosureController(
        IDailyClosureService closureService,
        ICurrentUserService currentUserService,
        IIdempotencyService? idempotencyService = null,
        IUserService? userService = null)
    {
        _closureService = closureService;
        _currentUserService = currentUserService;
        _userService = userService;
        _idempotencyResolver = new IdempotencyRequestResolver(idempotencyService, currentUserService);
    }

    // Model A (S3): live check via IUserService at this HTTP boundary only. A resolvable
    // actor whose user row is missing fails closed; only an indeterminate legacy construction
    // without a user service keeps the role gate. The real pipeline always resolves an active user.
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

    // S2: expected-totals and preview are role-restricted to Admin/Manager/Supervisor. A known
    // non-elevated role is rejected before any lookup (Cashier/Cajero even with grants); a live
    // user row, when resolvable, must be active Admin/Manager. Supervisor exists only as a role
    // string claim (enum has no Supervisor), and indeterminate legacy constructions keep the
    // role-attribute gate.
    private async Task<bool> CanReadExpectedTotalsLiveAsync(CancellationToken cancellationToken)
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
            return role.IsElevated || !role.HasRoleIdentity;
        }

        var userService = _userService
            ?? HttpContext?.RequestServices?.GetService(typeof(IUserService)) as IUserService;
        if (userService is null)
        {
            return role.IsElevated || !role.HasRoleIdentity;
        }

        var user = await userService.GetUserAsync(authUserId, cancellationToken);
        if (user is null || !user.IsActive)
        {
            return false;
        }

        return user.Role is Core.Entities.UserRole.Admin or Core.Entities.UserRole.Manager;
    }

    // S5/S6: server-side blind classification for POST /api/dailyclosure. Admin/Manager/Supervisor
    // claims keep the legacy path; a live Cashier user or explicit Cashier/Cajero claim is blind.
    // An indeterminate legacy construction (no role/user identity) defaults to non-blind.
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
            var userService = _userService
                ?? HttpContext?.RequestServices?.GetService(typeof(IUserService)) as IUserService;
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

    [HttpGet("expected-totals")]
    [Authorize(Roles = ClosureAuthorizationPolicy.ElevatedRoles)]
    public async Task<ActionResult<List<ExpectedTotalDto>>> GetExpectedTotalsAsync([FromQuery] DateTime dateUtc, CancellationToken cancellationToken)
    {
        if (!await CanReadExpectedTotalsLiveAsync(cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para consultar los totales esperados.");
        }

        if (dateUtc == default)
        {
            return this.ApiBadRequest("El parámetro dateUtc es obligatorio.");
        }

        var totals = await _closureService.GetExpectedTotalsByPaymentMethodAsync(dateUtc, cancellationToken);
        return Ok(totals);
    }

    [HttpGet("preview")]
    [Authorize(Roles = ClosureAuthorizationPolicy.ElevatedRoles)]
    public async Task<ActionResult<DailyClosurePreviewDto>> GetPreviewAsync([FromQuery] DateTime dateUtc, CancellationToken cancellationToken)
    {
        if (!await CanReadExpectedTotalsLiveAsync(cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para consultar la vista previa del cierre diario.");
        }

        if (dateUtc == default)
        {
            return this.ApiBadRequest("El parámetro dateUtc es obligatorio.");
        }

        var preview = await _closureService.GetPreviewAsync(dateUtc, cancellationToken);
        return Ok(preview);
    }

    [RequireSecurityStampValidation]
    [HttpPost]
    public async Task<ActionResult> CreateClosureAsync([FromBody] CreateClosureRequest request, CancellationToken cancellationToken)
    {
        if (User.IsInRole("Driver"))
        {
            return this.ApiForbidden("El rol Driver no tiene permisos para registrar cierres diarios.");
        }

        if (!await CanCloseDailySalesLiveAsync(cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para registrar el cierre diario.");
        }

        bool isBlindCashier = await IsBlindCashierLiveAsync(cancellationToken);
        string? validationError = ValidateClosureRequest(request, isBlindCashier);
        if (validationError is not null)
        {
            return this.ApiBadRequest(validationError);
        }

        // 8.149 (SRE-02): clave obligatoria + replay/422 antes de resolver fecha/tasa y persistir.
        string requestPath = "/api/dailyclosure";
        string bodyJson = _idempotencyResolver.GetActorUserId() + "|" + System.Text.Json.JsonSerializer.Serialize(request);
        var resolved = await _idempotencyResolver.ResolveAsync(this, requestPath, bodyJson);
        if (resolved.ShouldStop) return resolved.BlockingResult!;

        return await ExecuteCreateClosureAsync(request, cancellationToken, isBlindCashier, resolved, requestPath);
    }

    private async Task<ActionResult> ExecuteCreateClosureAsync(
        CreateClosureRequest request,
        CancellationToken cancellationToken,
        bool isBlindCashier,
        IdempotencyResolution? idempotency = null,
        string? requestPath = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            string finalUserId = ResolveUserId();
            DateTime closureDate = ResolveClosureDate(request.ClosureDate, finalUserId, User.IsInRole("Admin"));
            string? effectiveObservation = !string.IsNullOrWhiteSpace(request.Notes)
                ? request.Notes
                : request.Observation;

            var command = new CreateClosureCommand(
                ClosureDateUtc: closureDate,
                UserId: finalUserId,
                Observation: effectiveObservation,
                Declarations: request.Details
                    .Select(d => new DeclaredPaymentAmount(d.PaymentMethodId, d.ActualAmountBsS))
                    .ToList(),
                ActualClosingBalanceUsd: request.ActualClosingBalanceUsd,
                NextOpeningFundLocal: request.NextOpeningFundLocal,
                NextOpeningFundUsd: request.NextOpeningFundUsd,
                ConfirmDiscrepancy: request.ConfirmDiscrepancy,
                IsBlindCashier: isBlindCashier);

            // Post-cierre el comprobante publica monto sistema y diferencia a cualquier rol.
            // El cierre ciego aplica solo al formulario previo, no al resultado registrado.
            CloseShiftResult result;
            if (idempotency.HasValue && _closureService is IAtomicIdempotentClosureService atomicClosureService)
            {
                // SRE-02a: el servicio real persiste la clave dentro de la misma transacción
                // Serializable del cierre; el replay devuelve el mismo Reporte Z completo.
                result = await atomicClosureService.CreateClosureFromCommandAtomicAsync(
                    command,
                    idempotency.Value.Key,
                    idempotency.Value.PayloadHash,
                    requestPath,
                    completed => System.Text.Json.JsonSerializer.Serialize(completed),
                    cancellationToken);
            }
            else
            {
                result = await _closureService.CreateClosureFromCommandAsync(command, cancellationToken);
                if (idempotency.HasValue && requestPath != null)
                {
                    await _idempotencyResolver.RegisterSuccessAsync(
                        idempotency.Value,
                        requestPath,
                        System.Text.Json.JsonSerializer.Serialize(result),
                        cancellationToken);
                }
            }

            if (Response?.Headers != null)
            {
                Response.Headers["X-Cache-Lookup"] = "MISS";
            }

            return Ok(result);
        }
        catch (BlindRecountRequiredException ex)
        {
            return this.ApiBlindRecountRequired(ex.Message);
        }
        catch (InvalidOperationException ex) when (ex.Message == Sales.Module.Services.DailyClosureService.DuplicateClosureDateMessage)
        {
            return this.ApiConflict(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }
        catch (DbUpdateException ex) when (IsClosureDateUniqueViolation(ex))
        {
            // Carrera entre el guard serializable y el índice único: mismo conflicto explícito.
            return this.ApiConflict(Sales.Module.Services.DailyClosureService.DuplicateClosureDateMessage);
        }
        catch (DbUpdateException ex) when (idempotency.HasValue && IdempotencyRequestResolver.IsIdempotencyUniqueViolation(ex))
        {
            return await _idempotencyResolver.HandleCollisionAsync(this, ex, requestPath!, idempotency.Value.Key, idempotency.Value.PayloadHash);
        }
        catch (DbUpdateException)
        {
            return this.ApiConflict("Conflicto de concurrencia al registrar el cierre diario. Es posible que ya se haya ejecutado otro cierre en paralelo.");
        }
    }

    private static bool IsClosureDateUniqueViolation(DbUpdateException ex)
    {
        string combined = ex.Message + "|" + (ex.InnerException?.Message ?? "");
        return combined.Contains("IX_DailyClosures_ClosureDate", StringComparison.Ordinal)
            || combined.Contains("DailyClosures.ClosureDate", StringComparison.Ordinal);
    }

    private string ResolveUserId()
    {
        string? authenticatedUserId = _currentUserService.UserId
            ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? User.Identity?.Name;

        return !string.IsNullOrWhiteSpace(authenticatedUserId)
            ? authenticatedUserId
            : Core.Constants.SecurityConstants.RootAdminUsername;
    }

    private static string? ValidateClosureRequest(CreateClosureRequest? request, bool isBlindCashier)
    {
        if (request?.Details is null)
        {
            return "El arqueo debe incluir el desglose por métodos de pago.";
        }

        if (isBlindCashier)
        {
            // Blind cashier physical declarations may be empty (electronic-only shifts) and
            // electronic declarations are ignored/reconciled by the service; the physical
            // declarations are still validated (unknown/duplicate/negative) in the service.
            return null;
        }

        if (request.Details.Count == 0)
        {
            return "El arqueo debe incluir el desglose por métodos de pago.";
        }

        if (request.NextOpeningFundLocal is < 0m || request.NextOpeningFundUsd is < 0m)
        {
            return "El fondo de apertura del turno siguiente no puede ser negativo.";
        }

        var duplicatedMethodIds = request.Details
            .GroupBy(d => d.PaymentMethodId)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        return duplicatedMethodIds.Count > 0
            ? $"El desglose contiene métodos de pago duplicados: {string.Join(", ", duplicatedMethodIds)}."
            : null;
    }

    [HttpGet("by-date")]
    [Authorize(Roles = ClosureAuthorizationPolicy.ElevatedRoles)]
    public async Task<ActionResult<DailyClosureResponseDto>> GetClosureByDateAsync(
        [FromQuery] string? date,
        CancellationToken cancellationToken)
    {
        if (User?.IsInRole("Driver") == true || _currentUserService.UserRole == Core.Entities.UserRole.Driver)
        {
            return this.ApiForbidden("El rol Driver no tiene permisos para consultar cierres diarios.");
        }

        if (!await CanReadExpectedTotalsLiveAsync(cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para consultar cierres diarios.");
        }

        if (string.IsNullOrWhiteSpace(date)
            || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var localDate))
        {
            return this.ApiBadRequest("El parámetro date es obligatorio y debe tener el formato yyyy-MM-dd.");
        }

        var closure = await _closureService.GetClosureByDateAsync(localDate, cancellationToken);
        if (closure is null)
        {
            return this.ApiNotFound($"No existe un cierre diario registrado para la fecha {localDate:yyyy-MM-dd}.");
        }

        return Ok(closure);
    }

    // Model A (S4): Admin-only per-cashier breakdown of a persisted closure window.
    [HttpGet("{id:int}/cashier-breakdown")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<DailyClosureCashierBreakdownDto>> GetCashierBreakdownByIdAsync(
        int id,
        CancellationToken cancellationToken)
    {
        var breakdown = await _closureService.GetCashierBreakdownByClosureIdAsync(id, cancellationToken);
        if (breakdown is null)
        {
            return this.ApiNotFound($"No existe un cierre diario registrado con id {id}.");
        }

        return Ok(breakdown);
    }

    [HttpGet("by-date/cashier-breakdown")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<DailyClosureCashierBreakdownDto>> GetCashierBreakdownByDateAsync(
        [FromQuery] string? date,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(date)
            || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var localDate))
        {
            return this.ApiBadRequest("El parámetro date es obligatorio y debe tener el formato yyyy-MM-dd.");
        }

        var breakdown = await _closureService.GetCashierBreakdownByDateAsync(localDate, cancellationToken);
        if (breakdown is null)
        {
            return this.ApiNotFound($"No existe un cierre diario registrado para la fecha {localDate:yyyy-MM-dd}.");
        }

        return Ok(breakdown);
    }

    [HttpGet("{id}")]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<ActionResult<DailyClosureResponseDto>> GetClosureAsync(int id, CancellationToken cancellationToken)
    {
        var closure = await _closureService.GetClosureAsync(id, cancellationToken);
        if (closure == null) return NotFound();
        return Ok(closure);
    }

    private static DateTime ResolveClosureDate(DateTime requestDate, string userId, bool isAdmin)
    {
        if (requestDate == default)
        {
            return DateTime.UtcNow;
        }

        var now = DateTime.UtcNow;
        var requestedDateUtc = requestDate.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(requestDate, DateTimeKind.Utc)
            : requestDate.ToUniversalTime();

        if (!isAdmin)
        {
            return now;
        }

        if (requestedDateUtc > now.AddMinutes(5))
        {
            throw new InvalidOperationException("La fecha de cierre no puede ser en el futuro.");
        }

        if (now - requestedDateUtc > TimeSpan.FromHours(24))
        {
            throw new InvalidOperationException("No se permite registrar cierres con más de 24 horas de retroactividad.");
        }

        Core.Logging.AppLogger.LogSecurityAudit(
            $"[DAILY_CLOSURE_BACKDATE] Admin '{userId}' registró un cierre con fecha retroactiva: {requestedDateUtc:O} (Actual: {now:O})");

        return requestedDateUtc;
    }
}

