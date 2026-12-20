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
    // Dual-supplied USD/Bs.S legs must agree within a sub-cent USD band; rounded 2-dp legs
    // derived from the other currency are accepted only through their canonical rounding shape
    // and normalized to the anchor currency so per-leg rounding can never inflate coverage.
    internal const decimal PaymentAmountConsistencyToleranceUsd = 0.0001m;

    /// <summary>
    /// Normaliza la referencia (Trim; null si vacía) y aplica PaymentMethod.RequiresReference como
    /// única fuente de verdad: toda referencia provista debe contener solo dígitos y, si el método
    /// la exige, rechaza vacías y menores a 5 dígitos con un mensaje en español que nombra el
    /// método. Si no la exige, preserva la referencia opcional recortada para que el llamador la
    /// persista cuando su entidad lo permita.
    /// </summary>
    internal static string? NormalizeAndValidateReference(PaymentMethod? method, string? reference)
    {
        string? normalized = PaymentReferenceRules.Normalize(reference);
        if (normalized is not null && !PaymentReferenceRules.IsDigitsOnly(normalized))
        {
            throw new ArgumentException(PaymentReferenceRules.DigitsOnlyMessageFor(method?.Name));
        }

        if (method is null || !method.RequiresReference)
        {
            return normalized;
        }

        if (normalized is null)
        {
            throw new ArgumentException($"El método de pago '{method.Name}' requiere un número de referencia.");
        }

        if (!PaymentReferenceRules.IsValidReference(normalized))
        {
            throw new ArgumentException(PaymentReferenceRules.MinimumLengthMessageFor(method.Name));
        }

        return normalized;
    }

    // Compatibilidad con validadores previos: ambos delegan en la regla única por RequiresReference.
    internal static void EnsureMinimumReferenceIfProvided(PaymentMethod? method, string? reference)
        => _ = NormalizeAndValidateReference(method, reference);

    internal static void EnsureMinimumCreditPaymentReferenceIfProvided(PaymentMethod? method, string? reference)
        => _ = NormalizeAndValidateReference(method, reference);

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

            decimal convertedUsd = amountBsS / rate;
            bool exactConsistent = Math.Abs(convertedUsd - amountUsd) <= PaymentAmountConsistencyToleranceUsd;
            bool usdRoundedFromLocal = amountUsd == PricingCalculator.RoundToDigital(convertedUsd);
            bool localRoundedFromUsd = amountBsS == PricingCalculator.ToBsS(amountUsd, rate);
            if (!exactConsistent && !usdRoundedFromLocal && !localRoundedFromUsd)
            {
                throw new ArgumentException("Los montos en USD y Bs.S del pago no son consistentes con la tasa aplicada.");
            }

            // Anchor on the local leg when the local amount is valid (exact or the canonical
            // 2-dp rounding of a Bs.S-native amount); otherwise anchor on the USD leg.
            if (exactConsistent || usdRoundedFromLocal)
            {
                return (convertedUsd, amountBsS);
            }

            return (amountUsd, amountUsd * rate);
        }

        if (amountUsd > 0m)
        {
            if (rate <= 0m)
            {
                throw new ArgumentException("La tasa de cambio debe ser mayor a cero.");
            }

            // Keep the converted leg unrounded; callers aggregate and round once.
            return (amountUsd, amountUsd * rate);
        }

        if (amountBsS > 0m)
        {
            if (rate <= 0m)
            {
                throw new ArgumentException("La tasa de cambio debe ser mayor a cero.");
            }

            // Keep the converted leg unrounded; summing rounded per-leg USD figures let small
            // Bs.S split tenders liquidate an order.
            return (amountBsS / rate, amountBsS);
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
}
