using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Core.Helpers;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// S7: post-close Reporte Z snapshot. Rows and electronic change outflows live in memory until
/// the next closure/login reset, so reloading current-shift totals never wipes the result.
/// </summary>
public partial class DailyClosureViewModel
{
    public ObservableCollection<ClosureReportRowViewModel> ClosureReportRows { get; } = new();

    public ObservableCollection<ElectronicChangeOutflowRowViewModel> ElectronicChangeOutflowRows { get; } = new();

    public bool HasClosureReport => LastCreatedClosure != null
        || ClosureReportRows.Count > 0
        || ElectronicChangeOutflowRows.Count > 0;

    public bool HasElectronicChangeOutflows => ElectronicChangeOutflowRows.Count > 0;

    public bool HasClosureObservation => !string.IsNullOrWhiteSpace(LastCreatedClosure?.Observation);

    public string ClosureObservationDisplay => string.IsNullOrWhiteSpace(LastCreatedClosure?.Observation)
        ? "—"
        : LastCreatedClosure!.Observation!;

    /// <summary>
    /// Informational billing vs. cash-rounding reconciliation of the closed shift. It never
    /// feeds the drawer expected/declared totals.
    /// </summary>
    public bool HasRoundingSummary => LastCreatedClosure?.GrossInvoiceSalesBsS.HasValue == true
        && LastCreatedClosure?.NetRoundingAdjustmentBsS.HasValue == true;

    public string FacturadoNominalDisplay => LastCreatedClosure?.GrossInvoiceSalesBsS is { } gross
        ? CurrencyDisplay.FormatSecondary(gross)
        : "—";

    public string FacturadoNominalUsdDisplay => LastCreatedClosure?.GrossInvoiceSalesUsd is { } grossUsd
        ? CurrencyDisplay.FormatPrimary(grossUsd)
        : "—";

    public string AjustesRedondeoDisplay => LastCreatedClosure?.NetRoundingAdjustmentBsS is { } net
        ? FormatSignedSecondary(net)
        : "—";

    public string AjustesRedondeoUsdDisplay => LastCreatedClosure?.NetRoundingAdjustmentUsd is { } netUsd
        ? FormatSignedPrimary(netUsd)
        : "—";

    public string AjustesRedondeoDetailDisplay =>
        $"Ganancia +{CurrencyDisplay.FormatSecondary(LastCreatedClosure?.RoundingGainBsS ?? 0m)} / "
        + $"Faltante -{CurrencyDisplay.FormatSecondary(LastCreatedClosure?.RoundingShortfallBsS ?? 0m)}";

    public string CobradoFacturadoDisplay =>
        CurrencyDisplay.FormatSecondary((LastCreatedClosure?.GrossInvoiceSalesBsS ?? 0m)
            + (LastCreatedClosure?.NetRoundingAdjustmentBsS ?? 0m));

    public string CobradoFacturadoUsdDisplay =>
        CurrencyDisplay.FormatPrimary((LastCreatedClosure?.GrossInvoiceSalesUsd ?? 0m)
            + (LastCreatedClosure?.NetRoundingAdjustmentUsd ?? 0m));

    private void ApplyClosureResultSnapshot(DailyClosureDto? closure)
    {
        ClosureReportRows.Clear();
        ElectronicChangeOutflowRows.Clear();

        if (closure != null)
        {
            foreach (var detail in closure.Details ?? new List<ClosureDetailDto>())
            {
                if (detail != null)
                {
                    ClosureReportRows.Add(new ClosureReportRowViewModel(detail));
                }
            }

            foreach (var outflow in closure.ElectronicChangeOutflows ?? new List<ElectronicChangeOutflowClientDto>())
            {
                if (outflow != null)
                {
                    ElectronicChangeOutflowRows.Add(new ElectronicChangeOutflowRowViewModel(outflow));
                }
            }
        }

        OnPropertyChanged(nameof(HasClosureReport));
        OnPropertyChanged(nameof(HasElectronicChangeOutflows));
        OnPropertyChanged(nameof(HasClosureObservation));
        OnPropertyChanged(nameof(ClosureObservationDisplay));
        OnPropertyChanged(nameof(HasRoundingSummary));
        OnPropertyChanged(nameof(FacturadoNominalDisplay));
        OnPropertyChanged(nameof(FacturadoNominalUsdDisplay));
        OnPropertyChanged(nameof(AjustesRedondeoDisplay));
        OnPropertyChanged(nameof(AjustesRedondeoUsdDisplay));
        OnPropertyChanged(nameof(AjustesRedondeoDetailDisplay));
        OnPropertyChanged(nameof(CobradoFacturadoDisplay));
        OnPropertyChanged(nameof(CobradoFacturadoUsdDisplay));
    }

