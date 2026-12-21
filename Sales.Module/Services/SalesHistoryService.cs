using Core.DTOs;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

/// <summary>
/// 8.205 (split de SalesService por caso de uso): consultas de historial y entregas pendientes.
/// Es una superficie de solo lectura; las mutaciones de entrega siguen en SalesService.
/// </summary>
internal sealed class SalesHistoryService
{
    internal const int DefaultHistoryWindowDays = 365;
    private readonly SalesDbContext _context;

    // Optional store time zone; direct test compositions without it keep the Venezuela fallback.
    private readonly ITimeZoneProvider? _timeZoneProvider;

    public SalesHistoryService(SalesDbContext context, ITimeZoneProvider? timeZoneProvider = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _timeZoneProvider = timeZoneProvider;
    }

    public async Task<IEnumerable<PendingPickupDto>> GetPendingPickupsAsync(
        int? cashierId = null,
        int limit = 200,
        int offset = 0,
        string? search = null,
        string? status = null,
        string? sort = null,
        CancellationToken cancellationToken = default)
    {
        // 8.2-M9: tope de la cola (default 200, max 1000 en el controlador).
        // 8.14-N1: paginación real por offset.
        // S2: search, status filter and sort are resolved server-side before Skip/Take.
        if (limit <= 0) limit = 200;
        if (offset < 0) offset = 0;

        var query = ApplyPendingPickupStatusFilter(BuildPendingPickupQuery(cashierId, search), status);

        var sales = await ApplyPendingPickupSort(query, sort)
            .Skip(offset)
            .Take(limit)
            .Select(s => new PendingPickupDto
            {
                SaleId = s.Id,
                InvoiceNumber = s.InvoiceNumber,
                Date = s.Date,
                CustomerId = s.CustomerId,
                CustomerName = s.CustomerName ?? (s.Customer != null ? s.Customer.Name : "Cliente Desconocido"),
                CustomerCedula = s.CustomerCedula ?? (s.Customer != null ? s.Customer.CedulaOrRif : "V-00000000"),
                CustomerPhone = s.Customer != null ? s.Customer.Phone : string.Empty,
                TotalUSD = s.TotalUSD,
                TotalBsS = s.TotalBsS,
                AppliedRate = s.AppliedRate,
                TotalUnits = s.Items.Sum(i => i.Quantity - i.ReturnedFromCustodyQuantity),
                DeliveredUnits = s.Items.Sum(i => i.DeliveredQuantity),
                ReturnedFromCustodyUnits = s.Items.Sum(i => i.ReturnedFromCustodyQuantity),
                DeliveryStatus = s.DeliveryStatus.ToString(),
                PickupDate = s.PickupDate,
                Items = s.Items.Select(i => new PendingPickupItemDto
                {
                    SaleItemId = i.Id,
                    ProductId = i.ProductId,
                    ProductName = i.ProductName,
                    Quantity = i.Quantity,
                    DeliveredQuantity = i.DeliveredQuantity,
                    ReturnedFromCustodyQuantity = i.ReturnedFromCustodyQuantity,
                    PendingQuantity = i.Quantity - i.DeliveredQuantity - i.ReturnedFromCustodyQuantity,
                    UnitPrice = i.UnitPrice,
                    UnitPriceBsS = i.UnitPriceBsS,
                    SubtotalBsS = i.SubtotalBsS,
                    IsCustomPrice = i.IsCustomPrice
                }).ToList()
            })
            .ToListAsync(cancellationToken);

        return sales;
    }

    public async Task<int> CountPendingPickupsAsync(
        int? cashierId = null,
        string? search = null,
        string? status = null,
        CancellationToken cancellationToken = default)
    {
        return await ApplyPendingPickupStatusFilter(BuildPendingPickupQuery(cashierId, search), status)
            .CountAsync(cancellationToken);
    }

    public async Task<(int Total, int NotPickedUp, int Partial)> GetPendingPickupStatusCountsAsync(
        int? cashierId = null,
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        // S2: chips reflect the whole search-filtered dataset; the page status filter does not
        // participate, otherwise the active chip would zero out the other ones.
        var grouped = await BuildPendingPickupQuery(cashierId, search)
            .GroupBy(s => s.DeliveryStatus)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);

