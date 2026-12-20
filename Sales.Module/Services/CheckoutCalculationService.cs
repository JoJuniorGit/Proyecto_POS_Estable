using Core.Common;
using Core.DTOs;
using Core.Helpers;
using Core.Interfaces;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

/// <summary>
/// 8.159-T1 (CLEAN-04, REQ-CHC-01): servicio de dominio con la matemática espejo del
/// checkout-preview. Comportamiento observable idéntico al endpoint histórico: venta
/// inexistente → KeyNotFoundException (404 por middleware); tasa final ≤ 0 →
/// ArgumentException con mensaje exacto (400 por middleware de dominio).
/// La cobertura usa el validador compartido method-aware (CheckoutPaymentTotals): sin efectivo
/// físico Bs.S se exige cobertura exacta; con efectivo físico Bs.S se perdona como máximo
/// CashBsSSettlementToleranceBsS (monto fijo en Bs.S, nunca USD × tasa).
/// </summary>
public class CheckoutCalculationService : ICheckoutCalculationService
{
    public const decimal DefaultCashBsSSettlementToleranceBsS = 1.00m;
    public const decimal MaxCashBsSSettlementToleranceBsS = 50.00m;
    public const decimal MaxCheckoutToleranceBsS = 50.00m;
    public const decimal MinorRoundingToleranceBsS = CheckoutPaymentTotals.MinorRoundingToleranceBsS;
    public const decimal MinorRoundingToleranceUsd = CheckoutPaymentTotals.MinorRoundingToleranceUsd;

    public static decimal ResolveToleranceBsS(string? raw, decimal defaultValue = DefaultCashBsSSettlementToleranceBsS)
    {
        if (string.IsNullOrWhiteSpace(raw)
            || !decimal.TryParse(raw.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed)
            || parsed < 0m
            || parsed > MaxCheckoutToleranceBsS)
        {
            return defaultValue;
        }

        return PricingCalculator.RoundToDigital(parsed);
    }

    public static decimal ResolveCashBsSSettlementToleranceBsS(string? raw)
        => ResolveToleranceBsS(raw, DefaultCashBsSSettlementToleranceBsS);

    public static async Task<CheckoutToleranceSettingsDto> ResolveCheckoutTolerancesAsync(
        ISystemSettingsService? settingsService,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (settingsService == null)
        {
            return new CheckoutToleranceSettingsDto();
        }

        static async Task<string?> ReadSettingAsync(ISystemSettingsService svc, string key)
        {
            var task = svc.GetSettingAsync(key);
            return task is null ? null : await task;
        }

        var underRaw = await ReadSettingAsync(settingsService, Core.Constants.SettingKeys.Checkout.SaleUnderpaymentToleranceBsS);
        if (string.IsNullOrWhiteSpace(underRaw))
        {
            underRaw = await ReadSettingAsync(settingsService, Core.Constants.SettingKeys.Checkout.CashBsSSettlementToleranceBsS);
        }

        var overRaw = await ReadSettingAsync(settingsService, Core.Constants.SettingKeys.Checkout.SaleOverpaymentToleranceBsS);
        var changeShortRaw = await ReadSettingAsync(settingsService, Core.Constants.SettingKeys.Checkout.ChangeShortfallToleranceBsS);
        var changeOverRaw = await ReadSettingAsync(settingsService, Core.Constants.SettingKeys.Checkout.ChangeOverpaymentToleranceBsS);
        var electronicRaw = await ReadSettingAsync(settingsService, Core.Constants.SettingKeys.Checkout.ApplySaleTolerancesToElectronicMethods);

        return new CheckoutToleranceSettingsDto
        {
            SaleUnderpaymentToleranceBsS = ResolveToleranceBsS(underRaw),
            SaleOverpaymentToleranceBsS = ResolveToleranceBsS(overRaw),
            ChangeShortfallToleranceBsS = ResolveToleranceBsS(changeShortRaw),
            ChangeOverpaymentToleranceBsS = ResolveToleranceBsS(changeOverRaw),
            ApplySaleTolerancesToElectronicMethods = bool.TryParse(electronicRaw, out bool parsedElectronic) && parsedElectronic
        };
    }

