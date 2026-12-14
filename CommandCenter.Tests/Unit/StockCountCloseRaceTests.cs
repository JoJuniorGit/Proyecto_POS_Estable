using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.Integration;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Audit finding #6: serializes ScanAsync, SetCountedQuantityAsync, RemoveItemAsync, and CloseAsync
/// under session advisory lock (class 7) + relational open-session guard so a concurrent close
/// cannot be bypassed by late writes.
/// </summary>
[Collection(PostgresRealCollection.Name)]
public sealed class StockCountCloseRaceTests
{
    private static StockCountService CreateService(InventoryDbContext context, string userId = "race-user")
    {
        var user = new Mock<ICurrentUserService>();
        user.SetupGet(u => u.UserId).Returns(userId);
        user.SetupGet(u => u.CanMutateCatalog).Returns(true);
        var inventoryService = new InventoryService(context, user.Object);
        return new StockCountService(context, inventoryService, user.Object);
    }

    private static Product NewProduct(string sku, decimal stock = 10m, decimal cost = 2m) => new()
    {
        SKU = sku,
        Name = $"Prod {sku}",
        StockQuantity = stock,
        CostPriceUSD = cost,
        Cost = cost,
        PriceRetailUSD = cost * 2m,
        PriceUSD = cost * 2m,
        IsActive = true
    };

