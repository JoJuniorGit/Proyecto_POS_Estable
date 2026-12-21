using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Attributes;
using Backend.API.Services;
using Core.Common;
using Core.DTOs;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Sales.Module.Interfaces;
using Sales.Module.Receipts;

namespace Backend.API.Controllers;

/// <summary>
/// Fase 1: Anticipos y Saldo a Favor del Cliente (bolsillos multimonedas Bs.S/USD).
/// Driver queda bloqueado por RBAC en todos los endpoints.
/// </summary>
[RequireSecurityStampValidation]
[Authorize(Roles = "Admin,Manager,Cashier")]
[ApiController]
[Route("api/customer-credit")]
public class CustomerCreditController : ControllerBase
{
    private const string AuthorizationTokenHeader = "X-Authorization-Token";

    private readonly ICustomerCreditService _customerCreditService;
    private readonly ICurrentUserService _currentUserService;
    private readonly ISystemSettingsService _settingsService;
    private readonly IdempotencyRequestResolver _idempotencyResolver;
    private readonly ISalesClaimNotifier? _salesClaimNotifier;
    private readonly ICashDrawerChangedNotifier? _cashDrawerChangedNotifier;
    private readonly IAuthorizationCoordinator? _authorizationCoordinator;

    public CustomerCreditController(
        ICustomerCreditService customerCreditService,
        ICurrentUserService currentUserService,
        ISystemSettingsService settingsService,
        IIdempotencyService? idempotencyService = null,
        ISalesClaimNotifier? salesClaimNotifier = null,
        ICashDrawerChangedNotifier? cashDrawerChangedNotifier = null,
        IAuthorizationCoordinator? authorizationCoordinator = null)
    {
        _customerCreditService = customerCreditService ?? throw new ArgumentNullException(nameof(customerCreditService));
        _currentUserService = currentUserService ?? throw new ArgumentNullException(nameof(currentUserService));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _idempotencyResolver = new IdempotencyRequestResolver(idempotencyService, currentUserService);
        _salesClaimNotifier = salesClaimNotifier;
        _cashDrawerChangedNotifier = cashDrawerChangedNotifier;
        _authorizationCoordinator = authorizationCoordinator;
    }

