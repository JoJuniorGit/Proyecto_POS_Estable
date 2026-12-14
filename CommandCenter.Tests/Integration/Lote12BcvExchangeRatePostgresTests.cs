using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Services;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>Lote 12 (S5/S10): fecha efectiva, override manual y guardia de pico en PostgreSQL real.</summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public class Lote12BcvExchangeRatePostgresTests
{
    [Fact]
    public async Task FutureEffectiveDate_IsStoredUnderItsDateAndDoesNotOverwriteToday()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);

        var today = TimeZoneHelper.GetVenezuelaDate();
        await using var context = database.CreateInventoryDbContext();

        context.ExchangeRateHistory.AddRange(
            new ExchangeRateHistory
            {
                Date = today.AddDays(-1),
                Rate = 790m,
                UpdatedAt = DateTime.UtcNow.AddDays(-1)
            },
            new ExchangeRateHistory
            {
                Date = today,
                Rate = 800m,
                UpdatedAt = DateTime.UtcNow
            });
        await context.SaveChangesAsync();

        var service = CreateWriteService(context);
        var result = await service.UpsertRateAsync(900m, today.AddDays(2), isManualOverride: false);

        Assert.Equal(ExchangeRateWriteOutcome.Updated, result.Outcome);

        var todayRow = await context.ExchangeRateHistory.AsNoTracking().SingleAsync(r => r.Date == today);
        Assert.Equal(800m, todayRow.Rate);

        var futureRow = await context.ExchangeRateHistory.AsNoTracking().SingleAsync(r => r.Date == today.AddDays(2));
        Assert.Equal(900m, futureRow.Rate);

        var activeRate = await ExchangeRateResolver.ReadEffectiveTodayRateAsync(
            context,
            Mock.Of<ICashDrawerService>(),
            default);
        Assert.Equal(800m, activeRate);
    }

    [Fact]
    public async Task ManualRate_IsProtectedFromAutomaticSynchronization()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);

        var today = TimeZoneHelper.GetVenezuelaDate();
        await using var context = database.CreateInventoryDbContext();
        var service = CreateWriteService(context);

        var manual = await service.UpsertRateAsync(810m, today, isManualOverride: true, allowSpike: true);
        Assert.Equal(ExchangeRateWriteOutcome.Updated, manual.Outcome);

        var automatic = await service.UpsertRateAsync(820m, today, isManualOverride: false);

        Assert.Equal(ExchangeRateWriteOutcome.ManualOverrideProtected, automatic.Outcome);
        Assert.Equal(810m, automatic.Rate);

        var row = await context.ExchangeRateHistory.AsNoTracking().SingleAsync(r => r.Date == today);
        Assert.Equal(810m, row.Rate);

        var tracked = await context.ExchangeRateHistory.FirstAsync(r => r.Date == today);
        Assert.True(context.Entry(tracked).Property<bool>("IsManualOverride").CurrentValue);
    }

    [Fact]
    public async Task AutomaticJumpOver25Percent_IsRejectedUnlessExplicitlyConfirmed()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);

        var today = TimeZoneHelper.GetVenezuelaDate();
        await using var context = database.CreateInventoryDbContext();

        context.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = today.AddDays(-1),
            Rate = 100m,
            UpdatedAt = DateTime.UtcNow.AddDays(-1)
        });
        await context.SaveChangesAsync();

        var service = CreateWriteService(context);
        var rejected = await service.UpsertRateAsync(130m, today, isManualOverride: false);

        Assert.Equal(ExchangeRateWriteOutcome.SpikeRejected, rejected.Outcome);
        Assert.Equal(100m, rejected.PreviousRate);
        Assert.False(await context.ExchangeRateHistory.AsNoTracking().AnyAsync(r => r.Date == today));

        var confirmed = await service.UpsertRateAsync(130m, today, isManualOverride: false, allowSpike: true);

        Assert.Equal(ExchangeRateWriteOutcome.Updated, confirmed.Outcome);
        Assert.Equal(130m, (await context.ExchangeRateHistory.AsNoTracking().SingleAsync(r => r.Date == today)).Rate);
    }

    [Fact]
    public async Task LegacyUpsertTodayRate_MarksTheDateAsManualOverride()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);

        var today = TimeZoneHelper.GetVenezuelaDate();
        await using var context = database.CreateInventoryDbContext();
        var service = CreateWriteService(context);

        Assert.True(await service.UpsertTodayRateAsync(50m));

        var row = await context.ExchangeRateHistory.FirstAsync(r => r.Date == today);
        Assert.True(context.Entry(row).Property<bool>("IsManualOverride").CurrentValue);
    }

    [Fact]
    public async Task ManualRateWrites_WhenBcvAdvisoryLockHeld_ReturnConflictWithoutInsert_ThenSucceedAfterRelease()
    {
        // Audit Round 2 (#2): both manual endpoints share the BCV advisory lock with the
        // automatic job, so a manual upsert cannot race an automatic insert for today's date.
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);

        var today = TimeZoneHelper.GetVenezuelaDate();
        await using var holder = database.CreateInventoryDbContext();
        bool lockHeld = await BcvSyncAdvisoryLock.TryAcquireAsync(holder, CancellationToken.None);
        Assert.True(lockHeld);
        try
        {
            await using var attempt = database.CreateInventoryDbContext();
            var attemptWriteService = CreateWriteService(attempt);
            var user = new Mock<ICurrentUserService>();
            user.Setup(u => u.CanMutateExchangeRate).Returns(true);
            user.Setup(u => u.CanMutateSettings).Returns(true);
            var settingsService = new SystemSettingsService(attempt);
            var exchangeController = new ExchangeRateController(
                new ExchangeRateHistoryService(attempt),
                attemptWriteService,
                new Core.Services.TimeZoneProvider(settingsService),
                user.Object);
            var settingsController = new SettingsExchangeRateController(
                settingsService,
                user.Object,
                new ExchangeRateHistoryService(attempt),
                attemptWriteService,
                new Core.Services.TimeZoneProvider(settingsService));

            var exchangeResult = await exchangeController.UpsertRateAsync(
                new UpsertExchangeRateRequest { Value = 810m },
                attemptWriteService,
                attempt,
                CancellationToken.None);
            var exchangeProblem = Assert.IsType<ObjectResult>(exchangeResult);
            Assert.Equal(StatusCodes.Status409Conflict, exchangeProblem.StatusCode);
            Assert.Equal(
                "Ya hay una sincronización del BCV en curso. Intente nuevamente en unos segundos.",
                Assert.IsType<ProblemDetails>(exchangeProblem.Value).Detail);

            var settingsResult = await settingsController.SetExchangeRateAsync(
                new SetExchangeRateRequest { Value = 810m },
                CancellationToken.None,
                attempt);
            var settingsProblem = Assert.IsType<ObjectResult>(settingsResult);
            Assert.Equal(StatusCodes.Status409Conflict, settingsProblem.StatusCode);
            Assert.Equal(
                "Ya hay una sincronización del BCV en curso. Intente nuevamente en unos segundos.",
                Assert.IsType<ProblemDetails>(settingsProblem.Value).Detail);

            await using var verifyHeld = database.CreateInventoryDbContext();
            Assert.False(await verifyHeld.ExchangeRateHistory.AsNoTracking().AnyAsync(r => r.Date == today));

            await BcvSyncAdvisoryLock.ReleaseAsync(holder, lockHeld);
            lockHeld = false;

            var retryResult = await exchangeController.UpsertRateAsync(
                new UpsertExchangeRateRequest { Value = 810m },
                attemptWriteService,
                attempt,
                CancellationToken.None);
            Assert.IsType<OkObjectResult>(retryResult);

            await using var verify = database.CreateInventoryDbContext();
            var row = await verify.ExchangeRateHistory.AsNoTracking().SingleAsync(r => r.Date == today);
            Assert.Equal(810m, row.Rate);
        }
        finally
        {
            await BcvSyncAdvisoryLock.ReleaseAsync(holder, lockHeld);
        }
    }

    private static ExchangeRateWriteService CreateWriteService(InventoryDbContext context)
        => new(context, new InventoryService(context), new ExchangeRateRecalculationState());
}