        int notPickedUp = grouped.Where(g => g.Status == SaleDeliveryStatus.PendingPickup).Sum(g => g.Count);
        int partial = grouped.Where(g => g.Status == SaleDeliveryStatus.PartiallyDelivered).Sum(g => g.Count);
        return (notPickedUp + partial, notPickedUp, partial);
    }

    /// <summary>
    /// S2: single Retiros Pendientes base (Completed + custody, optional cashier and
    /// invoice/customer/cedula search) shared by page, count and chips.
    /// </summary>
    private IQueryable<Sale> BuildPendingPickupQuery(int? cashierId, string? search)
    {
        var query = _context.Sales
            .AsNoTracking()
            .Where(s => s.Status == SaleStatus.Completed
                && (s.DeliveryStatus == SaleDeliveryStatus.PendingPickup
                    || s.DeliveryStatus == SaleDeliveryStatus.PartiallyDelivered));

        if (cashierId.HasValue)
        {
            query = query.Where(s => s.CashierId == cashierId.Value);
        }

        return ApplySearchFilter(query, search, includeCashier: false);
    }

    private IQueryable<Sale> ApplySearchFilter(IQueryable<Sale> query, string? search, bool includeCashier)
    {
        if (string.IsNullOrWhiteSpace(search))
        {
            return query;
        }

        var term = search.Trim();
        var textPredicate = BuildTextSearchPredicate(term, includeCashier);

        if (!TryParseInvoicePrefix(term, out var invoicePrefix))
        {
            return query.Where(textPredicate);
        }

        var ranges = BuildInvoicePrefixRanges(invoicePrefix);
        if (ranges.Count == 0)
        {
            return query.Where(textPredicate);
        }

        var parameter = textPredicate.Parameters[0];
        var invoiceProperty = Expression.Property(parameter, nameof(Sale.InvoiceNumber));
        Expression combinedBody = textPredicate.Body;

        foreach (var (min, max) in ranges)
        {
            Expression rangePredicate = min == max
                ? Expression.Equal(
                    invoiceProperty,
                    Expression.Constant((int?)min, typeof(int?)))
                : Expression.AndAlso(
                    Expression.GreaterThanOrEqual(
                        invoiceProperty,
                        Expression.Constant((int?)min, typeof(int?))),
                    Expression.LessThanOrEqual(
                        invoiceProperty,
                        Expression.Constant((int?)max, typeof(int?))));

            combinedBody = Expression.OrElse(combinedBody, rangePredicate);
        }

        return query.Where(Expression.Lambda<Func<Sale, bool>>(combinedBody, parameter));
    }

    private Expression<Func<Sale, bool>> BuildTextSearchPredicate(string term, bool includeCashier)
    {
        // Npgsql keeps ILIKE (pg_trgm); InMemory/SQLite cannot translate it, so the test
        // harness uses the lowercased Contains equivalent (same pattern as SalesCustomerService).
        if (_context.Database.IsNpgsql())
        {
            var pattern = LikePattern.ToLikePattern(term);
            if (includeCashier)
            {
                return s =>
                    (s.CustomerName != null && EF.Functions.ILike(s.CustomerName, pattern))
                    || (s.CustomerCedula != null && EF.Functions.ILike(s.CustomerCedula, pattern))
                    || (s.Customer != null && EF.Functions.ILike(s.Customer.Name, pattern))
                    || (s.Customer != null && EF.Functions.ILike(s.Customer.CedulaOrRif, pattern))
                    || (s.Cashier != null
                        && ((s.Cashier.Name != null && EF.Functions.ILike(s.Cashier.Name, pattern))
                            || (s.Cashier.FullName != null && EF.Functions.ILike(s.Cashier.FullName, pattern))
                            || (s.Cashier.Cedula != null && EF.Functions.ILike(s.Cashier.Cedula, pattern))));
            }

            return s =>
                (s.CustomerName != null && EF.Functions.ILike(s.CustomerName, pattern))
                || (s.CustomerCedula != null && EF.Functions.ILike(s.CustomerCedula, pattern))
                || (s.Customer != null && EF.Functions.ILike(s.Customer.Name, pattern))
                || (s.Customer != null && EF.Functions.ILike(s.Customer.CedulaOrRif, pattern));
        }

        var lowered = term.ToLower();
        if (includeCashier)
        {
            return s =>
                (s.CustomerName != null && s.CustomerName.ToLower().Contains(lowered))
                || (s.CustomerCedula != null && s.CustomerCedula.ToLower().Contains(lowered))
                || (s.Customer != null && s.Customer.Name.ToLower().Contains(lowered))
                || (s.Customer != null && s.Customer.CedulaOrRif.ToLower().Contains(lowered))
                || (s.Cashier != null
                    && ((s.Cashier.Name != null && s.Cashier.Name.ToLower().Contains(lowered))
                        || (s.Cashier.FullName != null && s.Cashier.FullName.ToLower().Contains(lowered))
                        || (s.Cashier.Cedula != null && s.Cashier.Cedula.ToLower().Contains(lowered))));
        }

        return s =>
            (s.CustomerName != null && s.CustomerName.ToLower().Contains(lowered))
            || (s.CustomerCedula != null && s.CustomerCedula.ToLower().Contains(lowered))
            || (s.Customer != null && s.Customer.Name.ToLower().Contains(lowered))
            || (s.Customer != null && s.Customer.CedulaOrRif.ToLower().Contains(lowered));
    }

    internal static bool TryParseInvoicePrefix(string term, out int prefix)
    {
        prefix = 0;
        if (string.IsNullOrEmpty(term))
        {
            return false;
        }

        for (int i = 0; i < term.Length; i++)
        {
            if (!char.IsAsciiDigit(term[i]))
            {
                return false;
            }
        }

        return int.TryParse(term, NumberStyles.None, CultureInfo.InvariantCulture, out prefix);
    }

    internal static List<(int Min, int Max)> BuildInvoicePrefixRanges(int prefix)
    {
        var ranges = new List<(int Min, int Max)>();
        if (prefix < 0)
        {
            return ranges;
        }

        if (prefix == 0)
        {
            ranges.Add((0, 0));
            return ranges;
        }

        long min = prefix;
        long max = prefix;
        while (min <= int.MaxValue)
        {
            int clampedMax = max >= int.MaxValue ? int.MaxValue : (int)max;
            ranges.Add(((int)min, clampedMax));

            if (min > int.MaxValue / 10)
            {
                break;
            }

            min *= 10;
            max = max * 10 + 9;
        }

        return ranges;
    }

    private static IQueryable<Sale> ApplyPendingPickupStatusFilter(IQueryable<Sale> query, string? status)
    {
        if (string.IsNullOrWhiteSpace(status)
            || string.Equals(status, "All", StringComparison.OrdinalIgnoreCase))
        {
            return query;
        }

        if (string.Equals(status, "NotPickedUp", StringComparison.OrdinalIgnoreCase))
        {
            return query.Where(s => s.DeliveryStatus == SaleDeliveryStatus.PendingPickup);
        }

        if (string.Equals(status, "Partial", StringComparison.OrdinalIgnoreCase))
        {
            return query.Where(s => s.DeliveryStatus == SaleDeliveryStatus.PartiallyDelivered);
        }

        // Unknown value: ignored to preserve the clients' tolerant contract.
        return query;
    }

    private static IQueryable<Sale> ApplyPendingPickupSort(IQueryable<Sale> query, string? sort)
    {
        if (string.Equals(sort, "OldestFirst", StringComparison.OrdinalIgnoreCase))
        {
            return query.OrderBy(s => s.Date).ThenBy(s => s.Id);
        }

        if (string.Equals(sort, "MostPendingUnits", StringComparison.OrdinalIgnoreCase))
        {
            // Final Id tiebreak: without it, two sales with the same pending units and date
            // could swap position across pages and duplicate or skip rows.
            return query
                .OrderByDescending(s => s.Items.Sum(i => i.Quantity - i.DeliveredQuantity - i.ReturnedFromCustodyQuantity))
                .ThenByDescending(s => s.Date)
                .ThenByDescending(s => s.Id);
        }

        return query.OrderByDescending(s => s.Date).ThenByDescending(s => s.Id);
    }

    public async Task<(IEnumerable<SaleHistoryDto> Items, int TotalCount)> GetSalesHistoryAsync(
        int page,
        int pageSize,
        DateTime? startDate,
        DateTime? endDate,
        string? search = null,
        string? saleCondition = null,
        int? cashierId = null,
        CancellationToken cancellationToken = default)
    {
        var query = _context.Sales
            .AsNoTracking()
            .Include(s => s.Cashier)
            .Include(s => s.Customer)
            .Where(s => s.Status == SaleStatus.Completed);

        // 8.9-B2: filtro de propiedad para el rol Cashier.
        if (cashierId.HasValue)
        {
            query = query.Where(s => s.CashierId == cashierId.Value);
        }

        query = ApplySaleConditionFilter(query, saleCondition);

        // La columna Date es "timestamp with time zone" (UTC): Npgsql rechaza parámetros
        // DateTime con Kind != Utc. Se utiliza TimeZoneHelper.GetUtcRange para convertir las
        // fechas calendario locales (zona configurada del comercio; fallback Venezuela UTC-4) a
        // límites exactos UTC de inicio y fin inclusivo del día, garantizando que las ventas
        // nocturnas se incluyan correctamente.
        bool shouldDefaultRange = !startDate.HasValue && !endDate.HasValue;
        bool shouldDefaultEndDate = startDate.HasValue && !endDate.HasValue;
        TimeZoneInfo timeZone = _timeZoneProvider is null
            ? TimeZoneHelper.GetVenezuelaTimeZone()
            : await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);

        DateTime? effectiveStartDate = startDate;
        DateTime? effectiveEndDate = endDate;
        if (shouldDefaultRange)
        {
            var todayLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, timeZone).Date;
            effectiveStartDate = todayLocal.AddDays(-DefaultHistoryWindowDays);
            effectiveEndDate = todayLocal;
        }
        else if (shouldDefaultEndDate)
        {
            var nowUtc = DateTime.UtcNow;
            effectiveEndDate = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, timeZone).Date;
        }

        var (startUtc, endExclusiveUtc) = TimeZoneHelper.GetUtcRange(
            effectiveStartDate,
            effectiveEndDate,
            timeZone,
            defaultEndDateToToday: false);

        if (startUtc.HasValue) query = query.Where(s => s.Date >= startUtc.Value);
        if (endExclusiveUtc.HasValue) query = query.Where(s => s.Date < endExclusiveUtc.Value);

        // Búsqueda multicampo: ILIKE/Contains para texto y rangos acotados para InvoiceNumber
        // (aprovecha IX_Sales_InvoiceNumber sin casts ni ToString().Contains()).
        query = ApplySearchFilter(query, search, includeCashier: true);

        int totalCount = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderByDescending(s => s.Date)
            // Lote 20: desempate estable para que Skip/Take no repita ni omita ventas del mismo día.
            .ThenByDescending(s => s.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(s => new SaleHistoryDto
            {
                Id = s.Id,
                InvoiceNumber = s.InvoiceNumber,
                Date = s.Date,
                TotalUSD = s.TotalUSD,
                AppliedRate = s.AppliedRate,
                TotalBsS = s.TotalBsS,
                RoundingAdjustment = _context.Receivables.Any(r => r.SaleId == s.Id) ? 0m : s.RoundingAdjustment,
                Status = s.Status.ToString(),
                FinalPaidAmountBsS = s.FinalPaidAmountBsS,
                CashierName = s.Cashier != null ? (!string.IsNullOrWhiteSpace(s.Cashier.Name) ? s.Cashier.Name : (!string.IsNullOrWhiteSpace(s.Cashier.FullName) ? s.Cashier.FullName : s.Cashier.Cedula)) : "Usuario Desconocido",
                CustomerName = s.CustomerName ?? (s.Customer != null ? s.Customer.Name : "Consumidor Final"),
                CustomerCedula = s.CustomerCedula ?? (s.Customer != null ? s.Customer.CedulaOrRif : "V-00000000"),
                DeliveryStatus = s.DeliveryStatus.ToString(),
                PickupDate = s.PickupDate
            })
            .ToListAsync(cancellationToken);

        var saleIds = items.Select(s => s.Id).ToList();
        foreach (var dto in items)
        {
            // DateLocal uses the store zone resolved for this request, not a hardcoded UTC-4.
            dto.DateLocal = ToStoreLocal(dto.Date, timeZone);
        }

        if (saleIds.Count > 0)
        {
            var receivablesBySale = await _context.Receivables
                .AsNoTracking()
                .Where(r => saleIds.Contains(r.SaleId) && r.Status != ReceivableStatus.Anulada)
                .Select(r => new { r.SaleId, r.Status, r.BalanceUSD, r.HistoricalRate })
                .ToDictionaryAsync(x => x.SaleId, cancellationToken);

            var returnAggs = await _context.SalesReturns
                .AsNoTracking()
                .Where(r => saleIds.Contains(r.OriginalOrderId))
                .GroupBy(r => r.OriginalOrderId)
                .Select(g => new
                {
                    SaleId = g.Key,
                    Count = g.Count(),
                    ReturnedBsS = g.Sum(r => r.TotalReturnedBsS),
                    ReturnedUsd = g.Sum(r => r.TotalReturnedUsd)
                })
                .ToDictionaryAsync(x => x.SaleId, cancellationToken);

            var purchasedBySale = await _context.SaleItems
                .AsNoTracking()
                .Where(i => saleIds.Contains(i.SaleId))
                .GroupBy(i => i.SaleId)
                .Select(g => new { SaleId = g.Key, TotalQty = g.Sum(i => i.Quantity) })
                .ToDictionaryAsync(x => x.SaleId, x => x.TotalQty, cancellationToken);

            var returnedQtyBySale = await _context.SalesReturnItems
                .AsNoTracking()
                .Where(ri => saleIds.Contains(ri.SalesReturn.OriginalOrderId))
                .GroupBy(ri => ri.SalesReturn.OriginalOrderId)
                .Select(g => new
                {
                    SaleId = g.Key,
                    Qty = g.Sum(ri => ri.GoodConditionQty + ri.DamagedMermaQty + ri.CustodyReleasedQty)
                })
                .ToDictionaryAsync(x => x.SaleId, x => x.Qty, cancellationToken);

            foreach (var dto in items)
            {
                if (receivablesBySale.TryGetValue(dto.Id, out var receivable))
                {
                    ApplyCreditFields(dto, receivable.Status, receivable.BalanceUSD, receivable.HistoricalRate);
                }

                if (returnAggs.TryGetValue(dto.Id, out var agg))
                {
                    dto.SalesReturnsCount = agg.Count;
                    dto.TotalReturnedBsS = agg.ReturnedBsS;
                    dto.TotalReturnedUsd = agg.ReturnedUsd;
                    decimal purchased = purchasedBySale.GetValueOrDefault(dto.Id);
                    decimal returned = returnedQtyBySale.GetValueOrDefault(dto.Id);
                    dto.IsFullyReturned = purchased > 0m && returned >= purchased;
                }
            }
        }

        return (items, totalCount);
    }

    public async Task<SaleHistoryDto> GetSaleHistoryDetailAsync(
        int saleId,
        CancellationToken cancellationToken = default)
    {
        var sale = await _context.Sales
            .AsNoTracking()
            .AsSplitQuery()
            .Include(s => s.Items)
            .Include(s => s.Payments)
                .ThenInclude(p => p.PaymentMethod)
            .Include(s => s.Payments)
                .ThenInclude(p => p.SalesReturn)
            .Include(s => s.Cashier)
            .Include(s => s.Customer)
            .FirstOrDefaultAsync(s => s.Id == saleId, cancellationToken);

        if (sale == null) throw new KeyNotFoundException($"Sale {saleId} not found.");

        var dto = await MapToHistoryDetailAsync(sale, cancellationToken);

        var returns = await _context.SalesReturns
            .AsNoTracking()
            .AsSplitQuery()
            .Include(r => r.Items)
            .Include(r => r.ExchangeOrder)
            .Include(r => r.CreatedByUser)
            .Include(r => r.AuthorizedByUser)
            .Where(r => r.OriginalOrderId == saleId)
            .OrderByDescending(r => r.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        if (returns.Count > 0)
        {
            dto.SalesReturns = returns.Select(SalesReturnService.MapSummaryDto).ToList();
            dto.SalesReturnsCount = returns.Count;
            dto.TotalReturnedBsS = returns.Sum(r => r.TotalReturnedBsS);
            dto.TotalReturnedUsd = returns.Sum(r => r.TotalReturnedUsd);
            decimal purchased = sale.Items.Sum(i => i.Quantity);
            decimal returnedQty = returns.SelectMany(r => r.Items).Sum(i => i.GoodConditionQty + i.DamagedMermaQty + i.CustodyReleasedQty);
            dto.IsFullyReturned = purchased > 0m && returnedQty >= purchased;
        }

        return dto;
    }

    /// <summary>
    /// Async variant used by callers that already materialized a Sale (detail and
    /// ConfirmPickup): applies the configured store zone to DateLocal.
    /// </summary>
    internal async Task<SaleHistoryDto> MapToHistoryDetailAsync(Sale sale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sale);
        var dto = MapToHistoryDetail(sale);
        TimeZoneInfo timeZone = _timeZoneProvider is null
            ? TimeZoneHelper.GetVenezuelaTimeZone()
            : await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);
        dto.DateLocal = ToStoreLocal(dto.Date, timeZone);

        // La condición de crédito forma parte del detalle de historial: la obligación CxC no
        // anulada define la marca y su saldo vivo se proyecta con la tasa congelada.
        var receivable = await _context.Receivables
            .AsNoTracking()
            .Where(r => r.SaleId == sale.Id && r.Status != ReceivableStatus.Anulada)
            .Select(r => new { r.Status, r.BalanceUSD, r.HistoricalRate })
            .FirstOrDefaultAsync(cancellationToken);

        if (receivable != null)
        {
            ApplyCreditFields(dto, receivable.Status, receivable.BalanceUSD, receivable.HistoricalRate);
            dto.RoundingAdjustment = 0m;
        }
        else if (await _context.Receivables
            .AsNoTracking()
            .AnyAsync(r => r.SaleId == sale.Id, cancellationToken))
        {
            dto.RoundingAdjustment = 0m;
        }

        // Multi-leg Change (S6): change legs are the SalePayment Expense CashTransactions
        // (explicit legs and legacy automatic single-leg change); gross Payments stay intact.
        var changeTransactions = await _context.CashTransactions
            .AsNoTracking()
            .Include(t => t.PaymentMethod)
            .Where(t => t.SaleId == sale.Id
                && t.Type == CashTransactionType.Expense
                && t.Source == CashTransactionSource.SalePayment)
            .OrderBy(t => t.Id)
            .ToListAsync(cancellationToken);

        if (changeTransactions.Count > 0)
        {
            dto.ChangeLegs = changeTransactions
                .Select(t => new SaleChangeLegDto
                {
                    MethodName = t.PaymentMethod?.Name
                        ?? (t.PaymentMethodId.HasValue ? $"Método #{t.PaymentMethodId.Value}" : "Efectivo"),
                    CurrencyCode = t.CurrencyCode
                        ?? (t.PaymentMethod != null
                            ? PaymentMethodCurrencyResolver.ResolveStoredOrName(t.PaymentMethod.Currency, t.PaymentMethod.Name)
                            : PaymentMethodCurrencyResolver.LocalCurrency),
                    AmountBsS = t.AmountLocal,
                    AmountUSD = t.AmountUsd,
                    Reference = t.ReferenceNumber,
                    IsCash = t.PaymentMethod?.IsCash ?? t.IsPhysicalCash
                })
                .ToList();
            dto.TotalChangeBsS = dto.ChangeLegs.Sum(leg => leg.AmountBsS);
            dto.TotalChangeUSD = dto.ChangeLegs.Sum(leg => leg.AmountUSD);
        }

        return dto;
    }

    /// <summary>
    /// S2: condición de venta resuelta en servidor. `credit` = existe obligación CxC no anulada
    /// (la marca sobrevive al pago de la deuda); `cash` = su negación. Vacío o desconocido =
    /// todas, para conservar el contrato tolerante de los clientes existentes.
    /// </summary>
    private IQueryable<Sale> ApplySaleConditionFilter(IQueryable<Sale> query, string? saleCondition)
    {
        string condition = (saleCondition ?? string.Empty).Trim();

        if (string.Equals(condition, "credit", StringComparison.OrdinalIgnoreCase))
        {
            return query.Where(s => _context.Receivables
                .Any(r => r.SaleId == s.Id && r.Status != ReceivableStatus.Anulada));
        }

        if (string.Equals(condition, "cash", StringComparison.OrdinalIgnoreCase))
        {
            return query.Where(s => !_context.Receivables
                .Any(r => r.SaleId == s.Id && r.Status != ReceivableStatus.Anulada));
        }

        return query;
    }

    private static void ApplyCreditFields(
        SaleHistoryDto dto,
        ReceivableStatus status,
        decimal balanceUsd,
        decimal historicalRate)
    {
        dto.IsCredit = true;
        dto.CreditStatus = NormalizeCreditStatus(status);
        dto.CreditBalanceUSD = balanceUsd;
        dto.CreditBalanceBsS = Math.Round(balanceUsd * historicalRate, 2, MidpointRounding.AwayFromZero);
    }

    private static string NormalizeCreditStatus(ReceivableStatus status) => status switch
    {
        ReceivableStatus.Pagada => "Saldada",
        ReceivableStatus.Parcial => "Parcial",
        _ => "Pendiente"
    };

    // 8.9-M17: mapeo único a SaleHistoryDto para que ConfirmPickup y el detalle produzcan
    // exactamente el mismo DTO.
    internal static SaleHistoryDto MapToHistoryDetail(Sale sale, bool isCreditSale = false)
    {
        return new SaleHistoryDto
        {
            Id = sale.Id,
            InvoiceNumber = sale.InvoiceNumber,
            Date = sale.Date,
            TotalUSD = sale.TotalUSD,
            AppliedRate = sale.AppliedRate,
            TotalBsS = sale.TotalBsS,
            RoundingAdjustment = isCreditSale ? 0m : sale.RoundingAdjustment,
            Status = sale.Status.ToString(),
            FinalPaidAmountBsS = sale.FinalPaidAmountBsS,
            CashierName = sale.Cashier != null ? (!string.IsNullOrWhiteSpace(sale.Cashier.Name) ? sale.Cashier.Name : (!string.IsNullOrWhiteSpace(sale.Cashier.FullName) ? sale.Cashier.FullName : sale.Cashier.Cedula)) : "Usuario Desconocido",
            CustomerName = sale.CustomerName ?? (sale.Customer != null ? sale.Customer.Name : "Consumidor Final"),
            CustomerCedula = sale.CustomerCedula ?? (sale.Customer != null ? sale.Customer.CedulaOrRif : "V-00000000"),
            DeliveryStatus = sale.DeliveryStatus.ToString(),
            PickupDate = sale.PickupDate,
            Items = sale.Items.Select(i => new SaleItemHistoryDto
            {
                Id = i.Id,
                ProductName = i.ProductName,
                Quantity = i.Quantity,
                UnitPrice = i.UnitPrice,
                UnitPriceBsS = i.UnitPriceBsS,
                SubtotalBsS = i.SubtotalBsS,
                IsCustomPrice = i.IsCustomPrice
            }).ToList(),
            Payments = sale.Payments.Select(p => new PaymentDetailDto
            {
                MethodName = p.PaymentMethod != null
                    ? p.PaymentMethod.Name
                    : (p.SalesReturnId.HasValue
                        ? "Cobro con Crédito de Devolución"
                        : (p.CustomerCreditMovementId.HasValue ? $"Saldo a Favor ({p.CurrencyCode ?? "Bs.S"})" : "Desconocido")),
                AmountBsS = p.AmountBsS,
                Reference = p.ReferenceNumber ?? p.SalesReturn?.ReturnNumber
            }).ToList()
        };
    }

    private static DateTime ToStoreLocal(DateTime value, TimeZoneInfo timeZone) =>
        value.Kind == DateTimeKind.Utc ? TimeZoneInfo.ConvertTimeFromUtc(value, timeZone) : value;
}
