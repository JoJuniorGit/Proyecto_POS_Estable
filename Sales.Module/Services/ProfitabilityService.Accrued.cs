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
/// Paso 14 (F2-WU2, F2-S2): motor devengado. Todos los cortes son comparaciones directas
/// <c>&gt;= fromUtc</c> / <c>&lt; toUtc</c> sobre columnas indexadas; no se usan funciones SQL de
/// fecha. En Dual el reporte se expresa en USD con la inversa efectiva de la venta; en Single se
/// usan los snapshots locales (TotalBsS/SubtotalBsS, UnitCostLocal, CommissionAmountLocal,
/// FeeAmountLocal, AmountBsS).
/// </summary>
public partial class ProfitabilityService
{
    private async Task<AccruedResult> BuildAccruedAsync(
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

        var filteredSales = ApplySaleFilters(_context.Sales.AsNoTracking(), filter);

        var grossSalesQuery = filteredSales.Where(sale =>
            sale.SaleType == SaleType.Merchandise
            // F2-S2: InvoiceNumber is the immutable discriminator between an issued sale and a
            // Pending/OnHold order. Status cannot be used because a completed sale that is later
            // cancelled keeps its invoice but changes Status, which would drop it from gross
            // sales while the cancellation line still subtracts it.
            && sale.InvoiceNumber != null
            && sale.Date >= fromUtc
            && sale.Date < toUtc
            && (sale.CancelledAtUtc == null || sale.CancelledAtUtc >= fromUtc));

        // A sale issued before the period and cancelled inside it is not part of gross sales, but
        // its reversal belongs to the event period (same accrual rule as returns). A sale whose
        // cancellation is itself caused by a credit return is represented by the Returns line, so
        // it is excluded here to avoid subtracting the same event twice.
        var cancelledSalesQuery = filteredSales.Where(sale =>
            sale.SaleType == SaleType.Merchandise
            && sale.InvoiceNumber != null
            && sale.CancelledAtUtc >= fromUtc
            && sale.CancelledAtUtc < toUtc
            && !_context.CreditReturns.Any(creditReturn =>
                creditReturn.SaleId == sale.Id
                && creditReturn.CreatedAtUtc >= fromUtc
                && creditReturn.CreatedAtUtc < toUtc));

        var merchandiseSalesQuery = filteredSales.Where(sale => sale.SaleType == SaleType.Merchandise);

        // S1 (#13): loaders return provider-aggregated summaries (see IsSqliteProvider); only
        // SQLite falls back to projected decimal reads summed in C#.
        var grossItems = await LoadSaleItemsSummaryAsync(
            grossSalesQuery, productIds, hasProductFilter, isSingle, cancellationToken);
        var returnItems = await LoadReturnItemsSummaryAsync(
            merchandiseSalesQuery, fromUtc, toUtc, productIds, hasProductFilter, isSingle, cancellationToken);
        var cancelledItems = await LoadSaleItemsSummaryAsync(
            cancelledSalesQuery, productIds, hasProductFilter, isSingle, cancellationToken);

        var revenue = AggregateItemRevenue(grossItems, returnItems, cancelledItems);

        var grossSales = hasProductFilter
            ? grossItems.RevenueTotal
            : await LoadSaleAmountsSumAsync(grossSalesQuery, isSingle, cancellationToken);
        var cancellations = hasProductFilter
            ? cancelledItems.RevenueTotal
            : await LoadSaleAmountsSumAsync(cancelledSalesQuery, isSingle, cancellationToken);
        var returns = hasProductFilter
            ? returnItems.AmountTotal
            : await LoadReturnAmountsSumAsync(merchandiseSalesQuery, fromUtc, toUtc, isSingle, cancellationToken);
        var grossSettlementAdjustments = await LoadSettlementAdjustmentsSumAsync(
            grossSalesQuery, isSingle, cancellationToken);
        var cancelledSettlementAdjustments = await LoadSettlementAdjustmentsSumAsync(
            cancelledSalesQuery, isSingle, cancellationToken);
        var settlementAdjustments = grossSettlementAdjustments - cancelledSettlementAdjustments;

        var serviceCommissions = await LoadServiceCommissionsAsync(
            filteredSales, fromUtc, toUtc, isSingle, cancellationToken);
        var pettyCashExpenses = await LoadPettyCashExpensesAsync(
            fromUtc, toUtc, isSingle, cancellationToken);
        // P0 (S3): monthly operating expenses are a global period cost, prorated by active
        // calendar days. Product/payment-method filters never prune this line.
        var operatingExpenses = await LoadOperatingExpensesAsync(
            window, reportCurrency, cancellationToken);
        // F2-WU4: the method filter must reach the fee headline so a method-filtered report
        // reconciles with the realized/breakdown semantics. Without a filter the behavior is
        // unchanged.
        var paymentMethodIds = filter.PaymentMethodIds ?? Array.Empty<int>();
        var hasPaymentMethodFilter = paymentMethodIds.Count > 0;
        var feeSummary = await LoadFeeSummaryAsync(
            fromUtc, toUtc, paymentMethodIds, hasPaymentMethodFilter, isSingle, cancellationToken);
        var reversalFeeAmount = await LoadFeeReversalFeeSumAsync(
            fromUtc, toUtc, paymentMethodIds, hasPaymentMethodFilter, isSingle, cancellationToken);

        var paymentMethodFees = feeSummary.FeeAmount - reversalFeeAmount;
        var fxDifference = feeSummary.FxDifference;

        var netSales = grossSales - cancellations - returns + settlementAdjustments;
        var grossProfit = revenue.KnownRevenue - revenue.KnownCogs + settlementAdjustments;
        var netProfit = grossProfit + serviceCommissions - pettyCashExpenses - paymentMethodFees
            - operatingExpenses;
        var grossMarginPercent = revenue.KnownRevenue > 0m
            ? grossProfit / revenue.KnownRevenue * 100m
            : 0m;
        var netMarginPercent = revenue.KnownRevenue > 0m
            ? netProfit / revenue.KnownRevenue * 100m
            : 0m;

        var totalRevenue = revenue.KnownRevenue + revenue.UnknownRevenue;
        var costCoveragePercent = totalRevenue > 0m
            ? revenue.KnownRevenue / totalRevenue * 100m
            : 0m;

        // Cash payments have no acquirer fee by definition and never dilute fee coverage; the
        // fee summary already excludes them from the known/unknown coverage amounts.
        var feePaymentAmount = feeSummary.KnownFeePaymentAmount + feeSummary.UnknownFeePaymentAmount;
        var feeCoveragePercent = feePaymentAmount > 0m
            ? feeSummary.KnownFeePaymentAmount / feePaymentAmount * 100m
            : 0m;

        return new AccruedResult(
            new ProfitabilityAccruedDto
            {
                GrossSales = grossSales,
                Cancellations = cancellations,
                Returns = returns,
                SettlementAdjustments = settlementAdjustments,
                NetSales = netSales,
                KnownCostRevenue = revenue.KnownRevenue,
                UnknownCostRevenue = revenue.UnknownRevenue,
                Cogs = revenue.KnownCogs,
                GrossProfit = grossProfit,
                GrossMarginPercent = grossMarginPercent,
                ServiceCommissions = serviceCommissions,
                FxDifferenceInformational = fxDifference,
                PettyCashExpenses = pettyCashExpenses,
                PaymentMethodFees = paymentMethodFees,
                OperatingExpenses = operatingExpenses,
                NetProfit = netProfit,
                NetMarginPercent = netMarginPercent
            },
            new ProfitabilityCoverageDto
            {
                CostCoveragePercent = costCoveragePercent,
                KnownCostRevenue = revenue.KnownRevenue,
                KnownCogs = revenue.KnownCogs,
                UnknownCostRevenue = revenue.UnknownRevenue,
                UnknownCostLinesCount = revenue.UnknownLinesCount,
                FeeCoveragePercent = feeCoveragePercent,
                KnownFeePaymentAmount = feeSummary.KnownFeePaymentAmount,
                UnknownFeePaymentAmount = feeSummary.UnknownFeePaymentAmount,
                UnknownFeePaymentsCount = feeSummary.UnknownFeePaymentsCount
            });
    }

