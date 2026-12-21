using Core.DTOs;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Sales.Module.DTOs.Profitability;
using Sales.Module.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

/// <summary>
/// Paso 14 (F2-WU3, F2-S3): motor percibido en caja. Cada cobro (pago de contado o cuota CxC)
/// se imputa a su factura y el CMV se prorratea con el factor NetCogs/NetTotal de la factura.
/// Solo las facturas con cobertura de costo 100% alimentan el margen realizado; el ingreso con
/// costo desconocido queda segregado en <c>UnknownCostCollectedRevenue</c>. La extension de WU3
/// agrega prorrateo por producto seleccionado sin prorratear las lineas globales de operacion.
/// </summary>
public partial class ProfitabilityService
{
    private async Task<ProfitabilityRealizedDto> BuildRealizedAsync(
        ProfitabilityFilterDto filter,
        ProfitabilityTimeWindowResult window,
        ReportCurrencyContext reportCurrency,
        CancellationToken cancellationToken)
    {
        var isSingle = reportCurrency.Mode == MonetaryMode.Single;
        var fromUtc = window.FromUtc;
        var toUtc = window.ToUtc;
        var productIds = filter.ProductIds ?? Array.Empty<int>();
        var hasProductFilter = productIds.Count > 0;
        var paymentMethodIds = filter.PaymentMethodIds ?? Array.Empty<int>();
        var hasPaymentMethodFilter = paymentMethodIds.Count > 0;

        // ProductIds is a WU3 extension: the realized engine prorates the collected amounts by
        // the selected products' share of the invoice. Cashier/SaleType/PriceListType are applied
        // through the sale join; ProductIds is deliberately not applied to this query because the
        // engine still needs the full invoice to build NetTotal/NetCogs (the selected basis).
        var filteredSales = ApplySaleFilters(_context.Sales.AsNoTracking(), filter);
        var merchandiseSales = filteredSales.Where(sale =>
            sale.SaleType == SaleType.Merchandise && sale.InvoiceNumber != null);

        var salePaymentSource = _context.SalePayments.AsNoTracking();
        var saleChangeSource = _context.CashTransactions
            .AsNoTracking()
            .Where(tx => tx.SaleId != null
                && tx.Source == CashTransactionSource.SalePayment
                && tx.Type == CashTransactionType.Expense);
        if (hasPaymentMethodFilter)
        {
            salePaymentSource = salePaymentSource.Where(payment =>
                payment.PaymentMethodId.HasValue
                && paymentMethodIds.Contains(payment.PaymentMethodId.Value));
            saleChangeSource = saleChangeSource.Where(tx =>
                tx.PaymentMethodId.HasValue
                && paymentMethodIds.Contains(tx.PaymentMethodId.Value));
        }

        var salePaymentRows = await (
                from payment in salePaymentSource
                join sale in merchandiseSales on payment.SaleId equals sale.Id
                where payment.CreatedAt >= fromUtc && payment.CreatedAt < toUtc
                select new RealizedCollectionRow
                {
                    SaleId = sale.Id,
                    AmountUsd = payment.Amount,
                    AmountLocal = payment.AmountBsS
                })
            .ToListAsync(cancellationToken);

        var saleChangeRows = await (
                from tx in saleChangeSource
                join sale in merchandiseSales on tx.SaleId!.Value equals sale.Id
                where tx.TransactionTime >= fromUtc && tx.TransactionTime < toUtc
                select new RealizedCollectionRow
                {
                    SaleId = sale.Id,
                    AmountUsd = -tx.AmountUsd,
                    AmountLocal = -tx.AmountLocal
                })
            .ToListAsync(cancellationToken);

        var cancelledSalePaymentRows = await (
                from payment in salePaymentSource
                join sale in merchandiseSales on payment.SaleId equals sale.Id
                where sale.CancelledAtUtc >= fromUtc && sale.CancelledAtUtc < toUtc
                select new RealizedCollectionRow
                {
                    SaleId = sale.Id,
                    AmountUsd = -payment.Amount,
                    AmountLocal = -payment.AmountBsS
                })
            .ToListAsync(cancellationToken);

        var cancelledSaleChangeRows = await (
                from tx in saleChangeSource
                join sale in merchandiseSales on tx.SaleId!.Value equals sale.Id
                where sale.CancelledAtUtc >= fromUtc && sale.CancelledAtUtc < toUtc
                select new RealizedCollectionRow
                {
                    SaleId = sale.Id,
                    AmountUsd = tx.AmountUsd,
                    AmountLocal = tx.AmountLocal
                })
            .ToListAsync(cancellationToken);

        var receivablePaymentSource = _context.ReceivablePayments
            .AsNoTracking()
            .Where(payment => !payment.IsVoided);
        if (hasPaymentMethodFilter)
        {
            receivablePaymentSource = receivablePaymentSource.Where(payment =>
                payment.PaymentMethodId.HasValue
                && paymentMethodIds.Contains(payment.PaymentMethodId.Value));
        }

        // A CxC payment can be split across several receivables; each allocation is the portion
        // imputed to one invoice. AmountUSD is the 4dp effective amount in Dual and AmountBsS the
        // local snapshot in Single.
        var allocationRows = await (
                from allocation in _context.CreditPaymentAllocations.AsNoTracking()
                join payment in receivablePaymentSource
                    on allocation.ReceivablePaymentId equals payment.Id
                join receivable in _context.Receivables.AsNoTracking()
                    on allocation.ReceivableId equals receivable.Id
                join sale in merchandiseSales on receivable.SaleId equals sale.Id
                where payment.ReceivedAtUtc >= fromUtc && payment.ReceivedAtUtc < toUtc
                select new RealizedCollectionRow
                {
                    SaleId = sale.Id,
                    AmountUsd = allocation.AmountUSD,
                    AmountLocal = allocation.AmountBsS
                })
            .ToListAsync(cancellationToken);

        var refundRows = await (
                from creditReturn in _context.CreditReturns.AsNoTracking()
                join sale in merchandiseSales on creditReturn.SaleId equals sale.Id
                where creditReturn.CreatedAtUtc >= fromUtc && creditReturn.CreatedAtUtc < toUtc
                select new RealizedRefundRow
                {
                    SaleId = sale.Id,
                    RefundedUsd = creditReturn.RefundedUSD,
                    RefundedBsS = creditReturn.RefundedBsS
                })
            .ToListAsync(cancellationToken);

        var phase2Events = await LoadPhase2RealizedReturnEventsAsync(
            merchandiseSales,
            fromUtc,
            toUtc,
            productIds,
            hasProductFilter,
            paymentMethodIds,
            hasPaymentMethodFilter,
            isSingle,
            cancellationToken);
        foreach (var ev in phase2Events)
        {
            refundRows.Add(new RealizedRefundRow
            {
                SaleId = ev.SaleId,
                RefundedUsd = ev.ReversedUsd,
                RefundedBsS = ev.ReversedBsS,
                IsPhase2Return = true,
                MermaCogs = ev.MermaCogs
            });
        }

        var collectionRows = salePaymentRows
            .Concat(saleChangeRows)
            .Concat(allocationRows)
            .Concat(cancelledSalePaymentRows)
            .Concat(cancelledSaleChangeRows)
            .ToList();
        var saleIds = collectionRows.Select(row => row.SaleId)
            .Concat(refundRows.Select(row => row.SaleId))
            .Distinct()
            .ToList();

        var metricsBySale = await LoadRealizedSaleMetricsAsync(
            saleIds,
            productIds,
            hasProductFilter,
            isSingle,
            cancellationToken);

        var knownCollected = 0m;
        var unknownCollected = 0m;
        var realizedCogs = 0m;

        foreach (var row in collectionRows)
        {
            if (!metricsBySale.TryGetValue(row.SaleId, out var metrics))
            {
                continue;
            }

            var amount = isSingle ? row.AmountLocal : row.AmountUsd;
            if (metrics.HasFullCoverage)
            {
                knownCollected += amount * metrics.PaymentShare;
                realizedCogs += metrics.CogsFor(amount);
            }
            else
            {
                unknownCollected += amount * metrics.PaymentShare;
            }
        }

        foreach (var refund in refundRows)
        {
            if (!metricsBySale.TryGetValue(refund.SaleId, out var metrics))
            {
                continue;
            }

            var amount = isSingle ? refund.RefundedBsS : refund.RefundedUsd;
            var attributedRefund = amount * metrics.RefundShare;
            if (metrics.HasFullCoverage)
            {
                knownCollected -= attributedRefund;
                if (refund.IsPhase2Return)
                {
                    realizedCogs -= metrics.CogsFor(amount);
                    realizedCogs += refund.MermaCogs;
                }
            }
            else
            {
                unknownCollected -= attributedRefund;
            }
        }

        var saleFeeRows = await (
                from payment in salePaymentSource
                join sale in filteredSales on payment.SaleId equals sale.Id
                where payment.CreatedAt >= fromUtc && payment.CreatedAt < toUtc
                select new RealizedFeeRow
                {
                    FeeUsd = payment.FeeAmountUsd,
                    FeeLocal = payment.FeeAmountLocal
                })
            .ToListAsync(cancellationToken);

        var receivableFeeRows = await receivablePaymentSource
            .Where(payment => payment.ReceivedAtUtc >= fromUtc && payment.ReceivedAtUtc < toUtc)
            .Select(payment => new RealizedFeeRow
            {
                FeeUsd = payment.FeeAmountUsd,
                FeeLocal = payment.FeeAmountLocal
            })
            .ToListAsync(cancellationToken);

        // S10: an issued sale cancelled inside the window reverses exactly the fees frozen on its
        // original SalePayments. Merchandise returns do not reverse the acquirer fee because the
        // electronic collection itself is not reversed.
        var feeReversalRows = await (
                from payment in salePaymentSource
                join sale in filteredSales on payment.SaleId equals sale.Id
                where sale.InvoiceNumber != null
                    && sale.CancelledAtUtc >= fromUtc
                    && sale.CancelledAtUtc < toUtc
                select new RealizedFeeRow
                {
                    FeeUsd = payment.FeeAmountUsd,
                    FeeLocal = payment.FeeAmountLocal
                })
            .ToListAsync(cancellationToken);

        // FxDifference is summed once per ReceivablePayment (not per allocation), stays an
        // informational realized line and obeys the same PaymentMethodIds filter as fees and
        // allocations. A ReceivablePayment without a method (legacy) is excluded when filtering.
        var fxRows = await receivablePaymentSource
            .Where(payment => payment.ReceivedAtUtc >= fromUtc && payment.ReceivedAtUtc < toUtc)
            .Select(payment => new RealizedFxRow
            {
                FxDifferenceBsS = payment.FxDifferenceBsS,
                PaymentRate = payment.PaymentRate
            })
            .ToListAsync(cancellationToken);

        // Informational reconciliation line: collected revenue already uses real payments net of
        // change, so the signed rounding adjustment is never subtracted again from realized profit.
        var grossSettlementQuery = filteredSales.Where(sale =>
            sale.SaleType == SaleType.Merchandise
            && sale.InvoiceNumber != null
            && sale.Date >= fromUtc
            && sale.Date < toUtc
            && (sale.CancelledAtUtc == null || sale.CancelledAtUtc >= fromUtc));
        var cancelledSettlementQuery = filteredSales.Where(sale =>
            sale.SaleType == SaleType.Merchandise
            && sale.InvoiceNumber != null
            && sale.CancelledAtUtc >= fromUtc
            && sale.CancelledAtUtc < toUtc
            && !_context.CreditReturns.Any(creditReturn =>
                creditReturn.SaleId == sale.Id
                && creditReturn.CreatedAtUtc >= fromUtc
                && creditReturn.CreatedAtUtc < toUtc));
        var settlementAdjustments =
            await LoadSettlementAdjustmentsSumAsync(grossSettlementQuery, isSingle, cancellationToken)
            - await LoadSettlementAdjustmentsSumAsync(cancelledSettlementQuery, isSingle, cancellationToken);

        var serviceCommissions = await LoadServiceCommissionsAsync(
            filteredSales, fromUtc, toUtc, isSingle, cancellationToken);
        var pettyCashExpenses = await LoadPettyCashExpensesAsync(
            fromUtc, toUtc, isSingle, cancellationToken);
        // P0 (S3): same global period cost as the accrued block. The realized engine does not
        // prune it by product or payment-method filters.
        var operatingExpenses = await LoadOperatingExpensesAsync(
            window, reportCurrency, cancellationToken);
        var fxDifference = fxRows.Sum(row => RealizedFx(row, isSingle));
        var paymentMethodFees = saleFeeRows.Sum(row => RealizedFee(row, isSingle))
            + receivableFeeRows.Sum(row => RealizedFee(row, isSingle))
            - feeReversalRows.Sum(row => RealizedFee(row, isSingle));

        var collectedRevenue = knownCollected + unknownCollected;
        var realizedGrossProfit = knownCollected - realizedCogs;
        var realizedGrossMarginPercent = knownCollected > 0m
            ? realizedGrossProfit / knownCollected * 100m
            : 0m;
        var netProfit = realizedGrossProfit + serviceCommissions + fxDifference
            - pettyCashExpenses - paymentMethodFees - operatingExpenses;
        var netMarginPercent = knownCollected > 0m
            ? netProfit / knownCollected * 100m
            : 0m;

        return new ProfitabilityRealizedDto
        {
            CollectedRevenue = collectedRevenue,
            SettlementAdjustments = settlementAdjustments,
            KnownCostCollectedRevenue = knownCollected,
            UnknownCostCollectedRevenue = unknownCollected,
            RealizedCogs = realizedCogs,
            RealizedGrossProfit = realizedGrossProfit,
            RealizedGrossMarginPercent = realizedGrossMarginPercent,
            ServiceCommissions = serviceCommissions,
            FxDifference = fxDifference,
            PettyCashExpenses = pettyCashExpenses,
            PaymentMethodFees = paymentMethodFees,
            OperatingExpenses = operatingExpenses,
            NetProfit = netProfit,
            NetMarginPercent = netMarginPercent
        };
    }

