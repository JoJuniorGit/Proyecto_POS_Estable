using System.Linq;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Lote 21 (S7): two devices scanning the same SKU concurrently must never lose units. The
/// relational scan is an atomic UPDATE with a floor, and the unique-index race on the first row is
/// retried. Requires a real PostgreSQL lane (skipped/unavailable without TEST_POSTGRES_CONNECTION).
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public class Lote21StockCountConcurrencyPostgresTests
{
    [Fact]
    public async Task ConcurrentScansOnSameSku_PersistEveryUnitInOneRow()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);

        int sessionId;
        int productId;
        await using (var seed = database.CreateInventoryDbContext())
        {
            var product = new Product
            {
                SKU = "L21-PG-SCAN",
                Name = "Conteo concurrente",
                IsActive = true,
                IsFractional = true,
                StockQuantity = 10m,
                PriceUSD = 1m,
                CostPriceUSD = 0.5m
            };
            seed.Products.Add(product);
            await seed.SaveChangesAsync();
            productId = product.Id;

            var service = new StockCountService(seed, Mock.Of<Core.Interfaces.IInventoryService>());
            sessionId = (await service.CreateAsync(new CreateStockCountRequestDto("Conteo PG"))).Id;
        }

        await using var firstContext = database.CreateInventoryDbContext();
        await using var secondContext = database.CreateInventoryDbContext();
        var firstService = new StockCountService(firstContext, Mock.Of<Core.Interfaces.IInventoryService>());
        var secondService = new StockCountService(secondContext, Mock.Of<Core.Interfaces.IInventoryService>());

        await Task.WhenAll(
            firstService.ScanAsync(sessionId, new ScanStockCountRequestDto("L21-PG-SCAN", 1m)),
            secondService.ScanAsync(sessionId, new ScanStockCountRequestDto("L21-PG-SCAN", 2m)));

        await using var verify = database.CreateInventoryDbContext();
        var rows = await verify.StockCountItems.AsNoTracking()
            .Where(item => item.StockCountSessionId == sessionId && item.ProductId == productId)
            .ToListAsync();

        var row = Assert.Single(rows);
        Assert.Equal(3m, row.CountedQuantity);
    }
}
