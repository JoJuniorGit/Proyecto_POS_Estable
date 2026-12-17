using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Core.Helpers;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// S5 (3.2b/3.2c): separated refunds display for Daily Closure. The card is fed from the
/// preview before closing, from the POST CloseShiftResult (LastCreatedClosure) after closing
/// and from GET by-date during conflict recovery, with legacy electronicRefunds-only payloads
/// still rendered as a compatible fallback.
/// </summary>
public partial class DailyClosureViewModel
{
    /// <summary>Legacy electronic refunds audit rows; kept populated alongside the unified view.</summary>
    public ObservableCollection<ElectronicRefundRowViewModel> ElectronicRefunds { get; } = new();

    /// <summary>Refunds grouped by payment method/currency (physical cash vs electronic).</summary>
    public ObservableCollection<ClosureRefundMethodGroupRowViewModel> RefundMethodGroups { get; } = new();

    /// <summary>Itemized refund rows (DEV-...) including physical and electronic classes.</summary>
    public ObservableCollection<ClosureRefundItemRowViewModel> RefundItems { get; } = new();

    private decimal _totalRefundsBsS;
    public decimal TotalRefundsBsS
    {
        get => _totalRefundsBsS;
        private set
        {
            if (SetProperty(ref _totalRefundsBsS, value))
            {
                OnPropertyChanged(nameof(TotalRefundsBsSDisplay));
                OnPropertyChanged(nameof(HasElectronicRefunds));
            }
        }
    }

    private decimal _totalRefundsUsd;
    public decimal TotalRefundsUsd
    {
        get => _totalRefundsUsd;
        private set
        {
            if (SetProperty(ref _totalRefundsUsd, value))
            {
                OnPropertyChanged(nameof(TotalRefundsUsdDisplay));
                OnPropertyChanged(nameof(HasElectronicRefunds));
            }
        }
    }

    private decimal _physicalRefundsBsS;
    public decimal PhysicalRefundsBsS
    {
        get => _physicalRefundsBsS;
        private set
        {
            if (SetProperty(ref _physicalRefundsBsS, value))
            {
                OnPropertyChanged(nameof(PhysicalRefundsBsSDisplay));
                OnPropertyChanged(nameof(HasElectronicRefunds));
            }
        }
    }

    private decimal _physicalRefundsUsd;
    public decimal PhysicalRefundsUsd
    {
        get => _physicalRefundsUsd;
        private set
        {
            if (SetProperty(ref _physicalRefundsUsd, value))
            {
                OnPropertyChanged(nameof(PhysicalRefundsUsdDisplay));
                OnPropertyChanged(nameof(HasElectronicRefunds));
            }
        }
    }

    private decimal _electronicRefundsBsS;
    public decimal ElectronicRefundsBsS
    {
        get => _electronicRefundsBsS;
        private set
        {
            if (SetProperty(ref _electronicRefundsBsS, value))
            {
                OnPropertyChanged(nameof(ElectronicRefundsBsSDisplay));
                OnPropertyChanged(nameof(HasElectronicRefunds));
            }
        }
    }

    private decimal _electronicRefundsUsd;
    public decimal ElectronicRefundsUsd
    {
        get => _electronicRefundsUsd;
        private set
        {
            if (SetProperty(ref _electronicRefundsUsd, value))
            {
                OnPropertyChanged(nameof(ElectronicRefundsUsdDisplay));
                OnPropertyChanged(nameof(HasElectronicRefunds));
            }
        }
    }

    public string TotalRefundsBsSDisplay => $"Bs.S {CurrencyDisplay.Number(TotalRefundsBsS)}";
    public string TotalRefundsUsdDisplay => $"$ {CurrencyDisplay.Number(TotalRefundsUsd)}";
    public string PhysicalRefundsBsSDisplay => $"Bs.S {CurrencyDisplay.Number(PhysicalRefundsBsS)}";
    public string PhysicalRefundsUsdDisplay => $"$ {CurrencyDisplay.Number(PhysicalRefundsUsd)}";
    public string ElectronicRefundsBsSDisplay => $"Bs.S {CurrencyDisplay.Number(ElectronicRefundsBsS)}";
    public string ElectronicRefundsUsdDisplay => $"$ {CurrencyDisplay.Number(ElectronicRefundsUsd)}";

