using System;
using Core.Helpers;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class TimeZoneHelperUtcRangeTests
{
    [Theory]
    [InlineData(14)]
    [InlineData(-11)]
    public void GetUtcRange_WithExplicitTimeZoneAndNullEndDate_DefaultsToTodayInPassedTimeZone(int offsetHours)
    {
        var timeZone = TimeZoneInfo.CreateCustomTimeZone(
            $"Test/UTC{offsetHours:+0;-0}",
            TimeSpan.FromHours(offsetHours),
            $"UTC{offsetHours:+0;-0}",
            $"UTC{offsetHours:+0;-0}");
        var startDate = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Unspecified);

        var before = DateTime.UtcNow;
        var (startUtc, endExclusiveUtc) = TimeZoneHelper.GetUtcRange(startDate, null, timeZone, defaultEndDateToToday: true);
        var after = DateTime.UtcNow;

        Assert.NotNull(startUtc);
        Assert.NotNull(endExclusiveUtc);
        Assert.Equal(LocalMidnightUtc(new DateOnly(2026, 1, 5), timeZone), startUtc.Value);

        var todayBefore = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(before, timeZone));
        var todayAfter = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(after, timeZone));
        var acceptableEnds = new[]
        {
            NextLocalMidnightUtc(todayBefore, timeZone),
            NextLocalMidnightUtc(todayAfter, timeZone)
        };

        Assert.Contains(endExclusiveUtc.Value, acceptableEnds);
    }

    [Fact]
    public void GetUtcRange_WithNullTimeZoneAndNullEndDate_PreservesVenezuelaDefaultToday()
    {
        var startDate = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Unspecified);
        var venezuelaTimeZone = TimeZoneHelper.GetVenezuelaTimeZone();

        var before = DateTime.UtcNow;
        var (startUtc, endExclusiveUtc) = TimeZoneHelper.GetUtcRange(startDate, null, timeZone: null, defaultEndDateToToday: true);
        var after = DateTime.UtcNow;

        Assert.NotNull(startUtc);
        Assert.NotNull(endExclusiveUtc);
        Assert.Equal(LocalMidnightUtc(new DateOnly(2026, 1, 5), venezuelaTimeZone), startUtc.Value);

        var acceptableEnds = new[]
        {
            NextLocalMidnightUtc(TimeZoneHelper.GetVenezuelaDate(before), venezuelaTimeZone),
            NextLocalMidnightUtc(TimeZoneHelper.GetVenezuelaDate(after), venezuelaTimeZone)
        };

        Assert.Contains(endExclusiveUtc.Value, acceptableEnds);
    }

    private static DateTime LocalMidnightUtc(DateOnly localDate, TimeZoneInfo timeZone)
    {
        var localMidnight = new DateTime(localDate.Year, localDate.Month, localDate.Day, 0, 0, 0, DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(localMidnight, timeZone);
    }

    private static DateTime NextLocalMidnightUtc(DateOnly localDate, TimeZoneInfo timeZone) =>
        LocalMidnightUtc(localDate.AddDays(1), timeZone);
}
