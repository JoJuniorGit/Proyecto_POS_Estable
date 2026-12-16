using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Entities;

namespace Sales.Module.Services;

/// <summary>
/// Step 2 Wave 1 (S1/S2): cash refund of the verified CxC overpayment inside the general returns
/// engine, at parity with legacy SalesService.CreditReturns — debt reduction first, refund only
/// the excess effectively paid (capped at net received money, minus prior refunds/credits),
/// frozen last-payment rate, and a physical drawer Expense under the drawer lock, all inside the
/// caller's transaction (the entity is added here and persisted by the caller's SaveChanges).
/// </summary>
public partial class SalesReturnService
{
    internal sealed record CashRefundPlan(decimal RefundUsd, decimal RefundBsS, decimal Rate, int? LastPaymentMethodId);

    internal sealed record CashRefundInfo(
        decimal RefundedUsd,
        decimal RefundedBsS,
        decimal? Rate,
        int? TransactionId,
        bool IsPhysicalCash = true,
        int? PaymentMethodId = null,
        string? CurrencyCode = null,
        string? ReferenceNumber = null);

    internal sealed record RefundPayoutSelection(
        int MethodId,
        string MethodName,
        string CurrencyCode,
        bool IsPhysicalCash,
        string? ReferenceNumber);

    internal sealed record RefundPayoutOutcome(
        CashTransaction Transaction,
        int SessionId,
        RefundPayoutSelection Selection);

    private sealed record CashRefundProfile(string PrimaryCurrencyCode, string? SecondaryCurrencyCode, bool IsDual);

    // Net received money still refundable in cash for this sale (legacy formula: non-voided CxC
    // allocations + net initial SalePayments, minus prior cash refunds from either engine and
    // prior Phase-2 credits converted at each return's frozen rate).
    private async Task<decimal> ComputeNetRefundablePaidUsdAsync(
        Sale sale,
        Receivable? receivable,
        CancellationToken cancellationToken)
    {
        decimal nonVoidedCreditPaymentsUsd = receivable == null
            ? 0m
            : await _context.CreditPaymentAllocations
                .AsNoTracking()
                .Where(allocation => allocation.ReceivableId == receivable.Id
                                   && !allocation.ReceivablePayment.IsVoided)
                .SumAsync(allocation => (decimal?)allocation.AmountUSD, cancellationToken) ?? 0m;

        decimal initialSaleChangeUsd = await _context.CashTransactions
            .AsNoTracking()
            .Where(tx => tx.SaleId == sale.Id
                      && tx.Source == CashTransactionSource.SalePayment
                      && tx.Type == CashTransactionType.Expense)
            .SumAsync(tx => (decimal?)tx.AmountUsd, cancellationToken) ?? 0m;

        decimal initialSalePaidRaw = await _context.SalePayments
            .AsNoTracking()
            .Where(p => p.SaleId == sale.Id && p.SalesReturnId == null)
            .SumAsync(p => (decimal?)p.Amount, cancellationToken) ?? 0m;
        decimal initialSalePaidUsd = Math.Max(0m, Math.Round(initialSalePaidRaw - initialSaleChangeUsd, 4, MidpointRounding.AwayFromZero));

        // Money Refund Wave 1: the persisted SalesReturn.RefundedUsd snapshot REPLACES the
        // linked CashTransaction term (never adds to it, zero double-count). Unlinked legacy
        // CreditRefund movements (legacy engine, no SalesReturn link) still count in full.
        decimal linkedRefundedUsd = await _context.SalesReturns
            .AsNoTracking()
            .Where(sr => sr.OriginalOrderId == sale.Id)
            .SumAsync(sr => (decimal?)sr.RefundedUsd, cancellationToken) ?? 0m;

        var linkedCashTransactionIds = _context.SalesReturns
            .AsNoTracking()
            .Where(sr => sr.OriginalOrderId == sale.Id && sr.RefundCashTransactionId != null)
            .Select(sr => sr.RefundCashTransactionId!.Value);

        decimal unlinkedCashRefundedUsd = await _context.CashTransactions
            .AsNoTracking()
            .Where(tx => tx.SaleId == sale.Id
                      && tx.Source == CashTransactionSource.CreditRefund
                      && tx.Type == CashTransactionType.Expense
                      && !linkedCashTransactionIds.Contains(tx.Id))
            .SumAsync(tx => (decimal?)tx.AmountUsd, cancellationToken) ?? 0m;

        decimal priorCashRefundedUsd = linkedRefundedUsd + unlinkedCashRefundedUsd;

        var phase2Returns = await _context.SalesReturns
            .AsNoTracking()
            .Where(sr => sr.OriginalOrderId == sale.Id)
            .Select(sr => new { sr.CreditNoteGeneratedBsS, sr.ExchangeAppliedBsS, sr.OriginalExchangeRate })
            .ToListAsync(cancellationToken);
        decimal priorPhase2CreditsUsd = 0m;
        foreach (var sr in phase2Returns)
        {
            decimal emittedBsS = sr.CreditNoteGeneratedBsS + sr.ExchangeAppliedBsS;
            if (emittedBsS > 0m)
            {
                decimal srRate = sr.OriginalExchangeRate > 0m
                    ? sr.OriginalExchangeRate
                    : (sale.AppliedRate > 0m ? sale.AppliedRate : 1m);
                priorPhase2CreditsUsd = Math.Round(
                    priorPhase2CreditsUsd + PricingCalculator.ToUSD(emittedBsS, srRate, 4),
                    4, MidpointRounding.AwayFromZero);
            }
        }

        decimal totalReceivedUsd = Math.Round(nonVoidedCreditPaymentsUsd + initialSalePaidUsd, 4, MidpointRounding.AwayFromZero);
        return Math.Max(0m, Math.Round(
            totalReceivedUsd - priorCashRefundedUsd - priorPhase2CreditsUsd,
            4, MidpointRounding.AwayFromZero));
    }

