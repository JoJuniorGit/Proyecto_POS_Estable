using Core.Helpers;
using System;
using System.Collections.Generic;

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
/// </summary>
internal readonly record struct ResolvedCheckoutPayment(
    decimal AmountUsd,
    decimal AmountBsS,
    CheckoutPaymentTenderKind TenderKind);

/// <summary>Single-pass totals plus tender-segregated buckets (Bs.S domain).</summary>
internal sealed record CheckoutPaymentTotalsResult(
    decimal TotalPaidUsd,
    decimal TotalPaidBsS,
    decimal CashPaidBsS,
    decimal NonCashPaidBsS,
    decimal WalletPaidBsS);

/// <summary>
/// Shared pure totals + tender segregation for checkout completion and checkout preview,
/// so both paths enforce exactly the same rule with the exact same messages: wallet
/// (customer credit) and non-cash tenders together may not exceed the sale total in the
/// Bs.S domain beyond the 0.05 USD tolerance; cash overpay is allowed and yields change.
/// Callers pre-round new-payment amounts to digital precision exactly as the former
/// completion totals loop did, which keeps the per-step bucket rounding identical.
/// </summary>
internal static class CheckoutPaymentTotals
{
    internal const string WalletExceedsTotalMessage =
        "El monto aplicado desde Saldo a Favor no puede exceder el total por pagar de la venta.";

    internal const string NonCashExceedsTotalMessage =
        "Los pagos electrónicos y/o Saldo a Favor no pueden exceder el total por pagar de la venta ni generar vuelto en efectivo.";

    internal static CheckoutPaymentTotalsResult Compute(
        IReadOnlyList<ResolvedCheckoutPayment> payments,
        decimal targetAmountBsS,
        decimal toleranceBsS)
    {
        ArgumentNullException.ThrowIfNull(payments);

        decimal totalPaidUsd = 0m;
        decimal totalPaidBsS = 0m;
        decimal cashPaidBsS = 0m;
        decimal nonCashPaidBsS = 0m;
        decimal walletPaidBsS = 0m;

        foreach (var payment in payments)
        {
            totalPaidUsd += payment.AmountUsd;
            totalPaidBsS += payment.AmountBsS;

            // Zero tenders do not affect segregation (the completion guard for new payments).
            if (payment.AmountBsS <= 0m)
            {
                continue;
            }

            switch (payment.TenderKind)
            {
                case CheckoutPaymentTenderKind.Cash:
                    cashPaidBsS = PricingCalculator.RoundToDigital(cashPaidBsS + payment.AmountBsS);
                    break;
                case CheckoutPaymentTenderKind.Wallet:
                    walletPaidBsS = PricingCalculator.RoundToDigital(walletPaidBsS + payment.AmountBsS);
                    break;
                default:
                    nonCashPaidBsS = PricingCalculator.RoundToDigital(nonCashPaidBsS + payment.AmountBsS);
                    break;
            }
        }

        var result = new CheckoutPaymentTotalsResult(
            totalPaidUsd,
            totalPaidBsS,
            cashPaidBsS,
            nonCashPaidBsS,
            walletPaidBsS);

        EnsureNonCashAndWalletDoNotExceed(result, targetAmountBsS, toleranceBsS);
        return result;
    }

    private static void EnsureNonCashAndWalletDoNotExceed(
        CheckoutPaymentTotalsResult totals,
        decimal targetAmountBsS,
        decimal toleranceBsS)
    {
        decimal nonCashAndWalletPaidBsS = PricingCalculator.RoundToDigital(
            totals.WalletPaidBsS + totals.NonCashPaidBsS);

        if (nonCashAndWalletPaidBsS > targetAmountBsS + toleranceBsS)
        {
            if (totals.WalletPaidBsS > targetAmountBsS + toleranceBsS)
            {
                throw new ArgumentException(WalletExceedsTotalMessage);
            }

            throw new ArgumentException(NonCashExceedsTotalMessage);
        }
    }
}
