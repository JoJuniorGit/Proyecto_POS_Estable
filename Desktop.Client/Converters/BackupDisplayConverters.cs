using System;
using System.Globalization;
using System.Windows.Data;
using Desktop.Client.Formatting;

namespace Desktop.Client.Converters;

/// <summary>Renders the technical interval hours as "Cada 6 h" / "Cada 12 h" / "Cada 24 h".</summary>
public sealed class BackupIntervalLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is int hours ? BackupDisplayFormatter.IntervalLabel(hours) : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException("Interval labels are display-only.");
}

/// <summary>Renders the persisted English day name in Spanish without touching the bound value.</summary>
public sealed class BackupDayLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is string day ? BackupDisplayFormatter.DayOfWeekLabel(day) : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException("Day labels are display-only.");
}
