using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Sales.Module.Services;

public partial class SalesService : ISalesService
{
    private readonly SalesDbContext _context;
    private readonly IInventoryService _inventoryService;
    private readonly IDomainEventDispatcher _domainEventDispatcher;
    private readonly ICashDrawerService _cashDrawerService;
    private readonly ISystemSettingsService _settingsService;
    private readonly Microsoft.Extensions.Logging.ILogger<SalesService>? _logger;
    private readonly Sales.Module.Interfaces.IHoldOrderNotifier? _holdOrderNotifier;
    private readonly Sales.Module.Interfaces.ISalesClaimNotifier? _salesClaimNotifier;
    // 8.205: vertical de consultas de historial/entregas extraída para reducir la fachada.
    private readonly SalesHistoryService _history;
    // 8.205 (C-01): política de anclaje de tasa compartida con CashDrawerController.
    private readonly ExchangeRateAnchorService _rateAnchor;
    // 8.206: catálogo de clientes extraído de la fachada.
    private readonly SalesCustomerService _customers;
    // 8.187-T2 (F2a, S1/S2): perfil/elegibilidad de crédito para el cierre de venta a crédito.
    // Opcional para preservar la construcción directa histórica de tests (precedente 8.149/8.150);
    // el flujo de crédito falla cerrado si no está configurado.
    private readonly ICreditService? _creditService;
    // 8.211-T3a (S6): perfil monetario opcional para el snapshot aditivo de la venta. Null
    // conserva el comportamiento histórico USD/VES/Dual (composiciones directas de tests).
    private readonly IMonetaryProfileService? _monetaryProfileService;
    // 8.211-T3c3c1 (S4): manual per-pair rates for the anchor and CxC payment rate. Null keeps
    // the historical BCV behavior and fails closed when a manual pair is actually requested.
    private readonly ICurrencyRateService? _currencyRateService;
    private readonly ICustomerCreditService? _customerCreditService;
    // Unified closure control center: authoritative shift operational lock guard (sales/cash).
    private readonly IShiftOperationalLockGuard _shiftOperationalLockGuard;
    // Lote 12 (S9): TTL configurado de idempotencia; el fallback sin registro es 24 h.
    private readonly TimeSpan _idempotencyTtl;
    // 8.149 (SEC-02): mensaje único para ambos puntos de mutación de ítems de venta
    // (AddItemAsync y UpdateSaleItemsAsync). El adelanto de efectivo solo entra por CreateCashAdvanceSaleAsync.
    private const string CashAdvanceSaleItemRejectionMessage = "Los productos de adelanto de efectivo no pueden agregarse ni modificarse en una venta; use el flujo de adelanto de efectivo.";

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public SalesService(
        SalesDbContext context,
        IInventoryService inventoryService,
        IDomainEventDispatcher domainEventDispatcher,
        ICashDrawerService cashDrawerService,
        ISystemSettingsService settingsService,
        Sales.Module.Interfaces.IHoldOrderNotifier holdOrderNotifier,
        Microsoft.Extensions.Logging.ILogger<SalesService> logger,
        IMemoryCache cache,
        ICreditService creditService,
        IMonetaryProfileService monetaryProfileService,
        ICurrencyRateService currencyRateService,
        Sales.Module.Interfaces.ISalesClaimNotifier salesClaimNotifier,
        ICustomerCreditService customerCreditService,
        Sales.Module.Services.IdempotencyTtl idempotencyTtl,
        ITimeZoneProvider timeZoneProvider,
        IShiftOperationalLockGuard shiftOperationalLockGuard)
        : this(
            context,
            inventoryService,
            domainEventDispatcher,
            cashDrawerService,
            settingsService,
            holdOrderNotifier,
            logger,
            cache,
            creditService,
            monetaryProfileService,
            currencyRateService,
            salesClaimNotifier,
            customerCreditService,
            idempotencyTtl,
            timeZoneProvider,
            allowOptionalDependencies: true,
            shiftOperationalLockGuard: shiftOperationalLockGuard)
    {
        ArgumentNullException.ThrowIfNull(inventoryService);
        ArgumentNullException.ThrowIfNull(domainEventDispatcher);
        ArgumentNullException.ThrowIfNull(cashDrawerService);
        ArgumentNullException.ThrowIfNull(settingsService);
        ArgumentNullException.ThrowIfNull(holdOrderNotifier);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(creditService);
        ArgumentNullException.ThrowIfNull(monetaryProfileService);
        ArgumentNullException.ThrowIfNull(currencyRateService);
        ArgumentNullException.ThrowIfNull(salesClaimNotifier);
        ArgumentNullException.ThrowIfNull(customerCreditService);
        ArgumentNullException.ThrowIfNull(idempotencyTtl);
        ArgumentNullException.ThrowIfNull(timeZoneProvider);
        ArgumentNullException.ThrowIfNull(shiftOperationalLockGuard);
    }

