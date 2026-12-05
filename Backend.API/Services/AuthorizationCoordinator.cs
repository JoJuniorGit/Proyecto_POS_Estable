using Backend.API.Hubs;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;

namespace Backend.API.Services;

/// <summary>
/// 8.150 (T3, design D3/D4): compone la maquina de estados (T2), el token efimero y el notifier.
/// El DbContext solo se usa para enumerar las solicitudes vencidas antes del barrido: T2 expira y
/// audita en lote, pero devuelve un conteo, y el push de expiracion necesita cada DTO.
/// </summary>
public class AuthorizationCoordinator : IAuthorizationCoordinator
{
    private readonly IAuthorizationService _authorizationService;
    private readonly IAuthorizationTokenService _tokenService;
    private readonly IAuthorizationNotifier _notifier;
    private readonly SalesDbContext _db;
    private readonly TimeSpan _tokenTtl;
    // Lote 10 (S6): fuente de verdad de nombres/cantidades; opcional solo para composiciones de
    // test historicas, la DI de produccion siempre la resuelve.
    private readonly Core.Interfaces.IInventoryService? _inventoryService;

    public AuthorizationCoordinator(
        IAuthorizationService authorizationService,
        IAuthorizationTokenService tokenService,
        IAuthorizationNotifier notifier,
        SalesDbContext db,
        TimeSpan? tokenTtl = null,
        Core.Interfaces.IInventoryService? inventoryService = null)
    {
        ArgumentNullException.ThrowIfNull(authorizationService);
        ArgumentNullException.ThrowIfNull(tokenService);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(db);

        _tokenTtl = tokenTtl ?? TimeSpan.FromSeconds(60);
        if (_tokenTtl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(tokenTtl), "El TTL del token debe ser positivo.");
        }