    private static IQueryable<Sale> ApplySaleFilters(IQueryable<Sale> query, ProfitabilityFilterDto filter)
    {
        if (filter.CashierId.HasValue)
        {
            query = query.Where(sale => sale.CashierId == filter.CashierId.Value);
        }

        if (!string.IsNullOrWhiteSpace(filter.PriceListType))
        {
            query = query.Where(sale => sale.PriceListType == filter.PriceListType);
        }

        if (filter.SaleType.HasValue)
        {
            query = query.Where(sale => sale.SaleType == filter.SaleType.Value);
        }

        return query;
    }

    // S1 (#13): EF SQLite throws NotSupportedException on decimal SUM, so only SQLite falls
    // back to projected decimal reads summed in C#. ProviderName matches the SalesDbContext
    // SQLite convention; Sales.Module does not reference the Sqlite EF package, so the
    // IsSqlite() extension is unavailable here. PostgreSQL/InMemory aggregate in the provider.
    private bool IsSqliteProvider => _context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite";

    // The 2-arg Math.Round(decimal, digits) translates to PostgreSQL round(numeric, digits)
    // (half away from zero, matching the guarded quotients); the 3-arg overload does not
    // translate. InMemory executes aggregates in C#, where 2-arg is ToEven, so InMemory keeps
    // the explicit AwayFromZero overload for exact parity.
    private bool IsInMemoryProvider => _context.Database.ProviderName?.Contains("InMemory", StringComparison.OrdinalIgnoreCase) == true;

    private async Task<decimal> LoadSaleAmountsSumAsync(
        IQueryable<Sale> salesQuery,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        if (IsSqliteProvider)
        {
            var rows = await salesQuery
                .Select(sale => new SaleAmountRow
                {
                    TotalUSD = sale.TotalUSD,
                    TotalBsS = sale.TotalBsS,
                    AppliedRate = sale.AppliedRate
                })
                .ToListAsync(cancellationToken);
            return rows.Sum(row => SaleAmount(row, isSingle));
        }

        if (isSingle)
        {
            return await salesQuery.SumAsync(sale => (decimal?)sale.TotalBsS, cancellationToken) ?? 0m;
        }

        if (IsInMemoryProvider)
        {
            return await salesQuery.SumAsync(sale => (decimal?)(sale.TotalBsS > 0m && sale.AppliedRate > 0m
                ? Math.Round(sale.TotalBsS / sale.AppliedRate, 4, MidpointRounding.AwayFromZero)
                : sale.TotalUSD), cancellationToken) ?? 0m;
        }

        return await salesQuery.SumAsync(sale => (decimal?)(sale.TotalBsS > 0m && sale.AppliedRate > 0m
            ? Math.Round(sale.TotalBsS / sale.AppliedRate, 4)
            : sale.TotalUSD), cancellationToken) ?? 0m;
    }

    /// <summary>
    /// Converts a persisted Bs.S rounding adjustment into the report currency: Single sums local
    /// snapshots directly; Dual uses the immutable sale rate (negative forgiveness keeps its sign).
    /// </summary>
    private static decimal SettlementAdjustment(decimal roundingAdjustment, decimal appliedRate, bool isSingle)
    {
        if (roundingAdjustment == 0m)
        {
            return 0m;
        }

        if (isSingle)
        {
            return roundingAdjustment;
        }

        return appliedRate > 0m
            ? PricingCalculator.ToUSD(roundingAdjustment, appliedRate, decimals: 4)
            : 0m;
    }