    public static decimal ComputeRoundingAdjustment(decimal totalPaidBsS, decimal saleTotalBsS, decimal changeGivenBsS)
        => PricingCalculator.RoundToDigital(totalPaidBsS - saleTotalBsS - changeGivenBsS);

    internal static (decimal ChangeUsd, decimal ChangeBsS) ComputeValidatedCashChange(
        decimal excessBsS,
        decimal cashPaidBsS,
        decimal exchangeRate,
        decimal saleOverpaymentToleranceBsS,
        bool hasPhysicalBsSCashTender,
        bool hasNonCashTender = false,
        bool applySaleTolerancesToElectronicMethods = false)
    {
        decimal roundedExcessBsS = PricingCalculator.RoundToDigital(excessBsS);
        if (roundedExcessBsS <= 0m)
        {
            return (0m, 0m);
        }

        bool toleranceApplies = hasPhysicalBsSCashTender
            || (applySaleTolerancesToElectronicMethods && hasNonCashTender);
        decimal retentionLimit = toleranceApplies
            ? Math.Max(0m, saleOverpaymentToleranceBsS)
            : MinorRoundingToleranceBsS;
        if (roundedExcessBsS <= retentionLimit)
        {
            return (0m, 0m);
        }

        if (cashPaidBsS <= 0m || roundedExcessBsS > cashPaidBsS + MinorRoundingToleranceBsS)
        {
            throw new ArgumentException("El vuelto en efectivo solo puede provenir de efectivo físico entregado y no puede superar el efectivo recibido.");
        }

        decimal changeBsS = PricingCalculator.RoundToDigital(roundedExcessBsS > cashPaidBsS ? cashPaidBsS : roundedExcessBsS);
        decimal changeUsd = PricingCalculator.ToUSD(changeBsS, exchangeRate);
        return (changeUsd, changeBsS);
    }

    public static CheckoutSettlementResult EvaluateCheckoutSettlement(CheckoutSettlementRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var payments = CheckoutPaymentTotals.ResolveSettlementTenders(request);
        decimal underTolerance = request.SaleUnderpaymentToleranceBsS ?? request.CashBsSSettlementToleranceBsS;
        var totals = CheckoutPaymentTotals.Compute(
            payments,
            request.TotalBsS,
            request.TotalUsd,
            request.ExchangeRate,
            underTolerance,
            request.ForceLocalCurrencyDomain,
            request.SaleOverpaymentToleranceBsS,
            request.ApplySaleTolerancesToElectronicMethods);
        return new CheckoutSettlementResult
        {
            TotalPaidUsd = totals.TotalPaidUsd,
            TotalPaidBsS = totals.TotalPaidBsS,
            CashPaidBsS = totals.CashPaidBsS,
            NonCashPaidBsS = totals.NonCashPaidBsS,
            WalletPaidBsS = totals.WalletPaidBsS,
            PhysicalBsSCashPaidBsS = totals.PhysicalBsSCashPaidBsS,
            RemainingBalanceUsd = totals.RemainingBalanceUsd,
            RemainingBalanceBsS = totals.RemainingBalanceBsS,
            AllowedShortfallBsS = totals.AllowedShortfallBsS,
            IsFullyPaid = totals.IsFullyPaid,
            HasPhysicalBsSCash = totals.HasPhysicalBsSCash,
            UsedUsdSettlement = totals.UsedUsdSettlement
        };
    }

    CheckoutSettlementResult ICheckoutCalculationService.EvaluateSettlement(CheckoutSettlementRequest request)
        => EvaluateCheckoutSettlement(request);

    private readonly ISalesService _salesService;
    private readonly ISystemSettingsService? _settingsService;
    // 8.211-T3c3c1 (S5): the preview mirrors the active pricing currency so VES-only cash rules
    // are not applied to a Dual non-VES secondary or Single profile. Null keeps legacy USD/VES.
    private readonly IMonetaryProfileService? _monetaryProfileService;

    public CheckoutCalculationService(
        ISalesService salesService,
        ISystemSettingsService? settingsService = null,
        IMonetaryProfileService? monetaryProfileService = null)
    {
        ArgumentNullException.ThrowIfNull(salesService);
        _salesService = salesService;
        _settingsService = settingsService;
        _monetaryProfileService = monetaryProfileService;
    }

