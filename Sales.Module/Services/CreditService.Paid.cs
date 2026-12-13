using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Entities;

namespace Sales.Module.Services;

/// <summary>
/// CxC (historial realizado): deudas pagadas, cronologia por obligacion y bitacora de abonos.
/// Todos los montos se leen de los snapshots persistidos del cobro (tasa y moneda historicas);
/// nunca se reproyectan a la tasa del dia.
/// </summary>
public partial class CreditService
{
    /// <inheritdoc />
    public async Task<PaidReceivablesListDto> GetPaidReceivablesAsync(
        PaidReceivablesFilterDto filter,
        CancellationToken cancellationToken = default)
    {
        filter ??= new PaidReceivablesFilterDto();
        int page = Math.Max(1, filter.Page ?? 1);
        int pageSize = Math.Clamp(filter.PageSize ?? 25, 1, 200);

        var timeZone = await ResolveTimeZoneAsync(cancellationToken);
        var (fromUtc, toExclusiveUtc) = TimeZoneHelper.GetUtcRange(
            filter.PaidFrom,
            filter.PaidTo,
            timeZone,
            defaultEndDateToToday: false);

        var query = _context.Receivables
            .AsNoTracking()
            .Where(receivable => receivable.Status == ReceivableStatus.Pagada
                && receivable.PaymentAllocations.Any(allocation => !allocation.ReceivablePayment.IsVoided));

        // Filtros empujados a SQL: "fecha de cobro" es el ultimo abono no anulado de la
        // obligacion, por lo que el rango se expresa como existencia/ausencia de abonos.
        if (fromUtc.HasValue)
        {
            DateTime from = fromUtc.Value;
            query = query.Where(receivable => receivable.PaymentAllocations
                .Any(allocation => !allocation.ReceivablePayment.IsVoided
                    && allocation.ReceivablePayment.ReceivedAtUtc >= from));
        }

        if (toExclusiveUtc.HasValue)
        {
            DateTime to = toExclusiveUtc.Value;
            query = query.Where(receivable => !receivable.PaymentAllocations
                .Any(allocation => !allocation.ReceivablePayment.IsVoided
                    && allocation.ReceivablePayment.ReceivedAtUtc >= to));
        }

        if (filter.PaymentMethodId.HasValue)
        {
            int methodId = filter.PaymentMethodId.Value;
            query = query.Where(receivable => receivable.PaymentAllocations
                .Any(allocation => !allocation.ReceivablePayment.IsVoided
                    && allocation.ReceivablePayment.PaymentMethodId == methodId));
        }

        query = ApplyPaidReceivablesSearch(query, filter.Search);

        int totalCount = await query.CountAsync(cancellationToken);
        if (totalCount == 0)
        {
            return new PaidReceivablesListDto { Page = page, PageSize = pageSize };
        }

        var paidAllocations = query
            .SelectMany(receivable => receivable.PaymentAllocations)
            .Where(allocation => !allocation.ReceivablePayment.IsVoided);

        var summary = new PaidReceivablesSummaryDto
        {
            PaidDebtsCount = totalCount,
            TotalCollectedUsd = await paidAllocations.SumAsync(allocation => allocation.AmountUSD, cancellationToken),
            TotalCollectedLocalHistorical = await paidAllocations.SumAsync(allocation => allocation.AmountBsS, cancellationToken),
            TotalPaymentsCount = await paidAllocations
                .Select(allocation => allocation.ReceivablePaymentId)
                .Distinct()
                .CountAsync(cancellationToken),
            AverageDaysToSettle = await ComputeAverageDaysToSettleAsync(query, cancellationToken)
        };

        // Página resuelta en SQL: última fecha de cobro por obligación (agregada) y Skip/Take.
        var pageIds = await query
            .SelectMany(receivable => receivable.PaymentAllocations
                .Where(allocation => !allocation.ReceivablePayment.IsVoided)
                .Select(allocation => new { receivable.Id, allocation.ReceivablePayment.ReceivedAtUtc }))
            .GroupBy(row => row.Id)
            .Select(group => new { ReceivableId = group.Key, PaidAt = group.Max(row => row.ReceivedAtUtc) })
            .OrderByDescending(row => row.PaidAt)
            .ThenByDescending(row => row.ReceivableId)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(row => row.ReceivableId)
            .ToListAsync(cancellationToken);

        var receivables = await _context.Receivables
            .AsNoTracking()
            .Include(receivable => receivable.Customer)
            .Include(receivable => receivable.Sale)
            .Where(receivable => pageIds.Contains(receivable.Id))
            .ToListAsync(cancellationToken);

        var allocations = await _context.CreditPaymentAllocations
            .AsNoTracking()
            .AsSplitQuery()
            .Where(allocation => pageIds.Contains(allocation.ReceivableId))
            .Include(allocation => allocation.ReceivablePayment).ThenInclude(payment => payment.PaymentMethod)
            .ToListAsync(cancellationToken);

        var allocationsByReceivable = allocations
            .GroupBy(allocation => allocation.ReceivableId)
            .ToDictionary(group => group.Key, group => group.ToList());
        var receivablesById = receivables.ToDictionary(receivable => receivable.Id);

        var items = new List<PaidReceivableItemDto>(pageIds.Count);
        foreach (int receivableId in pageIds)
        {
            if (!receivablesById.TryGetValue(receivableId, out var receivable))
            {
                continue;
            }

            var receivableAllocations = allocationsByReceivable.GetValueOrDefault(receivableId)
                ?? new List<CreditPaymentAllocation>();
            items.Add(BuildPaidReceivableItem(receivable, receivableAllocations));
        }

        return new PaidReceivablesListDto
        {
            Items = items,
            Summary = summary,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            HasMore = page * pageSize < totalCount
        };
    }