    /// <summary>
    /// Signed <c>Sale.RoundingAdjustment</c> of the qualifying issued sales. Sales backed by a CxC
    /// receivable are excluded: credit checkout stores the financed remainder in that column, not
    /// a cash rounding residual, and counting it would manufacture a phantom loss.
    /// </summary>
    private async Task<decimal> LoadSettlementAdjustmentsSumAsync(
        IQueryable<Sale> salesQuery,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        var eligibleQuery = salesQuery.Where(sale =>
            !_context.Receivables.Any(receivable => receivable.SaleId == sale.Id));

        if (IsSqliteProvider)
        {
            var rows = await eligibleQuery
                .Select(sale => new SaleAmountRow
                {
                    RoundingAdjustment = sale.RoundingAdjustment,
                    AppliedRate = sale.AppliedRate
                })
                .ToListAsync(cancellationToken);
            return rows.Sum(row => SettlementAdjustment(row.RoundingAdjustment, row.AppliedRate, isSingle));
        }

        if (isSingle)
        {
            return await eligibleQuery.SumAsync(sale => (decimal?)sale.RoundingAdjustment, cancellationToken) ?? 0m;
        }

        if (IsInMemoryProvider)
        {
            return await eligibleQuery.SumAsync(sale => (decimal?)(sale.AppliedRate > 0m
                ? Math.Round(sale.RoundingAdjustment / sale.AppliedRate, 4, MidpointRounding.AwayFromZero)
                : 0m), cancellationToken) ?? 0m;
        }

        return await eligibleQuery.SumAsync(sale => (decimal?)(sale.AppliedRate > 0m
            ? Math.Round(sale.RoundingAdjustment / sale.AppliedRate, 4)
            : 0m), cancellationToken) ?? 0m;
    }

    private async Task<ItemSummary> LoadSaleItemsSummaryAsync(
        IQueryable<Sale> salesQuery,
        IReadOnlyList<int> productIds,
        bool hasProductFilter,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        var query =
            from sale in salesQuery
            join item in _context.SaleItems.AsNoTracking() on sale.Id equals item.SaleId
            select new SaleItemCostRow
            {
                Id = item.Id,
                ProductId = item.ProductId,
                Quantity = item.Quantity,
                Subtotal = item.Subtotal,
                SubtotalBsS = item.SubtotalBsS,
                UnitCostUSD = item.UnitCostUSD,
                UnitCostLocal = item.UnitCostLocal
            };

        if (hasProductFilter)
        {
            query = query.Where(row => productIds.Contains(row.ProductId));
        }

        if (IsSqliteProvider)
        {
            var rows = await query.ToListAsync(cancellationToken);
            return SummarizeSaleItems(rows, isSingle);
        }

        var groups = await query
            .GroupBy(row => (isSingle ? row.UnitCostLocal : row.UnitCostUSD) > 0m)
            .Select(group => new SaleItemGroupSummary
            {
                Known = group.Key,
                Revenue = group.Sum(row => (decimal?)(isSingle ? row.SubtotalBsS : row.Subtotal)) ?? 0m,
                Cogs = group.Sum(row => (decimal?)(((isSingle ? row.UnitCostLocal : row.UnitCostUSD) ?? 0m) * row.Quantity)) ?? 0m,
                Count = group.Count()
            })
            .ToListAsync(cancellationToken);

        return new ItemSummary(
            groups.Where(group => group.Known).Sum(group => group.Revenue),
            groups.Where(group => !group.Known).Sum(group => group.Revenue),
            groups.Where(group => group.Known).Sum(group => group.Cogs),
            groups.Where(group => !group.Known).Sum(group => group.Count));
    }

    private static ItemSummary SummarizeSaleItems(IReadOnlyList<SaleItemCostRow> rows, bool isSingle)
    {
        var knownRevenue = 0m;
        var unknownRevenue = 0m;
        var knownCogs = 0m;
        var unknownLinesCount = 0;

        foreach (var item in rows)
        {
            var revenue = ItemRevenue(item, isSingle);
            if (HasKnownCost(item.UnitCostUSD, item.UnitCostLocal, isSingle))
            {
                knownRevenue += revenue;
                knownCogs += UnitCost(item.UnitCostUSD, item.UnitCostLocal, isSingle) * item.Quantity;
            }
            else
            {
                unknownRevenue += revenue;
                unknownLinesCount++;
            }
        }

        return new ItemSummary(knownRevenue, unknownRevenue, knownCogs, unknownLinesCount);
    }