    public async Task<CheckoutPreviewResponse> CalculatePreviewAsync(int saleId, CheckoutPreviewRequest request, CancellationToken cancellationToken = default)
    {
        // Missing: GetSaleAsync lanza KeyNotFoundException("Sale {id} not found.") → 404 por
        // middleware de dominio (comportamiento real histórico, sin null-check del controller).
        var sale = await _salesService.GetSaleAsync(saleId, cancellationToken);

        // 8.152 (SEC-08): con tasa del cliente se aplica el MISMO anclaje del completar venta
        // (el ArgumentException del rechazo ±100% fluye al middleware global → 400).
        decimal rate = request.ExchangeRate > 0
            ? await _salesService.ResolveCheckoutRateAsync(saleId, request.ExchangeRate, cancellationToken)
            : sale.AppliedRate;
        if (rate <= 0)
        {
            throw new ArgumentException("Tasa de cambio inválida.");
        }

        decimal totalUsd = sale.TotalUSD;

        // 8.185-T3 (S5): total Bs.S EFECTIVO — derivación por línea idéntica a la del completar
        // venta (regla snapshot + toggle vigente). Sin líneas rige el total canónico del contrato.
        // 8.211-T3c3c1 (S5): las reglas cash-friendly solo aplican cuando la moneda de precio es VES.
        bool useVesCashRules = await ResolveUsesVesCashRulesAsync(sale, cancellationToken);
        decimal totalBsS = await ResolveEffectiveTotalBsSAsync(sale, rate, useVesCashRules, cancellationToken);

        // 22A-S1: los pagos persistidos son la fuente de verdad de lo PREVIO. Se valoran siempre
        // con proyección a la tasa de cierre, aunque el request los omita o lleguen sin tasa.
        var persistedPayments = sale.Payments ?? new List<SalePaymentDto>();
        var requestPayments = request.Payments != null
            ? request.Payments.ToList()
            : new List<SalePaymentDto>();

        // Audit #1/#4: load referenced payment-method rows in a single query (wallet tenders
        // are identified by a non-empty CustomerCreditCurrency and need no catalog row),
        // resolve every tender once, then run the shared totals + segregation helper that
        // completion also uses, so preview rejects with the exact same ArgumentException.
        var (tenderInfos, hasPaymentMethodCatalog) = await LoadPaymentMethodTenderInfosAsync(persistedPayments, requestPayments, cancellationToken);

        var resolvedPayments = new List<ResolvedCheckoutPayment>(persistedPayments.Count + requestPayments.Count);
        foreach (var existing in persistedPayments)
        {
            var (existingUsd, existingBsS) = ResolveProjectedPaymentValuation(
                existing.Amount,
                existing.AmountBsS,
                existing.ExchangeRate,
                rate);
            bool isWalletExisting = IsPersistedWallet(existing);
            var existingKind = ClassifyPreviewTender(
                isWalletExisting,
                existing.PaymentMethodId,
                tenderInfos,
                hasPaymentMethodCatalog);
            string? existingCurrency = ResolveTenderCurrencyCode(
                isWalletExisting,
                existing.CustomerCreditCurrency,
                existing.PaymentMethodId,
                tenderInfos,
                existing.CurrencyCode,
                existing.Amount,
                existing.AmountBsS);
            bool existingIsUsd = string.Equals(existingCurrency, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal);
            resolvedPayments.Add(new ResolvedCheckoutPayment(
                existingUsd,
                existingBsS,
                existingKind,
                IsPhysicalBsSCashTender(existingKind, existingIsUsd, existingCurrency),
                existingIsUsd));
        }

        // Los clientes de producción prependen los pagos previos al request; se descartan
        // contra las filas persistidas para no contarlos dos veces. El resto son NUEVOS y
        // conservan su pierna local real.
        var matchedPersisted = new bool[persistedPayments.Count];
        foreach (var p in requestPayments)
        {
            if (MatchesPersistedPayment(persistedPayments, matchedPersisted, p))
            {
                continue;
            }

            decimal paymentLocal = p.AmountBsS > 0 ? p.AmountBsS : p.AmountLocal;
            var (pUsd, pBsS) = ResolvePreviewPaymentValuation(p.Amount, paymentLocal, p.ExchangeRate, rate);
            bool isWallet = !string.IsNullOrWhiteSpace(p.CustomerCreditCurrency);
            var paymentKind = ClassifyPreviewTender(isWallet, p.PaymentMethodId, tenderInfos, hasPaymentMethodCatalog);
            string? currency = ResolveTenderCurrencyCode(
                isWallet,
                p.CustomerCreditCurrency,
                p.PaymentMethodId,
                tenderInfos,
                p.CurrencyCode,
                p.Amount,
                paymentLocal);
            bool isUsdNative = string.Equals(currency, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal);
            resolvedPayments.Add(new ResolvedCheckoutPayment(
                pUsd,
                pBsS,
                paymentKind,
                IsPhysicalBsSCashTender(paymentKind, isUsdNative, currency),
                isUsdNative));
        }

        var tolerances = await ResolveCheckoutTolerancesAsync(_settingsService, cancellationToken);
        var paymentTotals = CheckoutPaymentTotals.Compute(
            resolvedPayments,
            totalBsS,
            totalUsd,
            rate,
            tolerances.SaleUnderpaymentToleranceBsS,
            forceLocalCurrencyDomain: false,
            saleOverpaymentToleranceBsS: tolerances.SaleOverpaymentToleranceBsS,
            applySaleTolerancesToElectronicMethods: tolerances.ApplySaleTolerancesToElectronicMethods);
        decimal totalPaidUsd = paymentTotals.TotalPaidUsd;
        decimal totalPaidBsS = paymentTotals.TotalPaidBsS;

        decimal remainingUsd = Math.Max(0m, paymentTotals.RemainingBalanceUsd);
        decimal remainingBsS = Math.Max(0m, paymentTotals.RemainingBalanceBsS);
        bool isFullyPaid = paymentTotals.IsFullyPaid;
        decimal paidBsSMinusTotalBsS = PricingCalculator.RoundToDigital(totalPaidBsS - totalBsS);

        // El vuelto se mide contra el total EFECTIVO Bs.S; el exceso solo se devuelve cuando
        // supera la tolerancia de sobrepago configurada.
        var (changeUsd, changeBsS) = ComputeValidatedCashChange(
            paidBsSMinusTotalBsS,
            paymentTotals.CashPaidBsS,
            rate,
            tolerances.SaleOverpaymentToleranceBsS,
            paymentTotals.HasPhysicalBsSCash,
            paymentTotals.NonCashPaidBsS > 0m,
            tolerances.ApplySaleTolerancesToElectronicMethods);

        // El vuelto entregado se descuenta; el residuo real (incluido el perdón físico hasta
        // -tolerancia o los centavos retenidos) se expone solo cuando la venta queda liquidada.
        decimal roundingAdjustment = isFullyPaid
            ? ComputeRoundingAdjustment(totalPaidBsS, totalBsS, changeBsS)
            : 0m;

        // 8.186-T3 (S2): el USD efectivo es el inverso del MISMO TotalBsS efectivo devuelto, con
        // la MISMA tasa del preview (garantía: EffectiveTotalUSD == round(TotalBsS / rate, 4));
        // el canónico queda como fallback y sigue rigiendo gates/contratos internos.
        // Multi-leg Change (S4): preview exposes the configured toggle so clients skip the
        // explicit Change modal only when the server would auto-deliver Bs.S change.
        bool autoBsSChangeEnabled = await ResolveAutoBsSChangeEnabledAsync();

        int persistedPaymentCount = OrderPaymentLimitHelper.CountActiveSalePaymentDtos(persistedPayments);
        int maxPayments = Core.Constants.PaymentLimits.MaxPaymentsPerOrder;

        return new CheckoutPreviewResponse
        {
            TotalUSD = totalUsd,
            TotalBsS = totalBsS,
            EffectiveTotalUSD = PricingCalculator.EffectiveUsdFromBsS(totalBsS, rate, totalUsd),
            AppliedRate = rate,
            TotalPaidUSD = totalPaidUsd,
            TotalPaidBsS = totalPaidBsS,
            RemainingBalanceUSD = remainingUsd,
            RemainingBalanceBsS = remainingBsS,
            RoundingAdjustment = roundingAdjustment,
            ChangeDueUSD = changeUsd,
            ChangeDueBsS = changeBsS,
            IsFullyPaid = isFullyPaid,
            AutoBsSChangeEnabled = autoBsSChangeEnabled,
            CashBsSSettlementToleranceBsS = tolerances.SaleUnderpaymentToleranceBsS,
            SaleUnderpaymentToleranceBsS = tolerances.SaleUnderpaymentToleranceBsS,
            SaleOverpaymentToleranceBsS = tolerances.SaleOverpaymentToleranceBsS,
            ChangeShortfallToleranceBsS = tolerances.ChangeShortfallToleranceBsS,
            ChangeOverpaymentToleranceBsS = tolerances.ChangeOverpaymentToleranceBsS,
            ApplySaleTolerancesToElectronicMethods = tolerances.ApplySaleTolerancesToElectronicMethods,
            CurrentPaymentCount = persistedPaymentCount,
            MaxPaymentsPerOrder = maxPayments,
            RemainingPaymentSlots = Math.Max(0, maxPayments - persistedPaymentCount)
        };
    }