    public bool HasAnyRefundData => ElectronicRefunds.Count > 0
        || RefundMethodGroups.Count > 0
        || RefundItems.Count > 0
        || TotalRefundsBsS != 0m
        || TotalRefundsUsd != 0m
        || PhysicalRefundsBsS != 0m
        || PhysicalRefundsUsd != 0m
        || ElectronicRefundsBsS != 0m
        || ElectronicRefundsUsd != 0m;

    /// <summary>
    /// S4/S5 snapshot application. Prefers refundsSummary (totals + byMethod + items), then
    /// top-level refundsByMethod/refundItems and finally legacy electronicRefunds. When
    /// <paramref name="preserveExistingWhenEmpty"/> is true an empty incoming snapshot never
    /// hides a section already populated from the closure result.
    /// </summary>
    private void ApplyRefundSnapshot(
        IEnumerable<ElectronicRefundClientDto>? electronicRefunds,
        DailyClosureRefundsSummaryClientDto? summary,
        IEnumerable<DailyClosureRefundByMethodClientDto>? refundsByMethod,
        IEnumerable<DailyClosureRefundItemClientDto>? refundItems,
        bool preserveExistingWhenEmpty)
    {
        var electronicList = (electronicRefunds ?? Enumerable.Empty<ElectronicRefundClientDto>())
            .Where(r => r != null)
            .ToList();
        var summaryMethods = (summary?.ByMethod ?? new List<DailyClosureRefundByMethodClientDto>())
            .Where(m => m != null)
            .ToList();
        var summaryItems = (summary?.Items ?? new List<DailyClosureRefundItemClientDto>())
            .Where(i => i != null)
            .ToList();
        var topMethods = (refundsByMethod ?? Enumerable.Empty<DailyClosureRefundByMethodClientDto>())
            .Where(m => m != null)
            .ToList();
        var topItems = (refundItems ?? Enumerable.Empty<DailyClosureRefundItemClientDto>())
            .Where(i => i != null)
            .ToList();

        bool summaryHasTotals = summary != null && (
            summary.TotalRefundsBsS != 0m || summary.TotalRefundsUsd != 0m
            || summary.PhysicalRefundsBsS != 0m || summary.PhysicalRefundsUsd != 0m
            || summary.ElectronicRefundsBsS != 0m || summary.ElectronicRefundsUsd != 0m);

        var methods = summaryMethods.Count > 0 ? summaryMethods : topMethods;
        var items = summaryItems.Count > 0 ? summaryItems : topItems;

        bool hasIncoming = electronicList.Count > 0
            || methods.Count > 0
            || items.Count > 0
            || summaryHasTotals;
        if (!hasIncoming)
        {
            if (preserveExistingWhenEmpty && HasAnyRefundData)
            {
                return;
            }

            ClearRefunds();
            return;
        }

        // Legacy payloads expose only electronicRefunds; project them into the separated view.
        if (items.Count == 0 && electronicList.Count > 0)
        {
            items = electronicList.Select(ToRefundItem).ToList();
        }

        if (methods.Count == 0 && items.Count > 0)
        {
            methods = items
                .GroupBy(i => new
                {
                    i.PaymentMethodId,
                    PaymentMethodName = i.PaymentMethodName ?? string.Empty,
                    CurrencyCode = i.CurrencyCode ?? string.Empty,
                    i.IsPhysicalCash
                })
                .Select(group => new DailyClosureRefundByMethodClientDto
                {
                    PaymentMethodId = group.Key.PaymentMethodId,
                    PaymentMethodName = group.Key.PaymentMethodName,
                    CurrencyCode = group.Key.CurrencyCode,
                    IsPhysicalCash = group.Key.IsPhysicalCash,
                    IsElectronic = !group.Key.IsPhysicalCash,
                    Count = group.Count(),
                    TotalBsS = group.Sum(i => i.AmountBsS),
                    TotalUsd = group.Sum(i => i.AmountUsd)
                })
                .ToList();
        }

        decimal totalBsS;
        decimal totalUsd;
        decimal physicalBsS;
        decimal physicalUsd;
        decimal electronicBsS;
        decimal electronicUsd;
        if (summaryHasTotals)
        {
            totalBsS = summary!.TotalRefundsBsS;
            totalUsd = summary.TotalRefundsUsd;
            physicalBsS = summary.PhysicalRefundsBsS;
            physicalUsd = summary.PhysicalRefundsUsd;
            electronicBsS = summary.ElectronicRefundsBsS;
            electronicUsd = summary.ElectronicRefundsUsd;
            if (physicalBsS == 0m && physicalUsd == 0m && electronicBsS == 0m && electronicUsd == 0m
                && (totalBsS != 0m || totalUsd != 0m))
            {
                ComputeClassTotals(items, methods, out physicalBsS, out physicalUsd, out electronicBsS, out electronicUsd);
            }
        }
        else
        {
            if (items.Count > 0)
            {
                totalBsS = items.Sum(i => i.AmountBsS);
                totalUsd = items.Sum(i => i.AmountUsd);
                physicalBsS = items.Where(i => i.IsPhysicalCash).Sum(i => i.AmountBsS);
                physicalUsd = items.Where(i => i.IsPhysicalCash).Sum(i => i.AmountUsd);
                electronicBsS = items.Where(i => !i.IsPhysicalCash).Sum(i => i.AmountBsS);
                electronicUsd = items.Where(i => !i.IsPhysicalCash).Sum(i => i.AmountUsd);
            }
            else
            {
                totalBsS = methods.Sum(m => m.TotalBsS);
                totalUsd = methods.Sum(m => m.TotalUsd);
                physicalBsS = methods.Where(m => m.IsPhysicalCash).Sum(m => m.TotalBsS);
                physicalUsd = methods.Where(m => m.IsPhysicalCash).Sum(m => m.TotalUsd);
                electronicBsS = methods.Where(m => !m.IsPhysicalCash).Sum(m => m.TotalBsS);
                electronicUsd = methods.Where(m => !m.IsPhysicalCash).Sum(m => m.TotalUsd);
            }
        }

        // Keep the legacy audit collection populated: use the explicit list when present,
        // otherwise derive electronic rows from the separated items.
        var legacyRecords = electronicList.Count > 0
            ? electronicList
            : items.Where(i => !i.IsPhysicalCash).Select(ToElectronicRefund).ToList();

        ElectronicRefunds.Clear();
        foreach (var record in legacyRecords)
        {
            ElectronicRefunds.Add(new ElectronicRefundRowViewModel(record));
        }

        RefundMethodGroups.Clear();
        foreach (var method in methods)
        {
            RefundMethodGroups.Add(new ClosureRefundMethodGroupRowViewModel(method));
        }

        RefundItems.Clear();
        foreach (var item in items)
        {
            RefundItems.Add(new ClosureRefundItemRowViewModel(item));
        }

        TotalRefundsBsS = totalBsS;
        TotalRefundsUsd = totalUsd;
        PhysicalRefundsBsS = physicalBsS;
        PhysicalRefundsUsd = physicalUsd;
        ElectronicRefundsBsS = electronicBsS;
        ElectronicRefundsUsd = electronicUsd;
        OnPropertyChanged(nameof(HasElectronicRefunds));
    }

