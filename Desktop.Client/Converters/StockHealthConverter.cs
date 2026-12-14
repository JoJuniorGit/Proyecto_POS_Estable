using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Desktop.Client.Converters;

/// <summary>
/// Presentation-only resolver for the product editor stock badges: compares the current stock
/// with the configured low-stock threshold and returns a state token, a visibility or the pill
/// label. It never mutates the values; the number keeps the dialog's existing tabular format.
/// </summary>
public sealed class StockHealthConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var isLow = IsLowStock(values);

        return (parameter as string) switch
        {
            "visibility" => isLow ? Visibility.Visible : Visibility.Collapsed,
            "healthy-visibility" => isLow ? Visibility.Collapsed : Visibility.Visible,
            "text" => BuildLabel(values, isLow),
            _ => isLow ? "low" : "healthy",
        };
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException("Stock health is display-only.");

    private static bool IsLowStock(object[] values)
        => values.Length >= 2
            && TryGetDecimal(values[0], out var stock)
            && TryGetDecimal(values[1], out var threshold)
            && stock <= threshold;

    private static string BuildLabel(object[] values, bool isLow)
    {
        TryGetDecimal(values.Length > 0 ? values[0] : null, out var stock);
        var unit = values.Length >= 3 ? values[2]?.ToString() ?? string.Empty : string.Empty;
        var amount = stock.ToString("0.##", CultureInfo.InvariantCulture);
        return $"{(isLow ? "Stock bajo" : "Stock saludable")} · {amount} {unit}".TrimEnd();
    }

    private static bool TryGetDecimal(object? value, out decimal amount)
    {
        switch (value)
        {
            case decimal decimalValue:
                amount = decimalValue;
                return true;
            case double or float or long or int or short or byte:
                amount = System.Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                return true;
            default:
                amount = 0m;
                return false;
        }
    }
}
