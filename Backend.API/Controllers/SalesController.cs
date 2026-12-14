using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Backend.API.Attributes;
using Backend.API.Services;
using Core.DTOs;
using Core.Logging;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public partial class SalesController : ControllerBase
{
    private const string PriceOverrideForbiddenMessage = "Modificación de precios no autorizada. Se requiere rol de Administrador o Supervisor.";
    private const string AuthorizationTokenHeader = "X-Authorization-Token";
    private const string ClaimTokenHeader = "X-Claim-Token";
    private const string ClaimSessionHeader = "X-Claim-Session";
    private const string ClaimTerminalHeader = "X-Claim-Terminal";

    // 8.150 (T5, design D5): extensiones exactas del contrato 403 del gate de precio manual.
    private static readonly System.Collections.Generic.IReadOnlyDictionary<string, object?> ManualPriceOverrideExtensions =
        new System.Collections.Generic.Dictionary<string, object?>
        {
            ["authorizationRequired"] = true,
            ["authorizationAction"] = "ManualPriceOverride"
        };

    private readonly ISalesService _salesService;
    private readonly Core.Interfaces.ICurrentUserService _currentUserService;
    private readonly Core.Interfaces.IIdempotencyService? _idempotencyService;
    // 8.150 (T5, design D5): consumo del token efimero para acciones protegidas. Opcional para
    // preservar la construccion directa historica de tests; si falta, el gate falla cerrado.
    private readonly IAuthorizationCoordinator? _authorizationCoordinator;
    // 8.159 (CLEAN-04): cálculo del checkout-preview extraído del controlador a Sales.Module.
    // Opcional para preservar la construccion directa historica de tests (precedente 8.149/8.150);
    // el endpoint de preview lo consume y DI lo resuelve en produccion.
    private readonly ICheckoutCalculationService? _checkoutCalculator;
    // 8.149 (SRE-02): resolutor compartido extraído del método privado histórico.
    private readonly IdempotencyRequestResolver _idempotencyResolver;
    private readonly IManagementClaimService? _claimService;
    private readonly Core.Interfaces.IManualPricePolicy? _manualPricePolicy;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public SalesController(
        ISalesService salesService,
        Core.Interfaces.ICurrentUserService currentUserService,
        Core.Interfaces.IIdempotencyService idempotencyService,
        IAuthorizationCoordinator authorizationCoordinator,
        ICheckoutCalculationService checkoutCalculationService,
        IManagementClaimService claimService,
        Core.Interfaces.IManualPricePolicy manualPricePolicy)
        : this(
            salesService,
            currentUserService,
            idempotencyService,
            authorizationCoordinator,
            checkoutCalculationService,
            claimService,
            manualPricePolicy,
            allowOptionalDependencies: true)
    {
        ArgumentNullException.ThrowIfNull(idempotencyService);
        ArgumentNullException.ThrowIfNull(authorizationCoordinator);
        ArgumentNullException.ThrowIfNull(checkoutCalculationService);
        ArgumentNullException.ThrowIfNull(claimService);
        ArgumentNullException.ThrowIfNull(manualPricePolicy);
    }

    internal SalesController(
        ISalesService salesService,
        Core.Interfaces.ICurrentUserService currentUserService,
        Core.Interfaces.IIdempotencyService? idempotencyService = null,
        IAuthorizationCoordinator? authorizationCoordinator = null,
        ICheckoutCalculationService? checkoutCalculationService = null,
        IManagementClaimService? claimService = null,
        Core.Interfaces.IManualPricePolicy? manualPricePolicy = null,
        bool allowOptionalDependencies = true)
    {
        ArgumentNullException.ThrowIfNull(salesService);
        ArgumentNullException.ThrowIfNull(currentUserService);
        _ = allowOptionalDependencies;

        _salesService = salesService;
        _currentUserService = currentUserService;
        _idempotencyService = idempotencyService;
        _authorizationCoordinator = authorizationCoordinator;
        _checkoutCalculator = checkoutCalculationService;
        _claimService = claimService;
        _manualPricePolicy = manualPricePolicy;
        _idempotencyResolver = new IdempotencyRequestResolver(idempotencyService, currentUserService);
    }

    [HttpPost("start")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult<SaleDto>> StartSaleAsync([FromQuery] int? cashierId = null, CancellationToken cancellationToken = default)
    {
        int? effectiveCashierId = _currentUserService.UserId != null && int.TryParse(_currentUserService.UserId, out int uid) 
            ? uid 
            : cashierId;

        var sale = await _salesService.StartSaleAsync(effectiveCashierId, cancellationToken);
        return Ok(sale);
    }

    private async Task<bool> IsAuthorizedForSaleAsync(int saleId, CancellationToken cancellationToken)
    {
        bool isElevated = User.IsInRole("Admin") || User.IsInRole("Manager");
        if (isElevated) return true;

        if (_currentUserService.UserRole.HasValue && _currentUserService.UserRole.Value == Core.Entities.UserRole.Driver)
        {
            return false;
        }

        if (User.IsInRole("Driver")) return false;

        (string Status, int? CashierId)? meta;
        try
        {
            meta = await _salesService.GetSaleAuthMetadataAsync(saleId, cancellationToken);
            if (meta == null)
            {
                var target = await _salesService.GetSaleAsync(saleId, cancellationToken);
                if (target != null)
                {
                    meta = (target.Status, target.CashierId);
                }
            }
        }
        catch (System.Collections.Generic.KeyNotFoundException)
        {
            return false;
        }

        if (meta == null) return false;

        if (string.Equals(meta.Value.Status, "OnHold", StringComparison.Ordinal)) return true;

        if (!string.IsNullOrEmpty(_currentUserService.UserId))
        {
            return int.TryParse(_currentUserService.UserId, out int uid) && meta.Value.CashierId == uid;
        }

        if (User?.Identity?.IsAuthenticated == true || meta.Value.CashierId.HasValue)
        {
            return false;
        }

        return true;
    }

    private async Task<bool> IsDirectManualPriceAllowedAsync(CancellationToken cancellationToken)
    {
        var role = ResolveActorRole();
        if (!role.HasValue)
        {
            return false;
        }

        if (_manualPricePolicy is not null)
        {
            return await _manualPricePolicy.IsRoleAllowedDirectOverrideAsync(role.Value, cancellationToken);
        }

        return role.Value is Core.Entities.UserRole.Admin or Core.Entities.UserRole.Manager;
    }

    private Core.Entities.UserRole? ResolveActorRole()
    {
        if (User?.IsInRole("Admin") == true) return Core.Entities.UserRole.Admin;
        if (User?.IsInRole("Manager") == true) return Core.Entities.UserRole.Manager;
        if (User?.IsInRole("Cashier") == true) return Core.Entities.UserRole.Cashier;
        if (User?.IsInRole("Driver") == true) return Core.Entities.UserRole.Driver;
        return _currentUserService.UserRole;
    }

    private int? GetActorUserId()
    {
        return _currentUserService.UserId != null && int.TryParse(_currentUserService.UserId, out int uid)
            ? uid
            : null;
    }

    private (bool ScopeToCashier, int CashierId) GetCashierReadScope()
    {
        bool isElevated = User.IsInRole("Admin") || User.IsInRole("Manager");
        if (isElevated) return (false, 0);

        if (_currentUserService.UserId != null && int.TryParse(_currentUserService.UserId, out int uid))
        {
            return (true, uid);
        }

        return (false, 0);
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<SaleDto>> GetSaleAsync(int id, CancellationToken cancellationToken = default)
    {
        if (!await IsAuthorizedForSaleAsync(id, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para consultar esta venta.");
        }

        try
        {
            var sale = await _salesService.GetSaleAsync(id, cancellationToken);
            return Ok(sale);
        }
        catch (System.Collections.Generic.KeyNotFoundException)
        {
            return this.ApiNotFound($"Venta con ID {id} no encontrada.");
        }
    }

    [RequireSecurityStampValidation]
    [HttpPost("{id}/items")]
    public async Task<ActionResult<SaleDto>> AddItemAsync(int id, [FromBody] AddItemRequest request, CancellationToken cancellationToken = default)
    {
        if (!await IsAuthorizedForSaleAsync(id, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para modificar esta venta.");
        }

        string requestPath = $"/api/sales/{id}/items";
        string bodyJson = GetActorUserId() + "|" + System.Text.Json.JsonSerializer.Serialize(request);
        var preResolved = await _idempotencyResolver.ResolveIfPresentAsync(this, requestPath, bodyJson);
        if (preResolved.ShouldStop)
        {
            return preResolved.BlockingResult!;
        }

        bool isAuthorized = await IsDirectManualPriceAllowedAsync(cancellationToken);
        bool hasCustomPrice = request.CustomUnitPriceUsd.HasValue || request.CustomUnitPriceLocal.HasValue;

        // Lote 10 (S6): la cantidad se valida ANTES de consumir el token del precio manual, de
        // modo que una aprobacion para 0.5/0.001 jamas se cobre como 1 unidad.
        try
        {
            await _salesService.ValidateAddItemQuantityAsync(request.ProductId, request.Quantity, cancellationToken);
        }
        catch (ArgumentException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }

        // 8.150 (T5, design D5): el precio manual de un usuario no elevado exige un token
        // efimero single-use. El replay idempotente ya se resolvio arriba (HIT devuelve la
        // respuesta guardada sin tocar el token). Lote 11 (S1): el consumo se delega al servicio
        // para que ocurra dentro de la misma transaccion que la mutacion financiera.
        System.Func<CancellationToken, System.Threading.Tasks.Task<Sales.Module.DTOs.ConsumeAuthorizationResult>>? consumeAuthorization = null;
        if (hasCustomPrice && !isAuthorized)
        {
            // Lote 10 residual: el token manual liga ambos precios; sin el local explícito el
            // monto aprobado se derivaría con la tasa vigente al ejecutar.
            if (request.CustomUnitPriceUsd is null or <= 0m || request.CustomUnitPriceLocal is null or <= 0m)
            {
                return this.ApiBadRequest("El precio manual requiere monto en USD y en moneda local.");
            }

            string? authorizationToken = Request.Headers.TryGetValue(AuthorizationTokenHeader, out var headerValues)
                ? headerValues.ToString()
                : null;

            if (string.IsNullOrWhiteSpace(authorizationToken) || _authorizationCoordinator is null)
            {
                return this.ApiForbidden(PriceOverrideForbiddenMessage, ManualPriceOverrideExtensions);
            }

            var operation = new ManualPriceOverrideContext
            {
                ProductId = request.ProductId,
                Quantity = request.Quantity,
                CustomUnitPriceUsd = request.CustomUnitPriceUsd,
                CustomUnitPriceLocal = request.CustomUnitPriceLocal
            };

            consumeAuthorization = async ct =>
            {
                var consume = await _authorizationCoordinator.ConsumeAsync(authorizationToken, id, GetActorUserId(), operation, ct);
                return consume.ToSalesModuleResult();
            };
        }

        // 8.149 (SRE-02): clave obligatoria + replay/422 antes de tocar la venta.
        var resolved = !string.IsNullOrWhiteSpace(preResolved.Key)
            ? preResolved
            : await _idempotencyResolver.ResolveAsync(this, requestPath, bodyJson);
        if (resolved.ShouldStop) return resolved.BlockingResult!;

        try
        {
            var sale = await _salesService.AddItemAsync(
                id,
                request.ProductId,
                request.Quantity,
                request.ExchangeRate,
                request.CustomUnitPriceUsd,
                request.CustomUnitPriceLocal,
                isAuthorized,
                GetActorUserId(),
                cancellationToken,
                resolved.Key,
                resolved.PayloadHash,
                requestPath,
                consumeAuthorization,
                request.ReplaceSaleItemId);

            if (Response?.Headers != null)
            {
                Response.Headers["X-Cache-Lookup"] = "MISS";
            }

            return Ok(sale);
        }
        catch (Sales.Module.DTOs.AuthorizationConsumeFailedException)
        {
            // El token no se pudo reclamar (ajeno, vencido, de otro contexto o ya consumido sin
            // replay HIT): el servicio ya revirtio la transaccion y la aprobacion sigue intacta.
            return this.ApiForbidden(PriceOverrideForbiddenMessage, ManualPriceOverrideExtensions);
        }
        catch (KeyNotFoundException ex)
        {
            // Reemplazo de una linea inexistente o de otra venta: nada se muto.
            return this.ApiNotFound(ex.Message);
        }
        catch (ArgumentException ex)
        {
            // Reemplazo con producto distinto o payload invalido: nada se muto.
            return this.ApiBadRequest(ex.Message);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) when (IdempotencyRequestResolver.IsIdempotencyUniqueViolation(ex))
        {
            return await _idempotencyResolver.HandleCollisionAsync(this, ex, requestPath, resolved.Key, resolved.PayloadHash);
        }
    }

    [RequireSecurityStampValidation]
    [HttpDelete("{id}/items/{itemId}")]
    public async Task<ActionResult<SaleDto>> RemoveItemAsync(int id, int itemId, [FromQuery] string exchangeRate, CancellationToken cancellationToken = default)
    {
        if (!await IsAuthorizedForSaleAsync(id, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para modificar esta venta.");
        }

        var sale = await _salesService.RemoveItemAsync(id, itemId, ParseRateInvariant(exchangeRate), GetActorUserId(), cancellationToken);
        return Ok(sale);
    }

    [RequireSecurityStampValidation]
    [HttpPut("{id}/items/{itemId}")]
    public async Task<ActionResult<SaleDto>> UpdateItemQuantityAsync(int id, int itemId, [FromBody] UpdateQuantityRequest request, CancellationToken cancellationToken = default)
    {
        if (!await IsAuthorizedForSaleAsync(id, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para modificar esta venta.");
        }

        var sale = await _salesService.UpdateItemQuantityAsync(id, itemId, request.Quantity, request.ExchangeRate, GetActorUserId(), cancellationToken);
        return Ok(sale);
    }

    [RequireSecurityStampValidation]
    [HttpPut("{id}/exchange-rate")]
    public async Task<ActionResult<SaleDto>> UpdateExchangeRateAsync(int id, [FromQuery] string exchangeRate, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!await IsAuthorizedForSaleAsync(id, cancellationToken))
            {
                return this.ApiForbidden("Acceso denegado: no tiene permisos para modificar esta venta.");
            }

            var sale = await _salesService.UpdateExchangeRateAsync(id, ParseRateInvariant(exchangeRate), GetActorUserId(), cancellationToken);
            return Ok(sale);
        }
        catch (System.Collections.Generic.KeyNotFoundException ex)
        {
            return this.ApiNotFound(ex.Message);
        }
    }

    internal static decimal ParseRateInvariant(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0m;
        return decimal.TryParse(raw, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var rate)
            ? rate
            : 0m;
    }
}