    private static RealizedSaleMetrics BuildRealizedSaleMetrics(
        RealizedSaleRow sale,
        IReadOnlyList<RealizedSaleItemRow> items,
        IReadOnlyList<RealizedReturnItemRow> returnItems,
        IReadOnlyDictionary<int, decimal> returnedQuantityBySaleItem,
        IReadOnlyList<int> productIds,
        bool hasProductFilter,
        bool isSingle,
        bool isFullySettled,
        bool hasReceivable)
    {
        var saleAmount = isSingle
            ? sale.TotalBsS
            : PricingCalculator.EffectiveUsdFromBsS(sale.TotalBsS, sale.AppliedRate, sale.TotalUSD);

        // Sale-level coverage: a sale without item rows has no historical cost evidence and is
        // reported as unknown instead of fabricating a 100% margin (F2-S8).
        var hasFullCoverage = items.Count > 0
            && items.All(item => isSingle ? item.UnitCostLocal is > 0m : item.UnitCostUSD is > 0m);

        var netCogs = 0m;
        var selectedCogs = 0m;
        var selectedGrossRevenue = 0m;
        var productIdSet = hasProductFilter
            ? (productIds as HashSet<int> ?? productIds.ToHashSet())
            : null;

        foreach (var item in items)
        {
            returnedQuantityBySaleItem.TryGetValue(item.Id, out var returnedQuantity);
            var netQuantity = item.Quantity - returnedQuantity;
            var unitCost = isSingle ? item.UnitCostLocal : item.UnitCostUSD;
            if (unitCost is > 0m)
            {
                var itemCogs = unitCost.Value * netQuantity;
                netCogs += itemCogs;
                if (!hasProductFilter || productIdSet!.Contains(item.ProductId))
                {
                    selectedCogs += itemCogs;
                }
            }

            if (!hasProductFilter || productIdSet!.Contains(item.ProductId))
            {
                selectedGrossRevenue += isSingle ? item.SubtotalBsS : item.Subtotal;
            }
        }

        var productIdBySaleItem = items.ToDictionary(item => item.Id, item => item.ProductId);
        var totalReturnedRevenue = 0m;
        var selectedReturnedRevenue = 0m;

        foreach (var returnItem in returnItems)
        {
            // Returned revenue is the invoice's frozen net-revenue basis: USD in Dual, and the
            // sale's AppliedRate in Single. CreditReturn.RefundRate is the latest payment rate
            // used for the cash refund and can differ from the sale snapshot, so it must not
            // revalue the returned invoice line.
            var returnedRevenue = isSingle
                ? returnItem.AmountUSD * sale.AppliedRate
                : returnItem.AmountUSD;
            totalReturnedRevenue += returnedRevenue;

            if (!hasProductFilter)
            {
                selectedReturnedRevenue += returnedRevenue;
            }
            else if (productIdBySaleItem.TryGetValue(returnItem.SaleItemId, out var productId)
                && productIdSet!.Contains(productId))
            {
                selectedReturnedRevenue += returnedRevenue;
            }
        }

        var netTotal = saleAmount - totalReturnedRevenue;

        // The payment share uses the original selected revenue against the original invoice
        // amount (before returns), while the returned revenue is subtracted separately through
        // refundShare. Prorating the payment by net selected revenue would double-count the
        // return and make a fully returned selected product go negative. Without a product filter
        // the whole collection belongs to the sale (share 1) so payments and refunds cancel in
        // the same bucket.
        var paymentShare = !hasProductFilter
            ? 1m
            : saleAmount > 0m
                ? selectedGrossRevenue / saleAmount
                : 0m;

        var cogsBasis = hasProductFilter ? selectedCogs : netCogs;
        // Fully settled cash sales recognize 100% of the delivered COGS even when the real
        // collection differs from the nominal invoice because of cash rounding forgiveness or
        // retained cents (e.g. 757 collected on a 763 invoice). Proration by nominal total stays
        // only for credit sales with open debt, where collections are genuinely partial.
        var effectiveRoundingAdjustment = 0m;
        if (isFullySettled && !hasReceivable)
        {
            effectiveRoundingAdjustment = sale.RoundingAdjustment;
            if (effectiveRoundingAdjustment == 0m
                && sale.FinalPaidAmountBsS > 0m
                && sale.FinalPaidAmountBsS < sale.TotalBsS)
            {
                // Legacy tolerance settlements predate the persisted rounding column; their
                // final paid amount documents the real forgiveness.
                effectiveRoundingAdjustment = sale.FinalPaidAmountBsS - sale.TotalBsS;
            }
        }

        var settlementNetTotal = netTotal
            + SettlementAdjustment(effectiveRoundingAdjustment, sale.AppliedRate, isSingle);

        // With a product filter the refund is allocated by the returned item revenue share of the
        // selected products. A pure overpayment refund (no returned item revenue) has no product
        // basis and allocates 0; without a filter the full refund is a cash outflow.
        var refundShare = !hasProductFilter
            ? 1m
            : totalReturnedRevenue > 0m
                ? selectedReturnedRevenue / totalReturnedRevenue
                : 0m;

        // F2-S3: a fully returned invoice has NetTotal <= 0 and no realized CMV.
        return new RealizedSaleMetrics(
            hasFullCoverage,
            paymentShare,
            hasFullCoverage && settlementNetTotal > 0m ? cogsBasis : 0m,
            hasFullCoverage && settlementNetTotal > 0m ? settlementNetTotal : 0m,
            refundShare);
    }

