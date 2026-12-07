using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Data;

namespace Desktop.Client.Converters;

/// <summary>
/// Removes the technical "(UTC±hh:mm)" prefix from a system time zone name. The full name stays
/// available in the tooltip; the closed selector only shows the city the business owner recognizes.
/// </summary>
public sealed class TimeZoneFriendlyNameConverter : IValueConverter
{
    private static readonly Regex OffsetPrefix = new(@"^\(UTC[^)]*\)\s*", RegexOptions.Compiled);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => FriendlyName(value as string);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException("Friendly time zone names are display-only.");

    public static string FriendlyName(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return string.Empty;
        }

        var friendly = OffsetPrefix.Replace(displayName, string.Empty).Trim();
        return friendly.Length == 0 ? displayName : friendly;
    }
}