    private async Task<decimal> LoadReturnAmountsSumAsync(
        IQueryable<Sale> merchandiseSalesQuery,
        DateTime fromUtc,
        DateTime toUtc,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        var creditReturnsQuery =
            from creditReturn in _context.CreditReturns.AsNoTracking()
            join sale in merchandiseSalesQuery on creditReturn.SaleId equals sale.Id
            where creditReturn.CreatedAtUtc >= fromUtc && creditReturn.CreatedAtUtc < toUtc
            select new ReturnAmountRow
            {
                ReturnedUSD = creditReturn.ReturnedUSD,
                ReturnedBsS = null,
                AppliedRate = sale.AppliedRate
            };

        var salesReturnsQuery =
            from salesReturn in _context.SalesReturns.AsNoTracking()
            join sale in merchandiseSalesQuery on salesReturn.OriginalOrderId equals sale.Id
            where salesReturn.CreatedAtUtc >= fromUtc && salesReturn.CreatedAtUtc < toUtc
            select new ReturnAmountRow
            {
                ReturnedUSD = salesReturn.TotalReturnedUsd,
                ReturnedBsS = salesReturn.TotalReturnedBsS,
                AppliedRate = sale.AppliedRate
            };

        if (IsSqliteProvider)
        {
            var rows = await creditReturnsQuery.ToListAsync(cancellationToken);
            rows.AddRange(await salesReturnsQuery.ToListAsync(cancellationToken));
            return rows.Sum(row => ReturnAmount(row, isSingle));
        }

        if (isSingle)
        {
            // Credit returns have no Bs.S snapshot (ReturnedBsS is null by projection), so the
            // legacy rule multiplies by the sale snapshot rate; SalesReturn headers carry the
            // exact TotalReturnedBsS.
            var creditReturns = await creditReturnsQuery.SumAsync(
                row => (decimal?)(row.ReturnedUSD * row.AppliedRate), cancellationToken) ?? 0m;
            var salesReturns = await salesReturnsQuery.SumAsync(
                row => (decimal?)row.ReturnedBsS, cancellationToken) ?? 0m;
            return creditReturns + salesReturns;
        }

        var creditReturnsDual = await creditReturnsQuery.SumAsync(row => (decimal?)row.ReturnedUSD, cancellationToken) ?? 0m;
        var salesReturnsDual = await salesReturnsQuery.SumAsync(row => (decimal?)row.ReturnedUSD, cancellationToken) ?? 0m;
        return creditReturnsDual + salesReturnsDual;
    }

    private async Task<ReturnItemSummary> LoadReturnItemsSummaryAsync(
        IQueryable<Sale> merchandiseSalesQuery,
        DateTime fromUtc,
        DateTime toUtc,
        IReadOnlyList<int> productIds,
        bool hasProductFilter,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        var legacyQuery =
            from returnItem in _context.CreditReturnItems.AsNoTracking()
            join creditReturn in _context.CreditReturns.AsNoTracking()
                on returnItem.CreditReturnId equals creditReturn.Id
            join sale in merchandiseSalesQuery on creditReturn.SaleId equals sale.Id
            join saleItem in _context.SaleItems.AsNoTracking()
                on returnItem.SaleItemId equals saleItem.Id
            where creditReturn.CreatedAtUtc >= fromUtc && creditReturn.CreatedAtUtc < toUtc
            select new ReturnItemRow
            {
                SaleItemId = returnItem.SaleItemId,
                ProductId = saleItem.ProductId,
                Quantity = returnItem.Quantity,
                RecoveredCostQuantity = returnItem.Quantity,
                AmountUSD = returnItem.AmountUSD,
                AmountBsS = null,
                AppliedRate = sale.AppliedRate,
                ItemQuantity = saleItem.Quantity,
                ItemSubtotal = saleItem.Subtotal,
                ItemSubtotalBsS = saleItem.SubtotalBsS,
                UnitCostUSD = saleItem.UnitCostUSD,
                UnitCostLocal = saleItem.UnitCostLocal
            };

        var phase2Query =
            from returnItem in _context.SalesReturnItems.AsNoTracking()
            join salesReturn in _context.SalesReturns.AsNoTracking()
                on returnItem.SalesReturnId equals salesReturn.Id
            join sale in merchandiseSalesQuery on salesReturn.OriginalOrderId equals sale.Id
            join saleItem in _context.SaleItems.AsNoTracking()
                on returnItem.OriginalOrderItemId equals saleItem.Id
            where salesReturn.CreatedAtUtc >= fromUtc && salesReturn.CreatedAtUtc < toUtc
            select new ReturnItemRow
            {
                SaleItemId = returnItem.OriginalOrderItemId,
                ProductId = saleItem.ProductId,
                Quantity = returnItem.GoodConditionQty + returnItem.DamagedMermaQty + returnItem.CustodyReleasedQty,
                RecoveredCostQuantity = returnItem.GoodConditionQty + returnItem.CustodyReleasedQty,
                AmountUSD = returnItem.LineTotalUsd,
                AmountBsS = returnItem.LineTotalBsS,
                AppliedRate = sale.AppliedRate,
                ItemQuantity = saleItem.Quantity,
                ItemSubtotal = saleItem.Subtotal,
                ItemSubtotalBsS = saleItem.SubtotalBsS,
                UnitCostUSD = saleItem.UnitCostUSD,
                UnitCostLocal = saleItem.UnitCostLocal
            };

        if (hasProductFilter)
        {
            legacyQuery = legacyQuery.Where(row => productIds.Contains(row.ProductId));
            phase2Query = phase2Query.Where(row => productIds.Contains(row.ProductId));
        }

        if (IsSqliteProvider)
        {
            var rows = await legacyQuery.ToListAsync(cancellationToken);
            rows.AddRange(await phase2Query.ToListAsync(cancellationToken));
            return SummarizeReturnItems(rows, isSingle);
        }

        var legacyGroups = await GroupReturnItemRowsAsync(legacyQuery, isSingle, cancellationToken);
        var phase2Groups = await GroupReturnItemRowsAsync(phase2Query, isSingle, cancellationToken);
        var groups = legacyGroups.Concat(phase2Groups);

        return new ReturnItemSummary(
            groups.Where(group => group.Known).Sum(group => group.Revenue),
            groups.Where(group => !group.Known).Sum(group => group.Revenue),
            groups.Where(group => group.Known).Sum(group => group.Cogs),
            groups.Sum(group => group.Amount));
    }

    private static async Task<List<ReturnItemGroupSummary>> GroupReturnItemRowsAsync(
        IQueryable<ReturnItemRow> query,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        return await query
            .GroupBy(row => (isSingle ? row.UnitCostLocal : row.UnitCostUSD) > 0m)
            .Select(group => new ReturnItemGroupSummary
            {
                Known = group.Key,
                Revenue = group.Sum(row => (decimal?)(row.ItemQuantity > 0m
                    ? (isSingle ? row.ItemSubtotalBsS : row.ItemSubtotal) * (row.Quantity / row.ItemQuantity)
                    : 0m)) ?? 0m,
                Cogs = group.Sum(row => (decimal?)(((isSingle ? row.UnitCostLocal : row.UnitCostUSD) ?? 0m) * row.RecoveredCostQuantity)) ?? 0m,
                Amount = group.Sum(row => (decimal?)(isSingle ? (row.AmountBsS ?? row.AmountUSD * row.AppliedRate) : row.AmountUSD)) ?? 0m
            })
            .ToListAsync(cancellationToken);
    }