    private static decimal RealizedFee(RealizedFeeRow row, bool isSingle)
    {
        return isSingle ? row.FeeLocal : row.FeeUsd;
    }

    private static decimal RealizedFx(RealizedFxRow row, bool isSingle)
    {
        if (isSingle)
        {
            return row.FxDifferenceBsS;
        }

        if (row.PaymentRate <= 0m)
        {
            return 0m;
        }

        return Math.Round(row.FxDifferenceBsS / row.PaymentRate, 4, MidpointRounding.AwayFromZero);
    }

    private async Task<List<Phase2RealizedReturnEvent>> LoadPhase2RealizedReturnEventsAsync(
        IQueryable<Sale> merchandiseSales,
        DateTime fromUtc,
        DateTime toUtc,
        IReadOnlyList<int> productIds,
        bool hasProductFilter,
        IReadOnlyList<int> paymentMethodIds,
        bool hasPaymentMethodFilter,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        var baseQuery =
            from sr in _context.SalesReturns.AsNoTracking()
            join sale in merchandiseSales on sr.OriginalOrderId equals sale.Id
            where sr.CreatedAtUtc >= fromUtc && sr.CreatedAtUtc < toUtc
            select new
            {
                sr.Id,
                sr.OriginalOrderId,
                sr.CreatedAtUtc,
                sr.CreditNoteGeneratedBsS,
                sr.ExchangeAppliedBsS,
                sr.TotalReturnedUsd,
                sr.CxcDebtReducedUsd,
                sr.ResolutionType,
                sr.RefundedUsd,
                sr.RefundedLocal,
                sr.OriginalExchangeRate,
                SaleAppliedRate = sale.AppliedRate
            };

        if (hasPaymentMethodFilter)
        {
            baseQuery = baseQuery.Where(sr =>
                _context.SalePayments.AsNoTracking().Any(sp =>
                    sp.SaleId == sr.OriginalOrderId
                    && sp.PaymentMethodId.HasValue
                    && paymentMethodIds.Contains(sp.PaymentMethodId.Value))
                || (from allocation in _context.CreditPaymentAllocations.AsNoTracking()
                    join receivable in _context.Receivables.AsNoTracking() on allocation.ReceivableId equals receivable.Id
                    join recPayment in _context.ReceivablePayments.AsNoTracking() on allocation.ReceivablePaymentId equals recPayment.Id
                    where receivable.SaleId == sr.OriginalOrderId
                        && !recPayment.IsVoided
                        && recPayment.PaymentMethodId.HasValue
                        && paymentMethodIds.Contains(recPayment.PaymentMethodId.Value)
                    select allocation.Id).Any());
        }

        var returnHeaders = await baseQuery.ToListAsync(cancellationToken);
        if (returnHeaders.Count == 0)
        {
            return new List<Phase2RealizedReturnEvent>();
        }

        var returnIds = returnHeaders.Select(r => r.Id).ToList();
        var mermaQuery =
            from returnItem in _context.SalesReturnItems.AsNoTracking()
            join saleItem in _context.SaleItems.AsNoTracking()
                on returnItem.OriginalOrderItemId equals saleItem.Id
            where returnIds.Contains(returnItem.SalesReturnId)
                && returnItem.DamagedMermaQty > 0m
            select new
            {
                returnItem.SalesReturnId,
                saleItem.ProductId,
                returnItem.DamagedMermaQty,
                saleItem.UnitCostUSD,
                saleItem.UnitCostLocal
            };

        if (hasProductFilter)
        {
            mermaQuery = mermaQuery.Where(row => productIds.Contains(row.ProductId));
        }

        var mermaRows = await mermaQuery.ToListAsync(cancellationToken);
        var mermaCogsByReturnId = new Dictionary<int, decimal>();
        foreach (var row in mermaRows)
        {
            decimal? unitCost = isSingle ? row.UnitCostLocal : row.UnitCostUSD;
            if (unitCost is not > 0m)
            {
                continue;
            }

            mermaCogsByReturnId[row.SalesReturnId] =
                mermaCogsByReturnId.GetValueOrDefault(row.SalesReturnId) + (row.DamagedMermaQty * unitCost.Value);
        }

        var events = new List<Phase2RealizedReturnEvent>(returnHeaders.Count);
        foreach (var sr in returnHeaders)
        {
            decimal reversedBsS = sr.CreditNoteGeneratedBsS + sr.ExchangeAppliedBsS;
            decimal fallbackUsd = Math.Max(0m, sr.TotalReturnedUsd - sr.CxcDebtReducedUsd);
            decimal effectiveRate = sr.OriginalExchangeRate > 0m ? sr.OriginalExchangeRate : sr.SaleAppliedRate;
            decimal reversedUsd = reversedBsS > 0m
                ? PricingCalculator.EffectiveUsdFromBsS(reversedBsS, effectiveRate, fallbackUsd)
                : 0m;

            // Money Refund Wave 1: third disjoint reversal term, strictly for money-refund
            // (resolution 3) returns. The persisted RefundedUsd/RefundedLocal snapshot is
            // added as-is (never reconverted); Accrued profitability is untouched.
            if (sr.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund)
            {
                reversedUsd += sr.RefundedUsd;
                reversedBsS += sr.RefundedLocal;
            }

            decimal mermaCogs = mermaCogsByReturnId.GetValueOrDefault(sr.Id);

            if (reversedBsS == 0m && reversedUsd == 0m && mermaCogs == 0m)
            {
                continue;
            }

            events.Add(new Phase2RealizedReturnEvent(
                sr.OriginalOrderId,
                sr.CreatedAtUtc,
                reversedUsd,
                reversedBsS,
                mermaCogs));
        }

        return events;
    }

