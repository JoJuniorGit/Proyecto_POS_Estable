using System;
using System.Linq;
using System.Threading.Tasks;
using Backend.API.Jobs;
using Core.Entities;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>Lote 12 (S9/S10): auditoría preservada e índice único del archivo en PostgreSQL real.</summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public class Lote12StockMovementArchiverPostgresTests
{
    [Fact]
    public async Task Archiver_PreservesTimestampsAndTheUniqueIndexRejectsDuplicateArchiveRows()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);

        DateTime createdAt = new(2025, 3, 4, 10, 15, 0, DateTimeKind.Utc);
        DateTime updatedAt = new(2025, 3, 5, 11, 20, 0, DateTimeKind.Utc);
        int movementId;

        await using (var seed = database.CreateInventoryDbContext())
        {
            var product = new Product { SKU = "L12-PG-ARCH", Name = "Archivo L12", IsActive = true };
            seed.Products.Add(product);
            await seed.SaveChangesAsync();

            var movement = new StockMovement
            {
                Product = product,
                QuantityChange = 3m,
                NewStockLevel = 3m,
                Reason = "Lote 12 PG",
                MovementDate = DateTime.UtcNow.AddDays(-10),
                CreatedAt = createdAt,
                UpdatedAt = updatedAt
            };
            seed.StockMovements.Add(movement);
            await seed.SaveChangesAsync();
            movementId = movement.Id;
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<InventoryDbContext>(options =>
            options.UseNpgsql(database.ConnectionString, npgsql => npgsql.EnableRetryOnFailure(3)));
        using var provider = services.BuildServiceProvider();

        var job = new StockMovementArchiverJob(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<StockMovementArchiverJob>>());

        int archived = await job.ArchiveBatchAsync(DateTime.UtcNow.AddDays(-1));
        Assert.Equal(1, archived);

        await using var context = database.CreateInventoryDbContext();
        var archive = await context.StockMovements_Archive.AsNoTracking()
            .SingleAsync(row => row.OriginalMovementId == movementId);

        Assert.Equal(createdAt, archive.CreatedAt);
        Assert.Equal(updatedAt, archive.UpdatedAt);

        context.StockMovements_Archive.Add(new StockMovementArchive
        {
            OriginalMovementId = movementId,
            ProductId = archive.ProductId,
            QuantityChange = 1m,
            NewStockLevel = 1m,
            Reason = "duplicado",
            MovementDate = archive.MovementDate
        });

        var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        var postgres = Assert.IsType<PostgresException>(duplicate.InnerException);
        Assert.Equal("23505", postgres.SqlState);
    }
}
