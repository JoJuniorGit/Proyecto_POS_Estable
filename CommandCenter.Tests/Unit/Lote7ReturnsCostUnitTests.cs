using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 7: el costo histórico de una devolución de variante con stock compartido se divide por el
/// factor una sola vez y solo cuando el precio de la variante es independiente (costo por paquete).
/// </summary>
public sealed class Lote7ReturnsCostUnitTests
{
    [Fact]
    public async Task ApplyReturnStockMovementsAsync_SharedVariantWithoutIndependentPricing_UsesParentBaseCost()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        using var contextScope = context;
        using var connectionScope = connection;
        var (parent, variant) = await SeedSharedVariantAsync(context, hasIndependentPricing: false);
        var service = new InventoryService(context);

        await service.ApplyReturnStockMovementsAsync(new[]
        {
            new ReturnStockMovementItemRequest(
                OriginalOrderItemId: 1,
                ProductId: variant.Id,
                GoodConditionQty: 1m,
                DamagedMermaQty: 0m,
                CustodyReleasedQty: 0m,
                SaleId: 1,
                SalesReturnId: 1,
                ReturnNumber: "RET-L7-1",
                InvoiceNumber: null,
                HistoricalUnitCostUsd: null)
        });

        var movement = await context.StockMovements.SingleAsync();
        Assert.Equal(parent.Id, movement.ProductId);
        Assert.Equal(6m, movement.QuantityChange);
        // Costo base del padre (2), sin dividirlo otra vez por el factor 6.
        Assert.Equal(2m, movement.UnitCostUSD);
    }

    [Fact]
    public async Task ApplyReturnStockMovementsAsync_IndependentPricingHistoricalCost_DividesFactorOnce()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        using var contextScope = context;
        using var connectionScope = connection;
        var (parent, variant) = await SeedSharedVariantAsync(context, hasIndependentPricing: true);
        var service = new InventoryService(context);

        await service.ApplyReturnStockMovementsAsync(new[]
        {
            new ReturnStockMovementItemRequest(
                OriginalOrderItemId: 1,
                ProductId: variant.Id,
                GoodConditionQty: 1m,
                DamagedMermaQty: 0m,
                CustodyReleasedQty: 0m,
                SaleId: 1,
                SalesReturnId: 1,
                ReturnNumber: "RET-L7-2",
                InvoiceNumber: null,
                HistoricalUnitCostUsd: 12m)
        });

        var movement = await context.StockMovements.SingleAsync();
        Assert.Equal(parent.Id, movement.ProductId);
        // El costo histórico de la variante es por paquete: 12 / 6 = 2 unidades base.
        Assert.Equal(2m, movement.UnitCostUSD);
    }

    private static async Task<(Product Parent, Product Variant)> SeedSharedVariantAsync(
        Inventory.Module.Data.InventoryDbContext context,
        bool hasIndependentPricing)
    {
        var suffix = System.Guid.NewGuid().ToString("N")[..6];
        var parent = new Product
        {
            Name = "Parent L7 " + suffix,
            SKU = "L7-P-" + suffix,
            IsGroupHeader = true,
            IsStockShared = true,
            HasIndependentPricing = hasIndependentPricing,
            CostPriceUSD = 2m,
            StockQuantity = 10m
        };
        var variant = new Product
        {
            Name = "Variant L7 " + suffix,
            SKU = "L7-V-" + suffix,
            ParentProduct = parent,
            ConversionFactor = 6m,
            CostPriceUSD = 12m,
            StockQuantity = 0m
        };

        context.Products.AddRange(parent, variant);
        await context.SaveChangesAsync();
        return (parent, variant);
    }
}
