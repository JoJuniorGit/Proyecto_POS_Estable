using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.DTOs;
using Backend.API.Metrics;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class ExchangeRateStaleExpiryTests
{
    [Fact]
    public async Task GetTodayExchangeRateAsync_WhenSixDaysOld_AcceptsRate()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var today = TimeZoneHelper.GetVenezuelaDate();
        context.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today.AddDays(-6),
            Rate = 42.123m,
            UpdatedAt = DateTime.UtcNow.AddDays(-10)
        });
        await context.SaveChangesAsync();

        var service = new InventoryService(context);

        decimal rate = await service.GetTodayExchangeRateAsync();

        Assert.Equal(42.13m, rate);
    }

    [Fact]
    public async Task GetTodayExchangeRateAsync_WhenEightDaysOld_ReturnsZeroAndDoesNotCacheZero()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 });
        var today = TimeZoneHelper.GetVenezuelaDate();
        context.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today.AddDays(-8),
            Rate = 42.50m,
            UpdatedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        var service = new InventoryService(context, cache: cache);

        decimal staleRate = await service.GetTodayExchangeRateAsync();
        Assert.Equal(0m, staleRate);
        Assert.False(cache.TryGetValue("bcv_rate_today", out _));

        context.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today,
            Rate = 45.00m,
            UpdatedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        decimal freshRate = await service.GetTodayExchangeRateAsync();
        Assert.Equal(45.00m, freshRate);
    }

    [Fact]
    public async Task GetTodayExchangeRateAsync_WhenCachedThreeTupleHasStaleRateDate_IgnoresCacheAndReturnsZero()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 });
        var today = TimeZoneHelper.GetVenezuelaDate();
        cache.Set(
            "bcv_rate_today",
            (42.50m, today, today.AddDays(-8)),
            new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10), Size = 1 });

        var service = new InventoryService(context, cache: cache);

        decimal rate = await service.GetTodayExchangeRateAsync();

        Assert.Equal(0m, rate);
    }

    [Fact]
    public async Task GetTodayRateWithMetadataAsync_SixDayAccepted_EightDayReturnsZeroMetadata()
    {
        var today = TimeZoneHelper.GetVenezuelaDate();

        using (var context6 = TestDatabaseFactory.CreateInventoryDbContext())
        {
            var updatedAt = DateTime.UtcNow.AddDays(-12);
            context6.ExchangeRateHistory.Add(new ExchangeRateHistory
            {
                Date = today.AddDays(-6),
                Rate = 50.123m,
                UpdatedAt = updatedAt
            });
            await context6.SaveChangesAsync();

            var historyService = new ExchangeRateHistoryService(context6);
            var (rate, date, persistedUpdatedAt) = await historyService.GetTodayRateWithMetadataAsync();

            Assert.Equal(50.13m, rate);
            Assert.Equal(today.AddDays(-6), date);
            Assert.Equal(updatedAt, persistedUpdatedAt);
        }

        using (var context8 = TestDatabaseFactory.CreateInventoryDbContext())
        {
            context8.ExchangeRateHistory.Add(new ExchangeRateHistory
            {
                Date = today.AddDays(-8),
                Rate = 50.123m,
                UpdatedAt = DateTime.UtcNow
            });
            await context8.SaveChangesAsync();

            var historyService = new ExchangeRateHistoryService(context8);
            var (rate, date, persistedUpdatedAt) = await historyService.GetTodayRateWithMetadataAsync();

            Assert.Equal(0m, rate);
            Assert.Equal(today, date);
            Assert.Null(persistedUpdatedAt);
        }
    }

    [Fact]
    public async Task GetHistoryAsync_WhenOldAndFutureRatesExist_RemainsUnfiltered()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var today = TimeZoneHelper.GetVenezuelaDate();
        context.ExchangeRateHistory.AddRange(
            new ExchangeRateHistory { Date = today.AddDays(-30), Rate = 30m, UpdatedAt = DateTime.UtcNow.AddDays(-30) },
            new ExchangeRateHistory { Date = today.AddDays(-8), Rate = 35m, UpdatedAt = DateTime.UtcNow.AddDays(-8) },
            new ExchangeRateHistory { Date = today, Rate = 40m, UpdatedAt = DateTime.UtcNow },
            new ExchangeRateHistory { Date = today.AddDays(2), Rate = 42m, UpdatedAt = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var historyService = new ExchangeRateHistoryService(context);

        var history = await historyService.GetHistoryAsync();

        Assert.Equal(4, history.Count);
        Assert.Contains(history, r => r.Date == today.AddDays(-30));
        Assert.Contains(history, r => r.Date == today.AddDays(-8));
        Assert.Contains(history, r => r.Date == today.AddDays(2));
    }

    [Fact]
    public async Task ReadEffectiveTodayRateAsync_SixDayAccepted_EightDayAndStaleSessionReturnZero()
    {
        var today = TimeZoneHelper.GetVenezuelaDate();

        using (var context6 = TestDatabaseFactory.CreateInventoryDbContext())
        {
            context6.ExchangeRateHistory.Add(new ExchangeRateHistory
            {
                Date = today.AddDays(-6),
                Rate = 60.001m,
                UpdatedAt = DateTime.UtcNow.AddDays(-6)
            });
            await context6.SaveChangesAsync();

            decimal rate = await ExchangeRateResolver.ReadEffectiveTodayRateAsync(
                context6,
                Mock.Of<ICashDrawerService>(),
                CancellationToken.None);

            Assert.Equal(60.01m, rate);
        }

        using (var context8 = TestDatabaseFactory.CreateInventoryDbContext())
        {
            context8.ExchangeRateHistory.Add(new ExchangeRateHistory
            {
                Date = today.AddDays(-8),
                Rate = 60.00m,
                UpdatedAt = DateTime.UtcNow
            });
            await context8.SaveChangesAsync();

            var staleDrawer = new Mock<ICashDrawerService>();
            staleDrawer.Setup(d => d.GetActiveSessionHeaderAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CashDrawerSessionHeaderDto
                {
                    Id = 1,
                    OpenedAt = DateTime.UtcNow.AddDays(-8),
                    Status = CashDrawerStatus.Open,
                    OpeningExchangeRate = 61.00m
                });

            decimal staleRate = await ExchangeRateResolver.ReadEffectiveTodayRateAsync(
                context8,
                staleDrawer.Object,
                CancellationToken.None);

            Assert.Equal(0m, staleRate);

            var freshDrawer = new Mock<ICashDrawerService>();
            freshDrawer.Setup(d => d.GetActiveSessionHeaderAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CashDrawerSessionHeaderDto
                {
                    Id = 2,
                    OpenedAt = DateTime.UtcNow.AddDays(-6),
                    Status = CashDrawerStatus.Open,
                    OpeningExchangeRate = 62.341m
                });

            decimal sessionRate = await ExchangeRateResolver.ReadEffectiveTodayRateAsync(
                context8,
                freshDrawer.Object,
                CancellationToken.None);

            Assert.Equal(62.35m, sessionRate);
        }
    }

    [Fact]
    public async Task CurrencyRateService_GetBcvQuoteAsync_RespectsMaxAgeRelativeToRequestedDate()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var requestedDate = new DateOnly(2026, 10, 20);
        context.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = requestedDate.AddDays(-6),
            Rate = 41.123m
        });
        await context.SaveChangesAsync();

        var service = new CurrencyRateService(context);
        CurrencyRateQuote freshQuote = await service.GetRateAsync("USD", "VES", requestedDate);
        Assert.Equal(41.13m, freshQuote.Rate);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.GetRateAsync("USD", "VES", requestedDate.AddDays(2)));
    }

    [Fact]
    public async Task InventoryHealthProbe_GetLatestRateAsync_ExcludesFutureDates()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var today = TimeZoneHelper.GetVenezuelaDate();
        context.ExchangeRateHistory.AddRange(
            new ExchangeRateHistory { Date = today.AddDays(-2), Rate = 48.50m, UpdatedAt = DateTime.UtcNow.AddDays(-2) },
            new ExchangeRateHistory { Date = today.AddDays(3), Rate = 999.99m, UpdatedAt = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var probe = new InventoryHealthProbe(context);

        decimal? latestRate = await probe.GetLatestRateAsync();
        DateOnly? latestDate = await probe.GetLatestRateDateAsync();

        Assert.Equal(48.50m, latestRate);
        Assert.Equal(today.AddDays(-2), latestDate);
    }

    [Fact]
    public async Task HealthDetails_ExposesStaleRateAgeAndTracksConsecutiveSpikeRejectionsUntilManualSave()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var today = TimeZoneHelper.GetVenezuelaDate();
        context.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today.AddDays(-8),
            Rate = 100m,
            UpdatedAt = DateTime.UtcNow.AddDays(-8)
        });
        await context.SaveChangesAsync();

        var tracker = new BcvSyncStatusTracker();
        var writeService = new ExchangeRateWriteService(
            context,
            new InventoryService(context),
            new ExchangeRateRecalculationState(),
            syncStatusTracker: tracker);

        var spike1 = await writeService.UpsertRateAsync(130m, today, isManualOverride: false);
        var spike2 = await writeService.UpsertRateAsync(140m, today, isManualOverride: false);
        Assert.Equal(ExchangeRateWriteOutcome.SpikeRejected, spike1.Outcome);
        Assert.Equal(ExchangeRateWriteOutcome.SpikeRejected, spike2.Outcome);

        var salesProbe = new Mock<ISalesHealthProbe>();
        salesProbe.Setup(p => p.GetMigrationStatusAsync(It.IsAny<CancellationToken>())).ReturnsAsync((5, 0));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["BcvSettings:MaxRateAgeDays"] = "7" })
            .Build();
        var environment = new Mock<IWebHostEnvironment>();
        environment.SetupGet(e => e.ContentRootPath).Returns(AppContext.BaseDirectory);

        var controller = new HealthController(
            salesProbe.Object,
            new InventoryHealthProbe(context),
            configuration,
            environment.Object,
            new RequestMetricsRegistry(),
            bcvSyncStatusTracker: tracker);

        var staleResult = Assert.IsType<OkObjectResult>(await controller.GetDetailsAsync());
        var staleDto = Assert.IsType<HealthDetailsDto>(staleResult.Value);

        Assert.Equal(100m, staleDto.BcvLatestRate);
        Assert.Null(staleDto.BcvTodayRate);
        Assert.False(staleDto.BcvFreshToday);
        Assert.Equal(8, staleDto.BcvRateAgeDays);
        Assert.True(staleDto.BcvRateStale);
        Assert.Equal(2, staleDto.BcvConsecutiveSpikeRejections);
        Assert.Equal(140m, staleDto.LastSpikeRejectedRate);
        Assert.NotNull(staleDto.LastSpikeRejectedAtUtc);

        bool manualSaved = await writeService.UpsertTodayRateAsync(140m);
        Assert.True(manualSaved);

        var recoveredResult = Assert.IsType<OkObjectResult>(await controller.GetDetailsAsync());
        var recoveredDto = Assert.IsType<HealthDetailsDto>(recoveredResult.Value);

        Assert.Equal(140m, recoveredDto.BcvTodayRate);
        Assert.Equal(140m, recoveredDto.BcvLatestRate);
        Assert.True(recoveredDto.BcvFreshToday);
        Assert.Equal(0, recoveredDto.BcvRateAgeDays);
        Assert.False(recoveredDto.BcvRateStale);
        Assert.Equal(0, recoveredDto.BcvConsecutiveSpikeRejections);
        Assert.Null(recoveredDto.LastSpikeRejectedRate);
        Assert.Null(recoveredDto.LastSpikeRejectedAtUtc);

        // Repeated manual save with identical rate (Unchanged) after a spike also clears the tracker.
        var spike3 = await writeService.UpsertRateAsync(200m, today.AddDays(1), isManualOverride: false);
        Assert.Equal(ExchangeRateWriteOutcome.SpikeRejected, spike3.Outcome);
        Assert.Equal(1, tracker.GetSnapshot().ConsecutiveSpikeRejections);

        bool unchangedManual = await writeService.UpsertTodayRateAsync(140m);
        Assert.False(unchangedManual);
        Assert.Equal(0, tracker.GetSnapshot().ConsecutiveSpikeRejections);
    }

    [Fact]
    public async Task GetTodayExchangeRateAsync_WhenCachedThreeTupleIsFresh_ReturnsCeilingRate()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 });
        var today = TimeZoneHelper.GetVenezuelaDate();
        cache.Set(
            "bcv_rate_today",
            (804.63001m, today, today.AddDays(-6)),
            new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10), Size = 1 });

        var service = new InventoryService(context, cache: cache);

        decimal rate = await service.GetTodayExchangeRateAsync();

        Assert.Equal(804.64m, rate);
    }

    [Fact]
    public async Task ReadEffectiveTodayRateAsync_WhenSessionHasDefaultOpenedAt_ReturnsZeroWithoutThrowing()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var drawer = new Mock<ICashDrawerService>();
        drawer.Setup(d => d.GetActiveSessionHeaderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionHeaderDto
            {
                Id = 1,
                OpenedAt = default,
                Status = CashDrawerStatus.Open,
                OpeningExchangeRate = 55m
            });

        decimal rate = await ExchangeRateResolver.ReadEffectiveTodayRateAsync(
            context,
            drawer.Object,
            CancellationToken.None);

        Assert.Equal(0m, rate);
    }
}
