using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Core.Common;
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

public partial class SalesService
{
    /// <summary>
    /// 8.211-T3a (S6): perfil monetario congelado en la venta. Es aditivo: no participa del
    /// cálculo de montos, tasas ni redondeos, por lo que un fallo de lectura nunca aborta el cobro.
    /// </summary>
    private record MonetaryProfileSnapshot(string PrimaryCurrencyCode, string? SecondaryCurrencyCode, string MonetaryMode)
    {
        public static readonly MonetaryProfileSnapshot Default = new("USD", "VES", "Dual");
    }

    // 8.211-T3c3c2 (S7): el cierre regular admite Dual USD/{VES,COP,MXN,EUR} (secundaria 2dp)
    // y Single con una moneda primaria de 2 decimales. Hold, abonos y adelantos mantienen
    // allowSingle=false y rechazan Single antes de cualquier mutación con el mensaje de
    // operación pendiente.
    private const string SupportedCheckoutProfileMessage =
        "El perfil monetario actual no está habilitado para ventas: esta fase admite Dual USD/VES, USD/COP, USD/MXN o USD/EUR, o Single con una moneda de 2 decimales.";

    private const string SingleOperationPendingMessage =
        "La operación con moneda única se habilitará en la siguiente fase.";

    // 8.211-T3c3c2 (S7): secundarias 2dp habilitadas para el checkout bimonetario. VES conserva
    // la regla cash 2A; COP/MXN/EUR usan su unidad menor (2 decimales).
    private static readonly HashSet<string> SupportedDualSecondaryCurrencies = new(StringComparer.Ordinal)
    {
        "VES",
        "COP",
        "MXN",
        "EUR"
    };

