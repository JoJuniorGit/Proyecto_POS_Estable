using System;
using Core.Helpers;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class BusinessDayResolverTests
{
    [Fact]
    public void OpenDay_WithoutClosures_UsesLocalSaleDate()
    {
        var saleUtc = new DateTime(2026, 12, 4, 1, 30, 0, DateTimeKind.Utc);

        var day = BusinessDayResolver.ResolveOpenBusinessDay(null, saleUtc);

        Assert.Equal(new DateOnly(2026, 12, 3), day);
    }

    [Fact]
    public void OpenDay_AfterClosure_IsNextBusinessDayRegardlessOfCalendar()
    {
        var day = BusinessDayResolver.ResolveOpenBusinessDay(
            new DateOnly(2026, 12, 20),
            new DateTime(2026, 12, 21, 1, 0, 0, DateTimeKind.Utc));

        Assert.Equal(new DateOnly(2026, 12, 21), day);
    }

    [Fact]
    public void ClosedDay_WithoutPreviousClosure_UsesEarliestOpenSale()
    {
        var day = BusinessDayResolver.ResolveClosedBusinessDay(
            lastClosureBusinessDay: null,
            earliestOpenSaleBusinessDay: new DateOnly(2026, 12, 3),
            cutoffUtc: new DateTime(2026, 12, 4, 2, 0, 0, DateTimeKind.Utc));

        Assert.Equal(new DateOnly(2026, 12, 3), day);
    }

    [Fact]
    public void ClosedDay_AfterMidnightCutoff_DoesNotUseCutoffCalendarDate()
    {
        var day = BusinessDayResolver.ResolveClosedBusinessDay(
            lastClosureBusinessDay: new DateOnly(2026, 12, 2),
            earliestOpenSaleBusinessDay: null,
            cutoffUtc: new DateTime(2026, 12, 4, 2, 0, 0, DateTimeKind.Utc));

        Assert.Equal(new DateOnly(2026, 12, 3), day);
    }

    [Fact]
    public void ClosedDay_WithoutSales_UsesLocalCutoffDate()
    {
        var cutoffUtc = new DateTime(2026, 12, 3, 23, 0, 0, DateTimeKind.Utc);

        var day = BusinessDayResolver.ResolveClosedBusinessDay(null, null, cutoffUtc);

        Assert.Equal(TimeZoneHelper.GetVenezuelaDate(cutoffUtc), day);
    }
}