    internal SalesService(
        SalesDbContext context,
        IInventoryService inventoryService,
        IDomainEventDispatcher domainEventDispatcher,
        ICashDrawerService cashDrawerService,
        ISystemSettingsService settingsService,
        Sales.Module.Interfaces.IHoldOrderNotifier? holdOrderNotifier = null,
        Microsoft.Extensions.Logging.ILogger<SalesService>? logger = null,
        IMemoryCache? cache = null,
        ICreditService? creditService = null,
        IMonetaryProfileService? monetaryProfileService = null,
        ICurrencyRateService? currencyRateService = null,
        Sales.Module.Interfaces.ISalesClaimNotifier? salesClaimNotifier = null,
        ICustomerCreditService? customerCreditService = null,
        Sales.Module.Services.IdempotencyTtl? idempotencyTtl = null,
        ITimeZoneProvider? timeZoneProvider = null,
        bool allowOptionalDependencies = true,
        IShiftOperationalLockGuard? shiftOperationalLockGuard = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        _ = allowOptionalDependencies;

        _context = context;
        _shiftOperationalLockGuard = shiftOperationalLockGuard ?? new ShiftOperationalLockGuard(_context);
        _history = new SalesHistoryService(context, timeZoneProvider);
        // 8.211-T3c3b1 (S4): the profile must be assigned before the anchor is built so Single
        // mode resolves identity; the optional parameter keeps historical direct compositions working.
        _monetaryProfileService = monetaryProfileService;
        _currencyRateService = currencyRateService;
        _rateAnchor = new ExchangeRateAnchorService(
            inventoryService,
            settingsService,
            logger,
            monetaryProfileService,
            currencyRateService);
        _customers = new SalesCustomerService(context, cache, logger);
        _inventoryService = inventoryService;
        _domainEventDispatcher = domainEventDispatcher;
        _cashDrawerService = cashDrawerService;
        _settingsService = settingsService;
        _holdOrderNotifier = holdOrderNotifier;
        _logger = logger;
        _creditService = creditService;
        _salesClaimNotifier = salesClaimNotifier;
        _customerCreditService = customerCreditService;
        _idempotencyTtl = idempotencyTtl?.Value ?? Sales.Module.Services.IdempotencyTtl.Default;
    }