    private static ReturnItemSummary SummarizeReturnItems(IReadOnlyList<ReturnItemRow> rows, bool isSingle)
    {
        var knownRevenueReduction = 0m;
        var unknownRevenueReduction = 0m;
        var knownCogsReduction = 0m;
        var amountTotal = 0m;

        foreach (var row in rows)
        {
            var revenue = ReturnItemRevenue(row, isSingle);
            if (HasKnownCost(row.UnitCostUSD, row.UnitCostLocal, isSingle))
            {
                knownRevenueReduction += revenue;
                knownCogsReduction += UnitCost(row.UnitCostUSD, row.UnitCostLocal, isSingle) * row.RecoveredCostQuantity;
            }
            else
            {
                unknownRevenueReduction += revenue;
            }

            amountTotal += ReturnAmount(row, isSingle);
        }

        return new ReturnItemSummary(knownRevenueReduction, unknownRevenueReduction, knownCogsReduction, amountTotal);
    }

    private async Task<decimal> LoadServiceCommissionsAsync(
        IQueryable<Sale> filteredSales,
        DateTime fromUtc,
        DateTime toUtc,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        var earnedQuery = filteredSales.Where(sale =>
            sale.SaleType == SaleType.CashAdvance
            // Same invoice/completion pattern as merchandise: a cash advance completed and
            // cancelled inside the window stays in the earned set and nets against its reversal.
            && sale.InvoiceNumber != null
            && sale.Date >= fromUtc
            && sale.Date < toUtc
            && (sale.CancelledAtUtc == null || sale.CancelledAtUtc >= fromUtc));
        var earned = await LoadCommissionSumAsync(earnedQuery, isSingle, cancellationToken);

        // S10-style event-period reversal: the commission recognized in a previous period is
        // subtracted when the cash advance is cancelled inside the current window.
        var cancelledQuery = filteredSales.Where(sale =>
            sale.SaleType == SaleType.CashAdvance
            && sale.InvoiceNumber != null
            && sale.CancelledAtUtc >= fromUtc
            && sale.CancelledAtUtc < toUtc);
        var cancelled = await LoadCommissionSumAsync(cancelledQuery, isSingle, cancellationToken);

        return earned - cancelled;
    }

    private async Task<decimal> LoadCommissionSumAsync(
        IQueryable<Sale> salesQuery,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        if (IsSqliteProvider)
        {
            var rows = await salesQuery
                .Select(sale => new CommissionAmountRow
                {
                    CommissionUSD = sale.CommissionAmountUSD,
                    CommissionLocal = sale.CommissionAmountLocal
                })
                .ToListAsync(cancellationToken);
            return rows.Sum(row => isSingle ? row.CommissionLocal : row.CommissionUSD);
        }

        return isSingle
            ? await salesQuery.SumAsync(sale => (decimal?)sale.CommissionAmountLocal, cancellationToken) ?? 0m
            : await salesQuery.SumAsync(sale => (decimal?)sale.CommissionAmountUSD, cancellationToken) ?? 0m;
    }

    private async Task<decimal> LoadPettyCashExpensesAsync(
        DateTime fromUtc,
        DateTime toUtc,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        var activeQuery = _context.PettyCashExpenses
            .AsNoTracking()
            .Where(expense =>
                expense.Status == PettyCashStatus.Active
                && expense.CreatedAtUtc >= fromUtc
                && expense.CreatedAtUtc < toUtc);

        // A cancellation reverses an expense recognized in an earlier period; an expense created
        // and cancelled inside the same window was never counted (Status is already Cancelled).
        var reversedQuery = _context.PettyCashExpenses
            .AsNoTracking()
            .Where(expense =>
                expense.Status == PettyCashStatus.Cancelled
                && expense.CancelledAtUtc >= fromUtc
                && expense.CancelledAtUtc < toUtc
                && expense.CreatedAtUtc < fromUtc);

        if (IsSqliteProvider)
        {
            var activeRows = await activeQuery
                .Select(expense => new PettyCashAmountRow { AmountUsd = expense.AmountUsd, AmountBsS = expense.AmountBsS })
                .ToListAsync(cancellationToken);
            var reversedRows = await reversedQuery
                .Select(expense => new PettyCashAmountRow { AmountUsd = expense.AmountUsd, AmountBsS = expense.AmountBsS })
                .ToListAsync(cancellationToken);
            return activeRows.Sum(row => isSingle ? row.AmountBsS : row.AmountUsd)
                - reversedRows.Sum(row => isSingle ? row.AmountBsS : row.AmountUsd);
        }

        var activeSum = isSingle
            ? await activeQuery.SumAsync(expense => (decimal?)expense.AmountBsS, cancellationToken) ?? 0m
            : await activeQuery.SumAsync(expense => (decimal?)expense.AmountUsd, cancellationToken) ?? 0m;
        var reversedSum = isSingle
            ? await reversedQuery.SumAsync(expense => (decimal?)expense.AmountBsS, cancellationToken) ?? 0m
            : await reversedQuery.SumAsync(expense => (decimal?)expense.AmountUsd, cancellationToken) ?? 0m;
        return activeSum - reversedSum;
    }

