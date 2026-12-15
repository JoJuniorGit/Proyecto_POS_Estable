using Backend.API.Attributes;
using Backend.API.Services;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Receipts;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Controllers;

/// <summary>
/// T2a (Paso 13 / 8.188, S1/S4/S5): superficie HTTP de los egresos de caja chica del turno.
/// El registro y la anulación comparten el patrón de acciones protegidas: sin token (o con token
/// inválido/ajeno/ya usado/contexto distinto) responden 403 con authorizationAction=PettyCashExpense
/// y el contexto exacto; con un X-Authorization-Token vigente lo consumen (single-use) y reintentan.
/// </summary>
[RequireSecurityStampValidation]
[Authorize]
[ApiController]
[Route("api/cashdrawer/petty-cash")]
public class PettyCashController : ControllerBase
{
    private const string AuthorizationTokenHeader = "X-Authorization-Token";

    private readonly IPettyCashService _pettyCashService;
    private readonly ICurrentUserService _currentUserService;
    // Opcional para preservar la construccion directa historica de tests; si falta, el gate de
    // autorizacion falla cerrado con el 403 del contrato.
    private readonly IAuthorizationCoordinator? _authorizationCoordinator;
    private readonly ISystemSettingsService? _settingsService;
    private readonly IdempotencyRequestResolver _idempotencyResolver;
    private readonly ICashDrawerChangedNotifier? _cashDrawerChangedNotifier;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public PettyCashController(
        IPettyCashService pettyCashService,
        ICurrentUserService currentUserService,
        IAuthorizationCoordinator? authorizationCoordinator = null,
        ISystemSettingsService? settingsService = null,
        IIdempotencyService? idempotencyService = null,
        ICashDrawerChangedNotifier? cashDrawerChangedNotifier = null)
    {
        _pettyCashService = pettyCashService;
        _currentUserService = currentUserService;
        _authorizationCoordinator = authorizationCoordinator;
        _settingsService = settingsService;
        _cashDrawerChangedNotifier = cashDrawerChangedNotifier;
        _idempotencyResolver = new IdempotencyRequestResolver(idempotencyService, currentUserService);
    }

