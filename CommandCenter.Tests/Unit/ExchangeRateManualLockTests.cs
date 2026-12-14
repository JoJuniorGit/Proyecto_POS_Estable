using System;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Services;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Audit Round 2 (#2): manual exchange-rate writes must take the same
/// <see cref="BcvSyncAdvisoryLock"/> as the BCV sync endpoint/job so a manual upsert cannot
/// race an automatic insert for the same date. On non-Postgres providers the lock is a safe
/// no-op (returns true) and the write proceeds; real contention is covered by the Postgres
/// lane in Lote12BcvExchangeRatePostgresTests.
/// </summary>
public class ExchangeRateManualLockTests
{
    private static InventoryDbContext CreateInMemoryDb()
        => new(new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options);

    [Fact]
    public async Task UpsertRateAsync_WithInventoryContext_WhenLockAvailable_PersistsTodayRate()
    {
        using var db = CreateInMemoryDb();
        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.CanMutateExchangeRate).Returns(true);
        var writeService = new ExchangeRateWriteService(db, new InventoryService(db), new ExchangeRateRecalculationState());
        var controller = new ExchangeRateController(
            new ExchangeRateHistoryService(db),
            writeService,
            new Core.Services.TimeZoneProvider(new SystemSettingsService(db)),
            user.Object);

        var result = await controller.UpsertRateAsync(
            new UpsertExchangeRateRequest { Value = 45.75m },
            writeService,
            db,
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<ExchangeRateTodayResponseDto>(ok.Value);
        Assert.Equal(45.75m, dto.Value);
        Assert.True(await db.ExchangeRateHistory.AnyAsync(r => r.Rate == 45.75m));
    }

    [Fact]
    public async Task SetExchangeRateAsync_WithInventoryContext_WhenLockAvailable_PersistsTodayRate()
    {
        using var db = CreateInMemoryDb();
        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.CanMutateSettings).Returns(true);
        var settingsService = new SystemSettingsService(db);
        var controller = new SettingsExchangeRateController(
            settingsService,
            user.Object,
            new ExchangeRateHistoryService(db),
            new ExchangeRateWriteService(db, new InventoryService(db), new ExchangeRateRecalculationState()),
            new Core.Services.TimeZoneProvider(settingsService));

        var result = await controller.SetExchangeRateAsync(
            new SetExchangeRateRequest { Value = 45.75m },
            CancellationToken.None,
            db);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<SettingValueResponseDto>(ok.Value);
        Assert.Equal(45.75m, dto.Value);
        Assert.True(await db.ExchangeRateHistory.AnyAsync(r => r.Rate == 45.75m));
    }
}