    /// <inheritdoc />
    public async Task<ReceivablePaymentTimelineDto> GetReceivablePaymentTimelineAsync(
        int obligationId,
        CancellationToken cancellationToken = default)
    {
        var receivable = await _context.Receivables
            .AsNoTracking()
            .Include(entity => entity.Customer)
            .Include(entity => entity.Sale)
            .FirstOrDefaultAsync(entity => entity.Id == obligationId, cancellationToken)
            ?? throw new KeyNotFoundException($"Obligación CxC {obligationId} no encontrada.");

        var allocations = await _context.CreditPaymentAllocations
            .AsNoTracking()
            .AsSplitQuery()
            .Where(allocation => allocation.ReceivableId == obligationId)
            .Include(allocation => allocation.ReceivablePayment).ThenInclude(payment => payment.PaymentMethod)
            .Include(allocation => allocation.ReceivablePayment).ThenInclude(payment => payment.ReceivedByUser)
            .OrderBy(allocation => allocation.ReceivablePayment.ReceivedAtUtc)
            .ThenBy(allocation => allocation.ReceivablePaymentId)
            .ThenBy(allocation => allocation.Id)
            .ToListAsync(cancellationToken);

        var paymentIds = allocations
            .Select(allocation => allocation.ReceivablePaymentId)
            .Distinct()
            .ToList();

        var paymentAllocationCounts = paymentIds.Count == 0
            ? new Dictionary<int, int>()
            : await _context.CreditPaymentAllocations
                .AsNoTracking()
                .Where(allocation => paymentIds.Contains(allocation.ReceivablePaymentId))
                .GroupBy(allocation => allocation.ReceivablePaymentId)
                .Select(group => new { PaymentId = group.Key, Count = group.Count() })
                .ToDictionaryAsync(entry => entry.PaymentId, entry => entry.Count, cancellationToken);

        decimal runningBalance = Math.Round(receivable.OriginalUSD, 4, MidpointRounding.AwayFromZero);
        var timeline = new List<ObligationPaymentTimelineItemDto>(allocations.Count);
        int sequence = 1;

        foreach (var allocation in allocations)
        {
            var payment = allocation.ReceivablePayment;
            string currency = PaymentMethodCurrencyResolver.ResolveStoredOrName(
                payment.PaymentMethod?.Currency,
                payment.PaymentMethod?.Name);
            decimal amountPaidInCurrency = string.Equals(currency, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal)
                ? allocation.AmountUSD
                : allocation.AmountBsS;

            if (!payment.IsVoided)
            {
                runningBalance = Math.Max(
                    0m,
                    Math.Round(runningBalance - allocation.AmountUSD, 4, MidpointRounding.AwayFromZero));
            }


            timeline.Add(new ObligationPaymentTimelineItemDto
            {
                PaymentId = payment.Id,
                SequenceNumber = sequence++,
                PaidAt = payment.ReceivedAtUtc,
                PaymentMethodName = payment.PaymentMethod?.Name ?? "Método no disponible",
                PaymentCurrency = currency,
                AmountPaidInCurrency = amountPaidInCurrency,
                ExchangeRateApplied = payment.PaymentRate,
                AmountCreditedUsd = allocation.AmountUSD,
                Reference = payment.ReferenceNumber,
                ImputationMode = paymentAllocationCounts.GetValueOrDefault(payment.Id) > 1 ? "FIFO" : "Factura específica",
                CashierName = payment.ReceivedByUser?.Name ?? "Usuario",
                RunningBalanceAfterUsd = runningBalance,
                Status = payment.IsVoided ? "Anulado" : "Aplicado",
                Notes = payment.VoidReason
            });
        }

        decimal totalPaidUsd = allocations
            .Where(allocation => !allocation.ReceivablePayment.IsVoided)
            .Sum(allocation => allocation.AmountUSD);

        return new ReceivablePaymentTimelineDto
        {
            ObligationId = receivable.Id,
            InvoiceNumber = receivable.Sale?.InvoiceNumber,
            SaleId = receivable.SaleId,
            CustomerName = receivable.Customer?.Name ?? "Cliente",
            CustomerDocument = receivable.Customer?.CedulaOrRif ?? string.Empty,
            Status = receivable.Status.ToString(),
            OriginalAmountUsd = receivable.OriginalUSD,
            TotalPaidUsd = totalPaidUsd,
            BalanceUsd = receivable.BalanceUSD,
            IssuedAt = receivable.IssuedAtUtc,
            DueDate = receivable.DueDateUtc,
            Payments = timeline
        };
    }