    private static void ComputeClassTotals(
        IReadOnlyList<DailyClosureRefundItemClientDto> items,
        IReadOnlyList<DailyClosureRefundByMethodClientDto> methods,
        out decimal physicalBsS,
        out decimal physicalUsd,
        out decimal electronicBsS,
        out decimal electronicUsd)
    {
        if (items.Count > 0)
        {
            physicalBsS = items.Where(i => i.IsPhysicalCash).Sum(i => i.AmountBsS);
            physicalUsd = items.Where(i => i.IsPhysicalCash).Sum(i => i.AmountUsd);
            electronicBsS = items.Where(i => !i.IsPhysicalCash).Sum(i => i.AmountBsS);
            electronicUsd = items.Where(i => !i.IsPhysicalCash).Sum(i => i.AmountUsd);
            return;
        }

        physicalBsS = methods.Where(m => m.IsPhysicalCash).Sum(m => m.TotalBsS);
        physicalUsd = methods.Where(m => m.IsPhysicalCash).Sum(m => m.TotalUsd);
        electronicBsS = methods.Where(m => !m.IsPhysicalCash).Sum(m => m.TotalBsS);
        electronicUsd = methods.Where(m => !m.IsPhysicalCash).Sum(m => m.TotalUsd);
    }

    private void ClearRefunds()
    {
        ElectronicRefunds.Clear();
        RefundMethodGroups.Clear();
        RefundItems.Clear();
        TotalRefundsBsS = 0m;
        TotalRefundsUsd = 0m;
        PhysicalRefundsBsS = 0m;
        PhysicalRefundsUsd = 0m;
        ElectronicRefundsBsS = 0m;
        ElectronicRefundsUsd = 0m;
        OnPropertyChanged(nameof(HasElectronicRefunds));
    }

