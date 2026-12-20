using Core.Common;
using Core.DTOs;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

public partial class SalesService
{
    private sealed record ResolvedChangeLeg(
        PaymentMethod Method,
        string CurrencyCode,
        decimal AmountUsd,
        decimal AmountBsS,
        string? Reference,
        bool IsCash);

    // Multi-leg Change (S4): missing/invalid stored values default to true.
    internal static bool ResolveAutoBsSChangeEnabledFrom(string? value) =>
        !bool.TryParse(value, out var enabled) || enabled;

    private async Task<bool> ResolveAutoBsSChangeEnabledAsync()
    {
        if (_settingsService == null)
        {
            return true;
        }

        var task = _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Checkout.AutoBsSChangeEnabled);
        var value = task is null ? null : await task;
        return ResolveAutoBsSChangeEnabledFrom(value);
    }

    private Task<CheckoutToleranceSettingsDto> ResolveCheckoutTolerancesAsync(CancellationToken cancellationToken = default)
        => CheckoutCalculationService.ResolveCheckoutTolerancesAsync(_settingsService, cancellationToken);

    // H-SAL-3: Registro de vuelto como egreso (Expense) y validación de límites de sobrepago
    // 8.6-C1: El vuelto pasa por CashDrawerService.RecordSaleChangeAsync, que aplica advisory lock
    // y verifica que la caja tenga saldo para cubrirlo (evita saldo negativo).
    // 8.185-T3 (decisión mantenedor): el vuelto es DUAL — el exceso se mide contra el total
    // EFECTIVO Bs.S (pagos USD acreditados a la tasa anclada), no contra el canónico. Pagar
    // exacto el efectivo publicado no devuelve el escalón de la política (queda en caja) y un
    // pago por encima devuelve SOLO el exceso contra el efectivo. Con ExactMath (efectivo ==
    // canónico) el resultado coincide con el contrato previo (tolerancia 0.05 USD escalada).
    // Multi-leg Change (S2/S5): explicit ChangeLegs are validated and persisted as one Expense
    // CashTransaction per leg; the automatic local-cash path stays available only when enabled
    // and every effective tender is in the local Bs.S currency.
    private async Task<decimal> RecordCheckoutCashChangeAsync(
        Sale sale,
        MonetaryProfileSnapshot monetaryProfile,
        Dictionary<int, PaymentMethod> paymentMethodsDict,
        IReadOnlyList<CheckoutChangeLegRequest>? changeLegs,
        decimal exchangeRate,
        decimal remainingBalanceBsS,
        CheckoutToleranceSettingsDto tolerances,
        decimal cashPaidBsS,
        bool hasPhysicalBsSCashTender,
        bool hasNonCashTender,
        int activeSessionId,
        CancellationToken cancellationToken)
    {
        var (changeUsd, changeBsS) = CheckoutCalculationService.ComputeValidatedCashChange(
            -remainingBalanceBsS,
            cashPaidBsS,
            exchangeRate,
            tolerances.SaleOverpaymentToleranceBsS,
            hasPhysicalBsSCashTender,
            hasNonCashTender,
            tolerances.ApplySaleTolerancesToElectronicMethods);

        bool hasExplicitLegs = changeLegs is { Count: > 0 };
        if (changeBsS <= 0m)
        {
            if (hasExplicitLegs)
            {
                throw new ArgumentException("No hay vuelto a entregar para esta venta; no envíe ChangeLegs.");
            }

            return 0m;
        }

        bool paymentsAreBsSOnly = ResolvePaymentsAreBsSOnly(sale, monetaryProfile, paymentMethodsDict);
        if (!hasExplicitLegs)
        {
            bool autoBsSChangeEnabled = await ResolveAutoBsSChangeEnabledAsync();
            if (!autoBsSChangeEnabled || !paymentsAreBsSOnly)
            {
                throw new ArgumentException("El vuelto requiere distribución explícita entre métodos de pago (ChangeLegs).");
            }

            await RecordAutomaticLocalCashChangeAsync(
                sale,
                monetaryProfile,
                paymentMethodsDict,
                changeUsd,
                changeBsS,
                exchangeRate,
                activeSessionId,
                cancellationToken);
            return changeBsS;
        }

        return await RecordExplicitChangeLegsAsync(
            sale,
            monetaryProfile,
            paymentMethodsDict,
            changeLegs!,
            paymentsAreBsSOnly,
            changeUsd,
            changeBsS,
            exchangeRate,
            tolerances.ChangeShortfallToleranceBsS,
            tolerances.ChangeOverpaymentToleranceBsS,
            activeSessionId,
            cancellationToken);
    }

    private static bool ResolvePaymentsAreBsSOnly(
        Sale sale,
        MonetaryProfileSnapshot monetaryProfile,
        IReadOnlyDictionary<int, PaymentMethod> paymentMethodsDict)
    {
        string localDrawerCurrency = ResolveLocalDrawerCurrency(monetaryProfile);
        string localIso = CurrencyCodeNormalizer.NormalizeToIso(localDrawerCurrency) ?? localDrawerCurrency;
        bool sawTender = false;

        foreach (var payment in sale.Payments)
        {
            if (payment.Amount <= 0m && payment.AmountBsS <= 0m)
            {
                continue;
            }

            sawTender = true;
            string? currency;
            if (payment.PaymentMethodId.HasValue
                && paymentMethodsDict.TryGetValue(payment.PaymentMethodId.Value, out var method))
            {
                currency = PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name);
            }
            else
            {
                // Wallet tenders (Saldo a Favor / return credit) carry their currency snapshot.
                currency = payment.CurrencyCode;
            }

            string? currencyIso = CurrencyCodeNormalizer.NormalizeToIso(currency);
            if (currencyIso is null
                || string.Equals(currencyIso, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal)
                || !string.Equals(currencyIso, localIso, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return sawTender;
    }

    private async Task RecordAutomaticLocalCashChangeAsync(
        Sale sale,
        MonetaryProfileSnapshot monetaryProfile,
        IReadOnlyDictionary<int, PaymentMethod> paymentMethodsDict,
        decimal changeUsd,
        decimal changeBsS,
        decimal exchangeRate,
        int activeSessionId,
        CancellationToken cancellationToken)
    {
        // El vuelto se entrega en la moneda local de la gaveta: Single usa la primaria y
        // Dual la secundaria normalizada (VES se presenta como Bs.S). Se atribuye al
        // efectivo de esa moneda, nunca al primer efectivo del pago original (puede ser USD).
        string localDrawerCurrency = ResolveLocalDrawerCurrency(monetaryProfile);

        int? cashMethodId = null;
        foreach (var paymentMethodId in sale.Payments
            .Where(p => p.PaymentMethodId.HasValue)
            .Select(p => p.PaymentMethodId!.Value)
            .Distinct())
        {
            if (paymentMethodsDict.TryGetValue(paymentMethodId, out var cashMethod)
                && cashMethod.IsCash
                && string.Equals(
                    PaymentMethodCurrencyResolver.ResolveStoredOrName(cashMethod.Currency, cashMethod.Name),
                    localDrawerCurrency,
                    StringComparison.Ordinal))
            {
                if (!cashMethod.AllowForChange)
                {
                    throw new ArgumentException($"El método de pago '{cashMethod.Name}' no está habilitado para entregar vueltos.");
                }

                cashMethodId = paymentMethodId;
                break;
            }
        }

        // Ingresos cash de la venta aún en el tracker (persistidos junto con todo el cobro): se informan
        // al chequeo de saldo para que el vuelto NO se rechace por no verlos aún en la BD.
        // Solo el efectivo de la moneda local de la gaveta financia un vuelto en esa moneda.
        decimal pendingCashIncomeBsS = _context.CashTransactions.Local
            .Where(t => t.SessionId == activeSessionId
                     && t.Type == CashTransactionType.Income
                     && t.Source == CashTransactionSource.SalePayment
                     && t.IsPhysicalCash
                     && t.PaymentMethodId.HasValue
                     && paymentMethodsDict.TryGetValue(t.PaymentMethodId.Value, out var localCashMethod)
                     && localCashMethod.IsCash
                     && string.Equals(
                         PaymentMethodCurrencyResolver.ResolveStoredOrName(localCashMethod.Currency, localCashMethod.Name),
                         localDrawerCurrency,
                         StringComparison.Ordinal))
            .Sum(t => t.AmountLocal);

        var existingChangeLocalEntries = _context.CashTransactions.Local
            .Where(t => t.SessionId == activeSessionId && t.SaleId == sale.Id && t.Type == CashTransactionType.Expense && t.Source == CashTransactionSource.SalePayment)
            .ToHashSet();

        await _cashDrawerService.RecordSaleChangeAsync(
            sessionId: activeSessionId,
            changeUsd: changeUsd,
            changeBsS: changeBsS,
            exchangeRate: exchangeRate,
            description: $"Vuelto Venta #{sale.Id}",
            saleId: sale.Id,
            cashPaymentMethodId: cashMethodId,
            pendingCashIncomeBsS: pendingCashIncomeBsS,
            cancellationToken: cancellationToken);

        foreach (var changeTx in _context.CashTransactions.Local
            .Where(t => t.SessionId == activeSessionId && t.SaleId == sale.Id && t.Type == CashTransactionType.Expense && t.Source == CashTransactionSource.SalePayment && !existingChangeLocalEntries.Contains(t)))
        {
            changeTx.Description = $"__CHANGE_SALE_{sale.Id}__";
        }

        _logger?.LogInformation("[SalesService] Vuelto registrado en caja: ${ChangeUsd} USD / Bs. {ChangeBsS} para Venta #{SaleId}",
            changeUsd, changeBsS, sale.Id);
    }

    private async Task<decimal> RecordExplicitChangeLegsAsync(
        Sale sale,
        MonetaryProfileSnapshot monetaryProfile,
        Dictionary<int, PaymentMethod> paymentMethodsDict,
        IReadOnlyList<CheckoutChangeLegRequest> changeLegs,
        bool paymentsAreBsSOnly,
        decimal changeUsd,
        decimal changeBsS,
        decimal exchangeRate,
        decimal changeShortfallToleranceBsS,
        decimal changeOverpaymentToleranceBsS,
        int activeSessionId,
        CancellationToken cancellationToken)
    {
        string localDrawerCurrency = ResolveLocalDrawerCurrency(monetaryProfile);
        string localIso = CurrencyCodeNormalizer.NormalizeToIso(localDrawerCurrency) ?? localDrawerCurrency;

        var legMethodIds = new HashSet<int>();
        foreach (var leg in changeLegs)
        {
            if (leg is null)
            {
                throw new ArgumentException("Las líneas de vuelto (ChangeLegs) no pueden ser nulas.");
            }

            legMethodIds.Add(leg.PaymentMethodId);
        }

        var loadedMethods = legMethodIds.Count > 0
            ? await _context.PaymentMethods
                .AsNoTracking()
                .Where(paymentMethod => legMethodIds.Contains(paymentMethod.Id))
                .ToDictionaryAsync(paymentMethod => paymentMethod.Id, cancellationToken)
            : new Dictionary<int, PaymentMethod>();

        foreach (var loadedMethod in loadedMethods.Values)
        {
            paymentMethodsDict[loadedMethod.Id] = loadedMethod;
        }

        var validatedLegs = new List<(CheckoutChangeLegRequest Leg, PaymentMethod Method, string CurrencyCode, bool IsUsd, string? Reference)>(changeLegs.Count);
        foreach (var leg in changeLegs)
        {
            if (leg is null)
            {
                continue;
            }

            if (!loadedMethods.TryGetValue(leg.PaymentMethodId, out var method)
                || method is null
                || !method.IsActive
                || method.IsDeleted)
            {
                throw new ArgumentException($"Método de pago de vuelto inválido o inactivo: PaymentMethodId={leg.PaymentMethodId}. Verifique la configuración de métodos de pago.");
            }

            if (!method.AllowForChange)
            {
                throw new ArgumentException($"El método de pago '{method.Name}' no está habilitado para entregar vueltos.");
            }

            string methodCurrency = PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name);
            string? methodIso = CurrencyCodeNormalizer.NormalizeToIso(methodCurrency);
            bool isUsdMethod = string.Equals(methodIso, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal);
            bool isLocalMethod = methodIso is not null && string.Equals(methodIso, localIso, StringComparison.Ordinal);

            if (paymentsAreBsSOnly)
            {
                if (!isLocalMethod)
                {
                    throw new ArgumentException("Los pagos en Bs.S solo permiten entregar vuelto en métodos en Bs.S.");
                }
            }
            else if (!isUsdMethod && !isLocalMethod)
            {
                throw new ArgumentException($"El método de pago de vuelto '{method.Name}' usa una moneda no soportada para el vuelto ({methodCurrency}).");
            }

            if (leg.Amount <= 0m)
            {
                throw new ArgumentException($"El monto del vuelto para el método '{method.Name}' debe ser mayor a cero.");
            }

            string? normalizedReference = PaymentValidationHelper.NormalizeAndValidateReference(method, leg.ReferenceNumber);
            validatedLegs.Add((leg, method, methodCurrency, isUsdMethod, normalizedReference));
        }

        var resolvedLegs = new List<ResolvedChangeLeg>(validatedLegs.Count);
        decimal totalLegsBsS = 0m;
        decimal totalLegsUsd = 0m;
        foreach (var item in validatedLegs)
        {
            decimal amountUsd;
            decimal amountBsS;
            if (item.IsUsd)
            {
                decimal primaryUsd = PricingCalculator.RoundToDigital(item.Leg.Amount);
                if (primaryUsd <= 0m)
                {
                    throw new ArgumentException($"El monto del vuelto para el método '{item.Method.Name}' debe ser mayor a cero.");
                }

                if (item.Leg.AmountUSD.HasValue
                    && PricingCalculator.RoundToDigital(item.Leg.AmountUSD.Value) != primaryUsd)
                {
                    throw new ArgumentException($"El monto en USD del vuelto para el método '{item.Method.Name}' no es consistente con el monto indicado.");
                }

                if (item.Leg.AmountBsS.HasValue)
                {
                    decimal overrideBsS = PricingCalculator.RoundToDigital(item.Leg.AmountBsS.Value);
                    if (overrideBsS <= 0m)
                    {
                        throw new ArgumentException($"El monto en Bs.S del vuelto para el método '{item.Method.Name}' debe ser mayor a cero.");
                    }

                    var consistent = PaymentValidationHelper.ResolveConsistentPaymentAmounts(primaryUsd, overrideBsS, exchangeRate);
                    amountUsd = PricingCalculator.RoundToDigital(consistent.AmountUsd);
                    amountBsS = PricingCalculator.RoundToDigital(consistent.AmountBsS);
                }
                else
                {
                    amountUsd = primaryUsd;
                    amountBsS = PricingCalculator.ToBsS(primaryUsd, exchangeRate);
                }
            }
            else
            {
                decimal primaryBsS = PricingCalculator.RoundToDigital(item.Leg.Amount);
                if (primaryBsS <= 0m)
                {
                    throw new ArgumentException($"El monto del vuelto para el método '{item.Method.Name}' debe ser mayor a cero.");
                }

                if (item.Leg.AmountBsS.HasValue
                    && PricingCalculator.RoundToDigital(item.Leg.AmountBsS.Value) != primaryBsS)
                {
                    throw new ArgumentException($"El monto en Bs.S del vuelto para el método '{item.Method.Name}' no es consistente con el monto indicado.");
                }

                if (item.Leg.AmountUSD.HasValue)
                {
                    decimal overrideUsd = PricingCalculator.RoundToDigital(item.Leg.AmountUSD.Value);
                    if (overrideUsd <= 0m)
                    {
                        throw new ArgumentException($"El monto en USD del vuelto para el método '{item.Method.Name}' debe ser mayor a cero.");
                    }

                    var consistent = PaymentValidationHelper.ResolveConsistentPaymentAmounts(overrideUsd, primaryBsS, exchangeRate);
                    amountUsd = PricingCalculator.RoundToDigital(consistent.AmountUsd);
                    amountBsS = PricingCalculator.RoundToDigital(consistent.AmountBsS);
                }
                else
                {
                    amountBsS = primaryBsS;
                    amountUsd = PricingCalculator.RoundToDigital(PricingCalculator.ToUSD(primaryBsS, exchangeRate));
                }
            }

            totalLegsBsS = PricingCalculator.RoundToDigital(totalLegsBsS + amountBsS);
            totalLegsUsd = PricingCalculator.RoundToDigital(totalLegsUsd + amountUsd);
            resolvedLegs.Add(new ResolvedChangeLeg(
                item.Method,
                item.CurrencyCode,
                amountUsd,
                amountBsS,
                item.Reference,
                item.Method.IsCash));
        }

        decimal allowedShortfallBsS = Math.Max(0m, changeShortfallToleranceBsS);
        decimal allowedOverpaymentBsS = Math.Max(0m, changeOverpaymentToleranceBsS);
        decimal diffBsS = PricingCalculator.RoundToDigital(totalLegsBsS - changeBsS);
        if (diffBsS < 0m && Math.Abs(diffBsS) > allowedShortfallBsS)
        {
            throw new ArgumentException(
                "La distribución del vuelto no coincide con el vuelto requerido. " +
                $"Vuelto faltante fuera de tolerancia (máximo Bs.S {FormatChangeAmount(allowedShortfallBsS)}). " +
                $"Asignado: Bs.S {FormatChangeAmount(totalLegsBsS)} (USD {FormatChangeAmount(totalLegsUsd)}); " +
                $"requerido: Bs.S {FormatChangeAmount(changeBsS)} (USD {FormatChangeAmount(changeUsd)}).");
        }

        if (diffBsS > 0m && diffBsS > allowedOverpaymentBsS)
        {
            throw new ArgumentException(
                "La distribución del vuelto no coincide con el vuelto requerido. " +
                $"Sobre-vuelto fuera de tolerancia (máximo Bs.S {FormatChangeAmount(allowedOverpaymentBsS)}). " +
                $"Asignado: Bs.S {FormatChangeAmount(totalLegsBsS)} (USD {FormatChangeAmount(totalLegsUsd)}); " +
                $"requerido: Bs.S {FormatChangeAmount(changeBsS)} (USD {FormatChangeAmount(changeUsd)}).");
        }

        await ValidatePhysicalChangeLegBalancesAsync(
            sale,
            paymentMethodsDict,
            resolvedLegs,
            localDrawerCurrency,
            activeSessionId,
            cancellationToken);

        string changeMarker = $"__CHANGE_SALE_{sale.Id}__";
        foreach (var leg in resolvedLegs)
        {
            _context.CashTransactions.Add(new CashTransaction
            {
                SessionId = activeSessionId,
                Type = CashTransactionType.Expense,
                Source = CashTransactionSource.SalePayment,
                AmountUsd = PricingCalculator.RoundToDigital(leg.AmountUsd),
                AmountLocal = PricingCalculator.RoundToDigital(leg.AmountBsS),
                ExchangeRate = exchangeRate,
                IsPhysicalCash = leg.IsCash,
                SaleId = sale.Id,
                PaymentMethodId = leg.Method.Id,
                Description = changeMarker,
                TransactionTime = DateTime.UtcNow,
                CurrencyCode = leg.CurrencyCode,
                ReferenceNumber = leg.Reference
            });
        }

        _logger?.LogInformation(
            "[SalesService] Vuelto distribuido en {LegCount} tramo(s) para Venta #{SaleId}: Bs. {ChangeBsS} / ${ChangeUsd}",
            resolvedLegs.Count,
            sale.Id,
            totalLegsBsS,
            totalLegsUsd);

        return totalLegsBsS;
    }

    private async Task ValidatePhysicalChangeLegBalancesAsync(
        Sale sale,
        IReadOnlyDictionary<int, PaymentMethod> paymentMethodsDict,
        IReadOnlyList<ResolvedChangeLeg> resolvedLegs,
        string localDrawerCurrency,
        int activeSessionId,
        CancellationToken cancellationToken)
    {
        string localIso = CurrencyCodeNormalizer.NormalizeToIso(localDrawerCurrency) ?? localDrawerCurrency;
        var requiredByMethod = new Dictionary<int, (PaymentMethod Method, decimal RequiredNative)>();

        foreach (var leg in resolvedLegs)
        {
            if (!leg.IsCash)
            {
                continue;
            }

            string? methodIso = CurrencyCodeNormalizer.NormalizeToIso(leg.CurrencyCode);
            bool isUsdMethod = string.Equals(methodIso, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal);
            decimal requiredNative = isUsdMethod ? leg.AmountUsd : leg.AmountBsS;

            if (requiredByMethod.TryGetValue(leg.Method.Id, out var existing))
            {
                requiredByMethod[leg.Method.Id] = (
                    existing.Method,
                    PricingCalculator.RoundToDigital(existing.RequiredNative + requiredNative));
            }
            else
            {
                requiredByMethod[leg.Method.Id] = (leg.Method, requiredNative);
            }
        }

        if (requiredByMethod.Count == 0)
        {
            return;
        }

        var methodBalances = await _cashDrawerService.GetPhysicalMethodBalancesAsync(activeSessionId, cancellationToken);
        if (methodBalances is { Count: > 0 })
        {
            // Per-method rows are authoritative: a missing row counts as zero balance.
            foreach (var requirement in requiredByMethod.Values)
            {
                var row = methodBalances.FirstOrDefault(balance => balance.PaymentMethodId == requirement.Method.Id);
                decimal currentBalance = row?.CurrentBalance ?? 0m;
                decimal pendingIncome = SumPendingCashIncomeForMethod(sale, activeSessionId, requirement.Method);
                if (currentBalance + pendingIncome < requirement.RequiredNative)
                {
                    throw new InvalidOperationException(
                        $"Saldo de efectivo en caja insuficiente para entregar el vuelto con el método '{requirement.Method.Name}'. " +
                        $"Vuelto requerido en ese método: {FormatChangeAmount(requirement.RequiredNative)}.");
                }
            }

            return;
        }

        // Legacy/in-memory doubles without per-method rows: mirror RecordSaleChangeAsync's
        // aggregate local balance + pending cash income, and add the separate USD bucket.
        decimal requiredLocal = 0m;
        decimal requiredUsd = 0m;
        var localMethodNames = new HashSet<string>(StringComparer.Ordinal);
        var usdMethodNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var requirement in requiredByMethod.Values)
        {
            string methodCurrency = PaymentMethodCurrencyResolver.ResolveStoredOrName(
                requirement.Method.Currency,
                requirement.Method.Name);
            string? methodIso = CurrencyCodeNormalizer.NormalizeToIso(methodCurrency);
            bool isUsdBucket = string.Equals(methodIso, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal)
                && !string.Equals(localIso, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal);

            if (isUsdBucket)
            {
                requiredUsd += requirement.RequiredNative;
                usdMethodNames.Add(requirement.Method.Name);
            }
            else
            {
                requiredLocal += requirement.RequiredNative;
                localMethodNames.Add(requirement.Method.Name);
            }
        }

        decimal pendingLocalIncome = 0m;
        decimal pendingUsdIncome = 0m;
        foreach (var tx in _context.CashTransactions.Local.Where(t =>
            t.SessionId == activeSessionId
            && t.SaleId == sale.Id
            && t.Type == CashTransactionType.Income
            && t.Source == CashTransactionSource.SalePayment
            && t.IsPhysicalCash
            && t.PaymentMethodId.HasValue))
        {
            if (!paymentMethodsDict.TryGetValue(tx.PaymentMethodId!.Value, out var cashMethod) || cashMethod is null || !cashMethod.IsCash)
            {
                continue;
            }

            string methodCurrency = PaymentMethodCurrencyResolver.ResolveStoredOrName(cashMethod.Currency, cashMethod.Name);
            string? methodIso = CurrencyCodeNormalizer.NormalizeToIso(methodCurrency);
            bool isUsdBucket = string.Equals(methodIso, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal)
                && !string.Equals(localIso, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal);
            if (isUsdBucket)
            {
                pendingUsdIncome += tx.AmountUsd;
            }
            else if (string.Equals(methodIso, localIso, StringComparison.Ordinal))
            {
                pendingLocalIncome += tx.AmountLocal;
            }
        }

        if (requiredLocal > 0m)
        {
            decimal availableLocal = await _cashDrawerService.GetCurrentBalanceLocalAsync(activeSessionId, cancellationToken);
            availableLocal += pendingLocalIncome;
            if (availableLocal < requiredLocal)
            {
                string names = string.Join("', '", localMethodNames);
                throw new InvalidOperationException(
                    $"Saldo de efectivo en caja insuficiente para entregar el vuelto con el método '{names}'. " +
                    $"Vuelto requerido: {FormatChangeAmount(requiredLocal)}.");
            }
        }

        if (requiredUsd > 0m)
        {
            decimal availableUsd = await _cashDrawerService.GetPhysicalBalanceAsync(activeSessionId, PettyCashCurrency.Usd, cancellationToken);
            availableUsd += pendingUsdIncome;
            if (availableUsd < requiredUsd)
            {
                string names = string.Join("', '", usdMethodNames);
                throw new InvalidOperationException(
                    $"Saldo de efectivo en caja insuficiente para entregar el vuelto con el método '{names}'. " +
                    $"Vuelto requerido: {FormatChangeAmount(requiredUsd)} USD.");
            }
        }
    }

    private decimal SumPendingCashIncomeForMethod(Sale sale, int activeSessionId, PaymentMethod method)
    {
        string methodCurrency = PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name);
        bool isUsdMethod = string.Equals(
            CurrencyCodeNormalizer.NormalizeToIso(methodCurrency),
            PaymentMethodCurrencyResolver.Usd,
            StringComparison.Ordinal);

        return _context.CashTransactions.Local
            .Where(t => t.SessionId == activeSessionId
                && t.SaleId == sale.Id
                && t.Type == CashTransactionType.Income
                && t.Source == CashTransactionSource.SalePayment
                && t.IsPhysicalCash
                && t.PaymentMethodId == method.Id)
            .Sum(t => isUsdMethod ? t.AmountUsd : t.AmountLocal);
    }

    private static string FormatChangeAmount(decimal amount) =>
        amount.ToString("F2", CultureInfo.InvariantCulture);
}
