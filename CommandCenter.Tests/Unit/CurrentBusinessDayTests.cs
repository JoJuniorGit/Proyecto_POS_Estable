using System;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.TestHelpers;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class CurrentBusinessDayTests
{
    [Fact]
    public async Task GetCurrentBusinessDay_WithoutClosures_UsesVenezuelaDate()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = DailyClosureTestHelper.CreateService(context);
        var before = TimeZoneHelper.GetVenezuelaDate(DateTime.UtcNow);

        var day = await service.GetCurrentBusinessDayAsync(CancellationToken.None);

        var after = TimeZoneHelper.GetVenezuelaDate(DateTime.UtcNow);
        Assert.Contains(day, new[] { before, after });
    }

    [Fact]
    public async Task GetCurrentBusinessDay_AfterClosure_ReturnsNextBusinessDay()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.DailyClosures.Add(new DailyClosure
        {
            ClosureDate = new DateTime(2026, 12, 20, 23, 0, 0, DateTimeKind.Utc),
            BusinessDay = new DateOnly(2026, 12, 20),
            ExchangeRate = 50m
        });
        await context.SaveChangesAsync();
        var service = DailyClosureTestHelper.CreateService(context);

        var day = await service.GetCurrentBusinessDayAsync(CancellationToken.None);

        Assert.Equal(new DateOnly(2026, 12, 21), day);
    }

    [Fact]
    public async Task GetCurrentBusinessDay_ReturnsLatestClosurePlusOne()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.DailyClosures.AddRange(
            new DailyClosure { BusinessDay = new DateOnly(2026, 12, 19), ExchangeRate = 50m },
            new DailyClosure { BusinessDay = new DateOnly(2026, 12, 20), ExchangeRate = 50m });
        await context.SaveChangesAsync();
        var service = DailyClosureTestHelper.CreateService(context);

        var day = await service.GetCurrentBusinessDayAsync(CancellationToken.None);

        Assert.Equal(new DateOnly(2026, 12, 21), day);
    }

    [Fact]
    public async Task ShiftsController_CurrentBusinessDay_ReturnsDtoAndForwardsToken()
    {
        var closureService = new Mock<IDailyClosureService>();
        closureService
            .Setup(s => s.GetCurrentBusinessDayAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DateOnly(2026, 12, 21));
        var controller = new ShiftsController(closureService.Object, Mock.Of<ICurrentUserService>());
        using var cts = new CancellationTokenSource();

        var result = await controller.GetCurrentBusinessDayAsync(cts.Token);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var dto = Assert.IsType<CurrentBusinessDayDto>(ok.Value);
        Assert.Equal(new DateOnly(2026, 12, 21), dto.BusinessDay);
        closureService.Verify(s => s.GetCurrentBusinessDayAsync(cts.Token), Times.Once);
    }
}