    [HttpGet]
    [ProducesResponseType(typeof(CustomerCreditSummaryListDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<CustomerCreditSummaryListDto>> GetCustomerCreditsAsync(
        [FromQuery] CustomerCreditFilterDto filter,
        CancellationToken cancellationToken = default)
    {
        var result = await _customerCreditService.GetCustomerCreditsAsync(
            filter ?? new CustomerCreditFilterDto(),
            cancellationToken);
        return Ok(result);
    }

    [HttpGet("customers/{customerId:int}")]
    [ProducesResponseType(typeof(CustomerCreditDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CustomerCreditDetailDto>> GetCustomerCreditDetailAsync(
        int customerId,
        [FromQuery] int lotsPage = 1,
        [FromQuery] int lotsPageSize = 100,
        [FromQuery] int movementsPage = 1,
        [FromQuery] int movementsPageSize = 100,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var detail = await _customerCreditService.GetCustomerCreditDetailAsync(
                customerId,
                cancellationToken,
                lotsPage,
                lotsPageSize,
                movementsPage,
                movementsPageSize);
            return Ok(detail);
        }
        catch (KeyNotFoundException ex)
        {
            return this.ApiNotFound(ex.Message);
        }
    }

    [HttpGet("customers/{customerId:int}/balances")]
    [ProducesResponseType(typeof(CustomerCreditBalancesDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CustomerCreditBalancesDto>> GetCustomerBalancesAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var balances = await _customerCreditService.GetCustomerBalancesAsync(customerId, cancellationToken);
            return Ok(balances);
        }
        catch (KeyNotFoundException ex)
        {
            return this.ApiNotFound(ex.Message);
        }
    }

    [HttpPost("advances")]
    [ProducesResponseType(typeof(RegisterCustomerAdvanceResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<RegisterCustomerAdvanceResultDto>> RegisterAdvanceAsync(
        [FromBody] RegisterCustomerAdvanceRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
        {
            return this.ApiBadRequest("La solicitud de anticipo es requerida.");
        }

        if (!TryGetActorUserId(out int actorUserId))
        {
            return this.ApiUnauthorized("No se pudo identificar al usuario autenticado.");
        }

        string requestPath = "/api/customer-credit/advances";
        MirrorIdempotencyHeader(request.IdempotencyKey);
        string bodyJson = actorUserId + "|" + JsonSerializer.Serialize(request);
        var resolved = await _idempotencyResolver.ResolveIfPresentAsync(
            this,
            requestPath,
            bodyJson,
            parseNumericBodyAsInvoice: false);
        if (resolved.ShouldStop)
        {
            return (ActionResult<RegisterCustomerAdvanceResultDto>)resolved.BlockingResult!;
        }

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) && !string.IsNullOrWhiteSpace(resolved.Key))
        {
            request.IdempotencyKey = resolved.Key;
        }

        try
        {
            var result = await _customerCreditService.RegisterAdvanceAsync(
                request,
                actorUserId,
                HttpContext?.RequestAborted ?? cancellationToken);

            await _idempotencyResolver.RegisterSuccessAsync(
                resolved,
                requestPath,
                JsonSerializer.Serialize(result),
                cancellationToken);

            await NotifyChangesAsync(result.Lot.CashShiftId, cancellationToken);
            return Ok(result);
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
            var collision = await _idempotencyResolver.HandleCollisionAsync(this, ex, requestPath, resolved.Key, resolved.PayloadHash);
            return (ActionResult<RegisterCustomerAdvanceResultDto>)collision;
        }
    }

    [Authorize(Roles = "Admin,Manager")]
    [HttpPost("advances/{lotId:int}/void")]
    [ProducesResponseType(typeof(VoidCustomerAdvanceResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<VoidCustomerAdvanceResultDto>> VoidAdvanceAsync(
        int lotId,
        [FromBody] VoidCustomerAdvanceRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
        {
            return this.ApiBadRequest("La solicitud de anulación es requerida.");
        }

        if (!TryGetActorUserId(out int actorUserId))
        {
            return this.ApiUnauthorized("No se pudo identificar al usuario autenticado.");
        }

        string requestPath = $"/api/customer-credit/advances/{lotId}/void";
        MirrorIdempotencyHeader(request.IdempotencyKey);
        string bodyJson = actorUserId + "|" + JsonSerializer.Serialize(request);
        var resolved = await _idempotencyResolver.ResolveIfPresentAsync(
            this,
            requestPath,
            bodyJson,
            parseNumericBodyAsInvoice: false);
        if (resolved.ShouldStop)
        {
            return (ActionResult<VoidCustomerAdvanceResultDto>)resolved.BlockingResult!;
        }

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) && !string.IsNullOrWhiteSpace(resolved.Key))
        {
            request.IdempotencyKey = resolved.Key;
        }

        try
        {
            var result = await _customerCreditService.VoidAdvanceAsync(
                lotId,
                request,
                actorUserId,
                HttpContext?.RequestAborted ?? cancellationToken);

            await _idempotencyResolver.RegisterSuccessAsync(
                resolved,
                requestPath,
                JsonSerializer.Serialize(result),
                cancellationToken);

            await NotifyChangesAsync(null, cancellationToken);
            return Ok(result);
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
    }

    [HttpPost("customers/{customerId:int}/refund")]
    [ProducesResponseType(typeof(RefundCustomerAdvanceResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<RefundCustomerAdvanceResultDto>> RefundAdvanceCashAsync(
        int customerId,
        [FromBody] RefundCustomerAdvanceRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
        {
            return this.ApiBadRequest("La solicitud de retiro es requerida.");
        }

        if (!TryGetActorUserId(out int actorUserId))
        {
            return this.ApiUnauthorized("No se pudo identificar al usuario autenticado.");
        }

        string requestPath = $"/api/customer-credit/customers/{customerId}/refund";
        MirrorIdempotencyHeader(request.IdempotencyKey);
        string bodyJson = actorUserId + "|" + JsonSerializer.Serialize(request);
        var resolved = await _idempotencyResolver.ResolveIfPresentAsync(
            this,
            requestPath,
            bodyJson,
            parseNumericBodyAsInvoice: false);
        if (resolved.ShouldStop)
        {
            return (ActionResult<RefundCustomerAdvanceResultDto>)resolved.BlockingResult!;
        }

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) && !string.IsNullOrWhiteSpace(resolved.Key))
        {
            request.IdempotencyKey = resolved.Key;
        }

        int authorizedByAdminId = actorUserId;
        System.Func<CancellationToken, System.Threading.Tasks.Task<Sales.Module.DTOs.ConsumeAuthorizationResult>>? consumeAuthorization = null;
        if (!User.IsInRole("Admin"))
        {
            string? token = Request?.Headers != null && Request.Headers.TryGetValue(AuthorizationTokenHeader, out var values)
                ? values.ToString()
                : null;

            string normalizedCurrency = CurrencyCodeNormalizer.NormalizeToIso(request.Currency)
                ?? request.Currency.Trim().ToUpperInvariant();

            if (string.IsNullOrWhiteSpace(token) || _authorizationCoordinator is null)
            {
                return this.ApiForbidden(
                    "Solo un Administrador puede autorizar el retiro / devolución en efectivo de un anticipo.",
                    BuildRefundForbiddenExtensions(customerId, normalizedCurrency, request.Amount));
            }

            var context = new CustomerAdvanceRefundAuthorizationContext
            {
                CustomerId = customerId,
                Currency = normalizedCurrency,
                Amount = Math.Round(request.Amount, 2, MidpointRounding.AwayFromZero)
            };

            // Lote 11 (S1): el token se consume dentro de la transacción de la devolución; el
            // replay idempotente ya se resolvió arriba y un rollback no quema la aprobación.
            consumeAuthorization = async ct =>
            {
                var consume = await _authorizationCoordinator.ConsumeCustomerAdvanceRefundAsync(
                    token,
                    actorUserId,
                    context,
                    ct);
                return consume.ToSalesModuleResult();
            };

            authorizedByAdminId = 0;
        }

        try
        {
            var result = await _customerCreditService.RefundAdvanceCashAsync(
                customerId,
                request,
                actorUserId,
                authorizedByAdminId,
                HttpContext?.RequestAborted ?? cancellationToken,
                resolved.PayloadHash,
                requestPath,
                consumeAuthorization);

            await NotifyChangesAsync(result.CashShiftId, cancellationToken);
            return Ok(result);
        }
        catch (Sales.Module.DTOs.AuthorizationConsumeFailedException)
        {
            return this.ApiForbidden(
                "La devolución en efectivo de un anticipo requiere autorización especial de un Administrador.",
                BuildRefundForbiddenExtensions(customerId, request.Currency, request.Amount));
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
    }

    [HttpGet("advances/{lotId:int}/ticket")]
    [ProducesResponseType(typeof(CustomerAdvanceTicketDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CustomerAdvanceTicketDto>> GetAdvanceTicketAsync(
        int lotId,
        CancellationToken cancellationToken = default)
    {
        var ticket = await _customerCreditService.GetAdvanceTicketDataAsync(lotId, cancellationToken);
        if (ticket == null)
        {
            return this.ApiNotFound($"Anticipo #{lotId} no encontrado.");
        }

        return Ok(ticket);
    }

    [HttpGet("advances/{lotId:int}/receipt")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetAdvanceReceiptPdfAsync(
        int lotId,
        CancellationToken cancellationToken = default)
    {
        var ticket = await _customerCreditService.GetAdvanceTicketDataAsync(lotId, cancellationToken);
        if (ticket == null)
        {
            return this.ApiNotFound($"Anticipo #{lotId} no encontrado.");
        }

        string? currencyFormat = null;
        try
        {
            currencyFormat = await _settingsService.GetSettingAsync("CurrencyFormat");
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"No se pudo leer CurrencyFormat al generar recibo de anticipo #{lotId}: {ex.Message}", nameof(CustomerCreditController));
        }

        byte[] pdfBytes = CustomerAdvanceReceiptPdfGenerator.BuildPdf(ticket, MoneyFormat.ParseFormat(currencyFormat));
        return File(pdfBytes, "application/pdf", $"Anticipo_{ticket.ReceiptNumber}.pdf");
    }

    [HttpGet("settings/advance-expiration-days")]
    [ProducesResponseType(typeof(AdvanceExpirationSettingDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<AdvanceExpirationSettingDto>> GetAdvanceExpirationDaysAsync(
        CancellationToken cancellationToken = default)
    {
        int days = await _customerCreditService.GetAdvanceExpirationDaysAsync(cancellationToken);
        return Ok(new AdvanceExpirationSettingDto { Days = days });
    }

    private bool TryGetActorUserId(out int userId)
        => int.TryParse(_currentUserService.UserId, out userId) && userId > 0;

    private void MirrorIdempotencyHeader(string? bodyKey)
    {
        if (Request?.Headers != null && string.IsNullOrWhiteSpace(Request.Headers["Idempotency-Key"]) && !string.IsNullOrWhiteSpace(bodyKey))
        {
            Request.Headers["Idempotency-Key"] = bodyKey;
        }
    }

    private static IReadOnlyDictionary<string, object?> BuildRefundForbiddenExtensions(int customerId, string currency, decimal amount) =>
        new Dictionary<string, object?>
        {
            ["authorizationRequired"] = true,
            ["authorizationAction"] = "CustomerAdvanceRefund",
            ["authorizationContext"] = new Dictionary<string, object?>
            {
                ["customerId"] = customerId,
                ["currency"] = currency,
                ["amount"] = Math.Round(amount, 2, MidpointRounding.AwayFromZero)
            }
        };

    private async Task NotifyChangesAsync(int? sessionId, CancellationToken cancellationToken)
    {
        if (_salesClaimNotifier != null)
        {
            try
            {
                await _salesClaimNotifier.NotifyCreditReceivablesChangedAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogWarn($"No se pudo notificar CreditReceivablesUpdated: {ex.Message}", nameof(CustomerCreditController));
            }
        }

        if (sessionId.HasValue && _cashDrawerChangedNotifier != null)
        {
            try
            {
                await _cashDrawerChangedNotifier.NotifyCashDrawerChangedAsync(sessionId.Value, cancellationToken);
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogWarn($"No se pudo notificar CashDrawerChanged: {ex.Message}", nameof(CustomerCreditController));
            }
        }
    }
}
