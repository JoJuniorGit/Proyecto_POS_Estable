using CommandCenter.Tests.Builders;
using Core.Entities;
using Inventory.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Paso 15 (S1-S3): el snapshot de catalogo debe excluir productos no vendibles (borrados,
/// cabeceras de grupo y avances) y resolver la primera categoria sin cargar entidades completas.
/// </summary>
public class InventoryRotationCatalogQueryTests
{
    [Fact]
    public async Task Snapshot_ExcludesNonSaleableProductsAndResolvesFirstCategory()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        using var _ = context;
        using var __ = connection;

        var categoryA = new Category { Id = 1, Name = "Abarrotes", NormalizedName = "ABARROTES" };
        var categoryB = new Category { Id = 2, Name = "Lacteos", NormalizedName = "LACTEOS" };
        context.Categories.AddRange(categoryA, categoryB);
        context.Products.AddRange(
            new Product
            {
                Id = 1,
                Name = "Arroz",
                SKU = "ARROZ-1",
                IsActive = true,
                StockQuantity = 10m,
                CostPriceUSD = 2m,
                CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            },
            new Product
            {
                Id = 2,
                Name = "Grupo",
                SKU = "GRP-2",
                IsActive = true,
                IsGroupHeader = true
            },
            new Product
            {
                Id = 3,
                Name = "Avance",
                SKU = "ADV-3",
                IsActive = true,
                IsCashAdvance = true
            },
            new Product
            {
                Id = 4,
                Name = "Borrado",
                SKU = "DEL-4",
                IsActive = true,
                IsDeleted = true
            });
        context.ProductCategories.AddRange(
            new ProductCategory { Id = 1, ProductId = 1, CategoryId = 2 },
            new ProductCategory { Id = 2, ProductId = 1, CategoryId = 1 });
        await context.SaveChangesAsync();

        var service = new InventoryService(context);
        var snapshot = await service.GetInventoryRotationProductsAsync(null, null);

        var product = Assert.Single(snapshot);
        Assert.Equal(1, product.ProductId);
        Assert.Equal(1, product.CategoryId);
        Assert.Equal("Abarrotes", product.CategoryName);
        Assert.Equal(10m, product.StockQuantity);
        Assert.Equal(2m, product.CostPriceUsd);
    }

    [Fact]
    public async Task Snapshot_FiltersExplicitIdsAndSearch()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        using var _ = context;
        using var __ = connection;

        context.Products.AddRange(
            new Product { Id = 1, Name = "Arroz", SKU = "ARROZ-1", IsActive = true },
            new Product { Id = 2, Name = "Queso", SKU = "QUESO-2", IsActive = true });
        await context.SaveChangesAsync();

        var service = new InventoryService(context);

        var byIds = await service.GetInventoryRotationProductsAsync(new[] { 2 }, null);
        Assert.Equal(2, Assert.Single(byIds).ProductId);

        var bySearch = await service.GetInventoryRotationProductsAsync(null, "ques");
        Assert.Equal(2, Assert.Single(bySearch).ProductId);

        var empty = await service.GetInventoryRotationProductsAsync(Array.Empty<int>(), null);
        Assert.Empty(empty);
    }

    [Fact]
    public async Task Snapshot_CategoryAndSearchLinkedOnlyToSharedVariant_ResolveSharedParent()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        using var _ = context;
        using var __ = connection;

        context.Categories.Add(new Category { Id = 1, Name = "Bebidas", NormalizedName = "BEBIDAS" });
        context.Products.AddRange(
            new Product
            {
                Id = 10,
                Name = "Caja Compartida",
                SKU = "SH-PAR-10",
                IsGroupHeader = true,
                IsStockShared = true,
                StockQuantity = 24m,
                CostPriceUSD = 1.5m,
                IsActive = true
            },
            new Product
            {
                Id = 11,
                Name = "Botella Compartida",
                SKU = "SH-VAR-11",
                ParentProductId = 10,
                ConversionFactor = 6m,
                StockQuantity = 0m,
                IsActive = true
            },
            new Product
            {
                Id = 12,
                Name = "Producto Suelto",
                SKU = "SOLO-12",
                StockQuantity = 3m,
                CostPriceUSD = 1m,
                IsActive = true
            });
        context.ProductCategories.Add(new ProductCategory { Id = 1, ProductId = 11, CategoryId = 1 });
        await context.SaveChangesAsync();

        var service = new InventoryService(context);

        // La categoria esta vinculada solo a la variante: el reporte debe devolver al padre compartido.
        var byCategory = await service.GetInventoryRotationProductsAsync(new[] { 11 }, null);
        var categoryRow = Assert.Single(byCategory);
        Assert.Equal(10, categoryRow.ProductId);
        Assert.Equal(24m, categoryRow.StockQuantity);

        // Buscar por SKU o nombre de la variante tambien debe resolver la familia compartida.
        var bySku = await service.GetInventoryRotationProductsAsync(null, "sh-var-11");
        Assert.Contains(bySku, product => product.ProductId == 10);
        Assert.DoesNotContain(bySku, product => product.ProductId == 11);

        var byName = await service.GetInventoryRotationProductsAsync(null, "botella");
        Assert.Contains(byName, product => product.ProductId == 10);
        Assert.DoesNotContain(byName, product => product.ProductId == 11);
    }
}
