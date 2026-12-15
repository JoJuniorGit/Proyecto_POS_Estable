using System;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Frontera manual de tasa: el valor redondeado (ceiling a 2 decimales) debe quedar en (0, 1_000_000).
/// 1_000_000 y 999_999.999 (que redondea a 1_000_000.00) se rechazan con 400 en ambos controllers
/// sin mutar la tasa persistida; un re-guardado válido idempotente (Unchanged) sigue devolviendo 200.
/// </summary>
public class ExchangeRateManualBoundaryTests
{
    private const decimal StoredRate = 45.75m;

    private static InventoryDbContext CreateInMemoryDb()
        => new(new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options);

    private static async Task<DateOnly> SeedTodayRateAsync(InventoryDbContext db)
    {
        var today = TimeZoneHelper.GetVenezuelaDate();
        db.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today,
            Rate = StoredRate,
            UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return today;
    }

    private static async Task AssertStoredRateUnchangedAsync(InventoryDbContext db, DateOnly today)
    {
        var stored = await db.ExchangeRateHistory
            .AsNoTracking()
            .SingleAsync(r => r.Date == today);
        Assert.Equal(StoredRate, stored.Rate);
        Assert.Equal(1, await db.ExchangeRateHistory.CountAsync());
    }

    private static void AssertBadRequest(ActionResult result)
    {
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, badRequest.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(badRequest.Value);
        Assert.Equal(400, problem.Status);
    }

    [Theory]
    [InlineData(1_000_000)]
    [InlineData(999_999.999)]
    public async Task UpsertRateAsync_WhenRoundedRateReachesOneMillion_Returns400AndDoesNotMutateStoredRate(decimal value)
    {
        using var db = CreateInMemoryDb();
        var today = await SeedTodayRateAsync(db);

        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.CanMutateExchangeRate).Returns(true);
        var writeService = new ExchangeRateWriteService(db, new InventoryService(db), new ExchangeRateRecalculationState());
        var controller = ControllerFactory.CreateExchangeRateController(db, user.Object);

        var result = await controller.UpsertRateAsync(
            new UpsertExchangeRateRequest { Value = value },
            writeService);

        AssertBadRequest(result);
        await AssertStoredRateUnchangedAsync(db, today);
    }

    [Theory]
    [InlineData(1_000_000)]
    [InlineData(999_999.999)]
    public async Task SetExchangeRateAsync_WhenRoundedRateReachesOneMillion_Returns400AndDoesNotMutateStoredRate(decimal value)
    {
        using var db = CreateInMemoryDb();
        var today = await SeedTodayRateAsync(db);

        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.CanMutateSettings).Returns(true);
        var controller = ControllerFactory.CreateSettingsExchangeRateController(db, user.Object, new SystemSettingsService(db));

        var result = await controller.SetExchangeRateAsync(new SetExchangeRateRequest { Value = value });

        AssertBadRequest(result);
        await AssertStoredRateUnchangedAsync(db, today);
    }

    [Fact]
    public async Task UpsertRateAsync_WhenWriteServiceReturnsInvalidRate_Returns400()
    {
        using var db = CreateInMemoryDb();
        var today = TimeZoneHelper.GetVenezuelaDate();

        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.CanMutateExchangeRate).Returns(true);
        var writeMock = new Mock<IExchangeRateWriteService>();
        writeMock
            .Setup(w => w.UpsertRateAsync(It.IsAny<decimal>(), It.IsAny<DateOnly>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateWriteResult(ExchangeRateWriteOutcome.InvalidRate, today, 50m));
        var controller = ControllerFactory.CreateExchangeRateController(db, user.Object);

        var result = await controller.UpsertRateAsync(
            new UpsertExchangeRateRequest { Value = 50m },
            writeMock.Object);

        AssertBadRequest(result);
    }

    [Fact]
    public async Task SetExchangeRateAsync_WhenWriteServiceReturnsInvalidRate_Returns400()
    {
        using var db = CreateInMemoryDb();
        var today = TimeZoneHelper.GetVenezuelaDate();

        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.CanMutateSettings).Returns(true);
        var writeMock = new Mock<IExchangeRateWriteService>();
        writeMock
            .Setup(w => w.UpsertRateAsync(It.IsAny<decimal>(), It.IsAny<DateOnly>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateWriteResult(ExchangeRateWriteOutcome.InvalidRate, today, 50m));
        var settingsService = new SystemSettingsService(db);
        var controller = new SettingsExchangeRateController(
            settingsService,
            user.Object,
            new ExchangeRateHistoryService(db),
            writeMock.Object,
            new Core.Services.TimeZoneProvider(settingsService));

        var result = await controller.SetExchangeRateAsync(new SetExchangeRateRequest { Value = 50m });

        AssertBadRequest(result);
    }

    [Fact]
    public async Task UpsertRateAsync_WhenWriteServiceReturnsUnchanged_Returns200()
    {
        using var db = CreateInMemoryDb();
        var today = TimeZoneHelper.GetVenezuelaDate();

        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.CanMutateExchangeRate).Returns(true);
        var writeMock = new Mock<IExchangeRateWriteService>();
        writeMock
            .Setup(w => w.UpsertRateAsync(It.IsAny<decimal>(), It.IsAny<DateOnly>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateWriteResult(ExchangeRateWriteOutcome.Unchanged, today, 50m));
        var controller = ControllerFactory.CreateExchangeRateController(db, user.Object);

        var result = await controller.UpsertRateAsync(
            new UpsertExchangeRateRequest { Value = 50m },
            writeMock.Object);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<ExchangeRateTodayResponseDto>(ok.Value);
        Assert.Equal(50m, dto.Value);
    }

    [Fact]
    public async Task SetExchangeRateAsync_WhenWriteServiceReturnsUnchanged_Returns200()
    {
        using var db = CreateInMemoryDb();
        var today = TimeZoneHelper.GetVenezuelaDate();

        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.CanMutateSettings).Returns(true);
        var writeMock = new Mock<IExchangeRateWriteService>();
        writeMock
            .Setup(w => w.UpsertRateAsync(It.IsAny<decimal>(), It.IsAny<DateOnly>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateWriteResult(ExchangeRateWriteOutcome.Unchanged, today, 50m));
        var settingsService = new SystemSettingsService(db);
        var controller = new SettingsExchangeRateController(
            settingsService,
            user.Object,
            new ExchangeRateHistoryService(db),
            writeMock.Object,
            new Core.Services.TimeZoneProvider(settingsService));

        var result = await controller.SetExchangeRateAsync(new SetExchangeRateRequest { Value = 50m });

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<SettingValueResponseDto>(ok.Value);
        Assert.Equal(50m, dto.Value);
    }
}
