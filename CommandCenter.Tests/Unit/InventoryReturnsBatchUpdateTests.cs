using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CommandCenter.Tests.Unit;

public sealed class InventoryReturnsBatchUpdateTests
{
    private sealed class ProductUpdateCommandCounter : DbCommandInterceptor
    {
        public int ProductUpdateCount { get; private set; }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            CountIfProductUpdate(command.CommandText);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            CountIfProductUpdate(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public void Reset() => ProductUpdateCount = 0;

        private void CountIfProductUpdate(string? commandText)
        {
            if (string.IsNullOrWhiteSpace(commandText))
            {
                return;
            }

            if (commandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && commandText.Contains("\"Products\"", StringComparison.OrdinalIgnoreCase))
            {
                ProductUpdateCount++;
            }
        }
    }

    private static (InventoryDbContext Context, DbConnection Connection, ProductUpdateCommandCounter Counter) CreateTrackedSqliteContext()
    {
        var (_, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        var counter = new ProductUpdateCommandCounter();
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(counter)
            .Options;

        return (new InventoryDbContext(options), connection, counter);
    }

    private static Product NewProduct(string sku, decimal stock, decimal costUsd = 5m, bool isGroupHeader = false, bool isStockShared = false) => new()
    {
        SKU = sku,
        Name = $"Producto {sku}",
        StockQuantity = stock,
        CostPriceUSD = costUsd,
        Cost = costUsd,
        PriceUSD = costUsd * 1.5m,
        PriceRetailUSD = costUsd * 1.5m,
        IsGroupHeader = isGroupHeader,
        IsStockShared = isStockShared,
        IsActive = true
    };

    [Fact]
    public async Task ApplyReturnStockMovementsAsync_MultiLineSameProduct_OnSqlite_BatchesSingleUpdateAndSequentialKardex()
    {
        var (context, connection, counter) = CreateTrackedSqliteContext();
        await using var ctxScope = context;
        await using var connScope = connection;

        var product = NewProduct("RET-BATCH-SQLITE", stock: 10m, costUsd: 4m);
        context.Products.Add(product);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        counter.Reset();

        var service = new InventoryService(context);
        var requests = new[]
        {
            new ReturnStockMovementItemRequest(
                OriginalOrderItemId: 30,
                ProductId: product.Id,
                GoodConditionQty: 4m,
                DamagedMermaQty: 0m,
                CustodyReleasedQty: 0m,
                SaleId: 100,
                SalesReturnId: 200,
                ReturnNumber: "DEV-00001",
                InvoiceNumber: 77,
                HistoricalUnitCostUsd: 4m),
            new ReturnStockMovementItemRequest(
                OriginalOrderItemId: 10,
                ProductId: product.Id,
                GoodConditionQty: 3m,
                DamagedMermaQty: 0m,
                CustodyReleasedQty: 0m,
                SaleId: 100,
                SalesReturnId: 200,
                ReturnNumber: "DEV-00001",
                InvoiceNumber: 77,
                HistoricalUnitCostUsd: 4m),
            new ReturnStockMovementItemRequest(
                OriginalOrderItemId: 20,
                ProductId: product.Id,
                GoodConditionQty: 2m,
                DamagedMermaQty: 1m,
                CustodyReleasedQty: 0m,
                SaleId: 100,
                SalesReturnId: 200,
                ReturnNumber: "DEV-00001",
                InvoiceNumber: 77,
                HistoricalUnitCostUsd: 4m)
        };

        var results = await service.ApplyReturnStockMovementsAsync(requests, userId: "cashier-1");

        Assert.Equal(1, counter.ProductUpdateCount);
        Assert.Equal(new[] { 30, 10, 20 }, results.Select(r => r.OriginalOrderItemId).ToArray());

        var persisted = await context.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(19m, persisted.StockQuantity);

        var movements = await context.StockMovements
            .AsNoTracking()
            .Where(m => m.ProductId == product.Id)
            .OrderBy(m => m.Id)
            .ToListAsync();

        Assert.Equal(5, movements.Count);

        // Deterministic order: OriginalOrderItemId 10 (+3 -> 13), 20 (+2 -> 15, merma +1 -> 16, merma -1 -> 15), 30 (+4 -> 19)
        var expectedChain = new (decimal Delta, decimal PreviousStock, decimal NewStockLevel)[]
        {
            (3m, 10m, 13m),
            (2m, 13m, 15m),
            (1m, 15m, 16m),
            (-1m, 16m, 15m),
            (4m, 15m, 19m)
        };

        for (int i = 0; i < expectedChain.Length; i++)
        {
            decimal previousStock = movements[i].NewStockLevel - movements[i].QuantityChange;
            Assert.Equal(expectedChain[i].Delta, movements[i].QuantityChange);
            Assert.Equal(expectedChain[i].PreviousStock, previousStock);
            Assert.Equal(expectedChain[i].NewStockLevel, movements[i].NewStockLevel);
        }
    }

    [Fact]
    public async Task ApplyReturnStockMovementsAsync_MultiLineSameProductAndSharedVariant_OnInMemory_UpdatesTrackedStockAndKardex()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var parent = NewProduct("RET-BATCH-MEM-P", stock: 10m, costUsd: 2m, isGroupHeader: true, isStockShared: true);
        var variant = new Product
        {
            SKU = "RET-BATCH-MEM-V",
            Name = "Pack x6",
            ParentProduct = parent,
            ConversionFactor = 6m,
            CostPriceUSD = 12m,
            PriceUSD = 18m,
            PriceRetailUSD = 18m,
            StockQuantity = 0m,
            IsActive = true
        };
        context.Products.AddRange(parent, variant);
        await context.SaveChangesAsync();

        var service = new InventoryService(context);
        var requests = new[]
        {
            new ReturnStockMovementItemRequest(
                OriginalOrderItemId: 1,
                ProductId: parent.Id,
                GoodConditionQty: 2.5m,
                DamagedMermaQty: 0m,
                CustodyReleasedQty: 0m,
                SaleId: 101,
                SalesReturnId: 201,
                ReturnNumber: "DEV-00002",
                InvoiceNumber: 78,
                HistoricalUnitCostUsd: 2m),
            new ReturnStockMovementItemRequest(
                OriginalOrderItemId: 2,
                ProductId: variant.Id,
                GoodConditionQty: 1m,
                DamagedMermaQty: 0m,
                CustodyReleasedQty: 0m,
                SaleId: 101,
                SalesReturnId: 201,
                ReturnNumber: "DEV-00002",
                InvoiceNumber: 78,
                HistoricalUnitCostUsd: 2m)
        };

        var results = await service.ApplyReturnStockMovementsAsync(requests, userId: "cashier-2");

        Assert.Equal(2, results.Count);
        var persistedParent = await context.Products.SingleAsync(p => p.Id == parent.Id);
        Assert.Equal(18.5m, persistedParent.StockQuantity);

        var movements = await context.StockMovements
            .Where(m => m.ProductId == parent.Id)
            .OrderBy(m => m.Id)
            .ToListAsync();

        Assert.Equal(2, movements.Count);

        Assert.Equal(2.5m, movements[0].QuantityChange);
        Assert.Equal(10m, movements[0].NewStockLevel - movements[0].QuantityChange);
        Assert.Equal(12.5m, movements[0].NewStockLevel);

        Assert.Equal(6m, movements[1].QuantityChange);
        Assert.Equal(12.5m, movements[1].NewStockLevel - movements[1].QuantityChange);
        Assert.Equal(18.5m, movements[1].NewStockLevel);
    }