    // Multi-leg Change (S4): missing/invalid setting defaults to true; null service keeps true.
    private async Task<bool> ResolveAutoBsSChangeEnabledAsync()
    {
        if (_settingsService == null)
        {
            return true;
        }

        var task = _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Checkout.AutoBsSChangeEnabled);
        var value = task is null ? null : await task;
        return SalesService.ResolveAutoBsSChangeEnabledFrom(value);
    }

    private static string? ResolveTenderCurrencyCode(
        bool isWallet,
        string? customerCreditCurrency,
        int paymentMethodId,
        IReadOnlyDictionary<int, PaymentMethodTenderInfo> tenderInfos,
        string? snapshotCurrency,
        decimal amountUsd,
        decimal amountLocal)
    {
        if (isWallet)
        {
            return CurrencyCodeNormalizer.NormalizeToIso(customerCreditCurrency)
                ?? CurrencyCodeNormalizer.NormalizeToIso(snapshotCurrency)
                ?? (string.Equals(customerCreditCurrency?.Trim(), "USD", StringComparison.OrdinalIgnoreCase) ? PaymentMethodCurrencyResolver.Usd : null);
        }

        // La pierna nativa capturada manda sobre la moneda del método (filas legadas pueden
        // registrar un monto local Bs.S contra un método históricamente marcado USD).
        if (amountUsd > 0m && amountLocal <= 0m)
        {
            return PaymentMethodCurrencyResolver.Usd;
        }

        if (amountLocal > 0m && amountUsd <= 0m)
        {
            return null;
        }

        if (tenderInfos.TryGetValue(paymentMethodId, out var info))
        {
            string? normalizedTender = PaymentMethodCurrencyResolver.Normalize(info.Currency);
            if (normalizedTender is not null)
            {
                return normalizedTender;
            }
        }

        string? normalizedSnapshot = PaymentMethodCurrencyResolver.Normalize(snapshotCurrency);
        if (normalizedSnapshot is not null)
        {
            return normalizedSnapshot;
        }

        return null;
    }

    private static bool IsPhysicalBsSCashTender(
        CheckoutPaymentTenderKind kind,
        bool isUsdNative,
        string? currencyCode)
    {
        if (kind != CheckoutPaymentTenderKind.Cash || isUsdNative)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(currencyCode))
        {
            // Legacy methods without a persisted currency default to the local Bs.S drawer.
            return true;
        }

        return CurrencyCodeNormalizer.IsLocal(currencyCode)
            || string.Equals(currencyCode, PaymentMethodCurrencyResolver.LocalCurrency, StringComparison.Ordinal);
    }

    /// <summary>
    /// 8.185-T3 (S5): total Bs.S efectivo del preview. Espeja RecalculateTotalAsync: por línea
    /// aplica la regla cash snapshot (override resuelto al agregar) con el toggle vigente y cae al
    /// techo canónico 8.104 para reglas no-cash, líneas custom o líneas previas a 8.185.
    /// </summary>
    private async Task<decimal> ResolveEffectiveTotalBsSAsync(
        SaleDto sale,
        decimal rate,
        bool useVesCashRules,
        CancellationToken cancellationToken)
    {
        var items = sale.Items;
        if (items == null || items.Count == 0)
        {
            return PricingCalculator.RoundToDigital(sale.TotalUSD * rate);
        }

        // El toggle se lee UNA vez y solo si la moneda de precio es VES y alguna línea no-custom
        // tiene política cash (misma condición del completar venta); sin reglas VES es irrelevante.
        bool neverRoundDown = true;
        if (useVesCashRules
            && items.Any(i => !i.IsCustomPrice && SalesService.IsCashFriendlyRule(i.RoundingRuleCashBs)))
        {
            neverRoundDown = await ResolveNeverRoundDownAsync();
        }

        decimal total = 0m;
        foreach (var item in items)
        {
            // Lote 10 (S6): espeja RecalculateTotalAsync; una línea con precio manual conserva el
            // monto local aprobado y un cambio posterior de tasa no altera el preview.
            decimal unitPriceBsS = item.IsCustomPrice && item.UnitPriceBsS > 0m
                ? PricingCalculator.RoundToDigital(item.UnitPriceBsS)
                : SalesService.ApplyCashRoundingPolicy(
                    item.UnitPrice,
                    item.IsCustomPrice,
                    item.RoundingRuleCashBs,
                    rate,
                    neverRoundDown,
                    useVesCashRules);

            total += PricingCalculator.RoundToDigital(item.Quantity * unitPriceBsS);
        }

        return PricingCalculator.RoundToDigital(total);
    }

    /// <summary>
    /// 8.211-T3c3c1 (S5): pricing currency for the preview. Single ⇒ no VES rules; Dual ⇒
    /// normalized secondary; a profile read failure falls back to the sale snapshot (null does
    /// not apply VES rules). Null profile service preserves the legacy USD/VES behavior.
    /// </summary>
    private async Task<bool> ResolveUsesVesCashRulesAsync(SaleDto sale, CancellationToken cancellationToken)
    {
        if (_monetaryProfileService is null)
        {
            // Legacy compositions: Single never applies VES rules; Dual USD/VES keeps them.
            return ResolveUsesVesCashRulesFromSnapshot(sale);
        }

        try
        {
            var profile = await _monetaryProfileService.GetAsync(cancellationToken);
            if (profile.Mode != MonetaryMode.Dual)
            {
                return false;
            }

            var secondary = CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode) ?? "VES";
            return string.Equals(secondary, "VES", StringComparison.Ordinal);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return ResolveUsesVesCashRulesFromSnapshot(sale);
        }
    }

    private static bool ResolveUsesVesCashRulesFromSnapshot(SaleDto sale)
    {
        if (string.Equals(sale.MonetaryMode, "Single", StringComparison.Ordinal))
        {
            return false;
        }

        var snapshot = CurrencyCodeNormalizer.NormalizeToIso(sale.SecondaryCurrencyCode);
        return string.Equals(snapshot, "VES", StringComparison.Ordinal);
    }

    /// <summary>Toggle vigente del nunca-hacia-abajo (default true), mismo contrato del completar venta.</summary>
    private async Task<bool> ResolveNeverRoundDownAsync()
    {
        if (_settingsService == null)
        {
            return true;
        }

        var value = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor);
        return SalesService.ResolveNeverRoundDownFrom(value);
    }

    // Audit #1: single catalog query for every referenced non-wallet payment method.
    // Audit Round 2 (#1): the returned HasCatalog flag distinguishes a genuinely empty
    // catalog from referenced ids that all missed the by-id query; only the former may
    // fall back to cash for an unknown tender.
    private async Task<(IReadOnlyDictionary<int, PaymentMethodTenderInfo> TenderInfos, bool HasCatalog)> LoadPaymentMethodTenderInfosAsync(
        IReadOnlyList<SalePaymentDto> persistedPayments,
        IReadOnlyList<SalePaymentDto> requestPayments,
        CancellationToken cancellationToken)
    {
        var paymentMethodIds = new HashSet<int>();
        foreach (var existing in persistedPayments)
        {
            if (!IsPersistedWallet(existing) && existing.PaymentMethodId != 0)
            {
                paymentMethodIds.Add(existing.PaymentMethodId);
            }
        }

        foreach (var p in requestPayments)
        {
            if (string.IsNullOrWhiteSpace(p.CustomerCreditCurrency) && p.PaymentMethodId != 0)
            {
                paymentMethodIds.Add(p.PaymentMethodId);
            }
        }

        IReadOnlyDictionary<int, PaymentMethodTenderInfo> byId = new Dictionary<int, PaymentMethodTenderInfo>();
        if (paymentMethodIds.Count > 0)
        {
            var tenderTask = _salesService.GetPaymentMethodTenderInfosAsync(paymentMethodIds, cancellationToken);
            var tenderInfos = tenderTask is null ? null : await tenderTask;
            if (tenderInfos is not null && tenderInfos.Count > 0)
            {
                var loaded = new Dictionary<int, PaymentMethodTenderInfo>(tenderInfos.Count);
                foreach (var tenderInfo in tenderInfos)
                {
                    loaded[tenderInfo.Id] = tenderInfo;
                }

                byId = loaded;
            }
        }

        // Probe catalog presence only when some non-wallet tender has no catalog row: that
        // is the sole case where it decides the cash-vs-non-cash fallback. All-known
        // tenders and wallet-only previews skip the extra query, and legacy compositions
        // (default false) keep the historical empty-catalog cash fallback.
        bool hasUnknownNonWalletTender =
            persistedPayments.Any(p => !IsPersistedWallet(p) && !byId.ContainsKey(p.PaymentMethodId))
            || requestPayments.Any(p => string.IsNullOrWhiteSpace(p.CustomerCreditCurrency) && !byId.ContainsKey(p.PaymentMethodId));

        bool hasCatalog = false;
        if (hasUnknownNonWalletTender)
        {
            var catalogTask = _salesService.HasAnyPaymentMethodAsync(cancellationToken);
            hasCatalog = catalogTask is not null && await catalogTask;
        }

        return (byId, hasCatalog);
    }

    // Persisted wallet-like tenders: customer-credit pocket debit or merchandise-return
    // credit (exchange sale); completion segregates both as wallet.
    private static bool IsPersistedWallet(SalePaymentDto payment)
        => payment.CustomerCreditMovementId.HasValue
           || payment.SalesReturnId.HasValue
           || !string.IsNullOrWhiteSpace(payment.CustomerCreditCurrency);

    private static CheckoutPaymentTenderKind ClassifyPreviewTender(
        bool isWallet,
        int paymentMethodId,
        IReadOnlyDictionary<int, PaymentMethodTenderInfo> tenderInfos,
        bool hasPaymentMethodCatalog)
    {
        if (isWallet)
        {
            return CheckoutPaymentTenderKind.Wallet;
        }

        if (tenderInfos.TryGetValue(paymentMethodId, out var tenderInfo))
        {
            return tenderInfo.IsCash ? CheckoutPaymentTenderKind.Cash : CheckoutPaymentTenderKind.NonCash;
        }

        // Cash fallback only for a genuinely empty catalog (legacy compositions without
        // payment-method rows). With any catalog row present, an unknown id mirrors the
        // completion persisted-payment else branch and counts as non-cash.
        return hasPaymentMethodCatalog ? CheckoutPaymentTenderKind.NonCash : CheckoutPaymentTenderKind.Cash;
    }

    private const decimal PersistedPaymentMatchToleranceUsd = 0.01m;
    private const decimal PersistedPaymentMatchToleranceLocal = 0.01m;

    /// <summary>
    /// 22A-S1: empareja un pago del request con una fila persistida para no contabilizarlo dos
    /// veces en el preview. Compara método y monto USD, y además la pierna local o la moneda de
    /// Saldo a Favor según el tipo de pago.
    /// </summary>
    private static bool MatchesPersistedPayment(
        IReadOnlyList<SalePaymentDto> persistedPayments,
        bool[] matchedPersisted,
        SalePaymentDto requestPayment)
    {
        for (int index = 0; index < persistedPayments.Count; index++)
        {
            if (matchedPersisted[index])
            {
                continue;
            }

            var persisted = persistedPayments[index];
            if (persisted.PaymentMethodId != requestPayment.PaymentMethodId)
            {
                continue;
            }

            if (Math.Abs(persisted.Amount - requestPayment.Amount) > PersistedPaymentMatchToleranceUsd)
            {
                continue;
            }

            bool persistedWallet = !string.IsNullOrWhiteSpace(persisted.CustomerCreditCurrency);
            bool requestWallet = !string.IsNullOrWhiteSpace(requestPayment.CustomerCreditCurrency);
            if (persistedWallet || requestWallet)
            {
                if (!persistedWallet
                    || !requestWallet
                    || !string.Equals(
                        persisted.CustomerCreditCurrency,
                        requestPayment.CustomerCreditCurrency,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            else
            {
                decimal persistedLocal = persisted.AmountBsS > 0m ? persisted.AmountBsS : persisted.AmountLocal;
                decimal requestLocal = requestPayment.AmountBsS > 0m ? requestPayment.AmountBsS : requestPayment.AmountLocal;
                if (Math.Abs(persistedLocal - requestLocal) > PersistedPaymentMatchToleranceLocal)
                {
                    continue;
                }
            }

            matchedPersisted[index] = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 22A-S1: valoración de un pago PREVIO/PERSISTIDO. Su ancla USD se proyecta a la tasa de
    /// cierre; si la pierna USD es cero se deriva del monto local a la tasa congelada del pago
    /// cuando se conoce y, en su defecto, a la tasa de cierre. La pierna local histórica nunca se
    /// suma encima de la proyectada. Los pagos NUEVOS no usan este helper: conservan sus montos
    /// resueltos actuales.
    /// </summary>
    internal static (decimal AmountUsd, decimal AmountBsS) ResolveProjectedPaymentValuation(
        decimal amountUsd,
        decimal amountLocal,
        decimal paymentExchangeRate,
        decimal closingRate)
    {
        if (closingRate <= 0m)
        {
            throw new ArgumentException("Tasa de cambio inválida.");
        }

        // Prefer the real local leg over the frozen rate when available: the 2-dp persisted
        // USD anchor loses up to half a cent (e.g. 757 Bs.S stored as 0.81 USD -> 761.40 Bs.S).
        decimal rawUsdAnchor;
        if (amountLocal > 0m && paymentExchangeRate > 0m)
        {
            rawUsdAnchor = amountLocal / paymentExchangeRate;
        }
        else if (amountUsd > 0m)
        {
            rawUsdAnchor = amountUsd;
        }
        else if (amountLocal > 0m)
        {
            rawUsdAnchor = amountLocal / closingRate;
        }
        else
        {
            return (0m, 0m);
        }

        // Unrounded conversion; callers aggregate and round once.
        return (rawUsdAnchor, rawUsdAnchor * closingRate);
    }

    /// <summary>
    /// 22A-S1: valoración del preview para pagos nuevos. Un pago con tasa congelada distinta de
    /// la de cierre se proyecta; el resto se normaliza con la misma regla de consistencia del
    /// completar venta (sin redondear cada pierna a 2-dp USD).
    /// </summary>
    internal static (decimal AmountUsd, decimal AmountBsS) ResolvePreviewPaymentValuation(
        decimal amountUsd,
        decimal amountLocal,
        decimal paymentExchangeRate,
        decimal closingRate)
    {
        if (closingRate <= 0m)
        {
            throw new ArgumentException("Tasa de cambio inválida.");
        }

        decimal localAmount = amountLocal > 0m ? amountLocal : 0m;
        bool frozenRateDiffers = paymentExchangeRate > 0m && paymentExchangeRate != closingRate;
        if (frozenRateDiffers)
        {
            return ResolveProjectedPaymentValuation(amountUsd, localAmount, paymentExchangeRate, closingRate);
        }

        if (amountUsd > 0m && localAmount > 0m)
        {
            return PaymentValidationHelper.ResolveConsistentPaymentAmounts(amountUsd, localAmount, closingRate);
        }

        if (amountUsd > 0m)
        {
            return (amountUsd, amountUsd * closingRate);
        }

        if (localAmount > 0m)
        {
            return (localAmount / closingRate, localAmount);
        }

        return (0m, 0m);
    }
}
