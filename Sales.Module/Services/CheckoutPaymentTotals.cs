using Core.Helpers;
using Sales.Module.DTOs;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Sales.Module.Services;

/// <summary>Tender classification for checkout totals and segregation validation.</summary>
internal enum CheckoutPaymentTenderKind
{
    Cash,
    NonCash,
    Wallet
}

/// <summary>
/// One payment already resolved to USD/local amounts by the caller valuation rules
/// (persisted payments projected, new payments consistent with the closing rate).
/// Amounts are kept unrounded; totals round once at the aggregate level.
/// </summary>
internal readonly record struct ResolvedCheckoutPayment(
    decimal AmountUsd,
    decimal AmountBsS,
    CheckoutPaymentTenderKind TenderKind,
    bool IsPhysicalBsSCash = false,
    bool IsUsdNative = false);

/// <summary>Single-pass totals plus tender-segregated buckets and settlement evaluation.</summary>
internal sealed record CheckoutPaymentTotalsResult(
    decimal TotalPaidUsd,
    decimal TotalPaidBsS,
    decimal CashPaidBsS,
    decimal NonCashPaidBsS,
    decimal WalletPaidBsS,
    decimal PhysicalBsSCashPaidBsS,
    decimal RemainingBalanceUsd,
    decimal RemainingBalanceBsS,
    decimal AllowedShortfallBsS,
    bool IsFullyPaid,
    bool HasPhysicalBsSCash,
    bool UsedUsdSettlement);

/// <summary>
/// Shared pure totals + tender segregation + method-aware settlement validation for checkout
/// preview, completion, held orders and exchange differences.
/// - Non-cash / wallet tenders may not exceed the target beyond a single minor rounding cent
///   (only when a USD-native tender participates in the conversion).
/// - Without physical Bs.S cash tender, exact coverage is required in the native settlement
///   domain (USD for pure-USD tenders, Bs.S otherwise); cross-currency conversion allows at
///   most 0.01 Bs.S of mathematical rounding.
/// - Physical Bs.S cash tender may forgive at most CashBsSSettlementToleranceBsS (fixed Bs.S),
///   capped by the physical Bs.S cash actually tendered.
/// </summary>
internal static class CheckoutPaymentTotals
{
    internal const string WalletExceedsTotalMessage =
        "El monto aplicado desde Saldo a Favor no puede exceder el total por pagar de la venta.";

    internal const string NonCashExceedsTotalMessage =
        "Los pagos electrónicos y/o Saldo a Favor no pueden exceder el total por pagar de la venta ni generar vuelto en efectivo.";

    internal const decimal MinorRoundingToleranceBsS = 0.01m;
    internal const decimal MinorRoundingToleranceUsd = 0.01m;

