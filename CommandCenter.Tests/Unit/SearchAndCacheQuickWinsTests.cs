using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class SearchAndCacheQuickWinsTests
{
    private static InventoryDbContext CreateDb(string name)
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(name)
            .Options;
        return new InventoryDbContext(options);
    }

    private static MemoryCache CreateCache() => new(new MemoryCacheOptions { SizeLimit = 100 });

    [Fact]
    public async Task SystemSettingsService_GetSettingsAsync_ReadsFromCacheWhenWarmAndInvalidatesOnWrite()
    {
        var dbName = $"settings_cache_{Guid.NewGuid():N}";
        using var db = CreateDb(dbName);
        using var cache = CreateCache();
        db.SystemSettings.AddRange(
            new SystemSetting { Key = "k1", Value = "v1" },
            new SystemSetting { Key = "k2", Value = "v2" });
        await db.SaveChangesAsync();

        var service = new SystemSettingsService(db, cache);
        var keys = new[] { "k1", "k2", "k_missing" };

        // First call warms all keys (including negative sentinel for k_missing).
        var first = await service.GetSettingsAsync(keys);
        Assert.Equal("v1", first["k1"]);
        Assert.Equal("v2", first["k2"]);
        Assert.Null(first["k_missing"]);

        // Mutate DB directly bypassing service; warm cache must still serve previous snapshot.
        var row = await db.SystemSettings.SingleAsync(s => s.Key == "k1");
        row.Value = "v1_db_only";
        await db.SaveChangesAsync();

        var fromCache = await service.GetSettingsAsync(keys);
        Assert.Equal("v1", fromCache["k1"]);
        Assert.Null(fromCache["k_missing"]);

        // Writing through SetSettingsAsync invalidates cache immediately.
        await service.SetSettingsAsync(new Dictionary<string, string> { ["k1"] = "v1_updated" });
        var afterWrite = await service.GetSettingsAsync(keys);
        Assert.Equal("v1_updated", afterWrite["k1"]);
    }

    [Fact]
    public async Task CategoryService_CachesTreeAndInvalidatesOnMutations()
    {
        var dbName = $"cat_cache_{Guid.NewGuid():N}";
        using var db = CreateDb(dbName);
        using var cache = CreateCache();
        var service = new CategoryService(db, cache);

        var created = await service.CreateCategoryAsync(new CreateCategoryRequestDto { Name = "Bebidas", ParentCategoryId = null });
        var list1 = await service.GetCategoriesAsync();
        Assert.Single(list1);
        Assert.True(cache.TryGetValue(CacheKeys.AllCategories, out IReadOnlyList<CategoryDto>? _));

        // Seed CategoryNodes cache as well to verify mutations invalidate both keys.
        cache.Set(CacheKeys.CategoryNodes, new List<(int, int?)> { (created.Id, null) }, new MemoryCacheEntryOptions { Size = 1 });

        await service.UpdateCategoryAsync(created.Id, new UpdateCategoryRequestDto { Name = "Bebidas Frías", ParentCategoryId = null });
        Assert.False(cache.TryGetValue(CacheKeys.AllCategories, out object? _));
        Assert.False(cache.TryGetValue(CacheKeys.CategoryNodes, out object? _));

        var list2 = await service.GetCategoriesAsync();
        Assert.Equal("Bebidas Frías", Assert.Single(list2).Name);

        await service.DeleteCategoryAsync(created.Id);
        Assert.False(cache.TryGetValue(CacheKeys.AllCategories, out object? _));
        Assert.Empty(await service.GetCategoriesAsync());
    }

    [Fact]
    public async Task InventoryService_CatalogQueries_BatchGroupHeaderMetricsAndShortCircuitPage1Count()
    {
        var dbName = $"catalog_batch_{Guid.NewGuid():N}";
        using var db = CreateDb(dbName);
        using var cache = CreateCache();

        var category = new Category { Id = 10, Name = "Alimentos", NormalizedName = "ALIMENTOS" };
        db.Categories.Add(category);

        var standalone = new Product
        {
            Id = 1,
            SKU = "HARINA-1",
            Name = "Harina de Maiz",
            PriceRetailUSD = 2m,
            PriceUSD = 2m,
            StockQuantity = 15m,
            IsActive = true
        };
        var independentGroup = new Product
        {
            Id = 2,
            SKU = "GRP-IND",
            Name = "Refresco Multi",
            IsGroupHeader = true,
            IsStockShared = false,
            StockQuantity = 999m,
            IsActive = true
        };
        var sharedGroup = new Product
        {
            Id = 3,
            SKU = "GRP-SHR",
            Name = "Harina Compartida",
            IsGroupHeader = true,
            IsStockShared = true,
            StockQuantity = 40m,
            IsActive = true
        };
        var v1 = new Product { Id = 21, SKU = "REF-1", Name = "Refresco 1L", ParentProductId = 2, StockQuantity = 7m, IsActive = true };
        var v2 = new Product { Id = 22, SKU = "REF-2", Name = "Refresco 2L", ParentProductId = 2, StockQuantity = 5m, IsActive = true };
        var vDeleted = new Product { Id = 23, SKU = "REF-DEL", Name = "Refresco Borrado", ParentProductId = 2, StockQuantity = 100m, IsDeleted = true };
        var s1 = new Product { Id = 31, SKU = "HC-1", Name = "Harina 1kg", ParentProductId = 3, StockQuantity = 0m, IsActive = true };

        db.Products.AddRange(standalone, independentGroup, sharedGroup, v1, v2, vDeleted, s1);
        db.ProductCategories.Add(new ProductCategory { ProductId = 1, CategoryId = 10 });
        await db.SaveChangesAsync();

        var service = new InventoryService(db, cache: cache);

        // Multi-word search skips exact-SKU query and finds standalone product; category subtree populates cache.
        var multiWord = await service.GetSuggestionsAsync("harina de", activeOnly: true, CancellationToken.None, categoryId: 10);
        Assert.Equal(1, Assert.Single(multiWord).Id);
        Assert.True(cache.TryGetValue(CacheKeys.CategoryNodes, out object? _));

        // Exact SKU still resolves directly.
        var exact = await service.GetSuggestionsAsync("GRP-IND", activeOnly: true, CancellationToken.None);
        var indDto = Assert.Single(exact);
        Assert.Equal(2, indDto.VariantCount);
        Assert.Equal(12m, indDto.ConsolidatedStock);

        // Paged page 1 (< pageSize) short-circuits CountAsync and populates both group header types accurately.
        var paged = await service.GetProductsPagedAsync("harina", page: 1, pageSize: 25, statusFilter: "active");
        Assert.Equal(3, paged.TotalCount);
        Assert.False(paged.HasMore);

        var sharedDto = paged.Items.Single(i => i.Id == 3);
        Assert.Equal(1, sharedDto.VariantCount);
        Assert.Equal(40m, sharedDto.ConsolidatedStock);

        var standaloneDto = paged.Items.Single(i => i.Id == 1);
        Assert.Equal(0, standaloneDto.VariantCount);
        Assert.Equal(15m, standaloneDto.ConsolidatedStock);

        // Paged page 1 when items.Count == pageSize still computes full TotalCount & HasMore.
        var pagedSmall = await service.GetProductsPagedAsync("harina", page: 1, pageSize: 1, statusFilter: "active");
        Assert.Equal(3, pagedSmall.TotalCount);
        Assert.True(pagedSmall.HasMore);
    }

    [Fact]
    public void Migrations_DeclareCustomersTrgmAndKardexCompositeIndexes()
    {
        var salesMigration = new Sales.Module.Migrations.AddCustomersTrgmAndSalesCashierIndexes();
        var salesSql = string.Join("\n", salesMigration.UpOperations
            .OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>()
            .Select(op => op.Sql));

        Assert.Contains("IX_Customers_Name_trgm", salesSql, StringComparison.Ordinal);
        Assert.Contains("IX_Customers_CedulaOrRif_trgm", salesSql, StringComparison.Ordinal);
        Assert.Contains("IX_Customers_Phone_trgm", salesSql, StringComparison.Ordinal);
        Assert.Contains(
            salesMigration.UpOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.CreateIndexOperation>(),
            op => op.Name == "IX_Sales_Status_CashierId_Date");

        var invMigration = new Inventory.Module.Migrations.AddKardexCompositeIndexes();
        var invIndexes = invMigration.UpOperations
            .OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.CreateIndexOperation>()
            .Select(op => op.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("IX_StockMovements_ProductId_MovementDate", invIndexes);
        Assert.Contains("IX_StockMovements_Archive_ProductId_MovementDate", invIndexes);
    }

    [Fact]
    public async Task UpdateStockBatchAsync_EvictsOnlyAffectedSkus_PreservingBcvRateCategoriesAndUnrelatedSkus()
    {
        var dbName = $"stock_cache_{Guid.NewGuid():N}";
        using var db = CreateDb(dbName);
        using var cache = CreateCache();

        var affected = new Product
        {
            Id = 101,
            SKU = "SKU-AFFECTED-1",
            Name = "Arroz 1kg",
            PriceRetailUSD = 2m,
            PriceUSD = 2m,
            CostPriceUSD = 1m,
            StockQuantity = 50m,
            IsActive = true
        };
        var unrelated = new Product
        {
            Id = 102,
            SKU = "SKU-UNRELATED-2",
            Name = "Aceite 1L",
            PriceRetailUSD = 4m,
            PriceUSD = 4m,
            CostPriceUSD = 2m,
            StockQuantity = 30m,
            IsActive = true
        };
        db.Products.AddRange(affected, unrelated);
        await db.SaveChangesAsync();

        var opts = new MemoryCacheEntryOptions { Size = 1 };
        cache.Set("product_sku_SKU-AFFECTED-1", new ProductDto { Id = 101, SKU = "SKU-AFFECTED-1" }, opts);
        cache.Set("product_quick_SKU-AFFECTED-1", new ProductQuickInfoDto { Id = 101, SKU = "SKU-AFFECTED-1" }, opts);
        cache.Set("product_sku_SKU-UNRELATED-2", new ProductDto { Id = 102, SKU = "SKU-UNRELATED-2" }, opts);
        cache.Set("product_quick_SKU-UNRELATED-2", new ProductQuickInfoDto { Id = 102, SKU = "SKU-UNRELATED-2" }, opts);
        cache.Set("bcv_rate_today", 720m, opts);
        cache.Set(CacheKeys.AllCategories, new List<CategoryDto> { new(1, "Víveres", null, 0, "Víveres") }, opts);
        cache.Set(CacheKeys.CategoryNodes, new List<(int, int?)> { (1, null) }, opts);

        var service = new InventoryService(db, cache: cache);
        await service.UpdateStockBatchAsync(new[] { new StockDeductionRequest(101, -3m, "Venta #999", SaleId: 999) });

        Assert.False(cache.TryGetValue("product_sku_SKU-AFFECTED-1", out _));
        Assert.False(cache.TryGetValue("product_quick_SKU-AFFECTED-1", out _));

        Assert.True(cache.TryGetValue("product_sku_SKU-UNRELATED-2", out ProductDto? _));
        Assert.True(cache.TryGetValue("product_quick_SKU-UNRELATED-2", out ProductQuickInfoDto? _));
        Assert.True(cache.TryGetValue("bcv_rate_today", out decimal cachedRate));
        Assert.Equal(720m, cachedRate);
        Assert.True(cache.TryGetValue(CacheKeys.AllCategories, out IReadOnlyList<CategoryDto>? _));
        Assert.True(cache.TryGetValue(CacheKeys.CategoryNodes, out List<(int, int?)>? _));
    }
}
