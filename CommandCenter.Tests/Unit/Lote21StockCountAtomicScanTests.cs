using System;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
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
/// Lote 21 (S7): relational scans are atomic UPDATEs. The in-memory provider keeps the historical
/// read-modify-write clamp; SQLite exercises the relational branch.
/// </summary>
public class Lote21StockCountAtomicScanTests
{
    [Fact]
    public async Task ScanAsync_Relational_AccumulatesDeltasInOneRow()
    {
        var (service, context, connection) = CreateService();
        using (connection)
        using (context)
        {
            var product = await AddProductAsync(context, "L21-SCAN-1");
            var session = await service.CreateAsync(new CreateStockCountRequestDto("Conteo atómico"));

            var first = await service.ScanAsync(session.Id, new ScanStockCountRequestDto(product.SKU));
            var second = await service.ScanAsync(session.Id, new ScanStockCountRequestDto(product.SKU, 2m));

            Assert.Equal(1m, first.CountedQuantity);
            Assert.Equal(3m, second.CountedQuantity);

            var stored = await context.StockCountItems.AsNoTracking()
                .SingleAsync(item => item.StockCountSessionId == session.Id && item.ProductId == product.Id);
            Assert.Equal(3m, stored.CountedQuantity);
        }
    }

    [Fact]
    public async Task ScanAsync_Relational_DecrementBelowZeroThrowsAndKeepsTheCount()
    {
        var (service, context, connection) = CreateService();
        using (connection)
        using (context)
        {
            var product = await AddProductAsync(context, "L21-SCAN-2");
            var session = await service.CreateAsync(new CreateStockCountRequestDto("Conteo piso"));
            await service.ScanAsync(session.Id, new ScanStockCountRequestDto(product.SKU));

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.ScanAsync(session.Id, new ScanStockCountRequestDto(product.SKU, -2m)));

            Assert.Contains("no puede quedar negativo", exception.Message);

            var stored = await context.StockCountItems.AsNoTracking()
                .SingleAsync(item => item.StockCountSessionId == session.Id && item.ProductId == product.Id);
            Assert.Equal(1m, stored.CountedQuantity);
        }
    }

    [Fact]
    public async Task ScanAsync_Relational_MissingRowWithNegativeDeltaNeverGoesBelowZero()
    {
        var (service, context, connection) = CreateService();
        using (connection)
        using (context)
        {
            var product = await AddProductAsync(context, "L21-SCAN-3");
            var session = await service.CreateAsync(new CreateStockCountRequestDto("Conteo nuevo"));

            var scanned = await service.ScanAsync(session.Id, new ScanStockCountRequestDto(product.SKU, -1m));

            Assert.Equal(0m, scanned.CountedQuantity);
            var stored = await context.StockCountItems.AsNoTracking()
                .SingleAsync(item => item.StockCountSessionId == session.Id && item.ProductId == product.Id);
            Assert.Equal(0m, stored.CountedQuantity);
        }
    }

    private static (StockCountService Service, InventoryDbContext Context, Microsoft.Data.Sqlite.SqliteConnection Connection) CreateService()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        var service = new StockCountService(context, Mock.Of<IInventoryService>());
        return (service, context, connection);
    }

    private static async Task<Product> AddProductAsync(InventoryDbContext context, string sku)
    {
        var product = new Product
        {
            SKU = sku,
            Name = $"Producto {sku}",
            IsActive = true,
            StockQuantity = 100m,
            PriceUSD = 1m,
            CostPriceUSD = 0.5m
        };
        context.Products.Add(product);
        await context.SaveChangesAsync();
        return product;
    }
}