    private static DailyClosureRefundItemClientDto ToRefundItem(ElectronicRefundClientDto source)
    {
        bool isUsd = string.Equals(source.CurrencyCode, "USD", StringComparison.OrdinalIgnoreCase);
        return new DailyClosureRefundItemClientDto
        {
            ReturnNumber = source.ReturnNumber ?? string.Empty,
            InvoiceNumber = source.InvoiceNumber,
            CreatedAtUtc = source.CreatedAtUtc,
            PaymentMethodName = source.PaymentMethodName ?? string.Empty,
            CurrencyCode = source.CurrencyCode,
            IsPhysicalCash = false,
            ReferenceNumber = source.ReferenceNumber,
            AmountBsS = source.AmountBsS ?? (isUsd ? 0m : source.Amount),
            AmountUsd = source.AmountUsd ?? (isUsd ? source.Amount : 0m),
            CashierName = source.CashierName,
            AuthorizedByUserName = source.AuthorizedByUserName
        };
    }

    private static ElectronicRefundClientDto ToElectronicRefund(DailyClosureRefundItemClientDto source)
    {
        bool isUsd = string.Equals(source.CurrencyCode, "USD", StringComparison.OrdinalIgnoreCase);
        return new ElectronicRefundClientDto
        {
            ReturnNumber = source.ReturnNumber ?? string.Empty,
            InvoiceNumber = source.InvoiceNumber,
            CreatedAtUtc = source.CreatedAtUtc,
            PaymentMethodName = source.PaymentMethodName ?? string.Empty,
            ReferenceNumber = source.ReferenceNumber,
            Amount = isUsd ? source.AmountUsd : source.AmountBsS,
            AmountBsS = source.AmountBsS,
            AmountUsd = source.AmountUsd,
            CurrencyCode = source.CurrencyCode,
            CashierName = source.CashierName ?? string.Empty,
            AuthorizedByUserName = source.AuthorizedByUserName
        };
    }
}