    private static void EnsureSupportedCheckoutMonetaryProfile(MonetaryProfileSnapshot profile, bool allowSingle)
    {
        if (string.Equals(profile.MonetaryMode, "Dual", StringComparison.Ordinal)
            && string.Equals(CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode), "USD", StringComparison.Ordinal))
        {
            var secondary = CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode);
            if (secondary is not null && SupportedDualSecondaryCurrencies.Contains(secondary))
            {
                return;
            }
        }

        if (string.Equals(profile.MonetaryMode, "Single", StringComparison.Ordinal)
            && profile.SecondaryCurrencyCode is null)
        {
            if (!allowSingle)
            {
                throw new InvalidOperationException(SingleOperationPendingMessage);
            }

            // Guard against malformed profiles before the catalog throws its own argument error:
            // an unsupported primary code must reject with the profile contract message.
            if (CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode) is not null)
            {
                var precision = CurrencyPrecisionCatalog.For(profile.PrimaryCurrencyCode);
                if (precision.DigitalDecimals == 2 && precision.CashDecimals == 2)
                {
                    return;
                }
            }
        }

        throw new InvalidOperationException(SupportedCheckoutProfileMessage);
    }

    /// <summary>
    /// 8.211-T3c3b2 (S7/S8): every payment method must belong to the active profile. The method
    /// currency is the persisted one (name is only the legacy fallback) canonicalized to ISO.
    /// </summary>
    private static void EnsurePaymentMethodCurrencyMatchesProfile(MonetaryProfileSnapshot profile, PaymentMethod method)
        => PaymentValidationHelper.EnsurePaymentMethodCurrencyMatchesProfile(
            profile.PrimaryCurrencyCode,
            profile.SecondaryCurrencyCode,
            profile.MonetaryMode,
            method);

    /// <summary>
    /// 8.211-T3c3c1 (S4): currency of the physical local drawer. Single uses the primary; Dual
    /// uses the normalized secondary (VES displays as Bs.S, other ISO codes as-is).
    /// </summary>
    private static string ResolveLocalDrawerCurrency(MonetaryProfileSnapshot profile)
    {
        if (string.Equals(profile.MonetaryMode, "Single", StringComparison.Ordinal))
        {
            return profile.PrimaryCurrencyCode;
        }

        var secondary = CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode);
        return secondary is null || string.Equals(secondary, "VES", StringComparison.Ordinal)
            ? PaymentMethodCurrencyResolver.LocalCurrency
            : secondary;
    }

    /// <summary>
    /// 8.211-T3c3d (S4/S5): true only for the Dual USD + non-VES pair, the only regime whose
    /// rate is a manually loaded 8dp quote. BCV (USD/VES), Single and malformed profiles are not
    /// manual pairs.
    /// </summary>
    private static bool UsesManualPairRate(MonetaryProfileSnapshot profile)
    {
        if (!string.Equals(profile.MonetaryMode, "Dual", StringComparison.Ordinal))
        {
            return false;
        }

        var primary = CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode);
        var secondary = CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode);
        return string.Equals(primary, "USD", StringComparison.Ordinal)
            && secondary is not null
            && !string.Equals(secondary, "VES", StringComparison.Ordinal);
    }

    /// <summary>
    /// 8.211-T3c3d (S4/S5): rate frozen in the persisted columns (18,4). A manual pair keeps the
    /// exact 4dp snapshot; BCV keeps its legacy 2dp ceiling; Single is identity. The calculation
    /// rate (8dp for a manual pair) is passed separately to <see cref="RecalculateTotalAsync"/>.
    /// </summary>
    private static decimal RoundSnapshotRate(decimal rate, MonetaryProfileSnapshot profile)
    {
        if (string.Equals(profile.MonetaryMode, "Single", StringComparison.Ordinal))
        {
            return 1m;
        }

        return UsesManualPairRate(profile)
            ? PricingCalculator.RoundExchangeRate(rate, PricingCalculator.RateSnapshotDecimals)
            : PricingCalculator.RoundExchangeRateCeiling(rate);
    }

    /// <summary>
    /// 8.211-T3c3d (S4/S5): calculation rate paired with <see cref="RoundSnapshotRate"/>: the
    /// manual pair keeps its 8dp quote; BCV/Single keep using the persisted snapshot (null).
    /// </summary>
    private static decimal? ResolveCalculationRate(decimal rate, MonetaryProfileSnapshot profile)
        => UsesManualPairRate(profile)
            ? PricingCalculator.RoundExchangeRate(rate, PricingCalculator.ManualRateDecimals)
            : null;

    /// <summary>
    /// 8.211-T6-U4: an edit request may omit ExchangeRate (Web does). For a manual pair the
    /// calculation still needs the 8dp quote; resolve it from the daily manual rate instead of
    /// degrading to the persisted 4dp AppliedRate. Missing service/quote fails closed.
    /// </summary>
    private async Task<decimal> ResolveManualPairCalculationRateAsync(
        MonetaryProfileSnapshot profile,
        CancellationToken cancellationToken)
    {
        if (_currencyRateService is null)
        {
            throw new InvalidOperationException(
                "No hay servicio de tasas manuales configurado para el par monetario activo.");
        }

        var primary = CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode) ?? "USD";
        var secondary = CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode);
        if (secondary is null)
        {
            throw new InvalidOperationException(
                "La moneda secundaria del par manual no es válida.");
        }

        var quote = await _currencyRateService.GetRateAsync(primary, secondary, null, cancellationToken);
        decimal rate = PricingCalculator.RoundExchangeRate(quote.Rate, PricingCalculator.ManualRateDecimals);
        if (rate <= 0m)
        {
            throw new InvalidOperationException(
                $"La tasa manual configurada para el par {primary}/{secondary} no es válida.");
        }

        return rate;
    }

    /// <summary>
    /// 8.211-T3c3c1 (S4): frozen sale rate provenance. Identity in Single, BCV for USD/VES and
    /// the manual daily pair for any other Dual secondary.
    /// </summary>
    private static string ResolveAppliedRateSource(MonetaryProfileSnapshot profile)
    {
        if (string.Equals(profile.MonetaryMode, "Single", StringComparison.Ordinal))
        {
            return "Identity";
        }

        return UsesManualPairRate(profile) ? "Manual" : "Bcv";
    }

    /// <summary>
    /// Paso 14 (S4/S9): materializes the cost snapshot in the transaction currency at completion.
    /// Uses only the immutable sale snapshot (<see cref="Sale.AppliedRate"/>) and the line's
    /// <see cref="SaleItem.UnitCostUSD"/>: in Dual it converts USD to the secondary/local currency,
    /// in Single it converts USD to the primary currency (identity). Never reads the current
    /// product cost or an external rate; unknown cost stays null.
    /// </summary>
    private static void ApplyLocalCostSnapshots(Sale sale)
    {
        if (sale.AppliedRate <= 0m)
        {
            return;
        }

        foreach (var item in sale.Items)
        {
            item.UnitCostLocal = item.UnitCostUSD.HasValue
                ? Math.Round(item.UnitCostUSD.Value * sale.AppliedRate, 4, MidpointRounding.AwayFromZero)
                : null;
        }
    }

    /// <summary>
    /// Paso 14 (S7): resolves the immutable fee snapshot for a payment about to be persisted.
    /// A missing payment-method row is a legacy empty catalog (the flow already tolerates it and
    /// no rule can reference the method): the snapshot stays <see cref="PaymentMethodFeeSnapshot.None"/>.
    /// When the row exists the resolver enforces cash and configuration rules.
    /// </summary>
    private async Task<PaymentMethodFeeSnapshot> ResolvePaymentMethodFeeAsync(
        PaymentMethod? knownPaymentMethod,
        int paymentMethodId,
        DateTime paymentDateUtc,
        decimal amountUsd,
        decimal amountLocal,
        decimal rate,
        string localCurrencyCode,
        CancellationToken cancellationToken)
    {
        if (knownPaymentMethod is null)
        {
            return PaymentMethodFeeSnapshot.None;
        }

        return await PaymentMethodFeeResolver.ResolveAsync(
            _context,
            paymentMethodId,
            paymentDateUtc,
            amountUsd,
            amountLocal,
            rate,
            localCurrencyCode,
            cancellationToken);
    }

    /// <summary>
    /// Paso 14 (S7): local currency of the frozen monetary regime, used by the fee resolver.
    /// </summary>
    private static string ResolveLocalCurrencyCode(MonetaryProfileSnapshot profile)
        => PaymentMethodFeeResolver.ResolveLocalCurrencyCode(
            profile.MonetaryMode,
            profile.PrimaryCurrencyCode,
            profile.SecondaryCurrencyCode);

    private async Task<MonetaryProfileSnapshot> ResolveMonetaryProfileSnapshotAsync(
        CancellationToken cancellationToken,
        bool failClosed = true)
    {
        if (_monetaryProfileService is null)
        {
            return MonetaryProfileSnapshot.Default;
        }

        try
        {
            var profile = await _monetaryProfileService.GetAsync(cancellationToken);

            var primary = string.IsNullOrWhiteSpace(profile.PrimaryCurrencyCode)
                ? "USD"
                : profile.PrimaryCurrencyCode;

            // Single mode persists NULL: the secondary currency does not exist in that regime.
            var secondary = profile.Mode == MonetaryMode.Dual
                ? profile.SecondaryCurrencyCode ?? "VES"
                : null;

            return new MonetaryProfileSnapshot(primary, secondary, profile.Mode.ToString());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The snapshot describes the regime; it must never fail the sale or change amounts.
            // Financial mutations that route physical cash can opt into fail-closed instead, so a
            // non-VES profile is never silently treated as Dual USD/VES.
            if (failClosed)
            {
                throw new InvalidOperationException(
                    "No se pudo leer el perfil monetario para enrutar el efectivo. Verifique la configuración monetaria.",
                    ex);
            }

            _logger?.LogWarning(ex, "[SalesService] No se pudo leer el perfil monetario; se usa el snapshot por defecto USD/VES/Dual.");
            return MonetaryProfileSnapshot.Default;
        }
    }

    /// <summary>
    /// Audit #1: tender classification rows for preview segregation, loaded in a single
    /// query by payment method ids (IsCash, RequiresReference, Currency).
    /// </summary>
    public async Task<IReadOnlyList<PaymentMethodTenderInfo>> GetPaymentMethodTenderInfosAsync(
        IReadOnlyCollection<int> paymentMethodIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paymentMethodIds);
        if (paymentMethodIds.Count == 0)
        {
            return Array.Empty<PaymentMethodTenderInfo>();
        }

        var methods = await _context.PaymentMethods
            .AsNoTracking()
            .Where(paymentMethod => paymentMethodIds.Contains(paymentMethod.Id))
            .ToListAsync(cancellationToken);

        return methods
            .Select(paymentMethod => new PaymentMethodTenderInfo(
                paymentMethod.Id,
                paymentMethod.IsCash,
                paymentMethod.RequiresReference,
                PaymentMethodCurrencyResolver.ResolveStoredOrName(paymentMethod.Currency, paymentMethod.Name)))
            .ToList();
    }

    /// <summary>
    /// Audit Round 2 (#1): catalog-presence probe for checkout preview. True when the
    /// payment-method table has any row, regardless of the referenced ids.
    /// </summary>
    public async Task<bool> HasAnyPaymentMethodAsync(CancellationToken cancellationToken = default)
    {
        return await _context.PaymentMethods
            .AsNoTracking()
            .AnyAsync(cancellationToken);
    }

    public async Task<int> CompleteSaleAsync(
        int saleId, 
        decimal exchangeRate, 
        IEnumerable<PaymentInfo> payments, 
        int? cashierId = null, 
        bool isPendingPickup = false, 
        string? idempotencyKey = null,
        byte[]? idempotencyPayloadHash = null,
        System.Threading.CancellationToken cancellationToken = default,
        int? actingUserId = null,
        IReadOnlyList<CheckoutChangeLegRequest>? changeLegs = null)
    {
        await _shiftOperationalLockGuard.EnsureSalesOperationsAllowedAsync(cancellationToken);

        // 8.187-T2 (F2a): el cierre regular delega en el núcleo compartido SIN financiamiento.
        // Comportamiento observable intacto (mismo camino, mismos gates y mismos mensajes).
        return await CompleteSaleCoreAsync(
            saleId,
            exchangeRate,
            payments,
            cashierId,
            isPendingPickup,
            idempotencyKey,
            idempotencyPayloadHash,
            cancellationToken,
            actingUserId,
            allowFinancedRemainder: false,
            idempotentRequestPath: null,
            creditOverLimitAuthorized: false,
            changeLegs: changeLegs);
    }

    /// <summary>
    /// 8.187-T2 (F2a, S2/S6): núcleo transaccional compartido del cierre de venta. Con
    /// <paramref name="allowFinancedRemainder"/> en false es el cierre regular histórico; con
    /// true (checkout a crédito) el remanente efectivo en Bs.S por encima del polvo decimal se
    /// financia como Cuenta por Cobrar cuando el cliente es elegible. Lo cobrado genera pagos y
    /// movimientos de caja exactamente igual que en la ruta regular; lo financiado no toca caja.
    /// </summary>
    private async Task<int> CompleteSaleCoreAsync(
        int saleId, 
        decimal exchangeRate, 
        IEnumerable<PaymentInfo> payments, 
        int? cashierId, 
        bool isPendingPickup, 
        string? idempotencyKey,
        byte[]? idempotencyPayloadHash,
        System.Threading.CancellationToken cancellationToken,
        int? actingUserId,
        bool allowFinancedRemainder,
        string? idempotentRequestPath,
        // T3b1 (S4): exclusivo del cierre a crédito; false preserva byte a byte la ruta regular y
        // la primera pasada del cierre a crédito (que debe señalar el sobregiro sin omitirlo).
        bool creditOverLimitAuthorized = false,
        // Lote 11 (S1): consumo del token CreditOverLimit dentro de la transaccion del cierre.
        Func<CreditOverLimitAuthorizationInput, CancellationToken, Task<ConsumeAuthorizationResult>>? consumeCreditAuthorization = null,
        // Multi-leg Change (S2): explicit change distribution; credit-sale path passes null.
        IReadOnlyList<CheckoutChangeLegRequest>? changeLegs = null)
    {
        // Unified closure control center: every new payment leg or change leg whose catalog
        // payment method is physical cash is blocked while the cash lock is active (all roles).
        var cashPaymentMethodIds = new List<int?>();
        if (payments is not null)
        {
            foreach (var payment in payments)
            {
                if (payment is not null
                    && (payment.Amount > 0m || payment.AmountLocal > 0m)
                    && string.IsNullOrWhiteSpace(payment.CustomerCreditCurrency)
                    && payment.PaymentMethodId > 0)
                {
                    cashPaymentMethodIds.Add(payment.PaymentMethodId);
                }
            }
        }

        if (changeLegs is not null)
        {
            foreach (var changeLeg in changeLegs)
            {
                if (changeLeg is not null
                    && (changeLeg.Amount > 0m || changeLeg.AmountBsS is > 0m || changeLeg.AmountUSD is > 0m)
                    && changeLeg.PaymentMethodId > 0)
                {
                    cashPaymentMethodIds.Add(changeLeg.PaymentMethodId);
                }
            }
        }

        await _shiftOperationalLockGuard.EnsureCashOperationsAllowedForPaymentMethodsAsync(
            cashPaymentMethodIds,
            cancellationToken);

        var correlationId = Guid.NewGuid().ToString("N");
        _logger?.LogInformation("[TX_START] CorrelationId={CorrelationId}, SaleId={SaleId}, IsolationLevel=ReadCommitted", correlationId, saleId);

        int checkoutRetryAttempt = 0;
        var strategy = _context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (checkoutRetryAttempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }
            var sale = await GetSaleEntityAsync(saleId, asNoTracking: true);

            // Idempotency check: if sale is already completed, return existing InvoiceNumber immediately
            if (sale.Status == SaleStatus.Completed && sale.InvoiceNumber.HasValue)
            {
                _logger?.LogInformation("[SalesService] Idempotency: Venta #{SaleId} ya se encontraba completada con Factura N° {InvoiceNumber}. Retornando consecutivo.", saleId, sale.InvoiceNumber.Value);
                return sale.InvoiceNumber.Value;
            }

            EnsureHoldClaimAccess(sale, actingUserId);

            // 8.211-T3a (S6): se resuelve UNA vez por intento, fuera de la transacción SQL.
            var monetaryProfile = await ResolveMonetaryProfileSnapshotAsync(cancellationToken);
            // 8.211-T3c3b2 (S4/S5): el cierre regular (y el de crédito) habilita Single 2dp.
            EnsureSupportedCheckoutMonetaryProfile(monetaryProfile, allowSingle: true);

            // 8.187-T2 (F2a, S2): la modalidad a crédito exige vincular un cliente registrado
            // ANTES de evaluar solvencia y constituir la obligación: sin cliente no hay CxC.
            if (allowFinancedRemainder && !sale.CustomerId.HasValue)
            {
                throw new ArgumentException("Para registrar una venta a crédito se requiere seleccionar o crear un cliente registrado (Nombre, Cédula y Teléfono).");
            }

            if (exchangeRate <= 0)
            {
                throw new InvalidOperationException("Rechazo Defensivo: Tasa de cambio AppliedRate inválida o no inicializada (<= 0).");
            }

            // 8.5-A5/8.6-B3 / PERF-05: Anclaje de tasa BCV del día vs. tasa recibida del cliente.
            // Se resuelve ANTES de abrir la transacción SQL y los locks para minimizar la contención transaccional.
            exchangeRate = await ResolveAnchoredRateAsync(
                exchangeRate,
                contextLabel: "CompleteSale",
                referenceId: saleId);

            // 8.211-T3c3d (S4/S5): persisted snapshot (4dp manual / 2dp BCV); the totals are
            // recalculated with the calculation rate below, never with this snapshot.
            decimal roundedAppliedRate = RoundSnapshotRate(exchangeRate, monetaryProfile);

            IReadOnlyList<PaymentInfo> paymentList = payments switch
            {
                IReadOnlyList<PaymentInfo> list => list,
                null => Array.Empty<PaymentInfo>(),
                _ => payments.ToList()
            };

            var prevalidation = await ValidateAndLoadCheckoutPaymentMethodsAsync(
                sale,
                paymentList,
                monetaryProfile,
                exchangeRate,
                cancellationToken);
            var paymentMethodsDict = prevalidation.PaymentMethods;
            bool hasCustomerCreditPayment = prevalidation.HasCustomerCreditPayment;

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            if (transaction != null && _inventoryService != null)
            {
                var rawDbTx = transaction.GetDbTransaction();
                await _inventoryService.EnrollInTransactionAsync(rawDbTx, cancellationToken);
            }

            bool committed = false;
            int? completedInvoiceNumber = null;

            try
            {
                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", new object[] { 2, saleId }, cancellationToken);
                }

                // Recarga obligatoria bajo el advisory lock de venta: una lectura previa puede haber
                // quedado obsoleta por un abono o cierre concurrente (un Insert en SalePayments no cambia Sale.xmin).
                if (_context.Database.IsRelational())
                {
                    _context.ChangeTracker.Clear();
                    sale = await GetSaleEntityAsync(saleId);
                }

                sale.Payments ??= new List<SalePayment>();
                if (sale.Payments.Count > 0)
                {
                    var missingExistingMethodIds = sale.Payments
                        .Where(p => p.PaymentMethodId.HasValue && !paymentMethodsDict.ContainsKey(p.PaymentMethodId.Value))
                        .Select(p => p.PaymentMethodId!.Value)
                        .Distinct()
                        .ToList();
                    if (missingExistingMethodIds.Count > 0)
                    {
                        var extraMethods = await _context.PaymentMethods
                            .AsNoTracking()
                            .Where(pm => missingExistingMethodIds.Contains(pm.Id))
                            .ToDictionaryAsync(pm => pm.Id, cancellationToken);
                        foreach (var kv in extraMethods)
                        {
                            paymentMethodsDict[kv.Key] = kv.Value;
                        }
                    }
                }

                if (sale.Status == SaleStatus.Completed && sale.InvoiceNumber.HasValue)
                {
                    if (transaction != null)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        await DetachInventorySafelyAsync();
                    }

                    _logger?.LogInformation("[SalesService] Idempotency (post-lock): Venta #{SaleId} ya se encontraba completada con Factura N° {InvoiceNumber}. Retornando consecutivo.", saleId, sale.InvoiceNumber.Value);
                    return sale.InvoiceNumber.Value;
                }

                if (_inventoryService != null && sale.Items != null && sale.Items.Count > 0)
                {
                    var distinctProductIds = sale.Items
                        .Select(i => i.ProductId)
                        .Distinct()
                        .ToList();
                    var products = await _inventoryService.GetSaleProductsByIdsAsync(distinctProductIds, cancellationToken);
                    if (products != null)
                    {
                        foreach (var product in products)
                        {
                            EnsureProductAvailableForSale(product);
                        }
                    }
                }

                EnsureHoldClaimAccess(sale, actingUserId);

                if (allowFinancedRemainder && !sale.CustomerId.HasValue)
                {
                    throw new ArgumentException("Para registrar una venta a crédito se requiere seleccionar o crear un cliente registrado (Nombre, Cédula y Teléfono).");
                }

                if (hasCustomerCreditPayment && !sale.CustomerId.HasValue)
                {
                    throw new ArgumentException("Para pagar con Saldo a Favor debe seleccionar un cliente registrado.");
                }

                // 8.187-T2 (F2a, S2/S4): sección crítica POR CLIENTE del cierre a crédito. El lock
                // por venta no impide que dos ventas concurrentes del mismo cliente crucen el cupo;
                // este advisory lock transaccional serializa la evaluación de solvencia y el alta de
                // la obligación (misma técnica del lock por venta; clase 3 = cartera CxC).
                if ((allowFinancedRemainder || hasCustomerCreditPayment) && sale.CustomerId.HasValue && _context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", new object[] { 3, sale.CustomerId.Value }, cancellationToken);
                }

                if (sale.Status != SaleStatus.Pending && sale.Status != SaleStatus.OnHold) 
                    throw new InvalidOperationException("La venta no se encuentra en estado Pendiente o En Espera.");

                if (isPendingPickup)
                {
                    if (!sale.CustomerId.HasValue)
                    {
                        throw new ArgumentException("Para registrar un apartado pagado (mercancía en custodia), se requiere seleccionar o crear un cliente real (Nombre, Cédula y Teléfono).");
                    }

                    var cust = await _context.Customers.FindAsync(new object[] { sale.CustomerId.Value }, cancellationToken);
                    if (cust == null || cust.IsDefault || cust.CedulaOrRif == "V-00000000" || cust.Name.StartsWith("Consumidor Final", StringComparison.OrdinalIgnoreCase) || cust.Name.StartsWith("Cliente General", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ArgumentException("Para registrar un apartado pagado (mercancía en custodia), se requiere seleccionar o crear un cliente real (Nombre, Cédula y Teléfono).");
                    }
                }

                if (cashierId.HasValue)
                {
                    sale.CashierId = cashierId.Value;
                }

                sale.AppliedRate = roundedAppliedRate;

                // 8.211-T3a (S6): snapshot aditivo del perfil vigente, sin tocar totales ni tasa.
                sale.PrimaryCurrencyCode = monetaryProfile.PrimaryCurrencyCode;
                sale.SecondaryCurrencyCode = monetaryProfile.SecondaryCurrencyCode;
                sale.MonetaryMode = monetaryProfile.MonetaryMode;

                await RecalculateTotalAsync(sale, cancellationToken: cancellationToken, calculationRate: exchangeRate);

            var tolerances = await ResolveCheckoutTolerancesAsync(cancellationToken);
            var paymentTotals = ComputeCheckoutPaymentTotals(
                sale,
                paymentList,
                paymentMethodsDict,
                exchangeRate,
                tolerances);

            int existingPaymentCount = OrderPaymentLimitHelper.CountActiveSalePayments(sale.Payments);
            int incomingPaymentCount = paymentList.Count(p => p.Amount > 0m || p.AmountLocal > 0m);
            OrderPaymentLimitHelper.EnsureCanAddPayments(
                existingPaymentCount,
                incomingPaymentCount,
                isFullLiquidation: paymentTotals.IsFullyPaid,
                lastSlotMessage: Core.Constants.PaymentLimits.LastPaymentMustSettleHoldMessage);

            decimal totalPaidUsd = paymentTotals.TotalPaidUsd;
            decimal totalPaidBsSDomain = paymentTotals.TotalPaidBsSDomain;
            decimal remainingBalanceBsS = paymentTotals.RemainingBalanceBsS;
            bool isFullyPaid = paymentTotals.IsFullyPaid;
            decimal cashPaidBsS = paymentTotals.CashPaidBsS;

            if (isPendingPickup)
            {
                if (!isFullyPaid)
                {
                    throw new ArgumentException("Para registrar un apartado en custodia (Mercancía Pendiente por Retirar), la venta debe estar pagada al 100% (saldo restante $0.00).");
                }

                bool isDefaultCust = sale.CustomerId == null || sale.Customer == null || sale.Customer.IsDefault || (sale.CustomerName != null && sale.CustomerName.ToLower().Contains("consumidor final"));
                if (isDefaultCust)
                {
                    throw new ArgumentException("Para registrar un apartado en custodia (Mercancía Pendiente por Retirar), se requiere seleccionar o crear un cliente real (Nombre, Cédula y Teléfono).");
                }
            }

            var activeSession = await _cashDrawerService.GetOrCreateActiveSessionAsync(exchangeRate, cancellationToken);

            // 22A-S2: toda escritura de pago (efectivo o electrónico) se serializa con el cierre.
            // El lock se toma antes del foreach que asigna SalePayment.CreatedAt; el re-check bajo
            // el lock aborta si la sesión se cerró mientras esperábamos. La lógica de gaveta
            // (movimientos cash/vuelto) permanece separada.
            bool hasNewPaymentWrite = paymentList.Any(payment => payment.Amount > 0m || payment.AmountLocal > 0m);

            // 8.202-H1 (S2): solo se necesita serializar por el vuelto físico además de los pagos.
            bool requiresCashDrawerWrite = remainingBalanceBsS < -CheckoutCalculationService.MinorRoundingToleranceBsS;
            if (!requiresCashDrawerWrite && paymentList.Count > 0)
            {
                foreach (var payment in paymentList)
                {
                    if ((payment.Amount > 0m || payment.AmountLocal > 0m)
                        && string.IsNullOrWhiteSpace(payment.CustomerCreditCurrency)
                        && paymentMethodsDict.TryGetValue(payment.PaymentMethodId, out var cashMethod)
                        && cashMethod.IsCash)
                    {
                        requiresCashDrawerWrite = true;
                        break;
                    }
                }
            }

            if (hasNewPaymentWrite || requiresCashDrawerWrite)
            {
                await _cashDrawerService.LockOpenSessionForWriteAsync(activeSession.Id, cancellationToken);
                // Revalidate under the session lock so a concurrent shift lock cannot slip past
                // the pre-transaction guards.
                await _shiftOperationalLockGuard.EnsureSalesOperationsAllowedAsync(cancellationToken);
                await _shiftOperationalLockGuard.EnsureCashOperationsAllowedForPaymentMethodsAsync(
                    cashPaymentMethodIds,
                    cancellationToken);
            }

            var addedCashIncomeTransactions = await PersistCheckoutPaymentsAsync(
                sale,
                paymentList,
                paymentMethodsDict,
                monetaryProfile,
                exchangeRate,
                activeSession.Id,
                actingUserId,
                cancellationToken);

            decimal changeGivenBsS = await RecordCheckoutCashChangeAsync(
                sale,
                monetaryProfile,
                paymentMethodsDict,
                changeLegs,
                exchangeRate,
                remainingBalanceBsS,
                tolerances,
                cashPaidBsS,
                paymentTotals.HasPhysicalBsSCash,
                paymentTotals.NonCashPaidBsS > 0m,
                activeSession.Id,
                cancellationToken);

            // 8.187-T2 (F2a, S2/S6): remanente financiado del cierre a crédito derivado del TotalBsS
            // EFECTIVO (política cash incluida) contra lo efectivamente cobrado en el dominio Bs.S.
            // Con allowFinancedRemainder=false el bloque es inerte y la ruta regular queda intacta.
            // Solo se financia si la venta no está cubierta según el validador compartido.
            decimal financedBsS = 0m;
            decimal financedUsd = 0m;
            bool hasFinancedRemainder = false;
            if (allowFinancedRemainder && !isFullyPaid)
            {
                financedBsS = PricingCalculator.RoundToDigital(sale.TotalBsS - totalPaidBsSDomain);
                // 8.211-T3c3d (S4/S5): the principal is derived from the calculation rate (8dp
                // manual), never from the 4dp AppliedRate snapshot; the snapshot stays historical.
                financedUsd = financedBsS > 0m
                    ? Math.Round(financedBsS / exchangeRate, 4, MidpointRounding.AwayFromZero)
                    : 0m;
                // Polvo decimal (S7): ≤ 0.005 USD delega al cierre regular (sin Cuenta por Cobrar).
                hasFinancedRemainder = financedUsd > 0.005m;
            }

            // 1. Defensive Aggregated Total Validation:
            if (sale.Payments.Sum(p => p.Amount) <= 0m && sale.Payments.Sum(p => p.AmountBsS) <= 0m && !sale.IsZeroAmountOrder && !hasFinancedRemainder)
            {
                throw new InvalidOperationException("Rechazo Defensivo: El total acumulado de los métodos de pago es <= 0. Se aborta el guardado local.");
            }

            if (sale.AppliedRate <= 0)
            {
                throw new InvalidOperationException("Rechazo Defensivo: Tasa de cambio AppliedRate inválida o no inicializada (<= 0).");
            }

            // 2. Pre-Persistence Sanitation compatible with EF Core Change Tracker:
            var paymentsToRemove = sale.Payments.Where(p => p.Amount == 0m && p.AmountBsS == 0m).ToList();
            foreach (var payment in paymentsToRemove)
            {
                sale.Payments.Remove(payment);
            }

            if (!isFullyPaid && !hasFinancedRemainder)
            {
                throw new ArgumentException("El monto ingresado no cubre la totalidad de la venta. El flujo de cobro requiere liquidación al 100%. Para abonos parciales o guardar pedidos en espera, utilice la opción 'Guardar en Espera'.");
            }

            // Es liquidación total: el helper compartido (Wave2 S2) congela totales, redondeo,
            // stock y outbox más abajo; el remanente financiado se crea dentro, antes del stock.

            await FinalizeCompletedSaleAsync(
                sale,
                monetaryProfile,
                exchangeRate,
                calculationRate: exchangeRate,
                totalPaidUsd,
                totalPaidBsSDomain,
                stockUserId: cashierId?.ToString(),
                addedCashIncomeTransactions,
                changeMarker: $"__CHANGE_SALE_{sale.Id}__",
                changeGivenBsS: changeGivenBsS,
                deliveryStatus: isPendingPickup ? SaleDeliveryStatus.PendingPickup : SaleDeliveryStatus.Delivered,
                beforeStockDeduction: hasFinancedRemainder
                    ? () => CreateCreditReceivableAsync(sale, financedBsS, financedUsd, creditOverLimitAuthorized, consumeCreditAuthorization, cancellationToken)
                    : null,
                idempotencyKey: idempotencyKey,
                cancellationToken: cancellationToken,
                financedBsS: hasFinancedRemainder ? financedBsS : 0m);

            // Persistencia de IdempotentRequest dentro de la transacción compartida si se proveyó clave y hash
            if (!string.IsNullOrWhiteSpace(idempotencyKey) && idempotencyPayloadHash != null)
            {
                _context.IdempotentRequests.Add(new IdempotentRequest
                {
                    Key = idempotencyKey,
                    // El cierre regular conserva su ruta histórica; el checkout a crédito (T3/F2b)
                    // puede pasar una ruta propia para que el replay idempotente no colisione.
                    RequestPath = idempotentRequestPath ?? $"/api/sales/{saleId}/complete",
                    PayloadHash = idempotencyPayloadHash,
                    StatusCode = 200,
                    ResponseBody = JsonSerializer.Serialize(sale.InvoiceNumber!.Value),
                    UserId = actingUserId,
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.Add(_idempotencyTtl)
                });
            }

            _logger?.LogInformation(
                "[EF CORE ENTITY DEBUG] Persistiendo Sale ID: {SaleId}. Entidades SalePayment reales: {@Payments}",
                sale.Id,
                sale.Payments.Select(p => new { p.PaymentMethodId, p.Amount, p.AmountBsS }));

            await _context.SaveChangesAsync(cancellationToken);
            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
                committed = true;
                await DetachInventorySafelyAsync();
            }
            else
            {
                committed = true;
            }

            completedInvoiceNumber = sale.InvoiceNumber!.Value;
        }
        catch (OperationCanceledException opEx)
        {
            if (!committed && transaction != null)
            {
                await transaction.RollbackAsync(System.Threading.CancellationToken.None);
                await DetachInventorySafelyAsync();
            }
            _logger?.LogWarning(opEx, "[TX_ROLLBACK] CorrelationId={CorrelationId}, SaleId={SaleId}, Reason=OperationCanceled", correlationId, saleId);
            throw;
        }
        catch (Exception ex)
        {
            if (!committed && transaction != null)
            {
                await transaction.RollbackAsync(System.Threading.CancellationToken.None);
                await DetachInventorySafelyAsync();
            }
            _logger?.LogError(ex, "[TX_ROLLBACK] CorrelationId={CorrelationId}, SaleId={SaleId}, Reason={Reason}", correlationId, saleId, ex.Message);
            throw;
        }

        // Post-commit notifications live outside the rollback try/catch: the sale is already
        // persisted, so a notification failure must never roll back or surface as a 500.
        await NotifyHoldOrdersChangedAsync();

        // 8.211-T4a (S10/F4a): el comprobante impreso usa los códigos snapshot de la venta y
        // el símbolo configurado del perfil. La lectura es best-effort: jamás falla una venta
        // ya confirmada por no poder leer settings.
        _logger?.LogInformation("[TX_COMMIT] CorrelationId={CorrelationId}, SaleId={SaleId}, InvoiceNumber={InvoiceNumber}", correlationId, saleId, completedInvoiceNumber!.Value);

        return completedInvoiceNumber.Value;
        });
    }

    private async Task PopulateItemsMetadataAsync(IEnumerable<Sale> sales)
    {
        if (_inventoryService == null || sales == null) return;

        var allItems = sales.Where(s => s.Items != null).SelectMany(s => s.Items).ToList();
        if (!allItems.Any()) return;

        var productIds = allItems.Select(i => i.ProductId).Distinct().ToList();
        var productsDict = new Dictionary<int, SaleProductInfoDto>();

        try
        {
            var fetched = await _inventoryService.GetSaleProductsByIdsAsync(productIds);
            if (fetched != null && fetched.Count > 0)
            {
                productsDict = fetched.ToDictionary(p => p.Id);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Error populating items metadata from inventory service.");
        }

        foreach (var item in allItems)
        {
            if (productsDict.TryGetValue(item.ProductId, out var prod) && prod != null)
            {
                item.IsFractional = prod.IsFractional;
                item.UnitOfMeasure = prod.UnitOfMeasure;
                item.RetailUnitPrice = prod.PriceRetailUSD > 0m ? prod.PriceRetailUSD : prod.PriceUSD;
                item.WholesaleUnitPrice = prod.PriceWholesaleUSD > 0m ? prod.PriceWholesaleUSD : item.RetailUnitPrice;
                item.MinWholesaleQuantity = prod.MinWholesaleQuantity > 0m ? prod.MinWholesaleQuantity : 6m;
                item.HasWholesaleCatalog = prod.HasWholesale;
            }
        }
    }

    private async Task PopulateItemsMetadataAsync(Sale sale)
    {
        if (sale != null)
        {
            await PopulateItemsMetadataAsync(new[] { sale });
        }
    }
}