        _authorizationService = authorizationService;
        _tokenService = tokenService;
        _notifier = notifier;
        _db = db;
        _inventoryService = inventoryService;
    }

    public TimeSpan TokenTtl => _tokenTtl;

    public async Task<CreateAuthorizationResult> CreateAsync(
        RequestAuthorizationContract request,
        int requesterUserId,
        string requesterName,
        UserRole requesterRole,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(requesterName);

        // Lote 10 (S6): SignalR no ejecuta DataAnnotations; la cota del contrato se valida aqui.
        if (request.Terminal is { Length: > 100 })
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: "La terminal no puede exceder 100 caracteres.");
        }

        // Lote 10 (S6): SignalR no ejecuta DataAnnotations; sin venta/producto no hay nombre real
        // que resolver y el token jamas podria consumirse. Se rechaza antes de persistir para que
        // un cliente no pueda fabricar una notificacion de phishing con nombre arbitrario.
        if (request.ActionType == AuthorizationActionType.ManualPriceOverride
            && (request.SaleId is null or <= 0 || request.ProductId is null or <= 0))
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: "La autorización de precio manual requiere venta y producto válidos.");
        }

        // T3b1 (F2b, S4): el contrato transporta la accion; el sobregiro de credito tiene su
        // propio contexto canonico y jamas comparte payload con el override manual de precios.
        if (request.ActionType == AuthorizationActionType.CreditOverLimit)
        {
            return await CreateCreditOverLimitAsync(request, requesterUserId, requesterName, requesterRole, cancellationToken);
        }

        // T2a (Paso 13, S4): el egreso de caja chica tiene su propio contexto canonico sin venta.
        if (request.ActionType == AuthorizationActionType.PettyCashExpense)
        {
            return await CreatePettyCashExpenseAsync(request, requesterUserId, requesterName, requesterRole, cancellationToken);
        }

        if (request.ActionType == AuthorizationActionType.CustomerAdvanceRefund)
        {
            return await CreateCustomerAdvanceRefundAsync(request, requesterUserId, requesterName, requesterRole, cancellationToken);
        }

        if (request.ActionType == AuthorizationActionType.SalesReturn)
        {
            return await CreateSalesReturnAsync(request, requesterUserId, requesterName, requesterRole, cancellationToken);
        }

        if (request.ActionType != AuthorizationActionType.ManualPriceOverride)
        {
            // SaleCancellation u otra accion no habilitada por este contrato: el servicio la
            // aceptaria por estar definida en el enum, asi que se rechaza antes de persistir.
            return new CreateAuthorizationResult(CreateAuthorizationOutcome.UnknownAction, Message: AuthorizationMessages.UnknownAction);
        }

        var operation = new ManualPriceOverrideContext
        {
            ProductId = request.ProductId ?? 0,
            Quantity = request.Quantity,
            CustomUnitPriceUsd = request.CustomUnitPriceUsd,
            CustomUnitPriceLocal = request.CustomUnitPriceLocal
        };

        // Lote 10 (S6): cantidad exacta y nombre resuelto en servidor. La validacion corre antes
        // de emitir el token para que nunca se apruebe 0.5/0.001 sobre un producto no fraccionario
        // ni un nombre de presentacion elegido por el cliente.
        if (request.Quantity <= 0m)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: "La cantidad debe ser mayor a cero para autorizar el precio manual.");
        }

        // Lote 10 residual: el monto local aprobado debe viajar explícito y quedar congelado en la
        // línea. Un override de una sola moneda se derivaría con la tasa vigente al ejecutar.
        if (request.CustomUnitPriceUsd is null or <= 0m || request.CustomUnitPriceLocal is null or <= 0m)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: "El precio manual requiere monto en USD y en moneda local.");
        }

        // Lote 10 residual: sin servicio de inventario no hay nombre real ni validación de
        // fraccionarios; se falla cerrado en lugar de confiar en el nombre que manda el cliente.
        if (_inventoryService is null)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: "No se pudo validar el producto para autorizar el precio manual.");
        }

        var product = await _inventoryService.GetSaleProductByIdAsync(request.ProductId!.Value, cancellationToken);
        if (product is null || product.IsDeleted || !product.IsActive || product.IsGroupHeader)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: $"El producto #{request.ProductId.Value} no está disponible para autorizar un precio manual.");
        }

        if (!product.IsFractional && request.Quantity % 1m != 0m)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: $"La cantidad del producto '{product.Name}' debe ser un número entero.");
        }

        string resolvedProductName = product.Name;

        var payload = AuthorizationContextCanonicalizer.BuildManualPriceOverridePayload(operation, resolvedProductName);

        var command = new CreateAuthorizationRequestDto
        {
            RequestedByUserId = requesterUserId,
            RequestedByName = requesterName,
            RequesterRole = requesterRole,
            ActionType = AuthorizationActionType.ManualPriceOverride,
            SaleId = request.SaleId,
            ContextJson = payload.ContextJson,
            ContextHash = payload.ContextHash,
            Terminal = request.Terminal
        };

        var result = await _authorizationService.CreateAsync(command, cancellationToken);

        if (result.Outcome == CreateAuthorizationOutcome.Created && result.Request is not null)
        {
            await _notifier.NotifyRequestCreatedAsync(result.Request, cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// T3b1 (F2b, S4): creacion del canal de sobregiro. La misma maquina de estados/TTL/notifier
    /// del override manual; cambia solo la accion y el contexto canonico de credito. SignalR no
    /// ejecuta data annotations, por eso la completitud del contexto se valida aqui (fail-closed).
    /// </summary>
    private async Task<CreateAuthorizationResult> CreateCreditOverLimitAsync(
        RequestAuthorizationContract request,
        int requesterUserId,
        string requesterName,
        UserRole requesterRole,
        CancellationToken cancellationToken)
    {
        if (request.SaleId is null || request.CustomerId is null || request.FinancedUSD is null || request.AvailableCreditUSD is null)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: "La solicitud de sobregiro de crédito requiere venta, cliente, monto a financiar y crédito disponible.");
        }

        var operation = new CreditOverLimitContext
        {
            CustomerId = request.CustomerId.Value,
            SaleId = request.SaleId.Value,
            FinancedUSD = request.FinancedUSD.Value,
            AvailableCreditUSD = request.AvailableCreditUSD.Value
        };

        // Lote 10 (S6): el nombre visible se resuelve por CustomerId, jamas se confia en el
        // CustomerName que envia el cliente.
        string? resolvedCustomerName = await ResolveCustomerNameAsync(request.CustomerId.Value, cancellationToken);
        if (resolvedCustomerName is null)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: $"El cliente #{request.CustomerId.Value} no existe para autorizar el sobregiro.");
        }

        var payload = AuthorizationContextCanonicalizer.BuildCreditOverLimitPayload(operation, resolvedCustomerName);

        var command = new CreateAuthorizationRequestDto
        {
            RequestedByUserId = requesterUserId,
            RequestedByName = requesterName,
            RequesterRole = requesterRole,
            ActionType = AuthorizationActionType.CreditOverLimit,
            SaleId = request.SaleId,
            ContextJson = payload.ContextJson,
            ContextHash = payload.ContextHash,
            Terminal = request.Terminal
        };

        var result = await _authorizationService.CreateAsync(command, cancellationToken);

        if (result.Outcome == CreateAuthorizationOutcome.Created && result.Request is not null)
        {
            await _notifier.NotifyRequestCreatedAsync(result.Request, cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// T2a (Paso 13, S4): creación del canal del gasto de caja chica. Misma máquina de
    /// estados/TTL/notifier; cambia solo la acción y el contexto canónico sin venta (sesión,
    /// moneda, montos bimonetarios, categoría). SignalR no ejecuta data annotations, por eso la
    /// completitud del contexto se valida aquí (fail-closed).
    /// </summary>
    private async Task<CreateAuthorizationResult> CreatePettyCashExpenseAsync(
        RequestAuthorizationContract request,
        int requesterUserId,
        string requesterName,
        UserRole requesterRole,
        CancellationToken cancellationToken)
    {
        if (request.PettyCashSessionId is null
            || request.PettyCashCurrency is null
            || request.PettyCashAmountBsS is null
            || request.PettyCashAmountUsd is null
            || request.PettyCashCategory is null)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: "La solicitud del gasto de caja chica requiere sesión, moneda, montos bimonetarios y categoría.");
        }

        if (request.PettyCashIsCancellation == true && request.PettyCashExpenseId is null)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: "La anulación del gasto de caja chica requiere el identificador del gasto.");
        }

        if (string.IsNullOrWhiteSpace(request.PettyCashBeneficiary) || string.IsNullOrWhiteSpace(request.PettyCashConcept))
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: "La solicitud del gasto de caja chica requiere beneficiario y concepto.");
        }

        var operation = new PettyCashExpenseAuthorizationContext
        {
            SessionId = request.PettyCashSessionId.Value,
            Currency = request.PettyCashCurrency.Value,
            AmountBsS = request.PettyCashAmountBsS.Value,
            AmountUsd = request.PettyCashAmountUsd.Value,
            Category = request.PettyCashCategory.Value,
            IsCancellation = request.PettyCashIsCancellation ?? false,
            ExpenseId = request.PettyCashIsCancellation == true ? request.PettyCashExpenseId : null,
            Beneficiary = Core.Security.PettyCashExpenseCanonicalizer.NormalizeText(
                request.PettyCashBeneficiary,
                Core.Security.PettyCashExpenseCanonicalizer.MaxBeneficiaryLength),
            Concept = Core.Security.PettyCashExpenseCanonicalizer.NormalizeText(
                request.PettyCashConcept,
                Core.Security.PettyCashExpenseCanonicalizer.MaxConceptLength)
        };

        var payload = AuthorizationContextCanonicalizer.BuildPettyCashExpensePayload(operation);

        var command = new CreateAuthorizationRequestDto
        {
            RequestedByUserId = requesterUserId,
            RequestedByName = requesterName,
            RequesterRole = requesterRole,
            ActionType = AuthorizationActionType.PettyCashExpense,
            // El gasto de caja chica no pertenece a una venta: la sesión viaja en el contexto
            // canónico y el binding de consumo se resuelve con SaleId NULL.
            SaleId = null,
            ContextJson = payload.ContextJson,
            ContextHash = payload.ContextHash,
            Terminal = request.Terminal
        };

        var result = await _authorizationService.CreateAsync(command, cancellationToken);

        if (result.Outcome == CreateAuthorizationOutcome.Created && result.Request is not null)
        {
            await _notifier.NotifyRequestCreatedAsync(result.Request, cancellationToken);
        }

        return result;
    }

    private async Task<CreateAuthorizationResult> CreateCustomerAdvanceRefundAsync(
        RequestAuthorizationContract request,
        int requesterUserId,
        string requesterName,
        UserRole requesterRole,
        CancellationToken cancellationToken)
    {
        if (request.CustomerId is null
            || string.IsNullOrWhiteSpace(request.CustomerCreditCurrency)
            || request.CustomerCreditAmount is null or <= 0m)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: "La solicitud de devolución de anticipo requiere cliente, moneda del bolsillo y monto mayor a cero.");
        }

        var normalizedCurrency = Core.Common.CurrencyCodeNormalizer.NormalizeToIso(request.CustomerCreditCurrency)
            ?? request.CustomerCreditCurrency.Trim().ToUpperInvariant();

        var operation = new CustomerAdvanceRefundAuthorizationContext
        {
            CustomerId = request.CustomerId.Value,
            Currency = normalizedCurrency,
            // Lote 10 (S11): paridad con CustomerCreditController: monto de dinero a 2 decimales.
            Amount = Math.Round(request.CustomerCreditAmount.Value, 2, MidpointRounding.AwayFromZero)
        };

        string? resolvedCustomerName = await ResolveCustomerNameAsync(request.CustomerId.Value, cancellationToken);
        if (resolvedCustomerName is null)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: $"El cliente #{request.CustomerId.Value} no existe para autorizar la devolución del anticipo.");
        }

        var payload = AuthorizationContextCanonicalizer.BuildCustomerAdvanceRefundPayload(operation, resolvedCustomerName);

        var command = new CreateAuthorizationRequestDto
        {
            RequestedByUserId = requesterUserId,
            RequestedByName = requesterName,
            RequesterRole = requesterRole,
            ActionType = AuthorizationActionType.CustomerAdvanceRefund,
            SaleId = null,
            ContextJson = payload.ContextJson,
            ContextHash = payload.ContextHash,
            Terminal = request.Terminal
        };

        var result = await _authorizationService.CreateAsync(command, cancellationToken);

        if (result.Outcome == CreateAuthorizationOutcome.Created && result.Request is not null)
        {
            await _notifier.NotifyRequestCreatedAsync(result.Request, cancellationToken);
        }

        return result;
    }

    private async Task<CreateAuthorizationResult> CreateSalesReturnAsync(
        RequestAuthorizationContract request,
        int requesterUserId,
        string requesterName,
        UserRole requesterRole,
        CancellationToken cancellationToken)
    {
        if (request.SaleId is null or <= 0
            || request.ReturnResolutionType is null
            || request.ReturnTotalBsS is null or <= 0m)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: "La solicitud de devolución requiere factura original, resolución y monto mayor a cero.");
        }

        // Lote 10 (S1): sin lineas no se puede ligar el token a la mercaderia devuelta.
        if (request.ReturnLines is null || request.ReturnLines.Count == 0)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: "La solicitud de devolución requiere las líneas devueltas.");
        }

        var returnLines = request.ReturnLines
            .Select(line => new SalesReturnLineContext
            {
                OriginalOrderItemId = line.OriginalOrderItemId,
                GoodConditionQty = line.GoodConditionQty,
                DamagedMermaQty = line.DamagedMermaQty,
                CustodyReleasedQty = line.CustodyReleasedQty
            })
            .ToList();

        if (returnLines.Any(line => line.OriginalOrderItemId <= 0
            || line.GoodConditionQty < 0m
            || line.DamagedMermaQty < 0m
            || line.CustodyReleasedQty < 0m
            || line.GoodConditionQty + line.DamagedMermaQty + line.CustodyReleasedQty <= 0m))
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: "Las líneas devueltas contienen cantidades inválidas.");
        }

        var exchangeCustomPrices = request.ExchangeCustomPrices is { Count: > 0 }
            ? request.ExchangeCustomPrices
                .Select(p => new SalesReturnExchangeCustomPriceContext
                {
                    ProductId = p.ProductId,
                    Quantity = p.Quantity,
                    CustomUnitPriceUsd = p.CustomUnitPriceUsd,
                    CustomUnitPriceLocal = p.CustomUnitPriceLocal
                })
                .ToList()
            : null;

        string? resolvedReturnCustomerName = request.CustomerId.HasValue
            ? await ResolveCustomerNameAsync(request.CustomerId.Value, cancellationToken)
            : null;
        if (request.CustomerId.HasValue && resolvedReturnCustomerName is null)
        {
            return new CreateAuthorizationResult(
                CreateAuthorizationOutcome.UnknownAction,
                Message: $"El cliente #{request.CustomerId.Value} no existe para autorizar la devolución.");
        }

        var operation = new SalesReturnAuthorizationContext
        {
            SaleId = request.SaleId.Value,
            ResolutionType = request.ReturnResolutionType.Value,
            TotalReturnedBsS = Math.Round(request.ReturnTotalBsS.Value, 2, MidpointRounding.AwayFromZero),
            CustomerId = request.CustomerId,
            ExchangePriceListType = AuthorizationContextCanonicalizer.NormalizePriceListType(request.ExchangePriceListType),
            ReturnLines = returnLines,
            ExchangeCustomPrices = exchangeCustomPrices
        };

        var payload = AuthorizationContextCanonicalizer.BuildSalesReturnPayload(operation, resolvedReturnCustomerName);

        var command = new CreateAuthorizationRequestDto
        {
            RequestedByUserId = requesterUserId,
            RequestedByName = requesterName,
            RequesterRole = requesterRole,
            ActionType = AuthorizationActionType.SalesReturn,
            SaleId = request.SaleId,
            ContextJson = payload.ContextJson,
            ContextHash = payload.ContextHash,
            Terminal = request.Terminal
        };

        var result = await _authorizationService.CreateAsync(command, cancellationToken);

        if (result.Outcome == CreateAuthorizationOutcome.Created && result.Request is not null)
        {
            await _notifier.NotifyRequestCreatedAsync(result.Request, cancellationToken);
        }

        return result;
    }

    public async Task<ResolveAuthorizationResult> ResolveAsync(
        int requestId,
        int resolverUserId,
        string resolverName,
        bool approved,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resolverName);

        var result = await _authorizationService.ResolveAsync(requestId, resolverUserId, resolverName, approved, reason, cancellationToken);

        if (result.Outcome == ResolveAuthorizationOutcome.Resolved && result.Request is not null)
        {
            var token = approved ? IssueToken(result.Request) : null;
            await _notifier.NotifyResolvedAsync(result.Request, token, cancellationToken);
        }

        return result;
    }

    public async Task<LocalAuthorizationResult> ResolveLocalAsync(
        int requestId,
        string username,
        string password,
        string? reason = null,
        CancellationToken cancellationToken = default,
        int? callerUserId = null,
        bool callerIsElevated = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);

        var result = await _authorizationService.ResolveLocalAsync(
            requestId,
            username,
            password,
            reason,
            cancellationToken,
            callerUserId,
            callerIsElevated);

        var token = result.Outcome == LocalResolveOutcome.Resolved && result.Request is not null
            ? IssueToken(result.Request)
            : null;

        if (result.Outcome == LocalResolveOutcome.Resolved && result.Request is not null && token is not null)
        {
            // D4 (gap T3): la resolucion local tambien cierra los modales elevados y entrega el
            // token a la terminal solicitante; el notifier hace el split usuario/elevados.
            await _notifier.NotifyResolvedAsync(result.Request, token, cancellationToken);
        }

        return new LocalAuthorizationResult(
            result.Outcome,
            result.Request,
            token,
            result.SupervisorUserId,
            result.SupervisorName,
            result.Message);
    }

    public async Task<AuthorizationConsumeResult> ConsumeAsync(
        string rawToken,
        int saleId,
        int? actingUserId,
        ManualPriceOverrideContext operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        // Lote 10 residual: el token solo se emitió para un par USD/local explícito. Un consume
        // con una sola moneda no puede reproducir el mismo hash y se rechaza antes de quemarlo.
        if (operation.CustomUnitPriceUsd is null or <= 0m || operation.CustomUnitPriceLocal is null or <= 0m)
        {
            return new AuthorizationConsumeResult(
                AuthorizationConsumeStatus.InvalidToken,
                "El precio manual requiere monto en USD y en moneda local.");
        }

        var claims = _tokenService.Validate(rawToken);
        if (claims is null)
        {
            return new AuthorizationConsumeResult(AuthorizationConsumeStatus.InvalidToken, "El token de autorización no es válido o ya expiró.");
        }

        if (actingUserId is null)
        {
            return new AuthorizationConsumeResult(AuthorizationConsumeStatus.WrongUser);
        }

        var contextHash = AuthorizationContextCanonicalizer.ComputeManualPriceOverrideHash(operation);

        // El binding se valida contra la venta y el usuario REALES de la peticion: derivarlos de
        // las claims del token los volvia circulares (el token se emitio desde la misma fila).
        var result = await _authorizationService.TryConsumeAsync(
            claims.RequestId,
            actingUserId.Value,
            AuthorizationActionType.ManualPriceOverride,
            saleId,
            contextHash,
            cancellationToken);

        return new AuthorizationConsumeResult(MapConsumeOutcome(result.Outcome), result.Message);
    }

    public async Task<AuthorizationConsumeResult> ConsumeCreditOverLimitAsync(
        string rawToken,
        int saleId,
        int? actingUserId,
        CreditOverLimitContext operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var claims = _tokenService.Validate(rawToken);
        if (claims is null)
        {
            return new AuthorizationConsumeResult(AuthorizationConsumeStatus.InvalidToken, "El token de autorización no es válido o ya expiró.");
        }

        if (actingUserId is null)
        {
            return new AuthorizationConsumeResult(AuthorizationConsumeStatus.WrongUser);
        }

        // Mismo binding del override manual: la venta y el usuario se validan contra la peticion
        // REAL (derivarlos de las claims del token los volveria circulares).
        var contextHash = AuthorizationContextCanonicalizer.ComputeCreditOverLimitHash(operation);

        var result = await _authorizationService.TryConsumeAsync(
            claims.RequestId,
            actingUserId.Value,
            AuthorizationActionType.CreditOverLimit,
            saleId,
            contextHash,
            cancellationToken);

        return new AuthorizationConsumeResult(MapConsumeOutcome(result.Outcome), result.Message);
    }

    /// <summary>
    /// T2a (Paso 13, S4): consumo single-use del token del egreso de caja chica. Mismo binding
    /// exacto del override manual/sobregiro: usuario REAL de la petición, acción PettyCashExpense,
    /// sin venta (NULL) y hash del contexto (sesión, moneda, montos, categoría). En éxito devuelve
    /// también la solicitud consumida y el supervisor que autorizó, para que el controlador
    /// complete AuthorizedByUserId/AuthorizationRequestId del gasto.
    /// </summary>
    public async Task<AuthorizationConsumeResult> ConsumePettyCashExpenseAsync(
        string rawToken,
        int? actingUserId,
        PettyCashExpenseAuthorizationContext operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var claims = _tokenService.Validate(rawToken);
        if (claims is null)
        {
            return new AuthorizationConsumeResult(AuthorizationConsumeStatus.InvalidToken, "El token de autorización no es válido o ya expiró.");
        }

        if (actingUserId is null)
        {
            return new AuthorizationConsumeResult(AuthorizationConsumeStatus.WrongUser);
        }

        // El binding se valida contra el usuario y el contexto REALES de la peticion: derivarlos
        // de las claims del token los volveria circulares (mismo contrato del override manual).
        var contextHash = AuthorizationContextCanonicalizer.ComputePettyCashExpenseHash(operation);

        var result = await _authorizationService.TryConsumeAsync(
            claims.RequestId,
            actingUserId.Value,
            AuthorizationActionType.PettyCashExpense,
            saleId: null,
            contextHash,
            cancellationToken);

        if (result.Outcome != ConsumeAuthorizationOutcome.Consumed)
        {
            return new AuthorizationConsumeResult(MapConsumeOutcome(result.Outcome), result.Message);
        }

        var request = await _authorizationService.GetAsync(claims.RequestId, viewerUserId: 0, viewerIsElevated: true, cancellationToken);
        return new AuthorizationConsumeResult(AuthorizationConsumeStatus.Consumed, null, claims.RequestId, request?.ResolvedByUserId);
    }

    public async Task<AuthorizationConsumeResult> ConsumeCustomerAdvanceRefundAsync(
        string rawToken,
        int? actingUserId,
        CustomerAdvanceRefundAuthorizationContext operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var claims = _tokenService.Validate(rawToken);
        if (claims is null)
        {
            return new AuthorizationConsumeResult(AuthorizationConsumeStatus.InvalidToken, "El token de autorización no es válido o ya expiró.");
        }

        if (actingUserId is null)
        {
            return new AuthorizationConsumeResult(AuthorizationConsumeStatus.WrongUser);
        }

        var contextHash = AuthorizationContextCanonicalizer.ComputeCustomerAdvanceRefundHash(operation);

        var result = await _authorizationService.TryConsumeAsync(
            claims.RequestId,
            actingUserId.Value,
            AuthorizationActionType.CustomerAdvanceRefund,
            saleId: null,
            contextHash,
            cancellationToken);

        if (result.Outcome != ConsumeAuthorizationOutcome.Consumed)
        {
            return new AuthorizationConsumeResult(MapConsumeOutcome(result.Outcome), result.Message);
        }

        var request = await _authorizationService.GetAsync(claims.RequestId, viewerUserId: 0, viewerIsElevated: true, cancellationToken);
        return new AuthorizationConsumeResult(AuthorizationConsumeStatus.Consumed, null, claims.RequestId, request?.ResolvedByUserId);
    }

    public async Task<AuthorizationConsumeResult> ConsumeSalesReturnAsync(
        string rawToken,
        int? actingUserId,
        SalesReturnAuthorizationContext operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var claims = _tokenService.Validate(rawToken);
        if (claims is null)
        {
            return new AuthorizationConsumeResult(AuthorizationConsumeStatus.InvalidToken, "El token de autorización no es válido o ya expiró.");
        }

        if (actingUserId is null)
        {
            return new AuthorizationConsumeResult(AuthorizationConsumeStatus.WrongUser);
        }

        var contextHash = AuthorizationContextCanonicalizer.ComputeSalesReturnHash(operation);

        var result = await _authorizationService.TryConsumeAsync(
            claims.RequestId,
            actingUserId.Value,
            AuthorizationActionType.SalesReturn,
            saleId: operation.SaleId,
            contextHash,
            cancellationToken);

        if (result.Outcome != ConsumeAuthorizationOutcome.Consumed)
        {
            return new AuthorizationConsumeResult(MapConsumeOutcome(result.Outcome), result.Message);
        }

        var request = await _authorizationService.GetAsync(claims.RequestId, viewerUserId: 0, viewerIsElevated: true, cancellationToken);
        return new AuthorizationConsumeResult(AuthorizationConsumeStatus.Consumed, null, claims.RequestId, request?.ResolvedByUserId);
    }

    public async Task<int> ExpireStaleAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var candidateIds = await _db.AuthorizationRequests
            .AsNoTracking()
            .Where(candidate => candidate.Status == AuthorizationStatus.Pending && candidate.ExpiresAt < now)
            .OrderBy(candidate => candidate.Id)
            .Select(candidate => candidate.Id)
            .ToListAsync(cancellationToken);

        var affected = await _authorizationService.ExpireStaleAsync(cancellationToken);

        foreach (var requestId in candidateIds)
        {
            // Confirmacion post-barrido: si un admin gano la carrera entre el snapshot y el
            // UPDATE en lote, la solicitud quedo Approved/Rejected y no se notifica expiracion.
            var request = await _authorizationService.GetAsync(requestId, viewerUserId: 0, viewerIsElevated: true, cancellationToken);
            if (request?.Status == AuthorizationStatus.Expired)
            {
                await _notifier.NotifyExpiredAsync(request, cancellationToken);
            }
        }

        return affected;
    }

    public Task<AuthorizationRequestDto?> GetAsync(
        int requestId,
        int viewerUserId,
        bool viewerIsElevated,
        CancellationToken cancellationToken = default)
        => _authorizationService.GetAsync(requestId, viewerUserId, viewerIsElevated, cancellationToken);

    public async Task<AuthorizationStatusResult?> GetStatusAsync(
        int requestId,
        int viewerUserId,
        bool viewerIsElevated,
        CancellationToken cancellationToken = default)
    {
        var request = await _authorizationService.GetAsync(requestId, viewerUserId, viewerIsElevated, cancellationToken);
        if (request is null)
        {
            return null;
        }

        return new AuthorizationStatusResult(request, TryRecoverToken(request, viewerUserId, viewerIsElevated));
    }

    public async Task<CancelAuthorizationResult> CancelAsync(
        int requestId,
        int requesterUserId,
        CancellationToken cancellationToken = default)
    {
        var result = await _authorizationService.CancelAsync(requestId, requesterUserId, cancellationToken);

        if (result.Outcome == CancelAuthorizationOutcome.Cancelled && result.Request is not null)
        {
            // 8.151 (W1, design D4): mutacion y push comparten el mismo DTO; el token viaja null
            // porque cancelar no habilita la operacion protegida.
            await _notifier.NotifyResolvedAsync(result.Request, token: null, cancellationToken);
        }

        return result;
    }

    private string? TryRecoverToken(AuthorizationRequestDto request, int viewerUserId, bool viewerIsElevated)
    {
        // Lote 10 (S10): la entrega del token sigue restringida al solicitante, pero un Manager
        // tambien puede recuperar su PROPIO token aprobado por un Admin (el flag elevado solo
        // impedia el polling legitimo). La reemision reutiliza ResolvedAt como ancla.
        _ = viewerIsElevated;
        if (request.RequestedByUserId != viewerUserId)
        {
            return null;
        }

        if (request.Status != AuthorizationStatus.Approved || request.ConsumedAt.HasValue || !request.ResolvedAt.HasValue)
        {
            return null;
        }

        var resolvedAtUtc = request.ResolvedAt.Value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(request.ResolvedAt.Value, DateTimeKind.Utc)
            : request.ResolvedAt.Value.ToUniversalTime();

        if (DateTime.UtcNow > resolvedAtUtc.Add(_tokenTtl))
        {
            return null;
        }

        return IssueToken(request);
    }

    private string IssueToken(AuthorizationRequestDto request)
    {
        if (!request.ResolvedAt.HasValue)
        {
            throw new InvalidOperationException("La solicitud resuelta no tiene ResolvedAt; no se puede emitir el token efímero.");
        }

        return _tokenService.Issue(
            request.RequestedByUserId,
            request.Id,
            request.ActionType,
            request.SaleId,
            request.ContextHash,
            request.ResolvedAt.Value);
    }

    private async Task<string?> ResolveCustomerNameAsync(int customerId, CancellationToken cancellationToken)
    {
        return await _db.Customers
            .AsNoTracking()
            .Where(customer => customer.Id == customerId)
            .Select(customer => customer.Name)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static AuthorizationConsumeStatus MapConsumeOutcome(ConsumeAuthorizationOutcome outcome) => outcome switch
    {
        ConsumeAuthorizationOutcome.Consumed => AuthorizationConsumeStatus.Consumed,
        ConsumeAuthorizationOutcome.NotFound => AuthorizationConsumeStatus.NotFound,
        ConsumeAuthorizationOutcome.NotApproved => AuthorizationConsumeStatus.NotApproved,
        ConsumeAuthorizationOutcome.AlreadyConsumed => AuthorizationConsumeStatus.AlreadyConsumed,
        ConsumeAuthorizationOutcome.WrongUser => AuthorizationConsumeStatus.WrongUser,
        ConsumeAuthorizationOutcome.WrongAction => AuthorizationConsumeStatus.WrongAction,
        ConsumeAuthorizationOutcome.WrongSale => AuthorizationConsumeStatus.WrongSale,
        ConsumeAuthorizationOutcome.ContextMismatch => AuthorizationConsumeStatus.ContextMismatch,
        ConsumeAuthorizationOutcome.TokenExpired => AuthorizationConsumeStatus.TokenExpired,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Resultado de consumo no soportado.")
    };
}