/// <summary>One grouped refund line by payment method/currency and physical/electronic class.</summary>
public sealed class ClosureRefundMethodGroupRowViewModel
{
    public ClosureRefundMethodGroupRowViewModel(DailyClosureRefundByMethodClientDto source)
    {
        ArgumentNullException.ThrowIfNull(source);
        PaymentMethodId = source.PaymentMethodId;
        PaymentMethodName = string.IsNullOrWhiteSpace(source.PaymentMethodName) ? "—" : source.PaymentMethodName;
        CurrencyCode = source.CurrencyCode ?? string.Empty;
        IsPhysicalCash = source.IsPhysicalCash;
        IsElectronic = source.IsElectronic || !source.IsPhysicalCash;
        Count = source.Count;
        TotalBsS = source.TotalBsS;
        TotalUsd = source.TotalUsd;
    }

    public int? PaymentMethodId { get; }
    public string PaymentMethodName { get; }
    public string CurrencyCode { get; }
    public bool IsPhysicalCash { get; }
    public bool IsElectronic { get; }
    public int Count { get; }
    public decimal TotalBsS { get; }
    public decimal TotalUsd { get; }

    public string ClassDisplay => IsPhysicalCash ? "Efectivo físico" : "Electrónico";
    public string CountDisplay => Count == 1 ? "1 devolución" : $"{Count} devoluciones";
    public string AmountDisplay => FormatDualAmount(TotalBsS, TotalUsd);

    internal static string FormatDualAmount(decimal amountBsS, decimal amountUsd)
    {
        bool hasBsS = amountBsS != 0m;
        bool hasUsd = amountUsd != 0m;
        if (hasBsS && hasUsd)
        {
            return $"Bs.S {CurrencyDisplay.Number(amountBsS)} · $ {CurrencyDisplay.Number(amountUsd)}";
        }

        if (hasUsd)
        {
            return $"$ {CurrencyDisplay.Number(amountUsd)}";
        }

        return $"Bs.S {CurrencyDisplay.Number(amountBsS)}";
    }
}

/// <summary>One itemized refund row (DEV-...) in the separated Devoluciones / Reembolsos card.</summary>
public sealed class ClosureRefundItemRowViewModel
{
    public ClosureRefundItemRowViewModel(DailyClosureRefundItemClientDto source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ReturnNumber = string.IsNullOrWhiteSpace(source.ReturnNumber) ? "—" : source.ReturnNumber;
        InvoiceDisplay = source.InvoiceNumber.HasValue ? $"Factura N° {source.InvoiceNumber.Value:D6}" : "—";
        DateDisplay = source.CreatedAtUtc.HasValue
            ? source.CreatedAtUtc.Value.ToLocalTime().ToString("dd/MM/yyyy HH:mm", MoneyFormat.Culture)
            : "—";
        PaymentMethodName = string.IsNullOrWhiteSpace(source.PaymentMethodName) ? "—" : source.PaymentMethodName;
        ReferenceDisplay = string.IsNullOrWhiteSpace(source.ReferenceNumber) ? "—" : source.ReferenceNumber;
        AmountBsS = source.AmountBsS;
        AmountUsd = source.AmountUsd;
        AmountDisplay = ClosureRefundMethodGroupRowViewModel.FormatDualAmount(source.AmountBsS, source.AmountUsd);
        IsPhysicalCash = source.IsPhysicalCash;
        ClassTag = source.IsPhysicalCash ? "Efectivo físico" : "Electrónico";
        CashierName = string.IsNullOrWhiteSpace(source.CashierName) ? "—" : source.CashierName;
        AuthorizerDisplay = string.IsNullOrWhiteSpace(source.AuthorizedByUserName) ? "—" : source.AuthorizedByUserName;
    }

    public string ReturnNumber { get; }
    public string InvoiceDisplay { get; }
    public string DateDisplay { get; }
    public string PaymentMethodName { get; }
    public string ReferenceDisplay { get; }
    public decimal AmountBsS { get; }
    public decimal AmountUsd { get; }
    public string AmountDisplay { get; }
    public bool IsPhysicalCash { get; }
    public string ClassTag { get; }
    public string CashierName { get; }
    public string AuthorizerDisplay { get; }
}
