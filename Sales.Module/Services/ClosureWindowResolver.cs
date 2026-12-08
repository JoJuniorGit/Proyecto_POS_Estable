using System;
using Core.Helpers;

namespace Sales.Module.Services;

public static class ClosureWindowResolver
{
    /// <summary>
    /// Resuelve la ventana UTC del cierre para la fecha calendario local de la zona indicada
    /// (por defecto, la hora legal de Venezuela — fallback documentado).
    /// </summary>
    public static (DateTime StartUtc, DateTime EndExclusiveUtc) Resolve(
        DateTime dateUtc,
        DateTime? activeSessionOpenedAtUtc,
        DateTime? lastClosureDateUtc,
        TimeZoneInfo? timeZone = null)
    {
        var tz = timeZone ?? TimeZoneHelper.GetVenezuelaTimeZone();
        var utcDate = dateUtc.Kind == DateTimeKind.Utc
            ? dateUtc
            : DateTime.SpecifyKind(dateUtc, DateTimeKind.Utc);
        var localDate = TimeZoneInfo.ConvertTimeFromUtc(utcDate, tz).Date;
        var startOfDayUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(localDate, DateTimeKind.Unspecified), tz);
        var endExclusiveUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(localDate.AddDays(1), DateTimeKind.Unspecified), tz);

        var anchor = activeSessionOpenedAtUtc ?? lastClosureDateUtc ?? startOfDayUtc;

        if (anchor >= endExclusiveUtc)
        {
            anchor = (lastClosureDateUtc.HasValue && lastClosureDateUtc.Value > startOfDayUtc
                && lastClosureDateUtc.Value < endExclusiveUtc)
                ? lastClosureDateUtc.Value
                : startOfDayUtc;
        }

        return (anchor, endExclusiveUtc);
    }
}
