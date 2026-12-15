using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Attributes;
using Backend.API.Services;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Sales.Module.DTOs;
using Sales.Module.Exceptions;
using Sales.Module.Interfaces;
using Sales.Module.Receipts;

namespace Backend.API.Controllers;

/// <summary>
/// Fase 2 (Devoluciones, Cambios por Mercancía y Notas de Crédito): superficie REST unificada.
/// Bloquea por RBAC al rol Driver y exige autorización de Admin/Supervisor cuando ejecuta un Cajero.
/// </summary>
[RequireSecurityStampValidation]
[Authorize(Roles = "Admin,Manager,Cashier")]
[ApiController]
[Route("api/sales-returns")]
public class SalesReturnsController : ControllerBase
{
    private const string AuthorizationTokenHeader = "X-Authorization-Token";

    private readonly ISalesReturnService _salesReturnService;
    private readonly ICurrentUserService _currentUserService;
    private readonly ISystemSettingsService _settingsService;
    private readonly IdempotencyRequestResolver _idempotencyResolver;
    private readonly IAuthorizationCoordinator? _authorizationCoordinator;
    private readonly IManualPricePolicy? _manualPricePolicy;

    public SalesReturnsController(
        ISalesReturnService salesReturnService,
        ICurrentUserService currentUserService,
        ISystemSettingsService settingsService,
        IIdempotencyService? idempotencyService = null,
        IAuthorizationCoordinator? authorizationCoordinator = null,
        IManualPricePolicy? manualPricePolicy = null)
    {
        _salesReturnService = salesReturnService ?? throw new ArgumentNullException(nameof(salesReturnService));
        _currentUserService = currentUserService ?? throw new ArgumentNullException(nameof(currentUserService));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _idempotencyResolver = new IdempotencyRequestResolver(idempotencyService, currentUserService);
        _authorizationCoordinator = authorizationCoordinator;
        _manualPricePolicy = manualPricePolicy;
    }

    private UserRole? ResolveActorRole()
    {
        if (User?.IsInRole("Admin") == true) return UserRole.Admin;
        if (User?.IsInRole("Manager") == true) return UserRole.Manager;
        if (User?.IsInRole("Cashier") == true) return UserRole.Cashier;
        if (User?.IsInRole("Driver") == true) return UserRole.Driver;
        return _currentUserService.UserRole;
    }

    private bool CanViewReturnCosts() => ReturnCostMasker.CanViewCosts(ResolveActorRole());