    private IQueryable<FeeRow> BuildSaleFeeQuery(
        DateTime fromUtc,
        DateTime toUtc,
        IReadOnlyList<int> paymentMethodIds,
        bool hasPaymentMethodFilter)
    {
        var salePaymentSource = _context.SalePayments.AsNoTracking();
        if (hasPaymentMethodFilter)
        {
            salePaymentSource = salePaymentSource.Where(payment =>
                payment.PaymentMethodId.HasValue
                && paymentMethodIds.Contains(payment.PaymentMethodId.Value));
        }

        return
                from payment in salePaymentSource
                join method in _context.PaymentMethods.AsNoTracking()
                    on payment.PaymentMethodId equals (int?)method.Id into methods
                from method in methods.DefaultIfEmpty()
                where payment.CreatedAt >= fromUtc && payment.CreatedAt < toUtc
                select new FeeRow
                {
                    PaymentMethodId = payment.PaymentMethodId,
                    IsCash = method != null && method.IsCash,
                    Amount = payment.Amount,
                    AmountLocal = payment.AmountBsS,
                    FeeUsd = payment.FeeAmountUsd,
                    FeeLocal = payment.FeeAmountLocal,
                    FeeConfigured = payment.FeeConfigured || payment.CustomerCreditMovementId != null || payment.SalesReturnId != null,
                    FxDifferenceBsS = 0m,
                    PaymentRate = 0m
                };
    }

    private IQueryable<FeeRow> BuildReceivableFeeQuery(
        DateTime fromUtc,
        DateTime toUtc,
        IReadOnlyList<int> paymentMethodIds,
        bool hasPaymentMethodFilter)
    {
        var receivablePaymentSource = _context.ReceivablePayments
            .AsNoTracking()
            .Where(payment => !payment.IsVoided);
        if (hasPaymentMethodFilter)
        {
            receivablePaymentSource = receivablePaymentSource.Where(payment =>
                payment.PaymentMethodId.HasValue
                && paymentMethodIds.Contains(payment.PaymentMethodId.Value));
        }

        return
                from payment in receivablePaymentSource
                join method in _context.PaymentMethods.AsNoTracking()
                    on payment.PaymentMethodId equals (int?)method.Id into methods
                from method in methods.DefaultIfEmpty()
                where payment.ReceivedAtUtc >= fromUtc && payment.ReceivedAtUtc < toUtc
                select new FeeRow
                {
                    PaymentMethodId = payment.PaymentMethodId,
                    IsCash = method != null && method.IsCash,
                    Amount = payment.AmountUSD,
                    AmountLocal = payment.AmountBsS,
                    FeeUsd = payment.FeeAmountUsd,
                    FeeLocal = payment.FeeAmountLocal,
                    FeeConfigured = payment.FeeConfigured || payment.CustomerCreditMovementId != null,
                    FxDifferenceBsS = payment.FxDifferenceBsS,
                    PaymentRate = payment.PaymentRate
                };
    }

    private async Task<FeeSummary> LoadFeeSummaryAsync(
        DateTime fromUtc,
        DateTime toUtc,
        IReadOnlyList<int> paymentMethodIds,
        bool hasPaymentMethodFilter,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        var saleFeeQuery = BuildSaleFeeQuery(fromUtc, toUtc, paymentMethodIds, hasPaymentMethodFilter);
        var receivableFeeQuery = BuildReceivableFeeQuery(fromUtc, toUtc, paymentMethodIds, hasPaymentMethodFilter);

        if (IsSqliteProvider)
        {
            var rows = await saleFeeQuery.ToListAsync(cancellationToken);
            rows.AddRange(await receivableFeeQuery.ToListAsync(cancellationToken));
            return SummarizeFeeRows(rows, isSingle);
        }

        var saleGroups = await GroupFeeRowsAsync(saleFeeQuery, isSingle, cancellationToken);
        var receivableGroups = await GroupFeeRowsAsync(receivableFeeQuery, isSingle, cancellationToken);
        var fxDifference = await LoadReceivableFxDifferenceSumAsync(
            fromUtc, toUtc, paymentMethodIds, hasPaymentMethodFilter, isSingle, cancellationToken);
        var groups = saleGroups.Concat(receivableGroups).ToList();

        return new FeeSummary(
            groups.Sum(group => group.FeeAmount),
            fxDifference,
            groups.Where(group => !group.IsCash && group.FeeConfigured).Sum(group => group.Amount),
            groups.Where(group => !group.IsCash && !group.FeeConfigured).Sum(group => group.Amount),
            groups.Where(group => !group.IsCash && !group.FeeConfigured).Sum(group => group.Count));
    }

    private static async Task<List<FeeGroupSummary>> GroupFeeRowsAsync(
        IQueryable<FeeRow> query,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        return await query
            .GroupBy(row => new { row.IsCash, row.FeeConfigured })
            .Select(group => new FeeGroupSummary
            {
                IsCash = group.Key.IsCash,
                FeeConfigured = group.Key.FeeConfigured,
                FeeAmount = group.Sum(row => (decimal?)(isSingle ? row.FeeLocal : row.FeeUsd)) ?? 0m,
                Amount = group.Sum(row => (decimal?)(isSingle ? row.AmountLocal : row.Amount)) ?? 0m,
                Count = group.Count()
            })
            .ToListAsync(cancellationToken);
    }

    private static FeeSummary SummarizeFeeRows(IReadOnlyList<FeeRow> rows, bool isSingle)
    {
        var feeAmount = 0m;
        var fxDifference = 0m;
        var knownFeePaymentAmount = 0m;
        var unknownFeePaymentAmount = 0m;
        var unknownFeePaymentsCount = 0;

        foreach (var row in rows)
        {
            feeAmount += FeeAmount(row, isSingle);
            fxDifference += FxDifference(row, isSingle);

            // Cash payments have no acquirer fee by definition (FeeConfigured stays false without
            // meaning "unknown"); they must not dilute fee coverage.
            if (row.IsCash)
            {
                continue;
            }

            if (row.FeeConfigured)
            {
                knownFeePaymentAmount += PaymentAmount(row, isSingle);
            }
            else
            {
                unknownFeePaymentAmount += PaymentAmount(row, isSingle);
                unknownFeePaymentsCount++;
            }
        }

        return new FeeSummary(feeAmount, fxDifference, knownFeePaymentAmount, unknownFeePaymentAmount, unknownFeePaymentsCount);
    }

