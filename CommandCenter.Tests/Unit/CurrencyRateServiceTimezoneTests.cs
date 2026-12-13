using System;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S6 (#9 CurrencyRate half): the default rate date comes from the store-configured timezone
/// (ITimeZoneProvider), not from hard-coded Venezuela time. A null provider keeps the legacy
/// Venezuela behavior so direct constructions stay green.
/// </summary>
public class CurrencyRateServiceTimezoneTests
{
    // 2026-09-03T22:30Z: Madrid (CEST, UTC+2) is already on 2026-09-04 while Venezuela
    // (UTC-4) is still on 2026-09-03.
    private static readonly DateTime MadridBoundaryUtc = new(2026, 9, 3, 22, 30, 0, DateTimeKind.Utc);
    // 2026-09-04T04:30Z: Mexico City (UTC-6) is still on 2026-09-03 while Venezuela
    // already rolled to 2026-09-04.
    private static readonly DateTime MexicoBoundaryUtc = new(2026, 9, 4, 4, 30, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("Europe/Madrid", "2026-09-03T22:30:00Z", "2026-09-04")]
    [InlineData("America/Mexico_City", "2026-09-04T04:30:00Z", "2026-09-03")]
    public async Task GetRateAsync_StoreTimeZoneCrossesMidnightBeforeVenezuela_UsesStoreDate(
        string timeZoneId, string utcText, string expectedDateText)
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var utc = DateTime.Parse(utcText, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal);
        var service = CreateService(context, timeZoneId, utc);

        var quote = await service.GetRateAsync("USD", "USD");

        var expected = DateOnly.Parse(expectedDateText, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, quote.RateDate);
        Assert.NotEqual(TimeZoneHelper.GetVenezuelaDate(utc), quote.RateDate);
    }

    [Fact]
    public async Task GetRateAsync_NullTimeZoneProvider_DefaultsToVenezuelaDate()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = new CurrencyRateService(context);
        service.UtcNowProvider = () => MadridBoundaryUtc;

        var quote = await service.GetRateAsync("USD", "USD");

        Assert.Equal(new DateOnly(2026, 9, 3), quote.RateDate);
    }

    [Fact]
    public async Task GetRateAsync_ManualPairWithoutDate_ResolvesStoreDateInNonVenezuelaZone()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        context.CurrencyPairRates.Add(new CurrencyPairRate
        {
            RateDate = new DateOnly(2026, 9, 4),
            FromCurrencyCode = "USD",
            ToCurrencyCode = "COP",
            Rate = 4000m,
            UpdatedAtUtc = DateTime.UtcNow
        });
        await context.SaveChangesAsync();
        var service = CreateService(context, "Europe/Madrid", MadridBoundaryUtc);

        var quote = await service.GetRateAsync("USD", "COP");

        Assert.Equal(CurrencyRateSource.Manual, quote.Source);
        Assert.Equal(new DateOnly(2026, 9, 4), quote.RateDate);
        Assert.Equal(4000m, quote.Rate);
    }

    [Fact]
    public async Task SetManualRateAsync_RateDateEqualToStoreToday_IsNotFutureInMadrid()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context, "Europe/Madrid", MadridBoundaryUtc);

        // 2026-09-04 is "today" in Madrid but future in Venezuela at this instant.
        var quote = await service.SetManualRateAsync(
            new ManualCurrencyRateRequest
            {
                FromCurrencyCode = "USD",
                ToCurrencyCode = "COP",
                Rate = 4000m,
                RateDate = new DateOnly(2026, 9, 4)
            },
            updatedByUserId: null);

        Assert.Equal(new DateOnly(2026, 9, 4), quote.RateDate);
        Assert.Single(await context.CurrencyPairRates.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task GetManualRatesAsync_WithoutDate_ReturnsStoreTodayRows()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        context.CurrencyPairRates.AddRange(
            new CurrencyPairRate
            {
                RateDate = new DateOnly(2026, 9, 3),
                FromCurrencyCode = "USD",
                ToCurrencyCode = "EUR",
                Rate = 0.9m,
                UpdatedAtUtc = DateTime.UtcNow
            },
            new CurrencyPairRate
            {
                RateDate = new DateOnly(2026, 9, 4),
                FromCurrencyCode = "USD",
                ToCurrencyCode = "COP",
                Rate = 4000m,
                UpdatedAtUtc = DateTime.UtcNow
            });
        await context.SaveChangesAsync();
        var service = CreateService(context, "Europe/Madrid", MadridBoundaryUtc);

        var rows = await service.GetManualRatesAsync();

        var row = Assert.Single(rows);
        Assert.Equal(new DateOnly(2026, 9, 4), row.RateDate);
        Assert.Equal("COP", row.ToCurrencyCode);
    }

    private static CurrencyRateService CreateService(
        Inventory.Module.Data.InventoryDbContext context, string timeZoneId, DateTime utcNow)
    {
        var service = new CurrencyRateService(context, timeZoneProvider: new StubTimeZoneProvider(timeZoneId));
        service.UtcNowProvider = () => utcNow;
        return service;
    }

    private sealed class StubTimeZoneProvider(string timeZoneId) : ITimeZoneProvider
    {
        public Task<TimeZoneInfo> GetTimeZoneInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(TimeZoneInfo.FindSystemTimeZoneById(timeZoneId));

        public Task<string> GetTimeZoneIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(timeZoneId);

        public void Invalidate()
        {
        }
    }
}
