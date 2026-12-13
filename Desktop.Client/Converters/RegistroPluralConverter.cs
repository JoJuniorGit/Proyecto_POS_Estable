using System;
using System.Globalization;
using System.Windows.Data;

namespace Desktop.Client.Converters;

/// <summary>
/// Presentation-only singular/plural for record counts ("1 registro" vs "N registros").
/// With ConverterParameter "noun" returns only the noun phrase (with a leading space)
/// for inline Runs; otherwise returns the full "count + noun" text.
/// </summary>
public sealed class RegistroPluralConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var count = value switch
        {
            int i => i,
            long l => l,
            _ => 0L
        };

        var noun = count == 1 ? " registro" : " registros";
        return string.Equals(parameter?.ToString(), "noun", StringComparison.OrdinalIgnoreCase)
            ? noun
            : $"{count}{noun}";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException("Counts are display-only.");
}