    [Fact]
    public async Task ApplyReturnStockMovementsAsync_MultipleDistinctProducts_OnSqlite_IssuesOneUpdatePerProduct()
    {
        var (context, connection, counter) = CreateTrackedSqliteContext();
        await using var ctxScope = context;
        await using var connScope = connection;

        var productA = NewProduct("RET-DIST-A", stock: 10m);
        var productB = NewProduct("RET-DIST-B", stock: 20m);
        context.Products.AddRange(productA, productB);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        counter.Reset();

        var service = new InventoryService(context);
        var requests = new[]
        {
            new ReturnStockMovementItemRequest(1, productA.Id, 2m, 0m, 0m, 102, 202, "DEV-00003", 79, 5m),
            new ReturnStockMovementItemRequest(2, productB.Id, 3m, 0m, 0m, 102, 202, "DEV-00003", 79, 5m),
            new ReturnStockMovementItemRequest(3, productA.Id, 5m, 0m, 0m, 102, 202, "DEV-00003", 79, 5m),
            new ReturnStockMovementItemRequest(4, productB.Id, 1m, 0m, 0m, 102, 202, "DEV-00003", 79, 5m)
        };

        await service.ApplyReturnStockMovementsAsync(requests);

        Assert.Equal(2, counter.ProductUpdateCount);

        var savedA = await context.Products.AsNoTracking().SingleAsync(p => p.Id == productA.Id);
        var savedB = await context.Products.AsNoTracking().SingleAsync(p => p.Id == productB.Id);
        Assert.Equal(17m, savedA.StockQuantity);
        Assert.Equal(24m, savedB.StockQuantity);

        var movementsA = await context.StockMovements.AsNoTracking().Where(m => m.ProductId == productA.Id).OrderBy(m => m.Id).ToListAsync();
        var movementsB = await context.StockMovements.AsNoTracking().Where(m => m.ProductId == productB.Id).OrderBy(m => m.Id).ToListAsync();
        Assert.Equal(new[] { 12m, 17m }, movementsA.Select(m => m.NewStockLevel).ToArray());
        Assert.Equal(new[] { 23m, 24m }, movementsB.Select(m => m.NewStockLevel).ToArray());
    }

    [Fact]
    public async Task ApplyReturnStockMovementsAsync_CustodyOnly_OnSqlite_RestoresSellableStockAndKardex()
    {
        var (context, connection, counter) = CreateTrackedSqliteContext();
        await using var ctxScope = context;
        await using var connScope = connection;

        var product = NewProduct("RET-CUSTODY-ONLY", stock: 10m);
        context.Products.Add(product);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        counter.Reset();

        var service = new InventoryService(context);
        await service.ApplyReturnStockMovementsAsync(new[]
        {
            new ReturnStockMovementItemRequest(1, product.Id, 0m, 0m, 2m, 103, 203, "DEV-00004", 80, 5m)
        });

        Assert.Equal(1, counter.ProductUpdateCount);
        var saved = await context.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(12m, saved.StockQuantity);

        var movement = await context.StockMovements.AsNoTracking().SingleAsync(m => m.ProductId == product.Id);
        Assert.Equal(2m, movement.QuantityChange);
        Assert.Equal(12m, movement.NewStockLevel);
    }
}