    private sealed record Phase2RealizedReturnEvent(
        int SaleId,
        DateTime EventAtUtc,
        decimal ReversedUsd,
        decimal ReversedBsS,
        decimal MermaCogs);

    private sealed record RealizedSaleMetrics(
        bool HasFullCoverage,
        decimal PaymentShare,
        decimal CogsBasis,
        decimal CogsDenominator,
        decimal RefundShare)
    {
        // Multiply first, divide last: a fully settled sale (757 collected * 500 / 757) yields
        // exactly 500.00 COGS without decimal-context dust from a precomputed share quotient.
        public decimal CogsFor(decimal amount)
            => CogsDenominator > 0m ? amount * CogsBasis / CogsDenominator : 0m;
    }

    private sealed class RealizedCollectionRow
    {
        public int SaleId { get; init; }

        public decimal AmountUsd { get; init; }

        public decimal AmountLocal { get; init; }
    }

    private sealed class RealizedRefundRow
    {
        public int SaleId { get; init; }

        public decimal RefundedUsd { get; init; }

        public decimal RefundedBsS { get; init; }

        public bool IsPhase2Return { get; init; }

        public decimal MermaCogs { get; init; }
    }

    private sealed class RealizedSaleRow
    {
        public int Id { get; init; }

        public decimal TotalUSD { get; init; }

        public decimal TotalBsS { get; init; }

        public decimal AppliedRate { get; init; }

        public decimal RoundingAdjustment { get; init; }

        public decimal FinalPaidAmountBsS { get; init; }
    }

    private sealed class RealizedSaleItemRow
    {
        public int Id { get; init; }

        public int SaleId { get; init; }

        public int ProductId { get; init; }

        public decimal Quantity { get; init; }

        public decimal Subtotal { get; init; }

        public decimal SubtotalBsS { get; init; }

        public decimal? UnitCostUSD { get; init; }

        public decimal? UnitCostLocal { get; init; }
    }

    private sealed class RealizedReturnItemRow
    {
        public int SaleId { get; init; }

        public int SaleItemId { get; init; }

        public decimal Quantity { get; init; }

        public decimal RecoveredCostQuantity { get; init; }

        public decimal AmountUSD { get; init; }
    }

    private sealed class RealizedFeeRow
    {
        public decimal FeeUsd { get; init; }

        public decimal FeeLocal { get; init; }
    }

    private sealed class RealizedFxRow
    {
        public decimal FxDifferenceBsS { get; init; }

        public decimal PaymentRate { get; init; }
    }
}