    // Frozen rate/method of the last money actually received: latest non-voided CxC allocation
    // for this receivable, else the latest initial SalePayment of the sale (legacy snapshot).
    private async Task<(decimal Rate, int? MethodId)> ResolveLastReceivedPaymentAsync(
        Sale sale,
        Receivable? receivable,
        CancellationToken cancellationToken)
    {
        if (receivable != null)
        {
            var latestAllocation = await _context.ReceivablePayments
                .AsNoTracking()
                .Where(payment => !payment.IsVoided
                               && payment.Allocations.Any(allocation => allocation.ReceivableId == receivable.Id))
                .OrderByDescending(payment => payment.ReceivedAtUtc)
                .ThenByDescending(payment => payment.Id)
                .Select(payment => new { payment.PaymentRate, payment.PaymentMethodId })
                .FirstOrDefaultAsync(cancellationToken);
            if (latestAllocation != null)
            {
                return (latestAllocation.PaymentRate, latestAllocation.PaymentMethodId);
            }
        }

        var latestSalePayment = await _context.SalePayments
            .AsNoTracking()
            .Where(p => p.SaleId == sale.Id)
            .OrderByDescending(p => p.CreatedAt)
            .ThenByDescending(p => p.Id)
            .Select(p => new { p.ExchangeRate, p.PaymentMethodId })
            .FirstOrDefaultAsync(cancellationToken);
        if (latestSalePayment != null)
        {
            return (latestSalePayment.ExchangeRate, latestSalePayment.PaymentMethodId);
        }

        return (sale.AppliedRate > 0m ? sale.AppliedRate : 1m, null);
    }

    private async Task<CashRefundPlan?> ResolveCashRefundPlanAsync(
        Sale sale,
        Receivable? receivable,
        decimal excessUsd,
        CancellationToken cancellationToken)
    {
        if (excessUsd <= BalanceToleranceUsd)
        {
            return null;
        }

        decimal netRefundableUsd = await ComputeNetRefundablePaidUsdAsync(sale, receivable, cancellationToken);
        if (netRefundableUsd <= BalanceToleranceUsd)
        {
            return null;
        }

        decimal refundUsd = Math.Min(excessUsd, netRefundableUsd);
        var (rate, methodId) = await ResolveLastReceivedPaymentAsync(sale, receivable, cancellationToken);
        if (rate <= 0m)
        {
            rate = sale.AppliedRate > 0m ? sale.AppliedRate : 1m;
        }

        decimal refundBsS = Math.Round(refundUsd * rate, 2, MidpointRounding.AwayFromZero);
        return new CashRefundPlan(refundUsd, refundBsS, rate, methodId);
    }