    private async Task<decimal> LoadReceivableFxDifferenceSumAsync(
        DateTime fromUtc,
        DateTime toUtc,
        IReadOnlyList<int> paymentMethodIds,
        bool hasPaymentMethodFilter,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        // SalePayments contribute FxDifference 0 by construction (see BuildSaleFeeQuery), so the
        // FX line only aggregates receivable payments, exactly as the row loop did.
        var source = _context.ReceivablePayments
            .AsNoTracking()
            .Where(payment => !payment.IsVoided
                && payment.ReceivedAtUtc >= fromUtc
                && payment.ReceivedAtUtc < toUtc);
        if (hasPaymentMethodFilter)
        {
            source = source.Where(payment =>
                payment.PaymentMethodId.HasValue
                && paymentMethodIds.Contains(payment.PaymentMethodId.Value));
        }

        if (isSingle)
        {
            return await source.SumAsync(payment => (decimal?)payment.FxDifferenceBsS, cancellationToken) ?? 0m;
        }

        if (IsInMemoryProvider)
        {
            return await source.SumAsync(payment => (decimal?)(payment.PaymentRate > 0m
                ? Math.Round(payment.FxDifferenceBsS / payment.PaymentRate, 4, MidpointRounding.AwayFromZero)
                : 0m), cancellationToken) ?? 0m;
        }

        return await source.SumAsync(payment => (decimal?)(payment.PaymentRate > 0m
            ? Math.Round(payment.FxDifferenceBsS / payment.PaymentRate, 4)
            : 0m), cancellationToken) ?? 0m;
    }

    private async Task<decimal> LoadFeeReversalFeeSumAsync(
        DateTime fromUtc,
        DateTime toUtc,
        IReadOnlyList<int> paymentMethodIds,
        bool hasPaymentMethodFilter,
        bool isSingle,
        CancellationToken cancellationToken)
    {
        // F2-S2/S10: exactly the SalePayments of issued sales whose CancelledAtUtc falls in the
        // window. Merchandise returns do not reverse the acquirer fee because the electronic
        // collection itself is not reversed, and cancelled OnHold orders without an invoice never
        // had a completed collection to reverse. The payment-method filter applies to the original
        // payment method of the reversal.
        var paymentSource = _context.SalePayments.AsNoTracking();
        if (hasPaymentMethodFilter)
        {
            paymentSource = paymentSource.Where(payment =>
                payment.PaymentMethodId.HasValue
                && paymentMethodIds.Contains(payment.PaymentMethodId.Value));
        }

        var joinedQuery =
                from payment in paymentSource
                join sale in _context.Sales.AsNoTracking() on payment.SaleId equals sale.Id
                where sale.InvoiceNumber != null
                    && sale.CancelledAtUtc >= fromUtc
                    && sale.CancelledAtUtc < toUtc
                select payment;

        if (IsSqliteProvider)
        {
            var rows = await joinedQuery
                .Select(payment => new FeeRow
                {
                    PaymentMethodId = payment.PaymentMethodId,
                    Amount = 0m,
                    AmountLocal = 0m,
                    FeeUsd = payment.FeeAmountUsd,
                    FeeLocal = payment.FeeAmountLocal,
                    FeeConfigured = payment.FeeConfigured || payment.CustomerCreditMovementId != null || payment.SalesReturnId != null,
                    FxDifferenceBsS = 0m,
                    PaymentRate = 0m
                })
                .ToListAsync(cancellationToken);
            return rows.Sum(row => FeeAmount(row, isSingle));
        }

        return isSingle
            ? await joinedQuery.SumAsync(payment => (decimal?)payment.FeeAmountLocal, cancellationToken) ?? 0m
            : await joinedQuery.SumAsync(payment => (decimal?)payment.FeeAmountUsd, cancellationToken) ?? 0m;
    }

    private static ItemRevenueAggregate AggregateItemRevenue(
        ItemSummary grossItems,
        ReturnItemSummary returnItems,
        ItemSummary cancelledItems)
    {
        // F2-S2 coverage: only the gross qualifying lines count unknown-cost lines. Returns and
        // cancellations reduce UnknownCostRevenue proportionally, but they do not erase the
        // historical line from the coverage denominator.
        return new ItemRevenueAggregate(
            grossItems.KnownRevenue - returnItems.KnownRevenueReduction - cancelledItems.KnownRevenue,
            grossItems.UnknownRevenue - returnItems.UnknownRevenueReduction - cancelledItems.UnknownRevenue,
            grossItems.KnownCogs - returnItems.KnownCogsReduction - cancelledItems.KnownCogs,
            grossItems.UnknownLinesCount);
    }

    private static decimal SaleAmount(SaleAmountRow row, bool isSingle)
    {
        return isSingle
            ? row.TotalBsS
            : PricingCalculator.EffectiveUsdFromBsS(row.TotalBsS, row.AppliedRate, row.TotalUSD);
    }

    private static decimal ItemRevenue(SaleItemCostRow item, bool isSingle)
    {
        return isSingle ? item.SubtotalBsS : item.Subtotal;
    }

    private static decimal ReturnAmount(ReturnAmountRow row, bool isSingle)
    {
        // F2-WU4: Single returned invoice revenue uses the immutable sale snapshot
        // (Sale.AppliedRate) or exact Line/Header Bs.S on SalesReturn.
        return isSingle ? (row.ReturnedBsS ?? row.ReturnedUSD * row.AppliedRate) : row.ReturnedUSD;
    }