    [Fact]
    public async Task InMemory_StaleOpenSessionInTracker_AfterCloseByOtherContext_RejectsScanSetRemoveAndClose()
    {
        string dbName = $"stock_close_race_{Guid.NewGuid():N}";
        using var contextA = TestDatabaseFactory.CreateInventoryDbContext(dbName);
        using var contextB = TestDatabaseFactory.CreateInventoryDbContext(dbName);

        var product = NewProduct("MEM-RACE-1", stock: 10m, cost: 3m);
        contextA.Products.Add(product);
        await contextA.SaveChangesAsync();

        var serviceA = CreateService(contextA, "user-a");
        var serviceB = CreateService(contextB, "user-b");

        var created = await serviceA.CreateAsync(new CreateStockCountRequestDto("Conteo InMemory"));
        await serviceA.ScanAsync(created.Id, new ScanStockCountRequestDto("MEM-RACE-1", 4m));

        // Keep the session tracked as Open inside contextA before contextB closes it.
        var trackedSession = await contextA.StockCountSessions.FirstAsync(s => s.Id == created.Id);
        Assert.Equal(StockCountStatus.Open, trackedSession.Status);

        await serviceB.CloseAsync(created.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            serviceA.ScanAsync(created.Id, new ScanStockCountRequestDto("MEM-RACE-1", 1m)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            serviceA.SetCountedQuantityAsync(created.Id, product.Id, new SetCountedQuantityRequestDto(99m)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            serviceA.RemoveItemAsync(created.Id, product.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            serviceA.CloseAsync(created.Id));

        using var verify = TestDatabaseFactory.CreateInventoryDbContext(dbName);
        var item = await verify.StockCountItems.AsNoTracking().SingleAsync(i => i.StockCountSessionId == created.Id);
        Assert.Equal(4m, item.CountedQuantity);
        Assert.Equal(10m, item.TheoreticalStock);
        Assert.Equal(3m, item.UnitCostUSD);
    }

    [Fact]
    public async Task Sqlite_StaleOpenSessionInTracker_AfterCloseBySiblingContext_RejectsScanSetRemoveAndClose()
    {
        var (contextA, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        using var _conn = connection;
        using var _ctxA = contextA;
        using var contextB = new InventoryDbContext(
            new DbContextOptionsBuilder<InventoryDbContext>().UseSqlite(connection).Options);

        var product = NewProduct("SQLITE-RACE-1", stock: 8m, cost: 2.5m);
        contextA.Products.Add(product);
        await contextA.SaveChangesAsync();

        var serviceA = CreateService(contextA, "sqlite-a");
        var serviceB = CreateService(contextB, "sqlite-b");

        var created = await serviceA.CreateAsync(new CreateStockCountRequestDto("Conteo SQLite"));
        await serviceA.ScanAsync(created.Id, new ScanStockCountRequestDto("SQLITE-RACE-1", 3m));

        var trackedSession = await contextA.StockCountSessions.FirstAsync(s => s.Id == created.Id);
        Assert.Equal(StockCountStatus.Open, trackedSession.Status);

        await serviceB.CloseAsync(created.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            serviceA.ScanAsync(created.Id, new ScanStockCountRequestDto("SQLITE-RACE-1", 2m)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            serviceA.SetCountedQuantityAsync(created.Id, product.Id, new SetCountedQuantityRequestDto(50m)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            serviceA.RemoveItemAsync(created.Id, product.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            serviceA.CloseAsync(created.Id));

        var persisted = await contextB.StockCountItems.AsNoTracking()
            .SingleAsync(i => i.StockCountSessionId == created.Id && i.ProductId == product.Id);
        Assert.Equal(3m, persisted.CountedQuantity);
        Assert.Equal(8m, persisted.TheoreticalStock);
        Assert.Equal(2.5m, persisted.UnitCostUSD);
    }

    [Fact]
    public async Task Sqlite_ScanAsyncRelationalExecuteUpdate_WhenSessionClosedUnderOuterTx_RefusesMutation()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        using var _conn = connection;
        using var _ctx = context;

        var product = NewProduct("SQLITE-PRED-1", stock: 5m, cost: 1m);
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var service = CreateService(context);
        var created = await service.CreateAsync(new CreateStockCountRequestDto("Conteo Predicado"));
        await service.ScanAsync(created.Id, new ScanStockCountRequestDto("SQLITE-PRED-1", 2m));

        // Open an ambient transaction and keep session tracked as Open, then transition status via
        // ExecuteUpdateAsync in DB so the relational ExecuteUpdate predicate must reject the write.
        await using var tx = await context.Database.BeginTransactionAsync();
        var tracked = await context.StockCountSessions.FirstAsync(s => s.Id == created.Id);
        Assert.Equal(StockCountStatus.Open, tracked.Status);

        await context.StockCountSessions
            .Where(s => s.Id == created.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.Status, StockCountStatus.Closed));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ScanAsync(created.Id, new ScanStockCountRequestDto("SQLITE-PRED-1", 1m)));
        Assert.Contains("no está abierta", ex.Message, StringComparison.OrdinalIgnoreCase);

        await tx.RollbackAsync();

        var persisted = await context.StockCountItems.AsNoTracking()
            .SingleAsync(i => i.StockCountSessionId == created.Id && i.ProductId == product.Id);
        Assert.Equal(2m, persisted.CountedQuantity);
    }

    [Fact]
    [Trait("Category", "RequiresDocker")]
    public async Task CloseAsync_RacingWithConcurrentMutations_Postgres_NeverLandsPostCloseMutation()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);

        int sessionId;
        int productId;
        const string sku = "PG-CLOSE-RACE";
        await using (var seed = database.CreateInventoryDbContext())
        {
            var product = NewProduct(sku, stock: 10m, cost: 4m);
            seed.Products.Add(product);
            await seed.SaveChangesAsync();
            productId = product.Id;

            var seedService = CreateService(seed, "pg-seed");
            sessionId = (await seedService.CreateAsync(new CreateStockCountRequestDto("Conteo PG Lock"))).Id;
            await seedService.ScanAsync(sessionId, new ScanStockCountRequestDto(sku, 3m));
        }

        // 1) Deterministic lock verification: while a transaction holds session advisory lock (7, sessionId)
        // and closes the session, concurrent Scan/Set/Remove tasks block on the lock and fail closed.
        await using (var holder = database.CreateInventoryDbContext())
        {
            await holder.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var holderTx = await holder.Database.BeginTransactionAsync();
                await holder.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_xact_lock({0}, {1})",
                    new object[] { 7, sessionId });

                await using var scanCtx = database.CreateInventoryDbContext();
                await using var setCtx = database.CreateInventoryDbContext();
                await using var removeCtx = database.CreateInventoryDbContext();

                var scanTask = Assert.ThrowsAsync<InvalidOperationException>(() =>
                    CreateService(scanCtx, "pg-scan").ScanAsync(sessionId, new ScanStockCountRequestDto(sku, 2m)));
                var setTask = Assert.ThrowsAsync<InvalidOperationException>(() =>
                    CreateService(setCtx, "pg-set").SetCountedQuantityAsync(sessionId, productId, new SetCountedQuantityRequestDto(99m)));
                var removeTask = Assert.ThrowsAsync<InvalidOperationException>(() =>
                    CreateService(removeCtx, "pg-rem").RemoveItemAsync(sessionId, productId));

                // Confirm all writers are blocked on the session advisory lock until holder commits.
                await Task.Delay(150);
                Assert.False(scanTask.IsCompleted);
                Assert.False(setTask.IsCompleted);
                Assert.False(removeTask.IsCompleted);

                var sessionToClose = await holder.StockCountSessions
                    .Include(s => s.Items)
                    .FirstAsync(s => s.Id == sessionId);
                foreach (var item in sessionToClose.Items)
                {
                    item.TheoreticalStock = 10m;
                    item.UnitCostUSD = 4m;
                }
                sessionToClose.Status = StockCountStatus.Closed;
                sessionToClose.ClosedAt = DateTime.UtcNow;
                sessionToClose.UpdatedAt = DateTime.UtcNow;
                await holder.SaveChangesAsync();
                await holderTx.CommitAsync();

                await Task.WhenAll(scanTask, setTask, removeTask);
            });
        }