    private async Task NotifyPendingPickupsChangedAsync(System.Threading.CancellationToken cancellationToken = default)
    {
        if (_salesClaimNotifier == null) return;
        try
        {
            await _salesClaimNotifier.NotifyPendingPickupsChangedAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SalesService] Notificación de retiros pendientes falló.");
        }
    }

    private async Task NotifyCreditReceivablesChangedAsync(System.Threading.CancellationToken cancellationToken = default)
    {
        if (_salesClaimNotifier == null) return;
        try
        {
            await _salesClaimNotifier.NotifyCreditReceivablesChangedAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SalesService] Notificación de cuentas por cobrar falló.");
        }
    }

    private async Task NotifyHoldOrdersChangedAsync()
    {
        if (_holdOrderNotifier == null) return;

        try
        {
            await _holdOrderNotifier.NotifyHoldOrdersChangedAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SalesService] Notificación de pedidos en espera falló.");
        }
    }

    private async Task<bool> IsAllowNegativeStockEnabledAsync()
    {
        var value = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.AllowNegativeStock);
        return bool.TryParse(value, out var allowed) && allowed;
    }

    // 8.185-T2 (S2/S5): la clave global de efectivo se lee SOLO cuando el artículo no trae
    // override; el lector resuelve ExactMath ante ausencia/valor ilegible (contrato 8.184 de
    // SettingKeys). Null-safe: composiciones del repo pasan null! como ISystemSettingsService.
    private async Task<RoundingRuleType> ResolveEffectiveCashRuleAsync(SaleProductInfoDto? product)
    {
        if (product?.RoundingRuleCashBs is { } productRule)
        {
            return productRule;
        }

        if (_settingsService == null)
        {
            return RoundingRuleType.ExactMath;
        }

        var value = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Pricing.DefaultCashBsRoundingRule);
        return Enum.TryParse<RoundingRuleType>(value, ignoreCase: true, out var rule) && Enum.IsDefined(rule)
            ? rule
            : RoundingRuleType.ExactMath;
    }

    // Toggle vigente (default true, contrato del lector 8.184) leído solo cuando hay líneas cash.
    private async Task<bool> ResolveNeverRoundDownAsync()
    {
        if (_settingsService == null)
        {
            return true;
        }

        var value = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor);
        return ResolveNeverRoundDownFrom(value);
    }

    // 8.185-T3 (S5): contrato único del toggle neverRoundDown (default true ante ausencia o valor
    // ilegible); lo comparten el completar venta y el preview espejo del checkout.
    internal static bool ResolveNeverRoundDownFrom(string? value) =>
        !bool.TryParse(value, out var enforceFloor) || enforceFloor;

    internal static bool IsCashFriendlyRule(RoundingRuleType? rule) =>
        rule is RoundingRuleType.VesCashFriendlyInteger
            or RoundingRuleType.VesCashFriendlyStep5
            or RoundingRuleType.VesCashFriendlyStep10;

    public async Task<SaleDto> StartSaleAsync(int? cashierId = null, System.Threading.CancellationToken cancellationToken = default)
    {
        await _shiftOperationalLockGuard.EnsureSalesOperationsAllowedAsync(cancellationToken);

        // PERF-09: usa el cliente por defecto cacheado en lugar de consultar Customers por venta.
        var defaultCustomer = await _customers.GetDefaultCustomerAsync(cancellationToken);

        var sale = new Sale
        {
            Date = DateTime.UtcNow,
            Status = SaleStatus.Pending,
            CashierId = cashierId,
            CustomerId = defaultCustomer.Id,
            CustomerName = defaultCustomer.Name,
            CustomerCedula = defaultCustomer.CedulaOrRif,
            DeliveryStatus = SaleDeliveryStatus.PendingPickup
        };

        _context.Sales.Add(sale);
        await _context.SaveChangesAsync(cancellationToken);

        return new SaleDto
        {
            Id = sale.Id,
            Date = sale.Date,
            Status = sale.Status.ToString(),
            CashierId = sale.CashierId,
            CustomerName = defaultCustomer.Name,
            CustomerCedula = defaultCustomer.CedulaOrRif,
            DeliveryStatus = sale.DeliveryStatus.ToString(),
            PriceListType = "Retail",
            Items = new System.Collections.Generic.List<SaleItemDto>(),
            Payments = new System.Collections.Generic.List<SalePaymentDto>()
        };
    }

    public async Task<SaleDto> GetSaleAsync(int saleId, System.Threading.CancellationToken cancellationToken = default)
    {
        var sale = await GetSaleEntityAsync(saleId, includeCashier: true, asNoTracking: true);

        await PopulateItemsMetadataAsync(sale);
        return MapToDto(sale);
    }

    private async Task<Sale> GetSaleEntityAsync(int saleId, bool includeCashier = false, bool asNoTracking = false)
    {
        var query = _context.Sales
            .AsSplitQuery();

        if (asNoTracking && _context.Database.IsRelational())
        {
            query = query.AsNoTracking();
        }

        query = query
            .Include(s => s.Items)
            .Include(s => s.Customer)
            .Include(s => s.Payments)
                .ThenInclude(p => p.PaymentMethod);

        var sale = includeCashier
            ? await query.Include(s => s.Cashier).FirstOrDefaultAsync(s => s.Id == saleId)
            : await query.FirstOrDefaultAsync(s => s.Id == saleId);

        if (sale == null) throw new KeyNotFoundException($"Sale {saleId} not found.");
        return sale;
    }

    private Task<bool> IsOnHoldSaleAsync(
        int saleId,
        System.Threading.CancellationToken cancellationToken) =>
        _context.Sales
            .AsNoTracking()
            .AnyAsync(s => s.Id == saleId && s.Status == SaleStatus.OnHold, cancellationToken);

    private Task ExecuteOnHoldAdvisoryLockSqlAsync(
        int saleId,
        System.Threading.CancellationToken cancellationToken) =>
        _context.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock({0}, {1})",
            new object[] { 2, saleId },
            cancellationToken);

    private async Task AcquireOnHoldSaleLockInCurrentTransactionAsync(
        int saleId,
        System.Threading.CancellationToken cancellationToken)
    {
        if (!_context.Database.IsNpgsql() || !await IsOnHoldSaleAsync(saleId, cancellationToken))
        {
            return;
        }

        await ExecuteOnHoldAdvisoryLockSqlAsync(saleId, cancellationToken);
    }

    /// <summary>
    /// Lote 14A (S4): item/price edits of an OnHold sale take the same
    /// <c>pg_advisory_xact_lock(2, saleId)</c> class used by the payment flows, so a concurrent
    /// payment can never read a stale total and leave <c>TotalPaidUSD &gt; TotalUSD</c>.
    /// The lock is acquired before the caller reads the sale/items/payments. Pending sales keep
    /// the historical lock-free path, and non-relational providers skip the transaction.
    /// </summary>
    private async Task<IDbContextTransaction?> TryBeginOnHoldEditTransactionAsync(
        int saleId,
        System.Threading.CancellationToken cancellationToken)
    {
        if (!_context.Database.IsNpgsql() || !await IsOnHoldSaleAsync(saleId, cancellationToken))
        {
            return null;
        }

        var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await ExecuteOnHoldAdvisoryLockSqlAsync(saleId, cancellationToken);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    private static decimal ValidateAndAdjustQuantity(SaleProductInfoDto? product, decimal quantity)
    {
        if (quantity <= 0m)
        {
            throw new ArgumentException("La cantidad debe ser mayor a cero.", nameof(quantity));
        }

        if (product != null && !product.IsFractional)
        {
            // Lote 10 (S6): nunca redondear 0.5/0.001 a 1 en silencio; la cantidad aprobada por el
            // supervisor debe ser exactamente la cantidad cobrada.
            if (quantity % 1m != 0m)
            {
                throw new ArgumentException(
                    $"La cantidad del producto '{product.Name}' debe ser un número entero.",
                    nameof(quantity));
            }

            return quantity;
        }

        if (decimal.Round(quantity, 3) != quantity)
        {
            throw new ArgumentException("La cantidad no puede tener más de 3 decimales.", nameof(quantity));
        }

        return quantity;
    }

    public async Task ValidateAddItemQuantityAsync(
        int productId,
        decimal quantity,
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (quantity <= 0m)
        {
            throw new ArgumentException("La cantidad debe ser mayor a cero.", nameof(quantity));
        }

        SaleProductInfoDto? product = _inventoryService != null
            ? await _inventoryService.GetSaleProductByIdAsync(productId, cancellationToken)
            : null;

        ValidateAndAdjustQuantity(product, quantity);
    }

    private async Task<decimal> ValidateAndAdjustQuantityForProductAsync(int productId, decimal quantity)
    {
        SaleProductInfoDto? product = null;
        if (_inventoryService != null)
        {
            product = await _inventoryService.GetSaleProductByIdAsync(productId);
        }

        return ValidateAndAdjustQuantity(product, quantity);
    }

    public async Task<SaleDto> AddItemAsync(int saleId, int productId, decimal quantity, decimal exchangeRate, decimal? customUnitPriceUsd = null, decimal? customUnitPriceLocal = null, bool isPriceOverrideAuthorized = false, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default, string? idempotencyKey = null, byte[]? idempotencyPayloadHash = null, string? requestPath = null, System.Func<System.Threading.CancellationToken, System.Threading.Tasks.Task<ConsumeAuthorizationResult>>? consumeAuthorization = null, int? replaceSaleItemId = null)
    {
        await _shiftOperationalLockGuard.EnsureSalesOperationsAllowedAsync(cancellationToken);

        if (consumeAuthorization is null && (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyPayloadHash == null))
        {
            int retryAttempt = 0;
            return await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                if (retryAttempt++ > 0)
                {
                    _context.ChangeTracker.Clear();
                }

                // Lote 14A (S4): OnHold edits acquire pg_advisory_xact_lock(2, saleId) before reading the sale.
                await using var transaction = await TryBeginOnHoldEditTransactionAsync(saleId, cancellationToken);
                var dto = await AddItemCoreAsync(saleId, productId, quantity, exchangeRate, customUnitPriceUsd, customUnitPriceLocal, isPriceOverrideAuthorized, actingUserId, cancellationToken, replaceSaleItemId);
                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }
                return dto;
            });
        }

        var strategy = _context.Database.CreateExecutionStrategy();
        var isRetry = false;
        return await strategy.ExecuteAsync(async () =>
        {
            if (isRetry)
            {
                _context.ChangeTracker.Clear();
            }
            isRetry = true;

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(cancellationToken)
                : null;

            try
            {
                // Lote 14A (S4): OnHold edits acquire pg_advisory_xact_lock(2, saleId) inside the
                // active transaction before consuming authorization or reading the sale.
                await AcquireOnHoldSaleLockInCurrentTransactionAsync(saleId, cancellationToken);

                // Lote 11 (S1): el token se reclama dentro de la transaccion financiera; si la
                // validacion o el guardado fallan, el rollback deja la aprobacion sin quemar.
                if (consumeAuthorization is not null)
                {
                    var consumed = await consumeAuthorization(cancellationToken);
                    if (consumed.Outcome != ConsumeAuthorizationOutcome.Consumed)
                    {
                        throw new AuthorizationConsumeFailedException(consumed.Outcome, consumed.Message);
                    }
                }

                var authorized = isPriceOverrideAuthorized || consumeAuthorization is not null;
                var dto = await AddItemCoreAsync(saleId, productId, quantity, exchangeRate, customUnitPriceUsd, customUnitPriceLocal, authorized, actingUserId, cancellationToken, replaceSaleItemId);
                RegisterIdempotencyRecord(
                    idempotencyKey,
                    idempotencyPayloadHash,
                    requestPath ?? $"/api/sales/{saleId}/items",
                    JsonSerializer.Serialize(dto),
                    actingUserId);
                await _context.SaveChangesAsync(cancellationToken);

                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                return dto;
            }
            catch
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }

                throw;
            }
        });
    }

    private async Task<SaleDto> AddItemCoreAsync(int saleId, int productId, decimal quantity, decimal exchangeRate, decimal? customUnitPriceUsd, decimal? customUnitPriceLocal, bool isPriceOverrideAuthorized, int? actingUserId, System.Threading.CancellationToken cancellationToken, int? replaceSaleItemId = null)
    {
        var sale = await GetSaleEntityAsync(saleId);
        EnsureHoldClaimAccess(sale, actingUserId);
        if (sale.Status != SaleStatus.Pending && sale.Status != SaleStatus.OnHold) 
            throw new InvalidOperationException("No se puede modificar una venta ya finalizada.");

        SaleProductInfoDto? product = null;
        if (_inventoryService != null)
        {
            product = await _inventoryService.GetSaleProductByIdAsync(productId, cancellationToken);
        }

        EnsureProductAvailableForSale(product);

        // 8.149 (SEC-02): rechazo temprano, antes de cualquier lógica de precio.
        if (product?.IsCashAdvance == true)
        {
            throw new InvalidOperationException(CashAdvanceSaleItemRejectionMessage);
        }

        EnsurePriceOverrideAllowed(customUnitPriceUsd, customUnitPriceLocal, isPriceOverrideAuthorized);
        EnsureCustomPricesNonNegative(customUnitPriceUsd, customUnitPriceLocal);

        quantity = ValidateAndAdjustQuantity(product, quantity);

        if (exchangeRate <= 0)
        {
            throw new ArgumentException("La tasa de cambio debe ser mayor a cero.", nameof(exchangeRate));
        }

        // Precio manual sobre una fila existente: resolver y validar la pertenencia ANTES de
        // tocar AppliedRate/totales. Si algo no coincide, la venta original queda intacta.
        SaleItem? replacedItem = null;
        if (replaceSaleItemId.HasValue)
        {
            if (!customUnitPriceUsd.HasValue && !customUnitPriceLocal.HasValue)
            {
                throw new ArgumentException("El reemplazo de línea requiere un precio manual.", nameof(customUnitPriceUsd));
            }

            replacedItem = sale.Items.FirstOrDefault(i => i.Id == replaceSaleItemId.Value)
                ?? throw new KeyNotFoundException($"La línea {replaceSaleItemId.Value} no existe en la venta {saleId}.");

            if (replacedItem.ProductId != productId)
            {
                throw new ArgumentException("La línea a reemplazar no corresponde al producto indicado.", nameof(replaceSaleItemId));
            }
        }

        sale.AppliedRate = await ResolveAnchoredRateAsync(exchangeRate, contextLabel: "AddItem", referenceId: sale.Id);

        // Lote 20: si llegan ambas monedas, deben representar el mismo precio a la tasa anclada.
        // Se valida antes de derivar la pata omitida para no confundir un precio calculado con
        // una pareja contradictoria enviada por el cliente.
        EnsureManualPriceConsistency(customUnitPriceUsd, customUnitPriceLocal, sale.AppliedRate);

        if (customUnitPriceLocal.HasValue && !customUnitPriceUsd.HasValue && sale.AppliedRate > 0m)
        {
            customUnitPriceUsd = PricingCalculator.ToUSD(customUnitPriceLocal.Value, sale.AppliedRate, 4);
        }

        if (replacedItem != null)
        {
            if (!customUnitPriceUsd.HasValue || customUnitPriceUsd.Value <= 0m)
            {
                throw new ArgumentException("El precio manual requiere un monto en USD mayor a cero.", nameof(customUnitPriceUsd));
            }

            // Actualización in-place: conserva Id, nombre, costo y regla de redondeo snapshot; solo
            // cambia precio/cantidad y deja la línea marcada para el bloqueo SEC-09.
            replacedItem.Quantity = quantity;
            replacedItem.UnitPrice = Math.Round(customUnitPriceUsd.Value, 4);
            // La pata local aprobada es la fuente de verdad: se persiste con precisión digital
            // exacta y jamás se re-deriva de UnitPrice * tasa (1.0668 USD reintroduce 999.98).
            replacedItem.UnitPriceBsS = customUnitPriceLocal.HasValue
                ? PricingCalculator.RoundToDigital(customUnitPriceLocal.Value)
                : 0m;
            replacedItem.IsCustomPrice = true;

            await RecalculateTotalAsync(sale, cancellationToken: cancellationToken);
            ValidateHoldSaleTotal(sale);
            await _context.SaveChangesAsync(cancellationToken);
            return MapToDto(sale);
        }

        // 8.185-T2 (S5/S8): regla efectiva (override ?? default global) resuelta UNA vez al agregar
        // y persistida como snapshot de la línea nueva/mergeada. Sin consultas extra de producto.
        var effectiveCashRule = await ResolveEffectiveCashRuleAsync(product);

        var existingItem = sale.Items.FirstOrDefault(i => i.ProductId == productId && (!i.IsCustomPrice || customUnitPriceUsd.HasValue || customUnitPriceLocal.HasValue))
            ?? sale.Items.FirstOrDefault(i => i.ProductId == productId);
        if (existingItem != null)
        {
            await UpdateOrSplitExistingItemAsync(sale, saleId, productId, product, existingItem, quantity, customUnitPriceUsd, customUnitPriceLocal, effectiveCashRule, cancellationToken);
        }
        else
        {
            sale.Items.Add(await BuildNewSaleItemAsync(saleId, productId, product, quantity, customUnitPriceUsd, customUnitPriceLocal, sale.AppliedRate, effectiveCashRule, cancellationToken));
        }

        await RecalculateTotalAsync(sale, cancellationToken: cancellationToken);
        ValidateHoldSaleTotal(sale);
        await _context.SaveChangesAsync(cancellationToken);
        return MapToDto(sale);
    }

    private static void EnsureProductAvailableForSale(SaleProductInfoDto? product)
    {
        if (product != null && (product.IsDeleted || !product.IsActive))
        {
            throw new InvalidOperationException($"El producto '{product.Name}' no está disponible para la venta.");
        }
    }

    private static void EnsurePriceOverrideAllowed(decimal? customUnitPriceUsd, decimal? customUnitPriceLocal, bool isPriceOverrideAuthorized)
    {
        if ((customUnitPriceUsd.HasValue || customUnitPriceLocal.HasValue) && !isPriceOverrideAuthorized)
        {
            throw new UnauthorizedAccessException("Modificación de precios no autorizada. Se requiere rol de Administrador o Supervisor.");
        }
    }

    private static void EnsureCustomPricesNonNegative(decimal? customUnitPriceUsd, decimal? customUnitPriceLocal)
    {
        if (customUnitPriceUsd.HasValue && customUnitPriceUsd.Value <= 0m)
        {
            throw new ArgumentException("El precio debe ser mayor a cero.", nameof(customUnitPriceUsd));
        }
        if (customUnitPriceLocal.HasValue && customUnitPriceLocal.Value <= 0m)
        {
            throw new ArgumentException("El precio en moneda local debe ser mayor a cero.", nameof(customUnitPriceLocal));
        }
    }

    private static void EnsureManualPriceConsistency(decimal? customUnitPriceUsd, decimal? customUnitPriceLocal, decimal appliedRate)
    {
        if (customUnitPriceUsd.HasValue
            && customUnitPriceLocal.HasValue
            && !ManualPriceConsistency.IsConsistent(customUnitPriceUsd.Value, customUnitPriceLocal.Value, appliedRate))
        {
            throw new ArgumentException(
                "El precio manual en moneda local no coincide con el precio en USD a la tasa de cambio vigente.",
                nameof(customUnitPriceLocal));
        }
    }

    private async Task UpdateOrSplitExistingItemAsync(Sale sale, int saleId, int productId, SaleProductInfoDto? product, SaleItem existingItem, decimal quantity, decimal? customUnitPriceUsd, decimal? customUnitPriceLocal, RoundingRuleType effectiveCashRule, System.Threading.CancellationToken cancellationToken)
    {
        // SEC-09: Do not merge a standard item addition into an existing item with an authorized custom price.
        if (existingItem.IsCustomPrice && !customUnitPriceUsd.HasValue && !customUnitPriceLocal.HasValue)
        {
            sale.Items.Add(await BuildNewSaleItemAsync(saleId, productId, product, quantity, null, null, sale.AppliedRate, effectiveCashRule, cancellationToken));
            return;
        }

        if (customUnitPriceUsd.HasValue && existingItem.UnitPrice != customUnitPriceUsd.Value)
        {
            decimal resolvedBsS = ResolveCustomUnitPriceBsS(customUnitPriceUsd, customUnitPriceLocal, sale.AppliedRate, 0m);
            sale.Items.Add(new SaleItem
            {
                SaleId = saleId,
                ProductId = productId,
                ProductName = existingItem.ProductName,
                UnitPrice = Math.Round(customUnitPriceUsd.Value, 4),
                UnitPriceBsS = Math.Round(resolvedBsS, 4),
                Quantity = quantity,
                UnitCostUSD = product?.CostPriceUSD,
                IsCustomPrice = true,
                RoundingRuleCashBs = effectiveCashRule
            });
            return;
        }

        await MergeExistingItemAsync(existingItem, product, quantity, customUnitPriceUsd, customUnitPriceLocal, sale.AppliedRate, effectiveCashRule);
    }

    private static Task MergeExistingItemAsync(SaleItem existingItem, SaleProductInfoDto? productInfo, decimal quantity, decimal? customUnitPriceUsd, decimal? customUnitPriceLocal, decimal appliedRate, RoundingRuleType effectiveCashRule)
    {
        existingItem.Quantity += quantity;
        decimal grossPrice = customUnitPriceUsd ?? productInfo?.PriceUSD ?? existingItem.UnitPrice;
        decimal grossPriceBsS = ResolveCustomUnitPriceBsS(
            customUnitPriceUsd,
            customUnitPriceLocal,
            appliedRate,
            productInfo?.PriceBsS ?? existingItem.UnitPriceBsS);

        existingItem.UnitPrice = Math.Round(grossPrice, 4);
        existingItem.UnitPriceBsS = Math.Round(grossPriceBsS, 4);
        existingItem.IsCustomPrice = existingItem.IsCustomPrice || customUnitPriceUsd.HasValue || customUnitPriceLocal.HasValue;
        existingItem.RoundingRuleCashBs = effectiveCashRule;
        return Task.CompletedTask;
    }

    private async Task<SaleItem> BuildNewSaleItemAsync(int saleId, int productId, SaleProductInfoDto? product, decimal quantity, decimal? customUnitPriceUsd, decimal? customUnitPriceLocal, decimal appliedRate, RoundingRuleType effectiveCashRule, System.Threading.CancellationToken cancellationToken)
    {
        var fetchedProduct = product ?? await _inventoryService!.GetSaleProductByIdAsync(productId, cancellationToken);
        if (fetchedProduct == null) throw new KeyNotFoundException($"Product {productId} not found.");

        if (fetchedProduct.IsGroupHeader)
        {
            throw new ArgumentException($"El producto '{fetchedProduct.Name}' es un grupo de variantes. Debe seleccionar una variante específica para la venta.");
        }

        decimal grossPrice = customUnitPriceUsd ?? fetchedProduct.PriceUSD;
        decimal grossPriceBsS = ResolveCustomUnitPriceBsS(
            customUnitPriceUsd,
            customUnitPriceLocal,
            appliedRate,
            fetchedProduct.PriceBsS);

        return new SaleItem
        {
            SaleId = saleId,
            ProductId = productId,
            ProductName = fetchedProduct.Name,
            UnitPrice = Math.Round(grossPrice, 4),
            UnitPriceBsS = Math.Round(grossPriceBsS, 4),
            Quantity = quantity,
            UnitCostUSD = fetchedProduct.CostPriceUSD,
            IsCustomPrice = customUnitPriceUsd.HasValue || customUnitPriceLocal.HasValue,
            RoundingRuleCashBs = effectiveCashRule
        };
    }

    private static decimal ResolveCustomUnitPriceBsS(
        decimal? customUnitPriceUsd,
        decimal? customUnitPriceLocal,
        decimal appliedRate,
        decimal fallbackPriceBsS)
    {
        if (customUnitPriceLocal.HasValue)
        {
            // Pata local aprobada: 2dp digitales exactos; nunca se re-deriva de UnitPrice * tasa.
            return PricingCalculator.RoundToDigital(customUnitPriceLocal.Value);
        }

        if (customUnitPriceUsd.HasValue)
        {
            return appliedRate > 0m
                ? PricingCalculator.ToBsSCeiling(customUnitPriceUsd.Value, appliedRate)
                : 0m;
        }

        return fallbackPriceBsS;
    }

    public async Task<SaleDto> RemoveItemAsync(int saleId, int itemId, decimal exchangeRate, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default)
    {
        await _shiftOperationalLockGuard.EnsureSalesOperationsAllowedAsync(cancellationToken);

        int retryAttempt = 0;
        return await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (retryAttempt++ > 0)
            {
                _context.ChangeTracker.Clear();
            }

            // Lote 14A (S4): the lock must precede the sale read so the concurrent payment
            // re-read and this edit observe the same committed state.
            await using var transaction = await TryBeginOnHoldEditTransactionAsync(saleId, cancellationToken);

            var sale = await GetSaleEntityAsync(saleId);
            EnsureHoldClaimAccess(sale, actingUserId);
            if (sale.Status != SaleStatus.Pending && sale.Status != SaleStatus.OnHold)
                throw new InvalidOperationException("No se puede modificar una venta ya finalizada.");

            sale.AppliedRate = await ResolveAnchoredRateAsync(exchangeRate, contextLabel: "RemoveItem", referenceId: sale.Id);

            var item = sale.Items.FirstOrDefault(i => i.Id == itemId);
            if (item != null)
            {
                sale.Items.Remove(item);
                _context.SaleItems.Remove(item);
                if (sale.Items.Count == 0)
                {
                    sale.Subtotal = 0;
                    sale.SubtotalBsS = 0;
                    sale.TotalUSD = 0;
                    sale.TotalBsS = 0;
                }
                else
                {
                    await RecalculateTotalAsync(sale, cancellationToken: cancellationToken);
                }
                ValidateHoldSaleTotal(sale);
                await _context.SaveChangesAsync(cancellationToken);
            }

            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return MapToDto(sale);
        });
    }

    public async Task<SaleDto> UpdateItemQuantityAsync(int saleId, int itemId, decimal quantity, decimal exchangeRate, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default)
    {
        await _shiftOperationalLockGuard.EnsureSalesOperationsAllowedAsync(cancellationToken);

        int retryAttempt = 0;
        return await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (retryAttempt++ > 0)
            {
                _context.ChangeTracker.Clear();
            }

            // Lote 14A (S4): same OnHold (2, saleId) advisory lock as RemoveItemAsync.
            await using var transaction = await TryBeginOnHoldEditTransactionAsync(saleId, cancellationToken);

            var sale = await GetSaleEntityAsync(saleId);
            EnsureHoldClaimAccess(sale, actingUserId);
            if (sale.Status != SaleStatus.Pending && sale.Status != SaleStatus.OnHold)
                throw new InvalidOperationException("No se puede modificar una venta ya finalizada.");

            sale.AppliedRate = await ResolveAnchoredRateAsync(exchangeRate, contextLabel: "UpdateItemQuantity", referenceId: sale.Id);

            var item = sale.Items.FirstOrDefault(i => i.Id == itemId);
            if (item != null)
            {
                if (quantity <= 0m)
                {
                    sale.Items.Remove(item);
                    _context.SaleItems.Remove(item);
                    if (sale.Items.Count == 0)
                    {
                        sale.Subtotal = 0;
                        sale.SubtotalBsS = 0;
                        sale.TotalUSD = 0;
                        sale.TotalBsS = 0;
                    }
                    else
                    {
                        await RecalculateTotalAsync(sale, cancellationToken: cancellationToken);
                    }
                }
                else
                {
                    if (item.IsCustomPrice && quantity != item.Quantity)
                    {
                        throw new UnauthorizedAccessException("Cannot modify the quantity of an item with an authorized custom price.");
                    }

                    quantity = await ValidateAndAdjustQuantityForProductAsync(item.ProductId, quantity);
                    if (item.IsCustomPrice && quantity != item.Quantity)
                    {
                        throw new UnauthorizedAccessException("Cannot modify the quantity of an item with an authorized custom price.");
                    }

                    item.Quantity = quantity;
                    await RecalculateTotalAsync(sale, cancellationToken: cancellationToken);
                }
                ValidateHoldSaleTotal(sale);
                await _context.SaveChangesAsync(cancellationToken);
            }

            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return MapToDto(sale);
        });
    }

    public async Task CancelSaleAsync(int saleId, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default)
    {
        await _shiftOperationalLockGuard.EnsureSalesOperationsAllowedAsync(cancellationToken);

        int cancelRetryAttempt = 0;
        bool wasCancelled = await _context.Database.CreateExecutionStrategy().ExecuteAsync(async _ =>
        {
            if (cancelRetryAttempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var txn = _context.Database.IsNpgsql()
                ? await _context.Database.BeginTransactionAsync(cancellationToken)
                : null;

            if (_context.Database.IsNpgsql())
            {
                await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", new object[] { 2, saleId }, cancellationToken);
            }

            var sale = await GetSaleEntityAsync(saleId);
            EnsureHoldClaimAccess(sale, actingUserId);
            if (sale.Status == SaleStatus.Completed) 
                throw new InvalidOperationException("No se puede anular una venta que ya ha sido completada.");
            // 8.149 (SRE-02): anulación idempotente — una venta ya anulada retorna éxito sin
            // repetir efectos (status, claim y notificación quedan intactos). Los demás
            // precondiciones (abonos, entrega) se conservan para ventas no anuladas.
            if (sale.Status == SaleStatus.Cancelled) 
                return false;
            if (sale.Payments != null && sale.Payments.Any())
            {
                bool allCustomerCredit = sale.Payments.All(p => p.CustomerCreditMovementId.HasValue && !p.PaymentMethodId.HasValue);
                if (!allCustomerCredit || _customerCreditService == null)
                {
                    throw new InvalidOperationException("No se puede anular un pedido que posee abonos acumulados. Reembolse o reversa los abonos antes de anular.");
                }

                var movementIds = sale.Payments
                    .Where(p => p.CustomerCreditMovementId.HasValue)
                    .Select(p => p.CustomerCreditMovementId!.Value)
                    .ToList();
                await _customerCreditService.ReverseConsumptionInTransactionAsync(
                    movementIds,
                    actingUserId ?? sale.CashierId ?? 1,
                    $"Anulación de pedido #{sale.Id}",
                    cancellationToken);
            }
            if (sale.DeliveryStatus == SaleDeliveryStatus.Delivered && sale.PickupDate.HasValue) 
                throw new InvalidOperationException("No se puede anular un pedido que ya ha sido entregado al cliente.");

            sale.Status = SaleStatus.Cancelled;
            // Paso 14 (S3): fecha real de anulacion para las reversas de comision del periodo.
            sale.CancelledAtUtc = DateTime.UtcNow;
            ClearHoldClaim(sale);
            await _context.SaveChangesAsync(cancellationToken);

            if (txn != null)
            {
                await txn.CommitAsync(cancellationToken);
            }
            return true;
        }, cancellationToken);

        if (!wasCancelled) return;
        _logger?.LogInformation("Pedido #{SaleId} fue anulado exitosamente.", saleId);
        await NotifyHoldOrdersChangedAsync();
    }

}