    private async Task<CashRefundProfile> ResolveCashRefundProfileAsync(CancellationToken cancellationToken)
    {
        if (_monetaryProfileService == null)
        {
            return new CashRefundProfile("USD", "VES", true);
        }

        try
        {
            var profile = await _monetaryProfileService.GetAsync(cancellationToken);
            string primary = CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode) ?? "USD";
            bool isDual = profile.Mode == MonetaryMode.Dual;
            string? secondary = isDual
                ? CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode) ?? "VES"
                : null;
            return new CashRefundProfile(primary, secondary, isDual);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Fail closed: routing physical cash under a guessed profile could settle a non-VES
            // refund into the wrong drawer (same contract as the legacy CreditReturns route).
            throw new InvalidOperationException(
                "No se pudo leer el perfil monetario para enrutar el efectivo. Verifique la configuración monetaria.",
                ex);
        }
    }

    // Physical route of the refund (legacy parity): last payment's cash method keeps its own
    // drawer when that currency belongs to the profile; otherwise the first active cash method
    // of the profile's local currency. Never settles a physical exit on an electronic method.
    private async Task<(int MethodId, string MethodName, PettyCashCurrency Currency, string CurrencyCode)> ResolveCashRefundRouteAsync(
        int? lastPaymentMethodId,
        CancellationToken cancellationToken)
    {
        var profile = await ResolveCashRefundProfileAsync(cancellationToken);
        string localCurrency = !profile.IsDual
            ? profile.PrimaryCurrencyCode
            : profile.SecondaryCurrencyCode is null || profile.SecondaryCurrencyCode == "VES"
                ? PaymentMethodCurrencyResolver.LocalCurrency
                : profile.SecondaryCurrencyCode;
        bool includesUsd = MonetaryRateResolver.IsSameCurrency(profile.PrimaryCurrencyCode, PaymentMethodCurrencyResolver.Usd)
            || (profile.SecondaryCurrencyCode is not null
                && MonetaryRateResolver.IsSameCurrency(profile.SecondaryCurrencyCode, PaymentMethodCurrencyResolver.Usd));

        var cashMethods = await _context.PaymentMethods
            .AsNoTracking()
            .Where(method => method.IsCash && method.IsActive && !method.IsDeleted)
            .OrderBy(method => method.Id)
            .Select(method => new { method.Id, method.Name, method.Currency })
            .ToListAsync(cancellationToken);

        bool IsInProfile(string code) => MonetaryRateResolver.IsSameCurrency(code, profile.PrimaryCurrencyCode)
            || (profile.SecondaryCurrencyCode is not null
                && MonetaryRateResolver.IsSameCurrency(code, profile.SecondaryCurrencyCode));

        if (lastPaymentMethodId is int lastMethodId)
        {
            var lastPaymentMethod = cashMethods.FirstOrDefault(method => method.Id == lastMethodId);
            if (lastPaymentMethod is not null)
            {
                string methodCurrency = PaymentMethodCurrencyResolver.ResolveStoredOrName(
                    lastPaymentMethod.Currency,
                    lastPaymentMethod.Name);

                if (MonetaryRateResolver.IsSameCurrency(methodCurrency, PaymentMethodCurrencyResolver.Usd))
                {
                    if (includesUsd)
                    {
                        return (lastPaymentMethod.Id, lastPaymentMethod.Name, PettyCashCurrency.Usd, PaymentMethodCurrencyResolver.Usd);
                    }
                }
                else if (IsInProfile(methodCurrency))
                {
                    return (lastPaymentMethod.Id, lastPaymentMethod.Name, PettyCashCurrency.BsS, methodCurrency);
                }
            }
        }

        var localCashMethod = cashMethods.FirstOrDefault(method => MonetaryRateResolver.IsSameCurrency(
            PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name),
            localCurrency));

        if (localCashMethod is null)
        {
            throw new InvalidOperationException(
                $"No existe un método de pago de efectivo en {localCurrency} configurado para asentar el reembolso de la devolución.");
        }

        return (localCashMethod.Id, localCashMethod.Name, PettyCashCurrency.BsS, localCurrency);
    }

    // Money Refund Wave 1 (1A/4): authoritative payout-method validation. The selected method
    // must exist, be active/not deleted, allow refund payouts, and be denominated in a currency
    // the active Single/Dual monetary profile permits; a required bank reference must arrive
    // trimmed, non-empty and within the column limit.
    private async Task<RefundPayoutSelection> ResolveRefundPayoutSelectionAsync(
        int refundPayoutMethodId,
        string? refundReferenceNumber,
        CancellationToken cancellationToken,
        bool requireReferenceWhenMethodRequires = true)
    {
        var method = await _context.PaymentMethods
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == refundPayoutMethodId, cancellationToken)
            ?? throw new ArgumentException(
                $"El método de pago de reembolso seleccionado (ID {refundPayoutMethodId}) no existe.");

        if (!method.IsActive || method.IsDeleted || !method.AllowsRefundPayout)
        {
            throw new ArgumentException(
                $"El método de pago '{method.Name}' no admite reembolso de dinero. Seleccione un método habilitado para reembolsos (efectivo o transferencia / pago móvil).");
        }

        string currencyCode = PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name);
        var profile = await ResolveCashRefundProfileAsync(cancellationToken);
        var allowedCurrencies = new HashSet<string>(StringComparer.Ordinal);
        void AddAllowed(string? code)
        {
            var normalized = CurrencyCodeNormalizer.NormalizeToIso(code);
            if (normalized is not null)
            {
                allowedCurrencies.Add(normalized);
            }
        }

        AddAllowed(profile.PrimaryCurrencyCode);
        if (profile.IsDual)
        {
            AddAllowed(profile.SecondaryCurrencyCode);
        }

        string? normalizedCurrency = CurrencyCodeNormalizer.NormalizeToIso(currencyCode);
        if (normalizedCurrency is null || !allowedCurrencies.Contains(normalizedCurrency))
        {
            throw new ArgumentException(
                $"La moneda del método de pago seleccionado ({currencyCode}) no corresponde al perfil monetario activo y no puede usarse para reembolsar la devolución.");
        }

        string? referenceNumber = string.IsNullOrWhiteSpace(refundReferenceNumber)
            ? null
            : refundReferenceNumber.Trim();
        if (referenceNumber is { Length: > 100 })
        {
            throw new ArgumentException("La referencia del reembolso excede la longitud máxima permitida (100 caracteres).");
        }

        if (requireReferenceWhenMethodRequires && method.RequiresReference && referenceNumber is null)
        {
            throw new ArgumentException(
                $"La referencia del reembolso es obligatoria para el método de pago '{method.Name}'.");
        }

        return new RefundPayoutSelection(
            method.Id,
            method.Name,
            currencyCode,
            method.IsCash,
            referenceNumber);
    }

    // Creates (but does not save) the refund payout inside the caller's transaction. Both
    // channels resolve the open drawer session and take the drawer lock at the drawer-last
    // position (CloseShiftAsync cannot race either branch); physical cash additionally checks
    // routed-currency liquidity, electronic transfer skips ONLY that check and physical
    // routing while keeping the structured ReferenceNumber. A null selection keeps the legacy
    // physical route (last-payment cash method, else first active local-cash method).
    private async Task<RefundPayoutOutcome> CreateRefundPayoutAsync(
        Sale sale,
        SalesReturn salesReturn,
        CashRefundPlan plan,
        RefundPayoutSelection? selection,
        CancellationToken cancellationToken)
    {
        var activeSession = await _cashDrawerService.GetActiveSessionHeaderAsync(cancellationToken)
            ?? throw new InvalidOperationException(
                "No existe una sesión de caja abierta para asentar el reembolso de dinero de la devolución.");

        await _cashDrawerService.LockOpenSessionForWriteAsync(activeSession.Id, cancellationToken);

        RefundPayoutSelection resolvedSelection;
        PettyCashCurrency refundCurrency;
        if (selection is null)
        {
            (int routeMethodId, string routeMethodName, PettyCashCurrency routeCurrency, string routeCurrencyCode) =
                await ResolveCashRefundRouteAsync(plan.LastPaymentMethodId, cancellationToken);
            resolvedSelection = new RefundPayoutSelection(
                routeMethodId,
                routeMethodName,
                routeCurrencyCode,
                IsPhysicalCash: true,
                ReferenceNumber: null);
            refundCurrency = routeCurrency;
        }
        else
        {
            resolvedSelection = selection;
            refundCurrency = MonetaryRateResolver.IsSameCurrency(selection.CurrencyCode, PaymentMethodCurrencyResolver.Usd)
                ? PettyCashCurrency.Usd
                : PettyCashCurrency.BsS;
        }

        if (resolvedSelection.IsPhysicalCash)
        {
            decimal refundRequiredAmount = refundCurrency == PettyCashCurrency.Usd
                ? plan.RefundUsd
                : plan.RefundBsS;

            // S2 (#9): validate the chosen physical method's own balance. The currency
            // aggregate is only the legacy fallback for sessions without per-method rows.
            var methodBalances = await _cashDrawerService.GetPhysicalMethodBalancesAsync(activeSession.Id, cancellationToken);
            decimal availableInDrawer;
            if (methodBalances is { Count: > 0 })
            {
                availableInDrawer = methodBalances
                    .FirstOrDefault(balance => balance.PaymentMethodId == resolvedSelection.MethodId)?.CurrentBalance ?? 0m;
            }
            else
            {
                availableInDrawer = await _cashDrawerService.GetPhysicalBalanceAsync(
                    activeSession.Id,
                    refundCurrency,
                    cancellationToken);
            }

            if (availableInDrawer < refundRequiredAmount)
            {
                throw new InvalidOperationException(
                    $"Saldo de efectivo en {resolvedSelection.CurrencyCode} insuficiente en la gaveta para reembolsar la devolución de la venta #{sale.Id}. Reembolso requerido: {MoneyFormat.N2(refundRequiredAmount)} {resolvedSelection.CurrencyCode}.");
            }
        }

        string customerName = salesReturn.CustomerName ?? sale.CustomerName ?? $"Cliente #{salesReturn.CustomerId}";
        string description = resolvedSelection.IsPhysicalCash
            ? $"Reembolso devolución [{salesReturn.ReturnNumber}] venta N° {sale.InvoiceNumber} ({customerName})"
            : $"Reembolso electrónico devolución [{salesReturn.ReturnNumber}] venta N° {sale.InvoiceNumber} ({customerName})"
                + (resolvedSelection.ReferenceNumber is null ? string.Empty : $" Ref: {resolvedSelection.ReferenceNumber}");

        var refundCashTransaction = new CashTransaction
        {
            SessionId = activeSession.Id,
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.CreditRefund,
            AmountUsd = plan.RefundUsd,
            ExchangeRate = plan.Rate,
            AmountLocal = plan.RefundBsS,
            IsPhysicalCash = resolvedSelection.IsPhysicalCash,
            Description = description,
            TransactionTime = DateTime.UtcNow,
            SaleId = sale.Id,
            PaymentMethodId = resolvedSelection.MethodId,
            CurrencyCode = resolvedSelection.CurrencyCode,
            ReferenceNumber = resolvedSelection.ReferenceNumber
        };
        _context.CashTransactions.Add(refundCashTransaction);
        return new RefundPayoutOutcome(refundCashTransaction, activeSession.Id, resolvedSelection);
    }

    private async Task<CashTransaction> CreatePhysicalCashRefundAsync(
        Sale sale,
        SalesReturn salesReturn,
        CashRefundPlan plan,
        CancellationToken cancellationToken)
    {
        var outcome = await CreateRefundPayoutAsync(sale, salesReturn, plan, selection: null, cancellationToken);
        return outcome.Transaction;
    }

    // Maps the physical cash-out created for a persisted return (bracketed DEV token in the
    // description ties the drawer movement to exactly one return).
    private async Task<CashRefundInfo?> LoadCashRefundInfoAsync(
        int saleId,
        string returnNumber,
        CancellationToken cancellationToken)
    {
        string token = $"[{returnNumber}]";
        var tx = await _context.CashTransactions
            .AsNoTracking()
            .Where(t => t.SaleId == saleId
                     && t.Source == CashTransactionSource.CreditRefund
                     && t.Type == CashTransactionType.Expense
                     && t.Description.Contains(token))
            .OrderByDescending(t => t.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return tx == null
            ? null
            : new CashRefundInfo(
                tx.AmountUsd,
                tx.AmountLocal,
                tx.ExchangeRate,
                tx.Id,
                tx.IsPhysicalCash,
                tx.PaymentMethodId,
                tx.CurrencyCode,
                tx.ReferenceNumber);
    }
}
