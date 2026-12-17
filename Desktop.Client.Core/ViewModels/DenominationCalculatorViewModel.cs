using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// S3: UI-only bill/coin counter for one physical cash declaration row. It never persists or
/// talks to the server: quantities sum directly into the row's declared native amount.
/// </summary>
public sealed partial class DenominationCalculatorViewModel : ObservableObject
{
    private static readonly decimal[] UsdDenominations =
    {
        100m, 50m, 20m, 10m, 5m, 1m, 0.5m, 0.25m, 0.1m, 0.05m, 0.01m
    };

    private static readonly decimal[] LocalDenominations =
    {
        1000m, 500m, 200m, 100m, 50m, 20m, 10m, 5m, 1m
    };

    private readonly Action<decimal>? _onTotalChanged;

    public DenominationCalculatorViewModel()
        : this(null, null)
    {
    }

    public DenominationCalculatorViewModel(string? currencyCode, Action<decimal>? onTotalChanged = null)
    {
        _onTotalChanged = onTotalChanged;
        IsUsd = IsUsdCurrency(currencyCode);
        CurrencyCode = IsUsd ? "USD" : CurrencyDisplay.LocalCurrencyCode;

        foreach (decimal denomination in IsUsd ? UsdDenominations : LocalDenominations)
        {
            Denominations.Add(new DenominationEntryViewModel(
                denomination,
                FormatDenomination(denomination, IsUsd),
                Recalculate));
        }
    }

    public ObservableCollection<DenominationEntryViewModel> Denominations { get; } = new();

    public bool IsUsd { get; }

    public string CurrencyCode { get; }

    public decimal Total { get; private set; }

    public string TotalDisplay => IsUsd
        ? $"$ {CurrencyDisplay.Number(Total)}"
        : CurrencyDisplay.FormatSecondary(Total);

    public void SetQuantity(decimal denomination, int quantity)
    {
        var entry = Denominations.FirstOrDefault(item => item.Denomination == denomination);
        if (entry is null)
        {
            return;
        }

        entry.Quantity = quantity < 0 ? 0 : quantity;
    }

    public void Reset()
    {
        foreach (var entry in Denominations)
        {
            entry.Quantity = 0;
        }
    }

    private void Recalculate()
    {
        decimal total = Math.Round(
            Denominations.Sum(entry => entry.Denomination * entry.Quantity),
            2,
            MidpointRounding.AwayFromZero);

        if (Total == total)
        {
            return;
        }

        Total = total;
        OnPropertyChanged(nameof(Total));
        OnPropertyChanged(nameof(TotalDisplay));
        _onTotalChanged?.Invoke(Total);
    }

    private static bool IsUsdCurrency(string? currencyCode)
    {
        string? normalized = currencyCode?.Trim();
        return string.Equals(normalized, "USD", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "$", StringComparison.Ordinal)
            || string.Equals(normalized, "US$", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatDenomination(decimal denomination, bool isUsd)
    {
        string number = denomination == Math.Truncate(denomination)
            ? denomination.ToString("0", CultureInfo.InvariantCulture)
            : denomination.ToString("0.00", CultureInfo.InvariantCulture).Replace('.', ',');
        return isUsd ? $"$ {number}" : $"Bs.S {number}";
    }
}

/// <summary>One denomination row inside the UI-only bill calculator.</summary>
public sealed class DenominationEntryViewModel : ObservableObject
{
    private readonly Action _onQuantityChanged;
    private int _quantity;

    public DenominationEntryViewModel(decimal denomination, string label, Action onQuantityChanged)
    {
        Denomination = denomination;
        Label = label;
        _onQuantityChanged = onQuantityChanged ?? throw new ArgumentNullException(nameof(onQuantityChanged));
    }

    public decimal Denomination { get; }

    public string Label { get; }

    public int Quantity
    {
        get => _quantity;
        set
        {
            int normalized = value < 0 ? 0 : value;
            if (SetProperty(ref _quantity, normalized))
            {
                OnPropertyChanged(nameof(QuantityText));
                OnPropertyChanged(nameof(Subtotal));
                OnPropertyChanged(nameof(SubtotalDisplay));
                _onQuantityChanged.Invoke();
            }
        }
    }

    public string QuantityText
    {
        get => Quantity == 0 ? string.Empty : Quantity.ToString(CultureInfo.InvariantCulture);
        set
        {
            string raw = value?.Trim() ?? string.Empty;
            if (raw.Length == 0)
            {
                Quantity = 0;
                return;
            }

            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                Quantity = parsed < 0 ? 0 : parsed;
            }
        }
    }

    public decimal Subtotal => Denomination * Quantity;

    public string SubtotalDisplay => CurrencyDisplay.Number(Subtotal);
}
