using Core.Constants;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

/// <summary>
/// Active payment-count guard scoped strictly per order (<see cref="Sale.Id"/>).
/// Counts non-zero <see cref="SalePayment"/> rows plus non-voided CxC
/// <see cref="CreditPaymentAllocation"/> rows; change legs (<c>CashTransaction</c> expenses) never consume slots.
/// </summary>
internal static class OrderPaymentLimitHelper
{
    internal static int CountActiveSalePayments(IEnumerable<SalePayment>? payments)
        => payments?.Count(p => p != null && (p.Amount > 0m || p.AmountBsS > 0m)) ?? 0;

    internal static int CountActiveSalePaymentDtos(IEnumerable<Core.DTOs.SalePaymentDto>? payments)
        => payments?.Count(p => p != null && (p.Amount > 0m || p.AmountBsS > 0m)) ?? 0;

    internal static async Task<Dictionary<int, int>> CountActivePaymentsBySaleIdsAsync(
        SalesDbContext context,
        IReadOnlyCollection<int> saleIds,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<int, int>();
        if (saleIds == null || saleIds.Count == 0)
        {
            return counts;
        }

        var distinctIds = saleIds.Distinct().ToList();
        foreach (var saleId in distinctIds)
        {
            counts[saleId] = 0;
        }

        var salePaymentCounts = await context.SalePayments
            .AsNoTracking()
            .Where(p => distinctIds.Contains(p.SaleId) && (p.Amount > 0m || p.AmountBsS > 0m))
            .GroupBy(p => p.SaleId)
            .Select(g => new { SaleId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        foreach (var row in salePaymentCounts)
        {
            counts[row.SaleId] = row.Count;
        }

        var allocationCounts = await context.CreditPaymentAllocations
            .AsNoTracking()
            .Where(a => !a.ReceivablePayment.IsVoided
                        && distinctIds.Contains(a.Receivable.SaleId))
            .GroupBy(a => a.Receivable.SaleId)
            .Select(g => new { SaleId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        foreach (var row in allocationCounts)
        {
            counts[row.SaleId] = counts.GetValueOrDefault(row.SaleId) + row.Count;
        }

        return counts;
    }

    internal static void EnsureCanAddPayments(
        int currentCount,
        int incomingCount,
        bool isFullLiquidation,
        string lastSlotMessage)
    {
        if (incomingCount <= 0)
        {
            return;
        }

        int total = currentCount + incomingCount;
        if (total > PaymentLimits.MaxPaymentsPerOrder)
        {
            throw new ArgumentException(PaymentLimits.MaxPaymentsReachedMessage);
        }

        if (!isFullLiquidation && total == PaymentLimits.MaxPaymentsPerOrder)
        {
            throw new ArgumentException(lastSlotMessage);
        }
    }
}