    private static bool HasNativeReportDetail(ClosureDetailDto row)
        => !string.IsNullOrWhiteSpace(row.Currency) || !string.IsNullOrWhiteSpace(row.Status);

    private static decimal GetDeclaredAmountForReceipt(ClosureDetailDto row)
        => HasNativeReportDetail(row) ? row.DeclaredAmount : row.ActualAmountBsS;

    private static decimal GetSystemAmountForReceipt(ClosureDetailDto row)
        => HasNativeReportDetail(row) ? row.SystemAmount : row.ExpectedAmountBsS;

    private static decimal GetDifferenceForReceipt(ClosureDetailDto row)
        => HasNativeReportDetail(row) ? row.Difference : row.DifferenceBsS;

    private static string FormatDetailAmountForReceipt(ClosureDetailDto row, decimal amount)
        => HasNativeReportDetail(row) && IsUsdCurrency(row.Currency)
            ? $"$ {CurrencyDisplay.Number(amount)}"
            : CurrencyDisplay.FormatSecondary(amount);

    private static decimal ToBsSForReceipt(ClosureDetailDto row, decimal amount, decimal exchangeRate)
        => HasNativeReportDetail(row) && IsUsdCurrency(row.Currency) && exchangeRate > 0m
            ? Math.Round(amount * exchangeRate, 2, MidpointRounding.AwayFromZero)
            : amount;

    private static void ComputeReceiptTotalsFromDetails(
        IReadOnlyList<ClosureDetailDto> details,
        decimal exchangeRate,
        out decimal expectedBsS,
        out decimal actualBsS,
        out decimal differenceBsS)
    {
        expectedBsS = 0m;
        actualBsS = 0m;
        differenceBsS = 0m;
        foreach (var row in details)
        {
            if (row is null)
            {
                continue;
            }

            expectedBsS += ToBsSForReceipt(row, GetSystemAmountForReceipt(row), exchangeRate);
            actualBsS += ToBsSForReceipt(row, GetDeclaredAmountForReceipt(row), exchangeRate);
            differenceBsS += ToBsSForReceipt(row, GetDifferenceForReceipt(row), exchangeRate);
        }

        expectedBsS = Math.Round(expectedBsS, 2, MidpointRounding.AwayFromZero);
        actualBsS = Math.Round(actualBsS, 2, MidpointRounding.AwayFromZero);
        differenceBsS = Math.Round(differenceBsS, 2, MidpointRounding.AwayFromZero);
    }

    private static bool IsUsdCurrency(string? currency)
        => string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase)
            || string.Equals(currency, "$", StringComparison.Ordinal)
            || string.Equals(currency, "US$", StringComparison.OrdinalIgnoreCase);
}

/// <summary>S7: one per-method Declarado / Sistema / Diferencia row of the post-close Reporte Z.</summary>
public sealed class ClosureReportRowViewModel
{
    public ClosureReportRowViewModel(ClosureDetailDto source)
    {
        ArgumentNullException.ThrowIfNull(source);
        PaymentMethodId = source.PaymentMethodId;
        PaymentMethodName = string.IsNullOrWhiteSpace(source.PaymentMethodName) ? "—" : source.PaymentMethodName;

        bool hasNative = !string.IsNullOrWhiteSpace(source.Currency) || !string.IsNullOrWhiteSpace(source.Status);
        if (hasNative)
        {
            Currency = string.IsNullOrWhiteSpace(source.Currency) ? "Bs.S" : source.Currency!;
            DeclaredAmount = source.DeclaredAmount;
            SystemAmount = source.SystemAmount;
            Difference = source.Difference;
            Status = string.IsNullOrWhiteSpace(source.Status) ? "Balanced" : source.Status!;
        }
        else
        {
            Currency = "Bs.S";
            DeclaredAmount = source.ActualAmountBsS;
            SystemAmount = source.ExpectedAmountBsS;
            Difference = source.DifferenceBsS;
            decimal tolerance = IsUsd
                ? ClosureTolerancePolicy.DefaultUsdTolerance
                : ClosureTolerancePolicy.DefaultBsSTolerance;
            Status = Math.Abs(source.DifferenceBsS) <= tolerance
                ? "Balanced"
                : source.DifferenceBsS > 0m ? "Surplus" : "Shortage";
        }

        IsUsd = string.Equals(Currency, "USD", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Currency, "$", StringComparison.Ordinal)
            || string.Equals(Currency, "US$", StringComparison.OrdinalIgnoreCase);
    }

    public int PaymentMethodId { get; }

    public string PaymentMethodName { get; }

    public string Currency { get; }

    public bool IsUsd { get; }

    public decimal DeclaredAmount { get; }

    public decimal SystemAmount { get; }

    public decimal Difference { get; }