    internal static CheckoutPaymentTotalsResult Compute(
        IReadOnlyList<ResolvedCheckoutPayment> payments,
        decimal targetAmountBsS,
        decimal totalUsd,
        decimal exchangeRate,
        decimal cashBsSToleranceBsS,
        bool forceLocalCurrencyDomain = false,
        decimal? saleOverpaymentToleranceBsS = null,
        bool applySaleTolerancesToElectronicMethods = false)
    {
        ArgumentNullException.ThrowIfNull(payments);
        _ = exchangeRate;

        decimal rawPaidUsd = 0m;
        decimal rawPaidBsS = 0m;
        decimal rawCashBsS = 0m;
        decimal rawNonCashBsS = 0m;
        decimal rawWalletBsS = 0m;
        decimal rawPhysicalBsSCash = 0m;
        bool hasNonZeroPayment = false;
        bool hasUsdNativeTender = false;
        bool allEffectivePaymentsUsdNative = true;

        foreach (var payment in payments)
        {
            rawPaidUsd += payment.AmountUsd;
            rawPaidBsS += payment.AmountBsS;

            if (payment.AmountBsS <= 0m && payment.AmountUsd <= 0m)
            {
                continue;
            }

            hasNonZeroPayment = true;
            if (payment.IsUsdNative)
            {
                hasUsdNativeTender = true;
            }
            else
            {
                allEffectivePaymentsUsdNative = false;
            }

            switch (payment.TenderKind)
            {
                case CheckoutPaymentTenderKind.Cash:
                    rawCashBsS += payment.AmountBsS;
                    if (payment.IsPhysicalBsSCash)
                    {
                        rawPhysicalBsSCash += payment.AmountBsS;
                    }
                    break;
                case CheckoutPaymentTenderKind.Wallet:
                    rawWalletBsS += payment.AmountBsS;
                    break;
                default:
                    rawNonCashBsS += payment.AmountBsS;
                    break;
            }
        }

        decimal totalPaidUsd = PricingCalculator.RoundToDigital(rawPaidUsd);
        decimal totalPaidBsS = PricingCalculator.RoundToDigital(rawPaidBsS);
        decimal cashPaidBsS = PricingCalculator.RoundToDigital(rawCashBsS);
        decimal nonCashPaidBsS = PricingCalculator.RoundToDigital(rawNonCashBsS);
        decimal walletPaidBsS = PricingCalculator.RoundToDigital(rawWalletBsS);
        decimal physicalBsSCashPaidBsS = PricingCalculator.RoundToDigital(rawPhysicalBsSCash);
        decimal remainingUsd = PricingCalculator.RoundToDigital(totalUsd - totalPaidUsd);
        decimal remainingBsS = PricingCalculator.RoundToDigital(targetAmountBsS - totalPaidBsS);

        // Cross-currency conversion can leave a mathematical one-cent rounding gap; never more.
        decimal crossCurrencyOverageTolerance = hasUsdNativeTender ? MinorRoundingToleranceBsS : 0m;
        decimal effectiveOverpaymentTolerance = saleOverpaymentToleranceBsS.HasValue
            ? Math.Max(0m, saleOverpaymentToleranceBsS.Value)
            : Math.Max(0m, cashBsSToleranceBsS);
        decimal nonCashOverageTolerance = applySaleTolerancesToElectronicMethods && nonCashPaidBsS > 0m
            ? Math.Max(effectiveOverpaymentTolerance, crossCurrencyOverageTolerance)
            : crossCurrencyOverageTolerance;
        EnsureNonCashAndWalletDoNotExceed(
            walletPaidBsS,
            nonCashPaidBsS,
            targetAmountBsS,
            crossCurrencyOverageTolerance,
            nonCashOverageTolerance);

        bool hasPhysicalBsSCash = physicalBsSCashPaidBsS > 0m;
        bool hasNonCash = nonCashPaidBsS > 0m;
        bool usedUsdSettlement = !forceLocalCurrencyDomain
            && hasNonZeroPayment
            && allEffectivePaymentsUsdNative
            && !hasPhysicalBsSCash;

        decimal allowedShortfallBsS = 0m;
        bool isFullyPaid;
        if (usedUsdSettlement)
        {
            isFullyPaid = remainingUsd <= 0m && remainingBsS <= MinorRoundingToleranceBsS;
        }
        else
        {
            decimal crossCurrencyAllowance = hasUsdNativeTender ? MinorRoundingToleranceBsS : 0m;
            decimal configuredTolerance = Math.Max(0m, cashBsSToleranceBsS);
            if (applySaleTolerancesToElectronicMethods && (hasPhysicalBsSCash || hasNonCash))
            {
                decimal eligiblePaid = PricingCalculator.RoundToDigital(physicalBsSCashPaidBsS + nonCashPaidBsS);
                decimal forgiveness = Math.Min(configuredTolerance, eligiblePaid);
                allowedShortfallBsS = configuredTolerance > 0m
                    ? Math.Max(forgiveness, 0m)
                    : crossCurrencyAllowance;
            }
            else
            {
                decimal physicalForgiveness = Math.Min(configuredTolerance, physicalBsSCashPaidBsS);
                allowedShortfallBsS = hasPhysicalBsSCash
                    ? Math.Max(physicalForgiveness, 0m)
                    : crossCurrencyAllowance;
            }

            isFullyPaid = remainingBsS <= allowedShortfallBsS;
        }

        return new CheckoutPaymentTotalsResult(
            totalPaidUsd,
            totalPaidBsS,
            cashPaidBsS,
            nonCashPaidBsS,
            walletPaidBsS,
            physicalBsSCashPaidBsS,
            remainingUsd,
            remainingBsS,
            allowedShortfallBsS,
            isFullyPaid,
            hasPhysicalBsSCash,
            usedUsdSettlement);
    }

    private static void EnsureNonCashAndWalletDoNotExceed(
        decimal walletPaidBsS,
        decimal nonCashPaidBsS,
        decimal targetAmountBsS,
        decimal walletToleranceBsS,
        decimal nonCashAndWalletToleranceBsS)
    {
        if (walletPaidBsS > targetAmountBsS + walletToleranceBsS)
        {
            throw new ArgumentException(WalletExceedsTotalMessage);
        }

        decimal nonCashAndWalletPaidBsS = PricingCalculator.RoundToDigital(walletPaidBsS + nonCashPaidBsS);
        if (nonCashAndWalletPaidBsS > targetAmountBsS + nonCashAndWalletToleranceBsS)
        {
            throw new ArgumentException(NonCashExceedsTotalMessage);
        }
    }

    internal static IReadOnlyList<ResolvedCheckoutPayment> ResolveSettlementTenders(
        CheckoutSettlementRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var payments = request.Payments ?? Array.Empty<CheckoutSettlementTender>();
        return payments
            .Select(payment => new ResolvedCheckoutPayment(
                payment.AmountUsd,
                payment.AmountBsS,
                payment.IsWallet
                    ? CheckoutPaymentTenderKind.Wallet
                    : payment.IsCash
                        ? CheckoutPaymentTenderKind.Cash
                        : CheckoutPaymentTenderKind.NonCash,
                payment.IsPhysicalBsSCash,
                payment.IsUsdNative))
            .ToList();
    }
}
