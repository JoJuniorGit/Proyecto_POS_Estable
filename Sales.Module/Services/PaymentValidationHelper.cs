using Core.Common;
using Core.Helpers;
using Sales.Module.Entities;
using System;

namespace Sales.Module.Services;

/// <summary>
/// Reglas compartidas de validación monetaria para tenders de pago (Checkout, Abonos, Cambios).
/// </summary>
internal static class PaymentValidationHelper
{
    internal const decimal PaymentAmountConsistencyToleranceUsd = 0.01m;

    internal static (decimal AmountUsd, decimal AmountBsS) ResolveConsistentPaymentAmounts(decimal amountUsd, decimal amountBsS, decimal rate)
    {
        if (amountUsd < 0m || amountBsS < 0m)
        {
            throw new ArgumentException("Los montos del pago no pueden ser negativos.");
        }

        if (amountUsd > 0m && amountBsS > 0m)
        {
            if (rate <= 0m)
            {
                throw new ArgumentException("La tasa de cambio debe ser mayor a cero.");
            }

            if (Math.Abs(amountBsS / rate - amountUsd) > PaymentAmountConsistencyToleranceUsd)
            {
                throw new ArgumentException("Los montos en USD y Bs.S del pago no son consistentes con la tasa aplicada.");
            }

            return (amountUsd, amountBsS);
        }

        if (amountUsd > 0m)
        {
            if (rate <= 0m)
            {
                throw new ArgumentException("La tasa de cambio debe ser mayor a cero.");
            }

            return (amountUsd, PricingCalculator.ToBsS(amountUsd, rate));
        }

        if (amountBsS > 0m)
        {
            if (rate <= 0m)
            {
                throw new ArgumentException("La tasa de cambio debe ser mayor a cero.");
            }

            return (PricingCalculator.ToUSD(amountBsS, rate), amountBsS);
        }

        return (0m, 0m);
    }

    internal static void EnsurePaymentMethodCurrencyMatchesProfile(
        string primaryCurrencyCode,
        string? secondaryCurrencyCode,
        string monetaryMode,
        PaymentMethod method)
    {
        string rawMethodCurrency = PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name);
        EnsureCurrencyMatchesProfile(
            primaryCurrencyCode,
            secondaryCurrencyCode,
            monetaryMode,
            rawMethodCurrency,
            $"El método de pago '{method.Name}'");
    }

    internal static void EnsureCurrencyMatchesProfile(
        string primaryCurrencyCode,
        string? secondaryCurrencyCode,
        string monetaryMode,
        string currencyInput,
        string subjectLabel)
    {
        string? resolvedCurrency = CurrencyCodeNormalizer.NormalizeToIso(currencyInput);
        string? primaryIso = CurrencyCodeNormalizer.NormalizeToIso(primaryCurrencyCode) ?? primaryCurrencyCode;
        string? secondaryIso = CurrencyCodeNormalizer.NormalizeToIso(secondaryCurrencyCode) ?? secondaryCurrencyCode;
        bool isDual = string.Equals(monetaryMode, "Dual", StringComparison.Ordinal);

        bool isAllowed = resolvedCurrency is not null
            && (string.Equals(resolvedCurrency, primaryIso, StringComparison.Ordinal)
                || (isDual && string.Equals(resolvedCurrency, secondaryIso, StringComparison.Ordinal)));

        if (!isAllowed)
        {
            throw new ArgumentException(
                $"{subjectLabel} usa la moneda {resolvedCurrency ?? currencyInput}, pero el perfil actual solo admite {primaryIso}{(isDual ? $" y {secondaryIso}" : string.Empty)}.");
        }
    }

    internal static bool AllowsFractionalLocalCash(
        string primaryCurrencyCode,
        string? secondaryCurrencyCode,
        string monetaryMode)
    {
        if (string.Equals(monetaryMode, "Single", StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.Equals(monetaryMode, "Dual", StringComparison.Ordinal))
        {
            return false;
        }

        var secondary = CurrencyCodeNormalizer.NormalizeToIso(secondaryCurrencyCode);
        return secondary is not null
            && !string.Equals(secondary, "VES", StringComparison.Ordinal);
    }
}