    public string Status { get; }

    public string DeclaredDisplay => FormatNative(DeclaredAmount);

    public string SystemDisplay => FormatNative(SystemAmount);

    public string DifferenceDisplay
    {
        get
        {
            string prefix = Difference > 0m ? "+" : string.Empty;
            return IsUsd
                ? $"{prefix}$ {CurrencyDisplay.Number(Difference)}"
                : $"{prefix}{CurrencyDisplay.FormatSecondary(Difference)}";
        }
    }

    public string StatusDisplay => Status.Trim().ToLowerInvariant() switch
    {
        "balanced" => "Cuadrado",
        "surplus" => "Sobrante",
        "shortage" => "Faltante",
        _ => string.IsNullOrWhiteSpace(Status) ? "—" : Status
    };

    public string StatusColor => StatusKind switch
    {
        "balanced" => "#15803D",
        "surplus" => "#B45309",
        "shortage" => "#DC2626",
        _ => "#64748B"
    };

    public string StatusBadgeBackground => StatusKind switch
    {
        "balanced" => "#DCFCE7",
        "surplus" => "#FEF3C7",
        "shortage" => "#FEE2E2",
        _ => "#F1F5F9"
    };

    public string StatusBadgeForeground => StatusKind switch
    {
        "balanced" => "#15803D",
        "surplus" => "#B45309",
        "shortage" => "#B91C1C",
        _ => "#64748B"
    };

    private string StatusKind => Status.Trim().ToLowerInvariant();

    private string FormatNative(decimal amount)
        => IsUsd ? $"$ {CurrencyDisplay.Number(amount)}" : CurrencyDisplay.FormatSecondary(amount);
}

/// <summary>S7/S4: one electronic change payout row ("Vueltos entregados / Vueltos electrónicos").</summary>
public sealed class ElectronicChangeOutflowRowViewModel
{
    public ElectronicChangeOutflowRowViewModel(ElectronicChangeOutflowClientDto source)
    {
        ArgumentNullException.ThrowIfNull(source);
        SaleId = source.SaleId;
        InvoiceNumber = source.InvoiceNumber;
        CreatedAt = source.CreatedAtUtc ?? source.CreatedAt;
        PaymentMethodName = string.IsNullOrWhiteSpace(source.PaymentMethodName) ? "—" : source.PaymentMethodName;
        CurrencyCode = source.CurrencyCode;
        ReferenceNumber = source.ReferenceNumber;
        AmountUsd = source.AmountUsd;
        AmountBsS = source.AmountBsS;
        CashierName = string.IsNullOrWhiteSpace(source.CashierName) ? "—" : source.CashierName;
        InvoiceDisplay = source.InvoiceNumber.HasValue ? $"Factura N° {source.InvoiceNumber.Value:D6}" : "—";
        DateDisplay = CreatedAt.HasValue
            ? CreatedAt.Value.ToLocalTime().ToString("dd/MM/yyyy HH:mm", MoneyFormat.Culture)
            : "—";
        ReferenceDisplay = string.IsNullOrWhiteSpace(source.ReferenceNumber) ? "—" : source.ReferenceNumber;
        AmountDisplay = FormatAmount(source);
    }

    public int SaleId { get; }

    public int? InvoiceNumber { get; }

    public DateTime? CreatedAt { get; }

    public string MethodName => PaymentMethodName;

    public string PaymentMethodName { get; }

    public string? CurrencyCode { get; }

    public string? ReferenceNumber { get; }

    public decimal AmountUsd { get; }

    public decimal AmountBsS { get; }

    public decimal Amount => string.Equals(CurrencyCode, "USD", StringComparison.OrdinalIgnoreCase)
        ? AmountUsd
        : AmountBsS;

    public string CashierName { get; }

    public string InvoiceDisplay { get; }

    public string DateDisplay { get; }

    public string ReferenceDisplay { get; }

    public string AmountDisplay { get; }

    private static string FormatAmount(ElectronicChangeOutflowClientDto source)
    {
        if (string.Equals(source.CurrencyCode, "USD", StringComparison.OrdinalIgnoreCase))
        {
            return $"$ {CurrencyDisplay.Number(source.AmountUsd)}";
        }

        if (source.AmountBsS != 0m
            || string.Equals(source.CurrencyCode, "Bs.S", StringComparison.OrdinalIgnoreCase)
            || string.Equals(source.CurrencyCode, "VES", StringComparison.OrdinalIgnoreCase))
        {
            return CurrencyDisplay.FormatSecondary(source.AmountBsS);
        }

        return source.AmountUsd != 0m
            ? $"$ {CurrencyDisplay.Number(source.AmountUsd)}"
            : CurrencyDisplay.FormatSecondary(0m);
    }
}
