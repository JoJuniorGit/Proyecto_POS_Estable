using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Audit findings #1 &amp; #9: profile-aware GET /api/exchange-rate/today and BCV write/sync
/// guards under non-USD/VES monetary profiles.
/// </summary>
public sealed class ExchangeRateEffectiveProfileControllerTests
{
    private static MonetaryProfileDto SingleCopProfile() => new()
    {
        Mode = MonetaryMode.Single,
        PrimaryCurrencyCode = "COP",
        PrimaryCurrencySymbol = "$",
        SecondaryCurrencyCode = null,
        SecondaryCurrencySymbol = null,
        IsConfigured = true
    };

    private static MonetaryProfileDto DualProfile(string secondaryCode, string secondarySymbol) => new()
    {
        Mode = MonetaryMode.Dual,
        PrimaryCurrencyCode = "USD",
        PrimaryCurrencySymbol = "$",
        SecondaryCurrencyCode = secondaryCode,
        SecondaryCurrencySymbol = secondarySymbol,
        IsConfigured = true
    };

    private static Mock<IMonetaryProfileService> CreateProfileMock(MonetaryProfileDto profile)
    {
        var mock = new Mock<IMonetaryProfileService>();
        mock.Setup(p => p.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(profile);
        return mock;
    }

    private static Mock<ICurrentUserService> CreateAdminUserMock()
    {
        var user = new Mock<ICurrentUserService>();
        user.SetupGet(u => u.CanMutateExchangeRate).Returns(true);
        user.SetupGet(u => u.CanMutateSettings).Returns(true);
        return user;
    }

    private static Mock<ITimeZoneProvider> CreateTimeZoneMock(TimeZoneInfo? tz = null)
    {
        var mock = new Mock<ITimeZoneProvider>();
        mock.Setup(t => t.GetTimeZoneInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(tz ?? TimeZoneHelper.GetVenezuelaTimeZone());
        return mock;
    }

    [Fact]
    public async Task GetTodayAsync_SingleCopProfile_ReturnsIdentityRate1WithNonNullUpdatedAt_WithoutHistory()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var historyMock = new Mock<IExchangeRateHistoryService>(MockBehavior.Strict);
        var controller = new ExchangeRateController(
            historyMock.Object,
            Mock.Of<IExchangeRateWriteService>(),
            CreateTimeZoneMock().Object,
            CreateAdminUserMock().Object,
            CreateProfileMock(SingleCopProfile()).Object,
            currencyRateService: null);

        var result = await controller.GetTodayAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<ExchangeRateTodayResponseDto>(ok.Value);
        Assert.Equal(1m, dto.Value);
        Assert.NotNull(dto.UpdatedAt);
        Assert.NotNull(dto.UpdatedAtLocal);
        Assert.Equal(DateTimeKind.Utc, dto.UpdatedAt!.Value.Kind);
        Assert.Equal(TimeZoneHelper.GetVenezuelaDate(), dto.Date);
    }

    [Fact]
    public async Task GetTodayAsync_DualUsdCopProfile_ReadsCurrencyPairRateWithTimestamp_AndIgnoresBcvHistory()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var tz = TimeZoneHelper.GetVenezuelaTimeZone();
        var today = TimeZoneHelper.GetVenezuelaDate();

        // Stale BCV history row must NOT be used when active profile is Dual USD/COP.
        context.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today,
            Rate = 999m,
            UpdatedAt = DateTime.UtcNow.AddHours(-3)
        });
        await context.SaveChangesAsync();

        var timeZoneProvider = CreateTimeZoneMock(tz).Object;
        var currencyRateService = new CurrencyRateService(context, cache: null, timeZoneProvider);
        await currencyRateService.SetManualRateAsync(new ManualCurrencyRateRequest
        {
            FromCurrencyCode = "USD",
            ToCurrencyCode = "COP",
            RateDate = today,
            Rate = 4125.5m
        }, updatedByUserId: 1);

        var historyMock = new Mock<IExchangeRateHistoryService>(MockBehavior.Strict);
        var controller = new ExchangeRateController(
            historyMock.Object,
            Mock.Of<IExchangeRateWriteService>(),
            timeZoneProvider,
            CreateAdminUserMock().Object,
            CreateProfileMock(DualProfile("COP", "COP")).Object,
            currencyRateService);

        var result = await controller.GetTodayAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<ExchangeRateTodayResponseDto>(ok.Value);
        Assert.Equal(4125.5m, dto.Value);
        Assert.Equal(today, dto.Date);
        Assert.NotNull(dto.UpdatedAt);
        Assert.Equal(DateTimeKind.Utc, dto.UpdatedAt!.Value.Kind);
        Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(dto.UpdatedAt.Value, tz), dto.UpdatedAtLocal);
    }

    [Fact]
    public async Task GetTodayAsync_DualUsdEurProfile_PreservesFourDecimalsWithoutBcvCeiling()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var today = TimeZoneHelper.GetVenezuelaDate();
        var timeZoneProvider = CreateTimeZoneMock().Object;
        var currencyRateService = new CurrencyRateService(context, cache: null, timeZoneProvider);
        await currencyRateService.SetManualRateAsync(new ManualCurrencyRateRequest
        {
            FromCurrencyCode = "USD",
            ToCurrencyCode = "EUR",
            RateDate = today,
            Rate = 0.9245m
        }, updatedByUserId: 1);

        var controller = new ExchangeRateController(
            new ExchangeRateHistoryService(context),
            Mock.Of<IExchangeRateWriteService>(),
            timeZoneProvider,
            CreateAdminUserMock().Object,
            CreateProfileMock(DualProfile("EUR", "€")).Object,
            currencyRateService);

        var result = await controller.GetTodayAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<ExchangeRateTodayResponseDto>(ok.Value);
        Assert.Equal(0.9245m, dto.Value);
    }

    [Fact]
    public async Task GetTodayAsync_DualUsdCopProfile_WhenManualRateMissing_FailsClosedToZeroWithoutBcvFallback()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var today = TimeZoneHelper.GetVenezuelaDate();
        context.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today,
            Rate = 850m,
            UpdatedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        var timeZoneProvider = CreateTimeZoneMock().Object;
        var currencyRateService = new CurrencyRateService(context, cache: null, timeZoneProvider);
        var controller = new ExchangeRateController(
            new ExchangeRateHistoryService(context),
            Mock.Of<IExchangeRateWriteService>(),
            timeZoneProvider,
            CreateAdminUserMock().Object,
            CreateProfileMock(DualProfile("COP", "COP")).Object,
            currencyRateService);

        var result = await controller.GetTodayAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<ExchangeRateTodayResponseDto>(ok.Value);
        Assert.Equal(0m, dto.Value);
        Assert.Equal(today, dto.Date);
        Assert.Null(dto.UpdatedAt);
        Assert.Null(dto.UpdatedAtLocal);
    }

    [Fact]
    public async Task GetTodayAsync_DualUsdCopProfile_WhenCurrencyRateServiceNullOrNonPositive_FailsClosedToZero()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var today = TimeZoneHelper.GetVenezuelaDate();
        var timeZoneProvider = CreateTimeZoneMock().Object;

        var controllerWithoutService = new ExchangeRateController(
            new ExchangeRateHistoryService(context),
            Mock.Of<IExchangeRateWriteService>(),
            timeZoneProvider,
            CreateAdminUserMock().Object,
            CreateProfileMock(DualProfile("COP", "COP")).Object,
            currencyRateService: null);

        var noServiceDto = Assert.IsType<ExchangeRateTodayResponseDto>(
            Assert.IsType<OkObjectResult>(await controllerWithoutService.GetTodayAsync(CancellationToken.None)).Value);
        Assert.Equal(0m, noServiceDto.Value);
        Assert.Null(noServiceDto.UpdatedAt);
        Assert.Null(noServiceDto.UpdatedAtLocal);

        var badRateMock = new Mock<ICurrencyRateService>();
        badRateMock.Setup(r => r.GetRateAsync("USD", "COP", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CurrencyRateQuote(0m, CurrencyRateSource.Manual, today, "USD", "COP"));

        var controllerWithZeroRate = new ExchangeRateController(
            new ExchangeRateHistoryService(context),
            Mock.Of<IExchangeRateWriteService>(),
            timeZoneProvider,
            CreateAdminUserMock().Object,
            CreateProfileMock(DualProfile("COP", "COP")).Object,
            badRateMock.Object);

        var zeroRateDto = Assert.IsType<ExchangeRateTodayResponseDto>(
            Assert.IsType<OkObjectResult>(await controllerWithZeroRate.GetTodayAsync(CancellationToken.None)).Value);
        Assert.Equal(0m, zeroRateDto.Value);
        Assert.Null(zeroRateDto.UpdatedAt);
        Assert.Null(zeroRateDto.UpdatedAtLocal);
    }

    [Fact]
    public async Task GetTodayAsync_DualUsdVesProfile_ReadsBcvHistory()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var today = TimeZoneHelper.GetVenezuelaDate();
        var updatedAt = DateTime.UtcNow;
        context.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today,
            Rate = 812.34m,
            UpdatedAt = updatedAt
        });
        await context.SaveChangesAsync();

        var tz = TimeZoneHelper.GetVenezuelaTimeZone();
        var controller = new ExchangeRateController(
            new ExchangeRateHistoryService(context),
            Mock.Of<IExchangeRateWriteService>(),
            CreateTimeZoneMock(tz).Object,
            CreateAdminUserMock().Object,
            CreateProfileMock(DualProfile("VES", "Bs.S")).Object,
            Mock.Of<ICurrencyRateService>());

        var result = await controller.GetTodayAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<ExchangeRateTodayResponseDto>(ok.Value);
        Assert.Equal(812.34m, dto.Value);
        Assert.Equal(today, dto.Date);
        Assert.Equal(updatedAt, dto.UpdatedAt);
        Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(updatedAt, tz), dto.UpdatedAtLocal);
    }

    [Theory]
    [InlineData(MonetaryMode.Single, "COP", null, "moneda única")]
    [InlineData(MonetaryMode.Dual, "USD", "COP", "USD/VES")]
    public async Task UpsertRateAsync_UnderNonBcvProfile_Returns400AndDoesNotCallWriteService(
        MonetaryMode mode,
        string primary,
        string? secondary,
        string expectedFragment)
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var profile = mode == MonetaryMode.Single
            ? SingleCopProfile()
            : DualProfile(secondary!, secondary!);
        profile.PrimaryCurrencyCode = primary;

        var writeMock = new Mock<IExchangeRateWriteService>();
        var controller = new ExchangeRateController(
            new ExchangeRateHistoryService(context),
            writeMock.Object,
            CreateTimeZoneMock().Object,
            CreateAdminUserMock().Object,
            CreateProfileMock(profile).Object);

        var result = await controller.UpsertRateAsync(
            new UpsertExchangeRateRequest { Value = 50m },
            writeMock.Object,
            context,
            CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var problem = Assert.IsType<ProblemDetails>(badRequest.Value);
        Assert.Equal(StatusCodes.Status400BadRequest, problem.Status);
        Assert.Contains(expectedFragment, problem.Detail, StringComparison.OrdinalIgnoreCase);
        writeMock.Verify(w => w.UpsertTodayRateAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(MonetaryMode.Single, "COP", null, "moneda única")]
    [InlineData(MonetaryMode.Dual, "USD", "COP", "USD/VES")]
    public async Task SyncBcvAsync_UnderNonBcvProfile_Returns400BeforeScraperOrWriteService(
        MonetaryMode mode,
        string primary,
        string? secondary,
        string expectedFragment)
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        using var httpClient = new HttpClient();
        var scraperMock = new Mock<BcvScraperService>(httpClient, new Mock<ILogger<BcvScraperService>>().Object, null!);
        var writeMock = new Mock<IExchangeRateWriteService>();

        var profile = mode == MonetaryMode.Single
            ? SingleCopProfile()
            : DualProfile(secondary!, secondary!);
        profile.PrimaryCurrencyCode = primary;

        var controller = new ExchangeRateController(
            new ExchangeRateHistoryService(context),
            writeMock.Object,
            CreateTimeZoneMock().Object,
            CreateAdminUserMock().Object,
            CreateProfileMock(profile).Object);

        var result = await controller.SyncBcvAsync(
            scraperMock.Object,
            writeMock.Object,
            context,
            confirmSpike: false,
            CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var problem = Assert.IsType<ProblemDetails>(badRequest.Value);
        Assert.Equal(StatusCodes.Status400BadRequest, problem.Status);
        Assert.Contains(expectedFragment, problem.Detail, StringComparison.OrdinalIgnoreCase);
        scraperMock.Verify(s => s.GetOfficialUsdQuoteAsync(It.IsAny<CancellationToken>()), Times.Never);
        writeMock.Verify(
            w => w.UpsertRateAsync(It.IsAny<decimal>(), It.IsAny<DateOnly>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(MonetaryMode.Single, "COP", null, "moneda única")]
    [InlineData(MonetaryMode.Dual, "USD", "COP", "USD/VES")]
    public async Task SetExchangeRateAsync_UnderNonBcvProfile_Returns400AndDoesNotCallWriteService(
        MonetaryMode mode,
        string primary,
        string? secondary,
        string expectedFragment)
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var settingsService = new SystemSettingsService(context);
        var writeMock = new Mock<IExchangeRateWriteService>();

        var profile = mode == MonetaryMode.Single
            ? SingleCopProfile()
            : DualProfile(secondary!, secondary!);
        profile.PrimaryCurrencyCode = primary;

        var controller = new SettingsExchangeRateController(
            settingsService,
            CreateAdminUserMock().Object,
            new ExchangeRateHistoryService(context),
            writeMock.Object,
            CreateTimeZoneMock().Object,
            CreateProfileMock(profile).Object);

        var result = await controller.SetExchangeRateAsync(
            new SetExchangeRateRequest { Value = 50m },
            CancellationToken.None,
            context);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var problem = Assert.IsType<ProblemDetails>(badRequest.Value);
        Assert.Equal(StatusCodes.Status400BadRequest, problem.Status);
        Assert.Contains(expectedFragment, problem.Detail, StringComparison.OrdinalIgnoreCase);
        writeMock.Verify(w => w.UpsertTodayRateAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