    private static decimal ReturnAmount(ReturnItemRow row, bool isSingle)
    {
        return isSingle ? (row.AmountBsS ?? row.AmountUSD * row.AppliedRate) : row.AmountUSD;
    }

    private static decimal ReturnItemRevenue(ReturnItemRow row, bool isSingle)
    {
        if (row.ItemQuantity <= 0m)
        {
            return 0m;
        }

        var ratio = row.Quantity / row.ItemQuantity;
        return isSingle ? row.ItemSubtotalBsS * ratio : row.ItemSubtotal * ratio;
    }

    private static bool HasKnownCost(decimal? unitCostUsd, decimal? unitCostLocal, bool isSingle)
    {
        // Lote 7: un snapshot persistido en 0m tampoco es evidencia de costo conocido
        // (ventas históricas previas a la proyección nullable del producto).
        return isSingle ? unitCostLocal is > 0m : unitCostUsd is > 0m;
    }

    private static decimal UnitCost(decimal? unitCostUsd, decimal? unitCostLocal, bool isSingle)
    {
        return (isSingle ? unitCostLocal : unitCostUsd) ?? 0m;
    }

    private static decimal FeeAmount(FeeRow row, bool isSingle)
    {
        return isSingle ? row.FeeLocal : row.FeeUsd;
    }

    private static decimal PaymentAmount(FeeRow row, bool isSingle)
    {
        return isSingle ? row.AmountLocal : row.Amount;
    }

    private static decimal FxDifference(FeeRow row, bool isSingle)
    {
        if (isSingle || row.PaymentRate <= 0m)
        {
            return isSingle ? row.FxDifferenceBsS : 0m;
        }

        return Math.Round(row.FxDifferenceBsS / row.PaymentRate, 4, MidpointRounding.AwayFromZero);
    }

    private sealed record AccruedResult(
        ProfitabilityAccruedDto Accrued,
        ProfitabilityCoverageDto Coverage);

    private sealed record ItemRevenueAggregate(
        decimal KnownRevenue,
        decimal UnknownRevenue,
        decimal KnownCogs,
        int UnknownLinesCount);

    private sealed record ItemSummary(
        decimal KnownRevenue,
        decimal UnknownRevenue,
        decimal KnownCogs,
        int UnknownLinesCount)
    {
        public decimal RevenueTotal => KnownRevenue + UnknownRevenue;
    }

    private sealed record ReturnItemSummary(
        decimal KnownRevenueReduction,
        decimal UnknownRevenueReduction,
        decimal KnownCogsReduction,
        decimal AmountTotal);

    private sealed record FeeSummary(
        decimal FeeAmount,
        decimal FxDifference,
        decimal KnownFeePaymentAmount,
        decimal UnknownFeePaymentAmount,
        int UnknownFeePaymentsCount);

    private sealed class SaleItemGroupSummary
    {
        public bool Known { get; init; }

        public decimal Revenue { get; init; }

        public decimal Cogs { get; init; }

        public int Count { get; init; }
    }

    private sealed class ReturnItemGroupSummary
    {
        public bool Known { get; init; }

        public decimal Revenue { get; init; }

        public decimal Cogs { get; init; }

        public decimal Amount { get; init; }
    }

    private sealed class FeeGroupSummary
    {
        public bool IsCash { get; init; }

        public bool FeeConfigured { get; init; }

        public decimal FeeAmount { get; init; }

        public decimal Amount { get; init; }

        public int Count { get; init; }
    }

    private sealed class SaleAmountRow
    {
        public decimal TotalUSD { get; init; }

        public decimal TotalBsS { get; init; }

        public decimal AppliedRate { get; init; }

        public decimal RoundingAdjustment { get; init; }
    }

    private sealed class SaleItemCostRow
    {
        public int Id { get; init; }

        public int ProductId { get; init; }

        public decimal Quantity { get; init; }

        public decimal Subtotal { get; init; }

        public decimal SubtotalBsS { get; init; }

        public decimal? UnitCostUSD { get; init; }

        public decimal? UnitCostLocal { get; init; }
    }

    private sealed class ReturnAmountRow
    {
        public decimal ReturnedUSD { get; init; }

        public decimal? ReturnedBsS { get; init; }

        public decimal AppliedRate { get; init; }
    }

    private sealed class ReturnItemRow
    {
        public int SaleItemId { get; init; }

        public int ProductId { get; init; }

        public decimal Quantity { get; init; }

        public decimal RecoveredCostQuantity { get; init; }

        public decimal AmountUSD { get; init; }

        public decimal? AmountBsS { get; init; }

        public decimal AppliedRate { get; init; }

        public decimal ItemQuantity { get; init; }

        public decimal ItemSubtotal { get; init; }

        public decimal ItemSubtotalBsS { get; init; }

        public decimal? UnitCostUSD { get; init; }

        public decimal? UnitCostLocal { get; init; }
    }

    private sealed class CommissionAmountRow
    {
        public decimal CommissionUSD { get; init; }

        public decimal CommissionLocal { get; init; }
    }

    private sealed class PettyCashAmountRow
    {
        public decimal AmountUsd { get; init; }

        public decimal AmountBsS { get; init; }
    }

    private sealed class FeeRow
    {
        public int? PaymentMethodId { get; init; }

        public bool IsCash { get; init; }

        public decimal Amount { get; init; }

        public decimal AmountLocal { get; init; }

        public decimal FeeUsd { get; init; }

        public decimal FeeLocal { get; init; }

        public bool FeeConfigured { get; init; }

        public decimal FxDifferenceBsS { get; init; }

        public decimal PaymentRate { get; init; }
    }
}