    /// <summary>
    /// Registra el egreso de caja chica. La tasa BCV, la valoración bimonetaria y la liquidez por
    /// moneda las resuelve el servidor; el usuario autenticado prevalece como ejecutor.
    /// </summary>
    [RequireSecurityStampValidation]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    [HttpPost]
    [ProducesResponseType(typeof(PettyCashExpenseResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PettyCashExpenseResultDto>> RegisterAsync(
        [FromBody] PettyCashExpenseRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return this.ApiBadRequest("La solicitud del gasto de caja chica es requerida.");
        }

        string requestPath = HttpContext?.Request?.Path.Value ?? "/api/cashdrawer/petty-cash";
        if (Request?.Headers != null && string.IsNullOrWhiteSpace(Request.Headers["Idempotency-Key"]) && !string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            Request.Headers["Idempotency-Key"] = request.IdempotencyKey;
        }

        var idempotency = await _idempotencyResolver.ResolveAsync(
            this,
            requestPath,
            System.Text.Json.JsonSerializer.Serialize(request),
            missingKeyMessage: "El encabezado Idempotency-Key es obligatorio para registrar un gasto de caja chica.");
        if (idempotency.ShouldStop)
        {
            return idempotency.BlockingResult!;
        }

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) && !string.IsNullOrWhiteSpace(idempotency.Key))
        {
            request.IdempotencyKey = idempotency.Key;
        }

        // El usuario autenticado prevalece como ejecutor del gasto (la firma no es delegable por
        // el cuerpo de la petición; mismo contrato del cierre de venta y del abono CxC).
        int? actingUserId = GetActorUserId();
        UserRole? actingRole = _currentUserService.UserRole;

        try
        {
            // Lote 11 (S1): el token (si la jerarquía lo exige) se consume dentro de la misma
            // transacción del gasto; el controlador ya no lo quema antes de tocar la caja.
            var result = await _pettyCashService.RegisterAsync(
                request,
                actingUserId,
                actingRole,
                cancellationToken: cancellationToken,
                idempotencyPayloadHash: idempotency.PayloadHash,
                requestPath: requestPath,
                consumeAuthorization: BuildConsumeDelegate(actingUserId));

            await NotifyCashDrawerChangedAsync(result.SessionId, cancellationToken);

            return Ok(result);
        }
        catch (PettyCashAuthorizationRequiredException signal)
        {
            return this.ApiForbidden(
                $"{signal.Message} Se requiere autorización de un Administrador o Supervisor.",
                BuildForbiddenExtensions(signal));
        }
        catch (KeyNotFoundException ex)
        {
            return this.ApiNotFound(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return this.ApiConflict(ex.Message);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) when (IdempotencyRequestResolver.IsIdempotencyUniqueViolation(ex))
        {
            return await _idempotencyResolver.HandleCollisionAsync(this, ex, requestPath, idempotency.Key, idempotency.PayloadHash);
        }
    }

    /// <summary>
    /// Anula el gasto de su sesión original abierta con motivo obligatorio. Genera la reversa
    /// compensatoria con los snapshots congelados del gasto (efecto neto 0 en la gaveta).
    /// </summary>
    [RequireSecurityStampValidation]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    [HttpPost("{id:int}/cancel")]
    [ProducesResponseType(typeof(PettyCashExpenseResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PettyCashExpenseResultDto>> CancelAsync(
        int id,
        [FromBody] PettyCashCancelRequest? request,
        CancellationToken cancellationToken = default)
    {
        string requestPath = HttpContext?.Request?.Path.Value ?? $"/api/cashdrawer/petty-cash/{id}/cancel";
        var idempotency = await _idempotencyResolver.ResolveIfPresentAsync(
            this,
            requestPath,
            System.Text.Json.JsonSerializer.Serialize(request));
        if (idempotency.ShouldStop)
        {
            return idempotency.BlockingResult!;
        }

        int? actingUserId = GetActorUserId();
        UserRole? actingRole = _currentUserService.UserRole;

        try
        {
            // Lote 11 (S1): el token de anulación se consume dentro de la transacción que marca
            // el gasto y crea la reversa; un fallo posterior revierte sin quemar la aprobación.
            var result = await _pettyCashService.CancelAsync(
                id,
                request?.Reason,
                actingUserId,
                actingRole,
                cancellationToken: cancellationToken,
                idempotencyPayloadHash: idempotency.PayloadHash,
                requestPath: requestPath,
                consumeAuthorization: BuildConsumeDelegate(actingUserId),
                idempotencyKey: idempotency.Key);

            await NotifyCashDrawerChangedAsync(result.SessionId, cancellationToken);

            return Ok(result);
        }
        catch (PettyCashAuthorizationRequiredException signal)
        {
            return this.ApiForbidden(
                $"{signal.Message} Se requiere autorización de un Administrador o Supervisor.",
                BuildForbiddenExtensions(signal));
        }
        catch (KeyNotFoundException ex)
        {
            return this.ApiNotFound(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return this.ApiConflict(ex.Message);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) when (IdempotencyRequestResolver.IsIdempotencyUniqueViolation(ex))
        {
            return await _idempotencyResolver.HandleCollisionAsync(this, ex, requestPath, idempotency.Key, idempotency.PayloadHash);
        }
    }

    /// <summary>Gastos del turno (activos y anulados) para el listado de caja y supervisión.</summary>
    // Model A (S1): the operational list is Admin-only; register/cancel keep their policies and
    // the voucher receipt keeps its owner check below.
    [Authorize(Roles = "Admin")]
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<PettyCashExpenseResultDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IReadOnlyList<PettyCashExpenseResultDto>>> GetSessionExpensesAsync(
        [FromQuery] int sessionId,
        CancellationToken cancellationToken = default)
    {
        if (sessionId <= 0)
        {
            return this.ApiBadRequest("La sesión de caja es requerida para consultar los gastos de caja chica.");
        }

        return Ok(await _pettyCashService.GetSessionExpensesAsync(sessionId, cancellationToken));
    }

    /// <summary>
    /// S7: vale de caja chica on-demand (PDF) con correlativo VCC-000001, fecha/hora de
    /// Venezuela, turno, categoria, concepto, montos duales a la tasa congelada,
    /// cajero/autorizador, sello de anulacion y lineas de firma. El cajero solo descarga sus
    /// propios vales (creador del gasto, mismo contrato del recibo de venta); Admin/Manager
    /// tienen bypass. Gasto inexistente -> 404. Sin cola de impresion.
    /// </summary>
    [Authorize(Roles = "Admin,Manager,Cashier")]
    [HttpGet("{id:int}/receipt")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetVoucherReceiptAsync(int id, CancellationToken cancellationToken = default)
    {
        var data = await _pettyCashService.GetVoucherDataAsync(id, cancellationToken);
        if (data is null)
        {
            return this.ApiNotFound($"El gasto de caja chica #{id} no existe.");
        }

        bool isElevated = User.IsInRole("Admin") || User.IsInRole("Manager");
        if (!isElevated)
        {
            int? actingUserId = GetActorUserId();
            if (actingUserId is null || data.CreatedByUserId != actingUserId.Value)
            {
                return this.ApiForbidden("Acceso denegado: no tiene permisos para descargar el vale de caja chica de otro usuario.");
            }
        }

        // Mismo contrato de los comprobantes de credito: el vale honra el ajuste de formato de
        // moneda; best-effort (si falla la lectura, Venezuelan).
        string? currencyFormat = null;
        try
        {
            if (_settingsService is not null)
            {
                currencyFormat = await _settingsService.GetSettingAsync("CurrencyFormat");
            }
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"No se pudo leer CurrencyFormat al generar el vale de caja chica #{id}: {ex.Message}", nameof(PettyCashController));
        }

        byte[] bytes = PettyCashVoucherPdfGenerator.BuildPdf(data.Context, MoneyFormat.ParseFormat(currencyFormat));
        return File(bytes, "application/pdf", $"{data.Context.VoucherCode}.pdf");
    }

    /// <summary>
    /// Lote 11 (S1): traduce el contexto calculado por el servicio de caja chica al contrato del
    /// coordinador y devuelve el resultado de dominio que el servicio evalúa dentro de su
    /// transacción. Sin token no se pasa callback: el servicio conserva su señal 403 original.
    /// </summary>
    private Func<PettyCashAuthorizationInput, CancellationToken, Task<Sales.Module.DTOs.ConsumeAuthorizationResult>>? BuildConsumeDelegate(int? actingUserId)
    {
        string? authorizationToken = ReadAuthorizationToken();
        if (string.IsNullOrWhiteSpace(authorizationToken) || _authorizationCoordinator is null || actingUserId is null)
        {
            return null;
        }

        return async (input, ct) =>
        {
            var context = new PettyCashExpenseAuthorizationContext
            {
                SessionId = input.SessionId,
                Currency = input.Currency,
                AmountBsS = input.AmountBsS,
                AmountUsd = input.AmountUsd,
                Category = input.Category,
                IsCancellation = input.IsCancellation,
                ExpenseId = input.ExpenseId,
                Beneficiary = input.Beneficiary,
                Concept = input.Concept
            };

            var consume = await _authorizationCoordinator.ConsumePettyCashExpenseAsync(
                authorizationToken,
                actingUserId,
                context,
                ct);
            return consume.ToSalesModuleResult();
        };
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
                $"[PettyCash] No se pudo publicar CashDrawerChanged para la sesión {sessionId}: {ex.Message}",
                nameof(PettyCashController));
        }
    }

    /// <summary>
    /// Contexto exacto del 403: el hub debe reenviarlo (sessionId, currency, amountBss, amountUsd,
    /// category, expenseId para anulaciones, beneficiary/concept) para que la solicitud quede
    /// ligada al mismo hash del token. Los enums viajan como enteros.
    /// </summary>
    private static IReadOnlyDictionary<string, object?> BuildForbiddenExtensions(PettyCashAuthorizationRequiredException signal) =>
        new Dictionary<string, object?>
        {
            ["authorizationRequired"] = true,
            ["authorizationAction"] = "PettyCashExpense",
            ["authorizationContext"] = new Dictionary<string, object?>
            {
                ["sessionId"] = signal.SessionId,
                ["currency"] = signal.Currency,
                ["amountBss"] = signal.AmountBsS,
                ["amountUsd"] = signal.AmountUsd,
                ["category"] = signal.Category,
                ["isCancellation"] = signal.IsCancellation,
                ["expenseId"] = signal.ExpenseId,
                ["beneficiary"] = signal.Beneficiary,
                ["concept"] = signal.Concept
            }
        };

    private string? ReadAuthorizationToken()
        => Request.Headers.TryGetValue(AuthorizationTokenHeader, out var headerValues)
            ? headerValues.ToString()
            : null;

    private int? GetActorUserId()
        => _currentUserService.UserId is not null && int.TryParse(_currentUserService.UserId, out int userId)
            ? userId
            : null;
}
