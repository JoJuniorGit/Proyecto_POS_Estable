using System;
using Core.Helpers;

namespace Sales.Module.Services;

public static class ClosureWindowResolver
{
    /// <summary>
    /// Resuelve la ventana [ancla, fin) del cierre. Sin <paramref name="cutoffUtc"/> termina en la
    /// medianoche local histórica; con cutoff termina exactamente en la hora elegida (facturación
    /// apagada). El ancla sigue siendo la sesión abierta o el cierre anterior.
    /// </summary>
    public static (DateTime StartUtc, DateTime EndExclusiveUtc) Resolve(
        DateTime dateUtc,
        DateTime? activeSessionOpenedAtUtc,
        DateTime? lastClosureDateUtc,
        DateTime? cutoffUtc = null)
    {
        var venDate = TimeZoneHelper.GetVenezuelaDate(cutoffUtc ?? dateUtc);
        var tz = TimeZoneHelper.GetVenezuelaTimeZone();
        var startOfDayLocal = venDate.ToDateTime(TimeOnly.MinValue);
        var startOfDayUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(startOfDayLocal, DateTimeKind.Unspecified), tz);

        var endExclusiveUtc = cutoffUtc.HasValue
            ? NormalizeToUtc(cutoffUtc.Value)
            : startOfDayUtc.AddDays(1);

        var anchor = activeSessionOpenedAtUtc ?? lastClosureDateUtc ?? startOfDayUtc;

        if (anchor >= endExclusiveUtc)
        {
            anchor = (lastClosureDateUtc.HasValue && lastClosureDateUtc.Value > startOfDayUtc
                && lastClosureDateUtc.Value < endExclusiveUtc)
                ? lastClosureDateUtc.Value
                : startOfDayUtc;
        }

        return (NormalizeToUtc(anchor), endExclusiveUtc);
    }

    private static DateTime NormalizeToUtc(DateTime value)
        => value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();
}
