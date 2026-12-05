using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Jobs;
using Core.Entities;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>Lote 12 (S9/S10): archiver preserva auditoría y corre una vez al arrancar.</summary>
public class Lote12StockMovementArchiverTests
{
    [Fact]
    public async Task ArchiveBatch_PreservesCreatedAtAndUpdatedAtFromTheOriginalMovement()
    {
        string dbName = Guid.NewGuid().ToString();
        DateTime createdAt = new(2025, 1, 10, 8, 30, 0, DateTimeKind.Utc);
        DateTime updatedAt = new(2025, 1, 11, 9, 45, 0, DateTimeKind.Utc);
        DateTime movementDate = DateTime.UtcNow.AddDays(-5);
        int movementId;

        using (var seed = CreateContext(dbName))
        {
            var product = new Product { SKU = "L12-ARCH", Name = "Archivable L12", IsActive = true };
            seed.Products.Add(product);
            await seed.SaveChangesAsync();

            var movement = new StockMovement
            {
                Product = product,
                QuantityChange = 2m,
                NewStockLevel = 2m,
                Reason = "Lote 12",
                MovementDate = movementDate,
                CreatedAt = createdAt,
                UpdatedAt = updatedAt
            };
            seed.StockMovements.Add(movement);
            await seed.SaveChangesAsync();
            movementId = movement.Id;
        }

        var job = CreateJob(dbName, retentionDays: 30);
        int archived = await job.ArchiveBatchAsync(DateTime.UtcNow.AddDays(-1));

        Assert.Equal(1, archived);

        using var verify = CreateContext(dbName);
        var archive = await verify.StockMovements_Archive.AsNoTracking().SingleAsync(a => a.OriginalMovementId == movementId);
        Assert.Equal(createdAt, archive.CreatedAt);
        Assert.Equal(updatedAt, archive.UpdatedAt);
        Assert.Equal(movementDate, archive.MovementDate);
    }

    [Fact]
    public async Task ExecuteAsync_ArchivesImmediatelyAfterStartup_WithoutWaitingTheDailyTimer()
    {
        string dbName = Guid.NewGuid().ToString();
        int movementId;

        using (var seed = CreateContext(dbName))
        {
            var product = new Product { SKU = "L12-FIRST", Name = "First run", IsActive = true };
            seed.Products.Add(product);
            await seed.SaveChangesAsync();

            var movement = new StockMovement
            {
                Product = product,
                QuantityChange = 1m,
                NewStockLevel = 1m,
                Reason = "Primera corrida",
                MovementDate = DateTime.UtcNow.AddDays(-10)
            };
            seed.StockMovements.Add(movement);
            await seed.SaveChangesAsync();
            movementId = movement.Id;
        }

        var job = CreateJob(dbName, retentionDays: 1, intervalHours: 24);
        await job.StartAsync(CancellationToken.None);

        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            bool archived = false;
            while (DateTime.UtcNow < deadline)
            {
                using var check = CreateContext(dbName);
                archived = await check.StockMovements_Archive.AnyAsync(a => a.OriginalMovementId == movementId);
                if (archived)
                {
                    break;
                }
                await Task.Delay(50);
            }

            Assert.True(archived, "El archiver debe ejecutar ArchiveOldRecordsAsync inmediatamente al arrancar.");
        }
        finally
        {
            await job.StopAsync(CancellationToken.None);
        }
    }

    private static InventoryDbContext CreateContext(string dbName)
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new InventoryDbContext(options);
    }

    private static StockMovementArchiverJob CreateJob(string dbName, int retentionDays, int intervalHours = 24)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
            {
                ["Archiver:RetentionDays"] = retentionDays.ToString(),
                ["Archiver:IntervalHours"] = intervalHours.ToString()
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => CreateContext(dbName));
        var provider = services.BuildServiceProvider();

        return new StockMovementArchiverJob(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<StockMovementArchiverJob>>(),
            configuration);
    }
}
