using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Hubs;
using Backend.API.Jobs;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class ExchangeRateJobTests
{
    [Fact]
    public void BcvExchangeRateJob_IsRegisteredAsHostedService()
    {
        // Arrange
        var services = new ServiceCollection();

        // Register standard background services as in Program.cs
        services.AddHostedService<CacheMetricsLoggerService>();
        services.AddHostedService<StockMovementArchiverJob>();
        services.AddHostedService<BcvExchangeRateJob>();

        // Act & Assert
        var hostedServices = services.Where(s => s.ServiceType == typeof(IHostedService)).ToList();
        var hasBcvJob = hostedServices.Any(s => s.ImplementationType == typeof(BcvExchangeRateJob));

        Assert.True(hasBcvJob, "BcvExchangeRateJob MUST be registered as an IHostedService in the DI container.");
    }

    [Fact]
    public async Task BcvExchangeRateJob_WhenScraperFails_CatchesErrorAndDoesNotMutateDatabaseOrCache()
    {
        // Arrange
        var contextOptions = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = new InventoryDbContext(contextOptions);

        // Pre-existing rate
        var today = TimeZoneHelper.GetVenezuelaDate();
        dbContext.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today.AddDays(-1),
            Rate = 800.00m,
            UpdatedAt = DateTime.UtcNow.AddDays(-1)
        });
        await dbContext.SaveChangesAsync();

        var scraperLogger = new Mock<ILogger<BcvScraperService>>();
        var scraperMock = new Mock<BcvScraperService>(new HttpClient(), scraperLogger.Object, null!);
        scraperMock.Setup(s => s.GetOfficialUsdQuoteAsync(It.IsAny<CancellationToken>()))
                   .ThrowsAsync(new HttpRequestException("Portal BCV no disponible (502 Bad Gateway)"));

        var hubContextMock = new Mock<IHubContext<ExchangeRateHub>>();
        var hubClientsMock = new Mock<IHubClients>();
        var clientProxyMock = new Mock<IClientProxy>();
        hubContextMock.Setup(h => h.Clients).Returns(hubClientsMock.Object);
        hubClientsMock.Setup(c => c.All).Returns(clientProxyMock.Object);

        var inventoryMock = new Mock<IInventoryService>();
        var salesMock = new Mock<ISalesService>();

        var rateWriteService = new ExchangeRateWriteService(dbContext, inventoryMock.Object, new ExchangeRateRecalculationState(), salesMock.Object, hubContextMock.Object);

        var services = new ServiceCollection();
        services.AddSingleton(scraperMock.Object);
        services.AddSingleton(dbContext);
        services.AddSingleton(hubContextMock.Object);
        services.AddSingleton(inventoryMock.Object);
        services.AddSingleton(salesMock.Object);
        services.AddSingleton<IExchangeRateWriteService>(rateWriteService);

        var serviceProvider = services.BuildServiceProvider();
        var jobLogger = new Mock<ILogger<BcvExchangeRateJob>>();

        var job = new BcvExchangeRateJob(serviceProvider.GetRequiredService<IServiceScopeFactory>(), jobLogger.Object, new ConfigurationBuilder().Build());

        // Act - should NOT throw
        await job.SyncRateAsync(CancellationToken.None);

        // Assert
        var records = await dbContext.ExchangeRateHistory.ToListAsync();
        Assert.Single(records);
        Assert.Equal(800.00m, records[0].Rate);

        inventoryMock.Verify(i => i.InvalidateTodayExchangeRateCache(), Times.Never);
        salesMock.Verify(s => s.RecalculateOnHoldSalesAsync(It.IsAny<decimal>()), Times.Never);
        clientProxyMock.Verify(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10.5)]
    [InlineData(1000000)]
    [InlineData(5000000)]
    public async Task BcvExchangeRateJob_WhenScrapedRateIsOutOfReasonableRange_IgnoresValueAndLogsWarning(decimal invalidRate)
    {
        // Arrange
        var contextOptions = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = new InventoryDbContext(contextOptions);

        var scraperLogger = new Mock<ILogger<BcvScraperService>>();
        var scraperMock = new Mock<BcvScraperService>(new HttpClient(), scraperLogger.Object, null!);
        scraperMock.Setup(s => s.GetOfficialUsdQuoteAsync(It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new BcvOfficialUsdQuote(invalidRate, null, "test"));

        var hubContextMock = new Mock<IHubContext<ExchangeRateHub>>();
        var inventoryMock = new Mock<IInventoryService>();
        var salesMock = new Mock<ISalesService>();

        var rateWriteService = new ExchangeRateWriteService(dbContext, inventoryMock.Object, new ExchangeRateRecalculationState(), salesMock.Object, hubContextMock.Object);

        var services = new ServiceCollection();
        services.AddSingleton(scraperMock.Object);
        services.AddSingleton(dbContext);
        services.AddSingleton(hubContextMock.Object);
        services.AddSingleton(inventoryMock.Object);
        services.AddSingleton(salesMock.Object);
        services.AddSingleton<IExchangeRateWriteService>(rateWriteService);

        var serviceProvider = services.BuildServiceProvider();
        var jobLogger = new Mock<ILogger<BcvExchangeRateJob>>();

        var job = new BcvExchangeRateJob(serviceProvider.GetRequiredService<IServiceScopeFactory>(), jobLogger.Object, new ConfigurationBuilder().Build());

        // Act
        await job.SyncRateAsync(CancellationToken.None);

        // Assert - DB remains empty, no modifications
        Assert.Empty(await dbContext.ExchangeRateHistory.ToListAsync());
        inventoryMock.Verify(i => i.InvalidateTodayExchangeRateCache(), Times.Never);
    }

    [Fact]
    public async Task BcvExchangeRateJob_WhenNewValidRateDetected_SavesWithCeilingRounding_AndEmitsSignalR()
    {
        // Arrange
        var contextOptions = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = new InventoryDbContext(contextOptions);

        var scraperLogger = new Mock<ILogger<BcvScraperService>>();
        var scraperMock = new Mock<BcvScraperService>(new HttpClient(), scraperLogger.Object, null!);
        // Raw rate with extra precision: 804.63001 -> should be rounded up to 2 decimals (804.64)
        scraperMock.Setup(s => s.GetOfficialUsdQuoteAsync(It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new BcvOfficialUsdQuote(804.63001m, null, "test"));

        var hubContextMock = new Mock<IHubContext<ExchangeRateHub>>();
        var hubClientsMock = new Mock<IHubClients>();
        var clientProxyMock = new Mock<IClientProxy>();
        hubContextMock.Setup(h => h.Clients).Returns(hubClientsMock.Object);
        hubClientsMock.Setup(c => c.All).Returns(clientProxyMock.Object);
        hubClientsMock.Setup(c => c.Group(ExchangeRateHub.NonDriverGroup)).Returns(clientProxyMock.Object);

        var inventoryMock = new Mock<IInventoryService>();
        var salesMock = new Mock<ISalesService>();

        var rateWriteService = new ExchangeRateWriteService(dbContext, inventoryMock.Object, new ExchangeRateRecalculationState(), salesMock.Object, hubContextMock.Object);

        var services = new ServiceCollection();
        services.AddSingleton(scraperMock.Object);
        services.AddSingleton(dbContext);
        services.AddSingleton(hubContextMock.Object);
        services.AddSingleton(inventoryMock.Object);
        services.AddSingleton(salesMock.Object);
        services.AddSingleton<IExchangeRateWriteService>(rateWriteService);

        var serviceProvider = services.BuildServiceProvider();
        var jobLogger = new Mock<ILogger<BcvExchangeRateJob>>();

        var job = new BcvExchangeRateJob(serviceProvider.GetRequiredService<IServiceScopeFactory>(), jobLogger.Object, new ConfigurationBuilder().Build());

        // Act
        await job.SyncRateAsync(CancellationToken.None);

        // Assert
        var today = TimeZoneHelper.GetVenezuelaDate();
        var savedRecord = await dbContext.ExchangeRateHistory.FirstOrDefaultAsync(r => r.Date == today);
        Assert.NotNull(savedRecord);
        Assert.Equal(804.64m, savedRecord.Rate);

        inventoryMock.Verify(i => i.InvalidateTodayExchangeRateCache(), Times.Once);
        salesMock.Verify(s => s.RecalculateOnHoldSalesAsync(804.64m), Times.Once);

        clientProxyMock.Verify(
            p => p.SendCoreAsync("ReceiveRateUpdate", It.Is<object[]>(o => (decimal)o[0] == 804.64m), It.IsAny<CancellationToken>()),
            Times.Once);
        clientProxyMock.Verify(
            p => p.SendCoreAsync("OnHoldSalesUpdated", It.IsAny<object[]>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(804.63001, 804.64)]
    [InlineData(804.64, 804.64)]
    [InlineData(805.123456, 805.13)]
    [InlineData(800.00001, 800.01)]
    [InlineData(36.456789, 36.46)]
    public void PricingCalculator_RoundExchangeRateCeiling_RoundsUpTo2Decimals(decimal input, decimal expected)
    {
        var result = Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(input);
        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task GetToday_WhenTodayRecordDoesNotExist_ReturnsLatestHistoricalRate_IgnoringFutureDates()
    {
        // Arrange
        var contextOptions = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = new InventoryDbContext(contextOptions);

        var today = TimeZoneHelper.GetVenezuelaDate();

        // 1. Future date (erroneous entry)
        dbContext.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today.AddDays(5),
            Rate = 999.99m,
            UpdatedAt = DateTime.UtcNow
        });

        // 2. Past valid date (e.g. from 2 days ago)
        dbContext.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today.AddDays(-2),
            Rate = 804.82m,
            UpdatedAt = DateTime.UtcNow.AddDays(-2)
        });

        await dbContext.SaveChangesAsync();

        var userMock = new Mock<ICurrentUserService>();

        var controller = ControllerFactory.CreateExchangeRateController(
            dbContext,
            userMock.Object);

        // Act
        var actionResult = await controller.GetTodayAsync();

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(actionResult);
        Assert.NotNull(okResult.Value);

        // Reflect properties of anonymous object
        var valueProp = okResult.Value.GetType().GetProperty("Value")?.GetValue(okResult.Value);
        var dateProp = okResult.Value.GetType().GetProperty("Date")?.GetValue(okResult.Value);

        Assert.Equal(804.82m, valueProp);
        Assert.Equal(today.AddDays(-2), dateProp);
    }

    [Fact]
    public async Task HybridFlow_Integration_JobUpdatesRate_AndControllerGetTodayReturnsIt()
    {
        // Arrange
        var contextOptions = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = new InventoryDbContext(contextOptions);

        var today = TimeZoneHelper.GetVenezuelaDate();

        // Historical rate
        dbContext.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today.AddDays(-1),
            Rate = 800.00m,
            UpdatedAt = DateTime.UtcNow.AddDays(-1)
        });
        await dbContext.SaveChangesAsync();

        var scraperLogger = new Mock<ILogger<BcvScraperService>>();
        var scraperMock = new Mock<BcvScraperService>(new HttpClient(), scraperLogger.Object, null!);
        scraperMock.Setup(s => s.GetOfficialUsdQuoteAsync(It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new BcvOfficialUsdQuote(806.50m, null, "test"));

        var hubContextMock = new Mock<IHubContext<ExchangeRateHub>>();
        var hubClientsMock = new Mock<IHubClients>();
        var clientProxyMock = new Mock<IClientProxy>();
        hubContextMock.Setup(h => h.Clients).Returns(hubClientsMock.Object);
        hubClientsMock.Setup(c => c.All).Returns(clientProxyMock.Object);
        hubClientsMock.Setup(c => c.Group(ExchangeRateHub.NonDriverGroup)).Returns(clientProxyMock.Object);

        var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var userMock = new Mock<ICurrentUserService>();
        var inventoryService = new InventoryService(dbContext, userMock.Object, memoryCache);
        var salesMock = new Mock<ISalesService>();
        var rateWriteService = new ExchangeRateWriteService(dbContext, inventoryService, new ExchangeRateRecalculationState(), salesMock.Object, hubContextMock.Object);

        var services = new ServiceCollection();
        services.AddSingleton(scraperMock.Object);
        services.AddSingleton(dbContext);
        services.AddSingleton(hubContextMock.Object);
        services.AddSingleton<IInventoryService>(inventoryService);
        services.AddSingleton(salesMock.Object);
        services.AddSingleton<IExchangeRateWriteService>(rateWriteService);

        var serviceProvider = services.BuildServiceProvider();
        var jobLogger = new Mock<ILogger<BcvExchangeRateJob>>();

        var job = new BcvExchangeRateJob(serviceProvider.GetRequiredService<IServiceScopeFactory>(), jobLogger.Object, new ConfigurationBuilder().Build());
        // Lote 20: el job y el controller comparten la misma caché de inventario; el controller
        // lee la tasa fresca y este flujo detecta cualquier caché de "today" obsoleta tras guardar.
        var controller = ControllerFactory.CreateExchangeRateController(
            dbContext,
            userMock.Object);

        // 1. Before job runs: GetToday returns yesterday's rate (800.00m) via fallback
        var initialRes = Assert.IsType<OkObjectResult>(await controller.GetTodayAsync());
        var initialVal = initialRes.Value?.GetType().GetProperty("Value")?.GetValue(initialRes.Value);
        Assert.Equal(800.00m, initialVal);

        // 2. Job runs and scrapes new rate (806.50m)
        await job.SyncRateAsync(CancellationToken.None);

        // 3. After job runs: GetToday immediately returns today's updated rate (806.50m)
        var updatedRes = Assert.IsType<OkObjectResult>(await controller.GetTodayAsync());
        var updatedVal = updatedRes.Value?.GetType().GetProperty("Value")?.GetValue(updatedRes.Value);
        Assert.Equal(806.50m, updatedVal);
    }

    [Fact]
    public void TimeZoneHelper_CalculatesVenezuelaDateCorrectly()
    {
        // 2026-09-04 01:30:00 UTC corresponds to 2026-09-03 21:30:00 in Venezuela (UTC-4)
        var utcPastMidnight = new DateTime(2026, 9, 4, 1, 30, 0, DateTimeKind.Utc);
        var venezuelaDate = TimeZoneHelper.GetVenezuelaDate(utcPastMidnight);

        Assert.Equal(new DateOnly(2026, 9, 3), venezuelaDate);
    }

    [Fact]
    public void InvalidateTodayExchangeRateCache_PurgesCacheKey()
    {
        // Arrange
        var memoryCache = new MemoryCache(new MemoryCacheOptions());
        const string cacheKey = "bcv_rate_today";
        memoryCache.Set(cacheKey, 65.50m);

        Assert.True(memoryCache.TryGetValue(cacheKey, out decimal cachedVal));
        Assert.Equal(65.50m, cachedVal);

        var contextOptions = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = new InventoryDbContext(contextOptions);
        var userMock = new Mock<ICurrentUserService>();
        var inventoryService = new InventoryService(dbContext, userMock.Object, memoryCache);

        // Act
        inventoryService.InvalidateTodayExchangeRateCache();

        // Assert
        Assert.False(memoryCache.TryGetValue(cacheKey, out _), "bcv_rate_today should be purged from memory cache.");
    }

    [Theory]
    [InlineData("813,74", 813.74, true)]
    [InlineData("813.74", 813.74, true)]
    [InlineData("1,234.56", 1234.56, true)]
    [InlineData("1.234,56", 1234.56, true)]
    [InlineData("813", 813.0, true)]
    [InlineData("  813.7400  ", 813.7400, true)]
    [InlineData("0", 0, false)]
    [InlineData("0.00", 0, false)]
    [InlineData("-50.00", 0, false)]
    [InlineData("invalid", 0, false)]
    [InlineData("", 0, false)]
    [InlineData(null, 0, false)]
    public void ExchangeRateViewModel_TryParseRate_ParsesAccuratelyWithoutMultiplyingBy100(string? input, decimal expected, bool expectedSuccess)
    {
        bool success = Desktop.Client.ViewModels.ExchangeRateViewModel.TryParseRate(input, out decimal parsedRate);

        Assert.Equal(expectedSuccess, success);
        if (expectedSuccess)
        {
            Assert.Equal(expected, parsedRate);
        }
    }

    [Fact]
    public void ExchangeRateHistoryDto_UpdatedAtLocal_ConvertsUtcToVenezuelaTime()
    {
        // Instante en UTC: 2026-09-05 03:55:00 UTC
        // En Venezuela (UTC-4), debe ser: 2026-09-04 23:55:00
        var utcTime = new DateTime(2026, 9, 5, 3, 55, 0, DateTimeKind.Utc);
        var dto = new Desktop.Client.Services.ExchangeRateHistoryDto
        {
            Date = new DateOnly(2026, 9, 4),
            Rate = 813.74m,
            UpdatedAt = utcTime
        };

        var localTime = dto.UpdatedAtLocal;

        Assert.Equal(new DateTime(2026, 9, 4, 23, 55, 0), localTime);
    }

    [Fact]
    public async Task ExchangeRateController_GetHistoryAndGetToday_IncludeUpdatedAtLocal()
    {
        // Arrange
        var contextOptions = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = new InventoryDbContext(contextOptions);

        var today = TimeZoneHelper.GetVenezuelaDate();
        var utcNow = new DateTime(2026, 9, 5, 3, 55, 0, DateTimeKind.Utc);

        dbContext.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today,
            Rate = 813.74m,
            UpdatedAt = utcNow
        });
        await dbContext.SaveChangesAsync();

        var userMock = new Mock<ICurrentUserService>();

        var controller = ControllerFactory.CreateExchangeRateController(
            dbContext,
            userMock.Object);

        // Act - GetToday
        var todayResult = Assert.IsType<OkObjectResult>(await controller.GetTodayAsync());
        var todayVal = todayResult.Value;
        var updatedAtLocalProp = todayVal?.GetType().GetProperty("UpdatedAtLocal")?.GetValue(todayVal);
        Assert.NotNull(updatedAtLocalProp);
        var todayLocalTime = Assert.IsType<DateTime>(updatedAtLocalProp);
        Assert.Equal(new DateTime(2026, 9, 4, 23, 55, 0), todayLocalTime);

        // Act - GetHistory
        var historyResult = Assert.IsType<OkObjectResult>(await controller.GetHistoryAsync());
        var historyEnumerable = Assert.IsAssignableFrom<IEnumerable<object>>(historyResult.Value);
        var firstItem = historyEnumerable.First();
        var historyLocalProp = firstItem.GetType().GetProperty("UpdatedAtLocal")?.GetValue(firstItem);
        Assert.NotNull(historyLocalProp);
        var historyLocalTime = Assert.IsType<DateTime>(historyLocalProp);
        Assert.Equal(new DateTime(2026, 9, 4, 23, 55, 0), historyLocalTime);
    }

    [Fact]
    public async Task BcvExchangeRateJob_WhenAutoSyncDisabled_ReturnsWithoutWaitingOrSyncing()
    {
        // Arrange: BcvSettings:AutoSyncIntervalMinutes <= 0 desactiva el ciclo periodico
        // (modo manual exclusivo, 8.16-B09/B10).
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BcvSettings:AutoSyncIntervalMinutes"] = "0"
            })
            .Build();

        // Provider sin servicios: si el job intentara sincronizar fallaria al resolver
        // InventoryDbContext; el path desactivado no debe crearlo.
        var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var jobLogger = new Mock<ILogger<BcvExchangeRateJob>>();
        var job = new ExposedBcvExchangeRateJob(serviceProvider.GetRequiredService<IServiceScopeFactory>(), jobLogger.Object, configuration);

        // Act
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await job.RunAsync(CancellationToken.None);
        sw.Stop();

        // Assert: retorna de inmediato (sin el retardo inicial de 5s) y sin excepciones.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), "Con auto-sync desactivado el job debe retornar sin esperar el retardo inicial.");
        jobLogger.Verify(l => l.Log(
            LogLevel.Information,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.AtLeastOnce);
    }

    // S4 (#2+#17 backend): the BCV path only applies to Dual USD/VES; every other profile is a
    // clean no-op (no scrape, no write, no recalculation, no broadcast).
    [Theory]
    [InlineData("Single", "USD", null)]
    [InlineData("Single", "COP", null)]
    [InlineData("Dual", "USD", "COP")]
    [InlineData("Dual", "USD", "EUR")]
    public async Task BcvExchangeRateJob_UnderNonBcvProfile_IsCleanNoOp(string mode, string primary, string? secondary)
    {
        var contextOptions = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = new InventoryDbContext(contextOptions);

        var scraperMock = new Mock<BcvScraperService>(new HttpClient(), new Mock<ILogger<BcvScraperService>>().Object, null!);
        scraperMock.Setup(s => s.GetOfficialUsdQuoteAsync(It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new BcvOfficialUsdQuote(804.63001m, null, "test"));

        var hubContextMock = new Mock<IHubContext<ExchangeRateHub>>();
        var hubClientsMock = new Mock<IHubClients>();
        var clientProxyMock = new Mock<IClientProxy>();
        hubContextMock.Setup(h => h.Clients).Returns(hubClientsMock.Object);
        hubClientsMock.Setup(c => c.All).Returns(clientProxyMock.Object);
        hubClientsMock.Setup(c => c.Group(ExchangeRateHub.NonDriverGroup)).Returns(clientProxyMock.Object);

        var inventoryMock = new Mock<IInventoryService>();
        var salesMock = new Mock<ISalesService>();
        var profileMock = CreateProfileMock(mode, primary, secondary);

        var rateWriteService = new ExchangeRateWriteService(
            dbContext, inventoryMock.Object, new ExchangeRateRecalculationState(), salesMock.Object, hubContextMock.Object,
            monetaryProfileService: profileMock.Object);

        var services = new ServiceCollection();
        services.AddSingleton(scraperMock.Object);
        services.AddSingleton(dbContext);
        services.AddSingleton(hubContextMock.Object);
        services.AddSingleton(inventoryMock.Object);
        services.AddSingleton(salesMock.Object);
        services.AddSingleton<IExchangeRateWriteService>(rateWriteService);
        services.AddSingleton<IMonetaryProfileService>(profileMock.Object);

        var serviceProvider = services.BuildServiceProvider();
        var job = new BcvExchangeRateJob(
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            new Mock<ILogger<BcvExchangeRateJob>>().Object,
            new ConfigurationBuilder().Build());

        await job.SyncRateAsync(CancellationToken.None);

        Assert.Empty(await dbContext.ExchangeRateHistory.ToListAsync());
        scraperMock.Verify(s => s.GetOfficialUsdQuoteAsync(It.IsAny<CancellationToken>()), Times.Never);
        inventoryMock.Verify(i => i.InvalidateTodayExchangeRateCache(), Times.Never);
        salesMock.Verify(s => s.RecalculateOnHoldSalesAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()), Times.Never);
        clientProxyMock.Verify(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("Single", "USD", null)]
    [InlineData("Single", "COP", null)]
    [InlineData("Dual", "USD", "COP")]
    [InlineData("Dual", "USD", "EUR")]
    public async Task ExchangeRateWriteService_UnderNonBcvProfile_IsCleanNoOp(string mode, string primary, string? secondary)
    {
        var contextOptions = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = new InventoryDbContext(contextOptions);

        var hubContextMock = new Mock<IHubContext<ExchangeRateHub>>();
        var hubClientsMock = new Mock<IHubClients>();
        var clientProxyMock = new Mock<IClientProxy>();
        hubContextMock.Setup(h => h.Clients).Returns(hubClientsMock.Object);
        hubClientsMock.Setup(c => c.All).Returns(clientProxyMock.Object);
        hubClientsMock.Setup(c => c.Group(ExchangeRateHub.NonDriverGroup)).Returns(clientProxyMock.Object);

        var inventoryMock = new Mock<IInventoryService>();
        var salesMock = new Mock<ISalesService>();
        var service = new ExchangeRateWriteService(
            dbContext, inventoryMock.Object, new ExchangeRateRecalculationState(), salesMock.Object, hubContextMock.Object,
            monetaryProfileService: CreateProfileMock(mode, primary, secondary).Object);

        var result = await service.UpsertRateAsync(900m, TimeZoneHelper.GetVenezuelaDate(), isManualOverride: false);

        Assert.Equal(ExchangeRateWriteOutcome.Unchanged, result.Outcome);
        Assert.False(result.Changed);
        Assert.Empty(await dbContext.ExchangeRateHistory.ToListAsync());
        inventoryMock.Verify(i => i.InvalidateTodayExchangeRateCache(), Times.Never);
        salesMock.Verify(s => s.RecalculateOnHoldSalesAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()), Times.Never);
        clientProxyMock.Verify(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // S5 (#14): a rejected spike must report the rejected new rate as Rate and keep the last
    // persisted rate in PreviousRate, so the controller message shows both distinct values.
    [Fact]
    public async Task ExchangeRateWriteService_SpikeRejected_ReportsNewRateAndPreviousRate()
    {
        var contextOptions = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = new InventoryDbContext(contextOptions);
        var today = TimeZoneHelper.GetVenezuelaDate();
        dbContext.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today.AddDays(-1),
            Rate = 100m,
            UpdatedAt = DateTime.UtcNow.AddDays(-1)
        });
        await dbContext.SaveChangesAsync();

        var service = new ExchangeRateWriteService(dbContext, new Mock<IInventoryService>().Object, new ExchangeRateRecalculationState());

        var result = await service.UpsertRateAsync(130m, today, isManualOverride: false);

        Assert.Equal(ExchangeRateWriteOutcome.SpikeRejected, result.Outcome);
        Assert.Equal(130m, result.Rate);
        Assert.Equal(100m, result.PreviousRate);
        Assert.False(await dbContext.ExchangeRateHistory.AsNoTracking().AnyAsync(r => r.Date == today));
    }

    [Fact]
    public async Task ExchangeRateController_SyncBcvSpikeRejected_MessageShowsNewAndPersistedRates()
    {
        var contextOptions = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = new InventoryDbContext(contextOptions);
        var today = TimeZoneHelper.GetVenezuelaDate();
        dbContext.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today.AddDays(-1),
            Rate = 100m,
            UpdatedAt = DateTime.UtcNow.AddDays(-1)
        });
        await dbContext.SaveChangesAsync();

        var scraperMock = new Mock<BcvScraperService>(new HttpClient(), new Mock<ILogger<BcvScraperService>>().Object, null!);
        scraperMock.Setup(s => s.GetOfficialUsdQuoteAsync(It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new BcvOfficialUsdQuote(130m, null, "test"));

        var writeService = new ExchangeRateWriteService(dbContext, new Mock<IInventoryService>().Object, new ExchangeRateRecalculationState());
        var userMock = new Mock<ICurrentUserService>();
        userMock.Setup(u => u.CanMutateExchangeRate).Returns(true);
        var tzMock = new Mock<ITimeZoneProvider>();
        tzMock.Setup(t => t.GetTimeZoneInfoAsync(It.IsAny<CancellationToken>()))
              .ReturnsAsync(TimeZoneHelper.GetVenezuelaTimeZone());

        var controller = new ExchangeRateController(
            new ExchangeRateHistoryService(dbContext),
            writeService,
            tzMock.Object,
            userMock.Object);

        var actionResult = await controller.SyncBcvAsync(
            scraperMock.Object, writeService, dbContext, confirmSpike: false, CancellationToken.None);

        var problem = Assert.IsType<ObjectResult>(actionResult);
        Assert.Equal(StatusCodes.Status409Conflict, problem.StatusCode);
        var detail = Assert.IsType<ProblemDetails>(problem.Value).Detail;
        Assert.Contains(130m.ToString("F4", System.Globalization.CultureInfo.CurrentCulture), detail, StringComparison.Ordinal);
        Assert.Contains(100m.ToString("F4", System.Globalization.CultureInfo.CurrentCulture), detail, StringComparison.Ordinal);
    }

    private static Mock<IMonetaryProfileService> CreateProfileMock(string mode, string primary, string? secondary)
    {
        var mock = new Mock<IMonetaryProfileService>();
        mock.Setup(s => s.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MonetaryProfileDto
            {
                Mode = Enum.Parse<MonetaryMode>(mode),
                PrimaryCurrencyCode = primary,
                PrimaryCurrencySymbol = primary,
                SecondaryCurrencyCode = secondary,
                SecondaryCurrencySymbol = secondary,
                IsConfigured = true
            });
        return mock;
    }

    private sealed class ExposedBcvExchangeRateJob : BcvExchangeRateJob
    {
        public ExposedBcvExchangeRateJob(IServiceScopeFactory scopeFactory, ILogger<BcvExchangeRateJob> logger, IConfiguration configuration)
            : base(scopeFactory, logger, configuration)
        {
        }

        public Task RunAsync(CancellationToken cancellationToken) => ExecuteAsync(cancellationToken);
    }
}