        await using (var verify = database.CreateInventoryDbContext())
        {
            var item = await verify.StockCountItems.AsNoTracking()
                .SingleAsync(i => i.StockCountSessionId == sessionId && i.ProductId == productId);
            Assert.Equal(3m, item.CountedQuantity);
            Assert.Equal(10m, item.TheoreticalStock);
            Assert.Equal(4m, item.UnitCostUSD);
        }

        // 2) Uncontrolled Task.WhenAll race across multiple fresh sessions: CloseAsync vs Scan/Set/Remove.
        for (int round = 0; round < 5; round++)
        {
            int roundSessionId;
            await using (var seedRound = database.CreateInventoryDbContext())
            {
                var roundService = CreateService(seedRound, $"pg-r{round}");
                roundSessionId = (await roundService.CreateAsync(new CreateStockCountRequestDto($"Race {round}"))).Id;
                await roundService.ScanAsync(roundSessionId, new ScanStockCountRequestDto(sku, 1m));
            }

            await using var closeCtx = database.CreateInventoryDbContext();
            await using var scanCtx = database.CreateInventoryDbContext();
            await using var setCtx = database.CreateInventoryDbContext();
            await using var removeCtx = database.CreateInventoryDbContext();

            static async Task RunAllowingClosedReject(Func<Task> action)
            {
                try
                {
                    await action();
                }
                catch (InvalidOperationException)
                {
                }
                catch (KeyNotFoundException)
                {
                    // RemoveItemAsync may lose to an earlier RemoveItemAsync or post-remove state.
                }
            }

            var closeTask = CreateService(closeCtx, "pg-closer").CloseAsync(roundSessionId);
            await Task.WhenAll(
                closeTask,
                RunAllowingClosedReject(() => CreateService(scanCtx, "pg-scanner").ScanAsync(roundSessionId, new ScanStockCountRequestDto(sku, 2m))),
                RunAllowingClosedReject(() => CreateService(setCtx, "pg-setter").SetCountedQuantityAsync(roundSessionId, productId, new SetCountedQuantityRequestDto(25m))),
                RunAllowingClosedReject(() => CreateService(removeCtx, "pg-remover").RemoveItemAsync(roundSessionId, productId)));

            var closedDto = await closeTask;
            Assert.Equal(StockCountStatus.Closed, closedDto.Status);

            await using var verifyRound = database.CreateInventoryDbContext();
            var roundSession = await verifyRound.StockCountSessions.AsNoTracking().SingleAsync(s => s.Id == roundSessionId);
            Assert.Equal(StockCountStatus.Closed, roundSession.Status);

            var roundItems = await verifyRound.StockCountItems.AsNoTracking()
                .Where(i => i.StockCountSessionId == roundSessionId)
                .ToListAsync();
            Assert.All(roundItems, item =>
            {
                Assert.NotNull(item.TheoreticalStock);
                Assert.NotNull(item.UnitCostUSD);
            });

            // Once closed, any subsequent write must always fail closed.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CreateService(verifyRound, "pg-after").ScanAsync(roundSessionId, new ScanStockCountRequestDto(sku, 1m)));
        }
    }
}
