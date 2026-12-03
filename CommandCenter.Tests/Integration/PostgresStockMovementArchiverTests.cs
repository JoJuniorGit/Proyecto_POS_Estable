using System;
using System.Linq;
using System.Threading.Tasks;
using Backend.API.Jobs;
using Core.Entities;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CommandCenter.Tests.Integration;

[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public class PostgresStockMovementArchiverTests
{
    [Fact]
    public async Task TwoConcurrentArchivers_DoNotDuplicateArchiveRows()
    {
        const int movementCount = 20;
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);

        var cutoff = DateTime.UtcNow.AddDays(-365);

        await using (var seed = database.CreateInventoryDbContext())
        {
            var product = new Product { SKU = "ARCH-1", Name = "Archivable", IsActive = true };
            seed.Products.Add(product);
            await seed.SaveChangesAsync();

            for (int i = 0; i < movementCount; i++)
            {
                seed.StockMovements.Add(new StockMovement
                {
                    Product = product,
                    QuantityChange = 1m,
                    NewStockLevel = i + 1,
                    Reason = "old movement",
                    MovementDate = cutoff.AddDays(-i - 1)
                });
            }
            await seed.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<InventoryDbContext>(options =>
            options.UseNpgsql(database.ConnectionString, npgsql => npgsql.EnableRetryOnFailure(3)));
        using var provider = services.BuildServiceProvider();

        var logger = provider.GetRequiredService<ILogger<StockMovementArchiverJob>>();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var first = new StockMovementArchiverJob(scopeFactory, logger);
        var second = new StockMovementArchiverJob(scopeFactory, logger);

        var results = await Task.WhenAll(
            Task.Run(() => first.ArchiveBatchAsync(cutoff)),
            Task.Run(() => second.ArchiveBatchAsync(cutoff)));

        Assert.Equal(movementCount, results.Sum());

        await using var verify = database.CreateInventoryDbContext();
        Assert.Equal(0, await verify.StockMovements.CountAsync());

        var archived = await verify.StockMovements_Archive.AsNoTracking().ToListAsync();
        Assert.Equal(movementCount, archived.Count);
        Assert.Equal(movementCount, archived.Select(row => row.OriginalMovementId).Distinct().Count());
    }
}
