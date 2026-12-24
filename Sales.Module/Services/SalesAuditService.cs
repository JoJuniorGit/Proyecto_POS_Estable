using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Interfaces;

namespace Sales.Module.Services;

/// <summary>
/// Consulta de solo lectura de la Auditoría de ventas por medio de pago: cierres de caja
/// disponibles (último por defecto) y, para el cierre elegido, los pagos de las ventas
/// completadas de su día de negocio repartidos en Punto, Biopago y Transferencia / Pago Móvil.
/// </summary>
public sealed class SalesAuditService : ISalesAuditService
{
    private static readonly (SalesAuditPaymentCategory Category, string Key, string Label)[] GroupDefinitions =
    {
        (SalesAuditPaymentCategory.Punto, SalesAuditPaymentGroupKeys.Punto, "Punto"),
        (SalesAuditPaymentCategory.Biopago, SalesAuditPaymentGroupKeys.Biopago, "Biopago"),
        (SalesAuditPaymentCategory.TransferenciaPagoMovil, SalesAuditPaymentGroupKeys.TransferenciaPagoMovil, "Transferencia / Pago Móvil")
    };

    private readonly SalesDbContext _context;

    public SalesAuditService(SalesDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    public async Task<SalesAuditResponseDto> GetSalesAuditAsync(
        int? closureId,
        CancellationToken cancellationToken = default)
    {
        var closureRows = await _context.DailyClosures
            .AsNoTracking()
            .OrderByDescending(closure => closure.Id)
            .Select(closure => new
            {
                closure.Id,
                closure.BusinessDay,
                closure.ClosureDate,
                closure.UserId
            })
            .ToListAsync(cancellationToken);

        var cashierNames = await ResolveCashierNamesAsync(closureRows.Select(row => row.UserId), cancellationToken);
        var closures = closureRows
            .Select(row => new SalesAuditClosureDto
            {
                Id = row.Id,
                BusinessDay = row.BusinessDay,
                ClosedAtUtc = row.ClosureDate,
                CashierName = ResolveCashierName(row.UserId, cashierNames)
            })
            .ToList();

        var selected = closureId.HasValue
            ? closures.FirstOrDefault(closure => closure.Id == closureId.Value)
            : closures.FirstOrDefault();

        if (closureId.HasValue && selected is null)
        {
            throw new KeyNotFoundException($"El cierre de caja {closureId.Value} no existe.");
        }

        if (selected is null)
        {
            return new SalesAuditResponseDto
            {
                Closures = closures,
                SelectedClosure = null,
                Groups = BuildGroups(Array.Empty<PaymentRow>())
            };
        }

        var rows = await LoadPaymentRowsAsync(selected.BusinessDay, cancellationToken);
        return new SalesAuditResponseDto
        {
            Closures = closures,
            SelectedClosure = selected,
            Groups = BuildGroups(rows)
        };
    }

    private async Task<List<PaymentRow>> LoadPaymentRowsAsync(
        DateOnly businessDay,
        CancellationToken cancellationToken)
    {
        return await (
                from payment in _context.SalePayments.AsNoTracking()
                join sale in _context.Sales.AsNoTracking() on payment.SaleId equals sale.Id
                join method in _context.PaymentMethods.AsNoTracking() on payment.PaymentMethodId equals method.Id
                where sale.BusinessDay == businessDay
                    && sale.Status == SaleStatus.Completed
                orderby payment.CreatedAt descending, payment.Id descending
                select new PaymentRow
                {
                    SaleId = sale.Id,
                    InvoiceNumber = sale.InvoiceNumber,
                    PaymentDateUtc = payment.CreatedAt,
                    CustomerName = sale.CustomerName,
                    PaymentMethodName = method.Name,
                    MethodCurrency = method.Currency,
                    ReferenceNumber = payment.ReferenceNumber,
                    AmountUsd = payment.Amount,
                    AmountBsS = payment.AmountBsS,
                    CurrencyCode = payment.CurrencyCode,
                    IsCashAdvance = sale.SaleType == SaleType.CashAdvance
                })
            .ToListAsync(cancellationToken);
    }

    private async Task<Dictionary<int, string>> ResolveCashierNamesAsync(
        IEnumerable<string?> userIds,
        CancellationToken cancellationToken)
    {
        var numericIds = userIds
            .Select(userId => int.TryParse(userId, out var parsed) ? parsed : (int?)null)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        if (numericIds.Count == 0)
        {
            return new Dictionary<int, string>();
        }

        return await _context.Users
            .AsNoTracking()
            .Where(user => numericIds.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, user => user.Name, cancellationToken);
    }

    private static string ResolveCashierName(string? userId, IReadOnlyDictionary<int, string> cashierNames)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return "Cajero Activo";
        }

        return int.TryParse(userId, out var numericId)
            && cashierNames.TryGetValue(numericId, out var name)
            && !string.IsNullOrWhiteSpace(name)
                ? name
                : userId;
    }

    private static IReadOnlyList<SalesAuditGroupDto> BuildGroups(IReadOnlyList<PaymentRow> rows)
    {
        var buckets = new List<PaymentRow>[GroupDefinitions.Length];
        for (var index = 0; index < buckets.Length; index++)
        {
            buckets[index] = new List<PaymentRow>();
        }

        foreach (var row in rows)
        {
            var category = SalesAuditPaymentClassifier.Classify(row.PaymentMethodName);
            if (category.HasValue)
            {
                buckets[(int)category.Value].Add(row);
            }
        }

        return GroupDefinitions
            .Select(definition =>
            {
                var items = buckets[(int)definition.Category]
                    .Select(MapRow)
                    .ToList();

                return new SalesAuditGroupDto
                {
                    Key = definition.Key,
                    Label = definition.Label,
                    Count = items.Count,
                    TotalAmountUsd = items.Sum(item => item.AmountUsd),
                    TotalAmountBsS = items.Sum(item => item.AmountBsS),
                    Items = items
                };
            })
            .ToList();
    }

    private static SalesAuditPaymentRowDto MapRow(PaymentRow row)
    {
        var currencyCode = !string.IsNullOrWhiteSpace(row.CurrencyCode)
            ? row.CurrencyCode!
            : PaymentMethodCurrencyResolver.ResolveStoredOrName(row.MethodCurrency, row.PaymentMethodName);

        return new SalesAuditPaymentRowDto
        {
            SaleId = row.SaleId,
            InvoiceNumber = row.InvoiceNumber,
            PaymentDateUtc = row.PaymentDateUtc,
            CustomerName = string.IsNullOrWhiteSpace(row.CustomerName) ? "Consumidor Final" : row.CustomerName!,
            PaymentMethodName = row.PaymentMethodName,
            ReferenceNumber = row.ReferenceNumber,
            AmountUsd = row.AmountUsd,
            AmountBsS = row.AmountBsS,
            CurrencyCode = currencyCode,
            IsCashAdvance = row.IsCashAdvance
        };
    }

    private sealed class PaymentRow
    {
        public int SaleId { get; init; }
        public int? InvoiceNumber { get; init; }
        public DateTime PaymentDateUtc { get; init; }
        public string? CustomerName { get; init; }
        public string PaymentMethodName { get; init; } = string.Empty;
        public string? MethodCurrency { get; init; }
        public string? ReferenceNumber { get; init; }
        public decimal AmountUsd { get; init; }
        public decimal AmountBsS { get; init; }
        public string? CurrencyCode { get; init; }
        public bool IsCashAdvance { get; init; }
    }
}