    private async Task<bool> IsDirectManualPriceAllowedAsync(CancellationToken cancellationToken)
    {
        UserRole? role = ResolveActorRole();

        if (!role.HasValue)
        {
            return false;
        }

        if (_manualPricePolicy is not null)
        {
            return await _manualPricePolicy.IsRoleAllowedDirectOverrideAsync(role.Value, cancellationToken);
        }

        var raw = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.ManualPriceOverrideAllowedRoles);
        return Core.Services.ManualPricePolicy.ParseStoredOrDefault(raw).Contains(role.Value);
    }

    [HttpGet("sales/{saleId:int}/returnable")]
    [ProducesResponseType(typeof(ReturnableSaleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ReturnableSaleDto>> GetReturnableSaleAsync(
        int saleId,
        CancellationToken cancellationToken = default)
    {
        if (!await IsAuthorizedForSaleAsync(saleId, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para consultar esta venta.");
        }

        try
        {
            var result = await _salesReturnService.GetReturnableSaleAsync(saleId, cancellationToken);
            // LOTE 22B (S3): el costo de venta es información de margen; solo Admin/Manager lo ven.
            return Ok(CanViewReturnCosts() ? result : ReturnCostMasker.Mask(result));
        }
        catch (KeyNotFoundException ex)
        {
            return this.ApiNotFound(ex.Message);
        }
    }

    [HttpPost("sales/{saleId:int}/preview")]
    [ProducesResponseType(typeof(SalesReturnPreviewDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SalesReturnPreviewDto>> PreviewReturnAsync(
        int saleId,
        [FromBody] PreviewSalesReturnRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!await IsAuthorizedForSaleAsync(saleId, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para previsualizar devoluciones de esta venta.");
        }

        if (request == null)
        {
            return this.ApiBadRequest("La solicitud de previsualización es requerida.");
        }

        try
        {
            var preview = await _salesReturnService.PreviewReturnAsync(saleId, request, cancellationToken);
            return Ok(CanViewReturnCosts() ? preview : ReturnCostMasker.Mask(preview));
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

    [HttpGet("sales/{saleId:int}")]
    [ProducesResponseType(typeof(IReadOnlyList<SalesReturnSummaryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<SalesReturnSummaryDto>>> GetReturnsForSaleAsync(
        int saleId,
        CancellationToken cancellationToken = default)
    {
        if (!await IsAuthorizedForSaleAsync(saleId, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para consultar las devoluciones de esta venta.");
        }

        var returns = await _salesReturnService.GetReturnsForSaleAsync(saleId, cancellationToken);
        return Ok(CanViewReturnCosts() ? returns : ReturnCostMasker.Mask(returns));
    }

    [HttpGet("{returnId:int}")]
    [ProducesResponseType(typeof(SalesReturnResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SalesReturnResultDto>> GetReturnByIdAsync(
        int returnId,
        CancellationToken cancellationToken = default)
    {
        if (!await IsAuthorizedForReturnAsync(returnId, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para consultar esta devolución.");
        }

        var result = await _salesReturnService.GetReturnByIdAsync(returnId, cancellationToken);
        if (result == null)
        {
            return this.ApiNotFound($"Devolución #{returnId} no encontrada.");
        }

        return Ok(CanViewReturnCosts() ? result : ReturnCostMasker.Mask(result));
    }

    [HttpPost("sales/{saleId:int}")]
    [ProducesResponseType(typeof(SalesReturnResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SalesReturnResultDto>> ExecuteReturnAsync(
        int saleId,
        [FromBody] CreateSalesReturnRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
        {
            return this.ApiBadRequest("La solicitud de devolución es requerida.");
        }

        if (!TryGetActorUserId(out int actorUserId))
        {
            return this.ApiUnauthorized("No se pudo identificar al usuario autenticado.");
        }

        string requestPath = $"/api/sales-returns/sales/{saleId}";
        if (Request?.Headers != null
            && string.IsNullOrWhiteSpace(Request.Headers["Idempotency-Key"])
            && !string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            Request.Headers["Idempotency-Key"] = request.IdempotencyKey;
        }

        string bodyJson = actorUserId + "|" + JsonSerializer.Serialize(request);
        var resolved = await _idempotencyResolver.ResolveIfPresentAsync(
            this,
            requestPath,
            bodyJson,
            parseNumericBodyAsInvoice: false);
        if (resolved.ShouldStop)
        {
            // LOTE 22B (S3): el replay idempotente entrega el cuerpo persistido por el servicio,
            // que contiene los costos reales; se enmascara también en este borde.
            if (!CanViewReturnCosts() && resolved.BlockingResult is ContentResult replayContent)
            {
                replayContent.Content = ReturnCostMasker.MaskReturnCostsJson(replayContent.Content ?? string.Empty);
            }

            return (ActionResult<SalesReturnResultDto>)resolved.BlockingResult!;
        }

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) && !string.IsNullOrWhiteSpace(resolved.Key))
        {
            request.IdempotencyKey = resolved.Key;
        }

        int? authorizedByUserId;
        int? effectiveResolution = null;
        SalesReturnAuthorizationContext? authCtx = null;
        System.Func<CancellationToken, System.Threading.Tasks.Task<Sales.Module.DTOs.ConsumeAuthorizationResult>>? consumeAuthorization = null;
        bool isElevated = User.IsInRole("Admin") || User.IsInRole("Manager");
        var requestedCustomPrices = ExtractExchangeCustomPrices(request, (int)request.ResolutionType);
        bool requiresManualPriceTokenForElevated = isElevated
            && requestedCustomPrices.Count > 0
            && !await IsDirectManualPriceAllowedAsync(cancellationToken);

        if (isElevated && !requiresManualPriceTokenForElevated)
        {
            authorizedByUserId = actorUserId;
            // Lote 10 residual: tambien el camino elevado debe detectar que la resolucion cambio
            // bajo el lock (pago CxC concurrente). La resolucion solicitada es la expectativa.
            effectiveResolution = (int)request.ResolutionType;
        }
        else
        {
            SalesReturnPreviewDto preview;
            try
            {
                preview = await _salesReturnService.PreviewReturnAsync(
                    saleId,
                    new PreviewSalesReturnRequest
                    {
                        ReassignCustomerId = request.ReassignCustomerId,
                        ResolutionType = request.ResolutionType,
                        RefundPayoutMethodId = request.RefundPayoutMethodId,
                        RefundReferenceNumber = request.RefundReferenceNumber,
                        Items = request.Items
                    },
                    cancellationToken);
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

            int resolvedResolution = request.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund
                ? (int)request.ResolutionType
                : preview.AvailableCreditBsS <= 0m
                    ? (int)SalesReturnResolutionType.CxCDebtReductionOnly
                    : (int)request.ResolutionType;
            effectiveResolution = resolvedResolution;

            var exchangeCustomPrices = ExtractExchangeCustomPrices(request, resolvedResolution);
            authCtx = new SalesReturnAuthorizationContext
            {
                SaleId = saleId,
                ResolutionType = resolvedResolution,
                TotalReturnedBsS = Math.Round(preview.TotalReturnedBsS, 2, MidpointRounding.AwayFromZero),
                CustomerId = request.ReassignCustomerId ?? preview.EffectiveCustomerId,
                ExchangePriceListType = AuthorizationContextCanonicalizer.NormalizePriceListType(request.ExchangeOrder?.PriceListType),
                ReturnLines = BuildReturnLines(request),
                ExchangeCustomPrices = exchangeCustomPrices.Count > 0 ? exchangeCustomPrices : null,
                RefundPayoutMethodId = resolvedResolution == (int)SalesReturnResolutionType.CxCDebtReductionWithCashRefund && request.RefundPayoutMethodId.HasValue
                    ? request.RefundPayoutMethodId
                    : null,
                RefundCurrencyCode = resolvedResolution == (int)SalesReturnResolutionType.CxCDebtReductionWithCashRefund && request.RefundPayoutMethodId.HasValue
                    ? preview.RefundCurrencyCode
                    : null,
                RefundReferenceNumber = resolvedResolution == (int)SalesReturnResolutionType.CxCDebtReductionWithCashRefund && request.RefundPayoutMethodId.HasValue
                    ? request.RefundReferenceNumber
                    : null
            };

            string? token = Request?.Headers != null && Request.Headers.TryGetValue(AuthorizationTokenHeader, out var values)
                ? values.ToString()
                : null;

            if (!string.IsNullOrWhiteSpace(token) && _authorizationCoordinator != null)
            {
                // Lote 11 (S1): el token se consume dentro de la transaccion de la devolucion, no
                // antes; el replay idempotente ya se resolvio arriba y un rollback no lo quema.
                consumeAuthorization = async ct =>
                {
                    var consume = await _authorizationCoordinator.ConsumeSalesReturnAsync(
                        token,
                        actorUserId,
                        authCtx,
                        ct);
                    return consume.ToSalesModuleResult();
                };

                authorizedByUserId = null;
            }
            else
            {
                if (exchangeCustomPrices.Count > 0)
                {
                    Core.Logging.AppLogger.LogSecurityAudit(
                        $"[EXCHANGE_CUSTOM_PRICE_DENIED] SaleId={saleId}, ActorUserId={actorUserId}, Outcome=MissingToken, CustomItems={exchangeCustomPrices.Count}");
                }
                return this.ApiForbidden(
                    "La confirmación de devoluciones requiere autorización de un Administrador o Supervisor.",
                    BuildForbiddenExtensions(authCtx));
            }
        }

        // Lote 10 (S2): el permiso de precio manual en el cambio se deriva de las lineas custom
        // reales y de la política configurable (o del token de autorización consumido).
        bool isPriceOverrideAuthorized = ExtractExchangeCustomPrices(request, effectiveResolution ?? (int)request.ResolutionType).Count > 0;

        try
        {
            var claimContext = ResolveClaimExecutionContext(actorUserId);
            var result = await _salesReturnService.ExecuteReturnAsync(
                saleId,
                request,
                actorUserId,
                authorizedByUserId,
                claimContext,
                isPriceOverrideAuthorized,
                HttpContext?.RequestAborted ?? cancellationToken,
                effectiveResolution,
                resolved.PayloadHash,
                requestPath,
                consumeAuthorization);

            return Ok(CanViewReturnCosts() ? result : ReturnCostMasker.Mask(result));
        }
        catch (Sales.Module.DTOs.AuthorizationConsumeFailedException consumptionFailure)
        {
            if (authCtx is not null && ExtractExchangeCustomPrices(request, effectiveResolution ?? (int)request.ResolutionType).Count > 0)
            {
                Core.Logging.AppLogger.LogSecurityAudit(
                    $"[EXCHANGE_CUSTOM_PRICE_DENIED] SaleId={saleId}, ActorUserId={actorUserId}, Outcome={consumptionFailure.Outcome}, CustomItems={ExtractExchangeCustomPrices(request, effectiveResolution ?? (int)request.ResolutionType).Count}");
            }

            return this.ApiForbidden(
                "La confirmación de devoluciones por Cajero requiere autorización de un Administrador o Supervisor.",
                BuildForbiddenExtensions(authCtx!));
        }
        catch (UnauthorizedAccessException ex)
        {
            return this.ApiForbidden(ex.Message);
        }
        catch (ResourceLockedException ex)
        {
            return this.ApiConflict(ex.Message, new Dictionary<string, object?>
            {
                ["reason"] = "ResourceLocked",
                ["resourceType"] = ex.ResourceType,
                ["resourceId"] = ex.ResourceId,
                ["claimedByUserId"] = ex.ClaimedByUserId,
                ["claimedByUserName"] = ex.ClaimedByUser,
                ["claimedByTerminal"] = ex.ClaimedByTerminal,
                ["expiresAtUtc"] = ex.ExpiresAtUtc,
                ["isLostClaim"] = ex.IsLostClaim
            });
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

    [HttpGet("{returnId:int}/ticket")]
    [ProducesResponseType(typeof(SalesReturnTicketDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SalesReturnTicketDto>> GetReturnTicketAsync(
        int returnId,
        CancellationToken cancellationToken = default)
    {
        if (!await IsAuthorizedForReturnAsync(returnId, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para consultar el comprobante de esta devolución.");
        }

        var ticket = await _salesReturnService.GetReturnTicketDataAsync(returnId, cancellationToken);
        if (ticket == null)
        {
            return this.ApiNotFound($"Comprobante de devolución #{returnId} no encontrado.");
        }

        return Ok(ticket);
    }

    [HttpGet("{returnId:int}/receipt")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetReturnReceiptPdfAsync(
        int returnId,
        CancellationToken cancellationToken = default)
    {
        if (!await IsAuthorizedForReturnAsync(returnId, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para descargar el recibo de esta devolución.");
        }

        var ticket = await _salesReturnService.GetReturnTicketDataAsync(returnId, cancellationToken);
        if (ticket == null)
        {
            return this.ApiNotFound($"Comprobante de devolución #{returnId} no encontrado.");
        }

        string? currencyFormat = null;
        try
        {
            currencyFormat = await _settingsService.GetSettingAsync("CurrencyFormat");
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"No se pudo leer CurrencyFormat al generar PDF de devolución #{returnId}: {ex.Message}", nameof(SalesReturnsController));
        }

        byte[] pdfBytes = SalesReturnReceiptPdfGenerator.BuildPdf(ticket, MoneyFormat.ParseFormat(currencyFormat));
        return File(pdfBytes, "application/pdf", $"Devolucion_{ticket.ReturnNumber}.pdf");
    }

    private bool TryGetAuthorizedActor(out bool isElevated, out int actorUserId)
    {
        actorUserId = 0;
        UserRole? role = ResolveActorRole();
        if (role is UserRole.Admin or UserRole.Manager)
        {
            isElevated = true;
            return true;
        }

        isElevated = false;
        if (role is null or UserRole.Driver)
        {
            return false;
        }

        string? rawUserId = !string.IsNullOrWhiteSpace(_currentUserService.UserId)
            ? _currentUserService.UserId
            : User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

        return !string.IsNullOrWhiteSpace(rawUserId)
               && int.TryParse(rawUserId, out actorUserId)
               && actorUserId > 0;
    }

    private async Task<bool> IsAuthorizedForSaleAsync(int saleId, CancellationToken cancellationToken)
    {
        if (!TryGetAuthorizedActor(out bool isElevated, out int currentUserId))
        {
            return false;
        }

        if (isElevated)
        {
            return true;
        }

        try
        {
            var ownership = await _salesReturnService.GetSaleOwnershipAsync(saleId, cancellationToken);
            return ownership.Exists && ownership.CashierId == currentUserId;
        }
        catch (KeyNotFoundException)
        {
            return false;
        }
    }

    private async Task<bool> IsAuthorizedForReturnAsync(int returnId, CancellationToken cancellationToken)
    {
        if (!TryGetAuthorizedActor(out bool isElevated, out int currentUserId))
        {
            return false;
        }

        if (isElevated)
        {
            return true;
        }

        try
        {
            var ownership = await _salesReturnService.GetReturnOwnershipAsync(returnId, cancellationToken);
            if (ownership is null)
            {
                return false;
            }

            return ownership.Value.CreatedByUserId == currentUserId
                || ownership.Value.OriginalSaleCashierId == currentUserId;
        }
        catch (KeyNotFoundException)
        {
            return false;
        }
    }

    private bool TryGetActorUserId(out int userId)
    {
        userId = 0;
        return !string.IsNullOrWhiteSpace(_currentUserService.UserId)
               && int.TryParse(_currentUserService.UserId, out userId)
               && userId > 0;
    }

    private ClaimExecutionContext? ResolveClaimExecutionContext(int actingUserId)
    {
        if (Request?.Headers == null)
        {
            return null;
        }

        Guid? claimToken = null;
        if (Request.Headers.TryGetValue("X-Claim-Token", out var rawToken)
            && Guid.TryParse(rawToken.ToString(), out var parsed))
        {
            claimToken = parsed;
        }

        string? sessionId = Request.Headers.TryGetValue("X-Claim-Session", out var rawSession)
            ? rawSession.ToString()
            : null;

        bool requireActiveClaim = Request.Headers.TryGetValue("X-Require-Active-Claim", out var rawReq)
            && bool.TryParse(rawReq.ToString(), out var reqFlag) && reqFlag;

        return new ClaimExecutionContext
        {
            ActingUserId = actingUserId,
            ClaimToken = claimToken,
            SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim(),
            RequireActiveClaim = requireActiveClaim
        };
    }

    private static IReadOnlyList<SalesReturnLineContext> BuildReturnLines(CreateSalesReturnRequest request)
        => request.Items
            .Select(line => new SalesReturnLineContext
            {
                OriginalOrderItemId = line.OriginalOrderItemId,
                GoodConditionQty = line.GoodConditionQty,
                DamagedMermaQty = line.DamagedMermaQty,
                CustodyReleasedQty = line.CustodyReleasedQty
            })
            .ToList();

    private static IReadOnlyList<SalesReturnExchangeCustomPriceContext> ExtractExchangeCustomPrices(
        CreateSalesReturnRequest request,
        int effectiveResolution)
    {
        if (effectiveResolution != (int)SalesReturnResolutionType.MerchandiseExchange
            || request.ExchangeOrder?.Items is null
            || request.ExchangeOrder.Items.Count == 0)
        {
            return Array.Empty<SalesReturnExchangeCustomPriceContext>();
        }

        var list = new List<SalesReturnExchangeCustomPriceContext>();
        foreach (var item in request.ExchangeOrder.Items)
        {
            bool isCustom = item.IsCustomPrice
                || item.CustomUnitPriceUsd.HasValue
                || item.CustomUnitPriceLocal.HasValue
                || item.CustomUnitPrice.HasValue;
            if (!isCustom)
            {
                continue;
            }

            list.Add(new SalesReturnExchangeCustomPriceContext
            {
                ProductId = item.ProductId,
                Quantity = item.Quantity,
                CustomUnitPriceUsd = item.CustomUnitPriceUsd ?? item.CustomUnitPrice,
                CustomUnitPriceLocal = item.CustomUnitPriceLocal
            });
        }

        return list;
    }

    private static Dictionary<string, object?> BuildForbiddenExtensions(SalesReturnAuthorizationContext ctx)
    {
        var contextMap = new Dictionary<string, object?>
        {
            ["saleId"] = ctx.SaleId,
            ["returnResolutionType"] = ctx.ResolutionType,
            ["returnTotalBsS"] = ctx.TotalReturnedBsS,
            ["customerId"] = ctx.CustomerId,
            ["returnLines"] = ctx.ReturnLines,
            ["exchangePriceListType"] = ctx.ExchangePriceListType
        };

        if (ctx.ExchangeCustomPrices is { Count: > 0 })
        {
            contextMap["exchangeCustomPrices"] = ctx.ExchangeCustomPrices;
        }

        if (ctx.RefundPayoutMethodId != null)
        {
            contextMap["refundPayoutMethodId"] = ctx.RefundPayoutMethodId;
            contextMap["refundCurrencyCode"] = ctx.RefundCurrencyCode;
            contextMap["refundReferenceNumber"] = ctx.RefundReferenceNumber;
        }

        return new Dictionary<string, object?>
        {
            ["authorizationRequired"] = true,
            ["authorizationAction"] = "SalesReturn",
            ["authorizationContext"] = contextMap
        };
    }
}

/// <summary>
/// LOTE 22B (S3): enmascarado de costos de devolución en el borde HTTP. Admin/Manager
/// conservan los valores reales; cualquier otro rol recibe <c>null</c>. Los cálculos de
/// rentabilidad del servicio no se tocan: solo se oculta la foto de costo de la respuesta.
/// </summary>
internal static class ReturnCostMasker
{
    internal static bool CanViewCosts(UserRole? role)
        => role is UserRole.Admin or UserRole.Manager;

    internal static ReturnableSaleDto Mask(ReturnableSaleDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        MaskReturnableItems(dto.Items);
        MaskSummaries(dto.PreviousReturns);
        return dto;
    }

    internal static SalesReturnPreviewDto Mask(SalesReturnPreviewDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        MaskItems(dto.Lines);
        return dto;
    }

    internal static IReadOnlyList<SalesReturnSummaryDto> Mask(IReadOnlyList<SalesReturnSummaryDto> summaries)
    {
        ArgumentNullException.ThrowIfNull(summaries);
        MaskSummaries(summaries);
        return summaries;
    }

    internal static SalesReturnResultDto Mask(SalesReturnResultDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        MaskItems(dto.Items);
        return dto;
    }

    internal static SaleHistoryDto Mask(SaleHistoryDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        MaskSummaries(dto.SalesReturns);
        return dto;
    }

    /// <summary>
    /// Enmascara un replay idempotente ya serializado. El servicio persiste el cuerpo con los
    /// costos reales y el replay se entrega como JSON crudo, así que se neutralizan ambos
    /// nombres de propiedad (camelCase del contrato y PascalCase del serializador interno).
    /// </summary>
    internal static string MaskReturnCostsJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return json;
        }

        try
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(json);
            MaskCostProperties(root);
            return root?.ToJsonString() ?? json;
        }
        catch (System.Text.Json.JsonException)
        {
            return json;
        }
    }

    private static void MaskCostProperties(System.Text.Json.Nodes.JsonNode? node)
    {
        switch (node)
        {
            case System.Text.Json.Nodes.JsonObject jsonObject:
                foreach (var property in jsonObject.ToList())
                {
                    if (property.Key.Equals("unitCostAtSale", StringComparison.OrdinalIgnoreCase)
                        || property.Key.Equals("unitCostAtSaleUsd", StringComparison.OrdinalIgnoreCase))
                    {
                        jsonObject[property.Key] = null;
                        continue;
                    }

                    MaskCostProperties(property.Value);
                }
                break;
            case System.Text.Json.Nodes.JsonArray jsonArray:
                foreach (var child in jsonArray)
                {
                    MaskCostProperties(child);
                }
                break;
        }
    }

    private static void MaskReturnableItems(IEnumerable<ReturnableSaleItemDto>? items)
    {
        if (items == null)
        {
            return;
        }

        foreach (var item in items)
        {
            item.UnitCostAtSaleUsd = null;
        }
    }

    private static void MaskItems(IEnumerable<SalesReturnItemDto>? items)
    {
        if (items == null)
        {
            return;
        }

        foreach (var item in items)
        {
            item.UnitCostAtSale = null;
        }
    }

    private static void MaskSummaries(IEnumerable<SalesReturnSummaryDto>? summaries)
    {
        if (summaries == null)
        {
            return;
        }

        foreach (var summary in summaries)
        {
            MaskItems(summary.Items);
        }
    }
}