    /// <inheritdoc />
    public async Task<PaidReceivablePaymentsListDto> GetPaidReceivablePaymentsAsync(
        PaidReceivablesFilterDto filter,
        CancellationToken cancellationToken = default)
    {
        filter ??= new PaidReceivablesFilterDto();
        int page = Math.Max(1, filter.Page ?? 1);
        int pageSize = Math.Clamp(filter.PageSize ?? 25, 1, 200);

        var timeZone = await ResolveTimeZoneAsync(cancellationToken);
        var (fromUtc, toExclusiveUtc) = TimeZoneHelper.GetUtcRange(
            filter.PaidFrom,
            filter.PaidTo,
            timeZone,
            defaultEndDateToToday: false);

        var paymentsQuery = _context.ReceivablePayments
            .AsNoTracking()
            .Where(payment => payment.Allocations.Any(allocation =>
                allocation.Receivable.Status == ReceivableStatus.Pagada));

        if (fromUtc.HasValue)
        {
            DateTime from = fromUtc.Value;
            paymentsQuery = paymentsQuery.Where(payment => payment.ReceivedAtUtc >= from);
        }

        if (toExclusiveUtc.HasValue)
        {
            DateTime to = toExclusiveUtc.Value;
            paymentsQuery = paymentsQuery.Where(payment => payment.ReceivedAtUtc < to);
        }

        if (filter.PaymentMethodId.HasValue)
        {
            int methodId = filter.PaymentMethodId.Value;
            paymentsQuery = paymentsQuery.Where(payment => payment.PaymentMethodId == methodId);
        }

        paymentsQuery = ApplyPaidPaymentsSearch(paymentsQuery, filter.Search);

        int totalCount = await paymentsQuery.CountAsync(cancellationToken);

        // El resumen se agrega en SQL sobre la MISMA consulta filtrada: ya no se recarga el
        // historial completo de deudas pagadas para construir la tarjeta de totales.
        var summary = totalCount == 0
            ? new PaidReceivablesSummaryDto()
            : await BuildPaidPaymentsSummaryAsync(paymentsQuery, cancellationToken);

        var payments = await paymentsQuery
            .AsSplitQuery()
            .Include(payment => payment.Customer)
            .Include(payment => payment.PaymentMethod)
            .Include(payment => payment.ReceivedByUser)
            .Include(payment => payment.Allocations).ThenInclude(allocation => allocation.Receivable).ThenInclude(receivable => receivable.Sale)
            .OrderByDescending(payment => payment.ReceivedAtUtc)
            .ThenByDescending(payment => payment.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new PaidReceivablePaymentsListDto
        {
            Items = payments.Select(BuildPaidPaymentItem).ToList(),
            Summary = summary,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            HasMore = page * pageSize < totalCount
        };
    }

    private async Task<PaidReceivablesSummaryDto> BuildPaidPaymentsSummaryAsync(
        IQueryable<ReceivablePayment> paymentsQuery,
        CancellationToken cancellationToken)
    {
        var paidAllocations = paymentsQuery
            .SelectMany(payment => payment.Allocations
                .Where(allocation => allocation.Receivable.Status == ReceivableStatus.Pagada
                    && !allocation.ReceivablePayment.IsVoided));

        var summary = new PaidReceivablesSummaryDto
        {
            TotalCollectedUsd = await paidAllocations.SumAsync(allocation => allocation.AmountUSD, cancellationToken),
            TotalCollectedLocalHistorical = await paidAllocations.SumAsync(allocation => allocation.AmountBsS, cancellationToken),
            TotalPaymentsCount = await paidAllocations
                .Select(allocation => allocation.ReceivablePaymentId)
                .Distinct()
                .CountAsync(cancellationToken)
        };

        var obligationRows = await paidAllocations
            .GroupBy(allocation => new { allocation.ReceivableId, allocation.Receivable.IssuedAtUtc })
            .Select(group => new
            {
                group.Key.IssuedAtUtc,
                PaidAt = group.Max(allocation => allocation.ReceivablePayment.ReceivedAtUtc)
            })
            .ToListAsync(cancellationToken);

        summary.PaidDebtsCount = obligationRows.Count;
        summary.AverageDaysToSettle = obligationRows.Count == 0
            ? 0m
            : Math.Round(
                obligationRows.Average(row => (decimal)ComputeDaysToSettle(row.PaidAt, row.IssuedAtUtc)),
                1,
                MidpointRounding.AwayFromZero);

        return summary;
    }

    /// <summary>
    /// Diferencia de fechas en días calendario. La resta de timestamps no es traducible a SQL por
    /// el provider, por eso el promedio proyecta solo dos timestamps por obligación filtrada
    /// (sin entidades ni asignaciones completas) y termina el cálculo en memoria.
    /// shortcut: day difference is not SQL-translatable; revisit if the paid history outgrows the
    /// two-timestamp projection.
    /// </summary>
    private async Task<decimal> ComputeAverageDaysToSettleAsync(
        IQueryable<Receivable> filteredReceivables,
        CancellationToken cancellationToken)
    {
        var rows = await filteredReceivables
            .SelectMany(receivable => receivable.PaymentAllocations
                .Where(allocation => !allocation.ReceivablePayment.IsVoided)
                .Select(allocation => new
                {
                    receivable.Id,
                    receivable.IssuedAtUtc,
                    allocation.ReceivablePayment.ReceivedAtUtc
                }))
            .GroupBy(row => new { row.Id, row.IssuedAtUtc })
            .Select(group => new
            {
                group.Key.IssuedAtUtc,
                PaidAt = group.Max(row => row.ReceivedAtUtc)
            })
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
        {
            return 0m;
        }

        return Math.Round(
            rows.Average(row => (decimal)ComputeDaysToSettle(row.PaidAt, row.IssuedAtUtc)),
            1,
            MidpointRounding.AwayFromZero);
    }

    private static int ComputeDaysToSettle(DateTime paidAt, DateTime issuedAt) =>
        Math.Max(0, (paidAt.Date - issuedAt.Date).Days);

    private IQueryable<Receivable> ApplyPaidReceivablesSearch(IQueryable<Receivable> query, string? search)
    {
        if (string.IsNullOrWhiteSpace(search))
        {
            return query;
        }

        string term = search.Trim();
        if (_context.Database.IsNpgsql())
        {
            string pattern = LikePattern.ToLikePattern(term);
            bool isNumericTerm = int.TryParse(term, out int invoiceNumber);
            return query.Where(receivable =>
                (receivable.Customer != null
                    && (EF.Functions.ILike(receivable.Customer.Name, pattern)
                        || EF.Functions.ILike(receivable.Customer.CedulaOrRif, pattern)))
                || (receivable.Sale != null
                    && receivable.Sale.InvoiceNumber != null
                    && receivable.Sale.InvoiceNumber.Value.ToString().Contains(term))
                || (isNumericTerm
                    && receivable.Sale != null
                    && receivable.Sale.InvoiceNumber == invoiceNumber)
                || receivable.PaymentAllocations.Any(allocation =>
                    !allocation.ReceivablePayment.IsVoided
                    && (allocation.ReceivablePayment.ReferenceNumber != null
                            && EF.Functions.ILike(allocation.ReceivablePayment.ReferenceNumber, pattern)
                        || allocation.ReceivablePayment.PaymentMethod != null
                            && EF.Functions.ILike(allocation.ReceivablePayment.PaymentMethod.Name, pattern))));
        }

        return query.Where(receivable =>
            (receivable.Customer != null
                && (receivable.Customer.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || receivable.Customer.CedulaOrRif.Contains(term, StringComparison.OrdinalIgnoreCase)))
            || (receivable.Sale != null
                && receivable.Sale.InvoiceNumber != null
                && receivable.Sale.InvoiceNumber.Value.ToString().Contains(term))
            || receivable.PaymentAllocations.Any(allocation =>
                !allocation.ReceivablePayment.IsVoided
                && ((allocation.ReceivablePayment.ReferenceNumber != null
                        && allocation.ReceivablePayment.ReferenceNumber.Contains(term, StringComparison.OrdinalIgnoreCase))
                    || (allocation.ReceivablePayment.PaymentMethod != null
                        && allocation.ReceivablePayment.PaymentMethod.Name.Contains(term, StringComparison.OrdinalIgnoreCase)))));
    }

    private IQueryable<ReceivablePayment> ApplyPaidPaymentsSearch(
        IQueryable<ReceivablePayment> query,
        string? search)
    {
        if (string.IsNullOrWhiteSpace(search))
        {
            return query;
        }

        string term = search.Trim();
        if (_context.Database.IsNpgsql())
        {
            string pattern = LikePattern.ToLikePattern(term);
            return query.Where(payment =>
                (payment.Customer != null
                    && (EF.Functions.ILike(payment.Customer.Name, pattern)
                        || EF.Functions.ILike(payment.Customer.CedulaOrRif, pattern)))
                || (payment.ReferenceNumber != null
                    && EF.Functions.ILike(payment.ReferenceNumber, pattern))
                || payment.Allocations.Any(allocation =>
                    allocation.Receivable != null
                    && allocation.Receivable.Sale != null
                    && allocation.Receivable.Sale.InvoiceNumber != null
                    && allocation.Receivable.Sale.InvoiceNumber.Value.ToString().Contains(term)));
        }

        return query.Where(payment =>
            (payment.Customer != null
                && (payment.Customer.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || payment.Customer.CedulaOrRif.Contains(term, StringComparison.OrdinalIgnoreCase)))
            || (payment.ReferenceNumber != null
                && payment.ReferenceNumber.Contains(term, StringComparison.OrdinalIgnoreCase))
            || payment.Allocations.Any(allocation =>
                allocation.Receivable != null
                && allocation.Receivable.Sale != null
                && allocation.Receivable.Sale.InvoiceNumber != null
                && allocation.Receivable.Sale.InvoiceNumber.Value.ToString().Contains(term)));
    }

    private static PaidReceivableItemDto BuildPaidReceivableItem(
        Receivable receivable,
        List<CreditPaymentAllocation> allocations)
    {
        var ordered = allocations
            .Where(allocation => !allocation.ReceivablePayment.IsVoided)
            .OrderBy(allocation => allocation.ReceivablePayment.ReceivedAtUtc)
            .ThenBy(allocation => allocation.ReceivablePaymentId)
            .ThenBy(allocation => allocation.Id)
            .ToList();

        DateTime paidAt = ordered.Count > 0
            ? ordered[^1].ReceivablePayment.ReceivedAtUtc
            : receivable.IssuedAtUtc;
        decimal totalPaidUsd = ordered.Count > 0
            ? ordered.Sum(allocation => allocation.AmountUSD)
            : receivable.OriginalUSD;
        decimal totalPaidLocal = ordered.Count > 0
            ? ordered.Sum(allocation => allocation.AmountBsS)
            : receivable.OriginalBsS;

        var methods = ordered
            .Select(allocation => allocation.ReceivablePayment.PaymentMethod?.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        int daysToSettle = ComputeDaysToSettle(paidAt, receivable.IssuedAtUtc);

        return new PaidReceivableItemDto
        {
            ObligationId = receivable.Id,
            InvoiceNumber = receivable.Sale?.InvoiceNumber,
            SaleId = receivable.SaleId,
            CustomerName = receivable.Customer?.Name ?? "Cliente",
            CustomerDocument = receivable.Customer?.CedulaOrRif ?? string.Empty,
            IssuedAt = receivable.IssuedAtUtc,
            DueDate = receivable.DueDateUtc,
            PaidAt = paidAt,
            DaysToSettle = daysToSettle,
            SettledOnTime = paidAt <= receivable.DueDateUtc,
            OriginalAmountUsd = receivable.OriginalUSD,
            TotalPaidUsd = totalPaidUsd,
            TotalPaidLocalHistorical = totalPaidLocal,
            PaymentsCount = ordered.Select(allocation => allocation.ReceivablePaymentId).Distinct().Count(),
            PaymentMethodsSummary = string.Join(" · ", methods)
        };
    }

    private static PaidReceivablePaymentItemDto BuildPaidPaymentItem(ReceivablePayment payment)
    {
        string currency = PaymentMethodCurrencyResolver.ResolveStoredOrName(
            payment.PaymentMethod?.Currency,
            payment.PaymentMethod?.Name);
        decimal amountPaidInCurrency = string.Equals(currency, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal)
            ? payment.AmountUSD
            : payment.AmountBsS;

        var allocations = payment.Allocations
            .OrderBy(allocation => allocation.ReceivableId)
            .Select(allocation => new PaidPaymentAllocationDto
            {
                ObligationId = allocation.ReceivableId,
                InvoiceNumber = allocation.Receivable?.Sale?.InvoiceNumber,
                AmountUsd = allocation.AmountUSD,
                AmountBsS = allocation.AmountBsS
            })
            .ToList();

        string invoiceSummary = BuildInvoiceSummary(allocations);

        return new PaidReceivablePaymentItemDto
        {
            PaymentId = payment.Id,
            PaidAt = payment.ReceivedAtUtc,
            CashierName = payment.ReceivedByUser?.Name ?? "Usuario",
            CustomerName = payment.Customer?.Name ?? "Cliente",
            CustomerDocument = payment.Customer?.CedulaOrRif ?? string.Empty,
            PaymentMethodName = payment.PaymentMethod?.Name ?? "Método no disponible",
            PaymentCurrency = currency,
            AmountPaidInCurrency = amountPaidInCurrency,
            ExchangeRateApplied = payment.PaymentRate,
            AmountCreditedUsd = payment.AmountUSD,
            Reference = payment.ReferenceNumber,
            ImputationMode = allocations.Count > 1 ? "FIFO" : "Factura específica",
            Status = payment.IsVoided ? "Anulado" : "Aplicado",
            Allocations = allocations,
            InvoiceSummary = invoiceSummary
        };
    }

    private static string BuildInvoiceSummary(List<PaidPaymentAllocationDto> allocations)
    {
        var invoices = allocations
            .Select(allocation => allocation.InvoiceNumber.HasValue
                ? $"F{allocation.InvoiceNumber.Value:D5}"
                : $"CxC-{allocation.ObligationId}")
            .Distinct()
            .ToList();

        if (invoices.Count == 0)
        {
            return "—";
        }

        return invoices.Count == 1
            ? invoices[0]
            : $"{invoices[0]} + {invoices.Count - 1} más";
    }
}
