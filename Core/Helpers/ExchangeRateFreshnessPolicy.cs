using System;
using System.Threading;

namespace Core.Helpers;

/// <summary>
/// Política centralizada de frescura para tasas BCV basada exclusivamente en <c>ExchangeRateHistory.Date</c>
/// (nunca en <c>UpdatedAt</c>, preservando la semántica de Fecha Valor).
/// </summary>
public static class ExchangeRateFreshnessPolicy
{
    public const int DefaultMaxRateAgeDays = 7;

    private static int _maxRateAgeDays = DefaultMaxRateAgeDays;

    public static int MaxRateAgeDays => Volatile.Read(ref _maxRateAgeDays);

    public static void Configure(int? maxRateAgeDays)
    {
        Volatile.Write(ref _maxRateAgeDays, Math.Max(0, maxRateAgeDays ?? DefaultMaxRateAgeDays));
    }

    public static DateOnly GetMinAcceptedDate(DateOnly referenceDate, int? maxAgeDays = null)
        => referenceDate.AddDays(-Math.Max(0, maxAgeDays ?? MaxRateAgeDays));

    public static bool IsWithinMaxAge(DateOnly rateDate, DateOnly referenceDate, int? maxAgeDays = null)
        => rateDate <= referenceDate
            && (referenceDate.DayNumber - rateDate.DayNumber) <= Math.Max(0, maxAgeDays ?? MaxRateAgeDays);

    public static bool IsWithinMaxAge(DateTime rateDate, DateOnly referenceDate, int? maxAgeDays = null)
        => IsWithinMaxAge(DateOnly.FromDateTime(rateDate), referenceDate, maxAgeDays);
}
