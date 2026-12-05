using System;
using System.Linq;
using System.Threading.Tasks;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Lote 9 contra PostgreSQL 18 real: agregación SQL en StockKardexService.GetSummaryAsync sobre
/// movimientos activos + archivados y NewStockLevel secuencial en lotes con variantes compartidas.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class Lote9KardexAndScalePostgresTests
{
    [Fact]
    public async Task StockKardex_GetSummaryAsync_AggregatesActiveAndArchivedInSqlOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);

        await using (var seed = database.CreateInventoryDbContext())
        {
            var prod = new Product { SKU = "PG9-KDX-1", Name = "PG Kardex", IsActive = true };
            seed.Products.Add(prod);
            await seed.SaveChangesAsync();

            var now = DateTime.UtcNow;
            seed.StockMovements.AddRange(
                new StockMovement { ProductId = prod.Id, QuantityChange = 10m, NewStockLevel = 10m, UnitCostUSD = 1.235m, Reason = "Carga inicial", MovementDate = now },
                new StockMovement { ProductId = prod.Id, QuantityChange = -3m, NewStockLevel = 7m, UnitCostUSD = 2.005m, Reason = "Sale #1", SaleId = 1, MovementDate = now },
                new StockMovement { ProductId = prod.Id, QuantityChange = 4m, NewStockLevel = 11m, UnitCostUSD = null, Reason = "Sin costo", MovementDate = now });
            seed.StockMovements_Archive.Add(
                new StockMovementArchive { OriginalMovementId = 50, ProductId = prod.Id, QuantityChange = 5m, NewStockLevel = 5m, UnitCostUSD = 2m, Reason = "Archivo", MovementDate = now.AddDays(-20) });
            await seed.SaveChangesAsync();
        }

        await using var verify = database.CreateInventoryDbContext();
        var service = new StockKardexService(verify, Mock.Of<ISystemSettingsService>());
        var summary = await service.GetSummaryAsync(new Core.DTOs.StockKardexFilterDto());

        Assert.Equal(4, summary.TotalMovements);
        Assert.Equal(16m, summary.NetVolume);
        Assert.Equal(1, summary.UnvaluedMovements);
        Assert.Equal(22.35m, summary.EntriesValueUsd);
        Assert.Equal(6.02m, summary.LossesValueUsd);
        Assert.Equal(16.33m, summary.NetValueUsd);
    }

    [Fact]
    public async Task UpdateStockBatchAsync_MultipleVariantsSameParent_WritesSequentialNewStockLevelOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        int parentId;
        int packId;
        int boxId;

        await using (var seed = database.CreateInventoryDbContext())
        {
            var parent = new Product
            {
                SKU = "PG9-PAR",
                Name = "PG Padre",
                IsGroupHeader = true,
                IsStockShared = true,
                StockQuantity = 100m,
                CostPriceUSD = 2m,
                PriceRetailUSD = 3m,
                PriceUSD = 3m,
                IsActive = true
            };
            var pack = new Product { SKU = "PG9-P6", Name = "A-Pack 6", ParentProduct = parent, ConversionFactor = 6m, PriceRetailUSD = 18m, PriceUSD = 18m, IsActive = true };
            var box = new Product { SKU = "PG9-B12", Name = "B-Caja 12", ParentProduct = parent, ConversionFactor = 12m, PriceRetailUSD = 36m, PriceUSD = 36m, IsActive = true };
            seed.Products.AddRange(parent, pack, box);
            await seed.SaveChangesAsync();
            parentId = parent.Id;
            packId = pack.Id;
            boxId = box.Id;
        }

        await using (var run = database.CreateInventoryDbContext())
        {
            var userMock = new Mock<ICurrentUserService>();
            userMock.Setup(u => u.CanMutateCatalog).Returns(true);
            userMock.Setup(u => u.UserId).Returns("pg9-user");
            await new InventoryService(run, userMock.Object).UpdateStockBatchAsync(new[]
            {
                new StockDeductionRequest(packId, -1m, "Sale #901", SaleId: 901),
                new StockDeductionRequest(boxId, -1m, "Sale #901", SaleId: 901)
            });
        }

        await using var verify = database.CreateInventoryDbContext();
        var movements = await verify.StockMovements.AsNoTracking()
            .Where(m => m.ProductId == parentId)
            .OrderBy(m => m.Id)
            .ToListAsync();

        Assert.Equal(2, movements.Count);
        Assert.Equal(94m, movements[0].NewStockLevel);
        Assert.Equal(82m, movements[1].NewStockLevel);
    }
}
