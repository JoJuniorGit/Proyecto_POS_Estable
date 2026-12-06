using System;
using System.Linq;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Moq;
using Npgsql;
using Xunit;

namespace CommandCenter.Tests.Integration;

[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public class ProductSkuNormalizationPostgresTests
{
    private const string PreviousInventoryMigration = "20261202031451_AddStockMovementSalesReturnIdPhase2";

    private static InventoryService CreateService(InventoryDbContext context)
    {
        var user = new Mock<ICurrentUserService>();
        user.SetupGet(service => service.CanMutateCatalog).Returns(true);
        return new InventoryService(context, user.Object);
    }

    private static CreateProductDto NewProduct(string sku, string name = "Producto")
        => new()
        {
            SKU = sku,
            Name = name,
            CostPriceUSD = 1m,
            ProfitMarginRetail = 20m,
            PriceRetailUSD = 1.20m,
            PriceUSD = 1.20m
        };

    private static ProductImportDto ImportProduct(string sku, string name = "Producto importado")
        => new()
        {
            SKU = sku,
            Name = name,
            CostPriceUSD = 1m,
            ProfitMarginRetail = 20m,
            PriceRetailUSD = 1.20m
        };

    [Fact]
    public async Task CreateAndQuickCheck_NormalizeSkuCaseInsensitive()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);
        await using var context = database.CreateInventoryDbContext();
        var service = CreateService(context);

        var created = await service.CreateProductFromDtoAsync(NewProduct("coca-2l", "Coca dos litros"));

        Assert.Equal("COCA-2L", created.SKU);

        var byLower = await service.GetProductQuickInfoAsync("coca-2l", useCache: false);
        var byUpper = await service.GetProductQuickInfoAsync("COCA-2L", useCache: false);

        Assert.NotNull(byLower);
        Assert.NotNull(byUpper);
        Assert.Equal(created.Id, byLower!.Id);
        Assert.Equal(created.Id, byUpper!.Id);
    }

    [Fact]
    public async Task Create_RejectsCaseOnlyDuplicate()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);
        await using var context = database.CreateInventoryDbContext();
        var service = CreateService(context);

        await service.CreateProductFromDtoAsync(NewProduct("ABC-1", "Primero"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateProductFromDtoAsync(NewProduct("abc-1", "Duplicado")));

        Assert.Contains("already exists", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await context.Products.CountAsync());
    }

    [Fact]
    public async Task BulkImport_RejectsCaseOnlyDuplicatesInsideTheSameBatch()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);
        await using var context = database.CreateInventoryDbContext();
        var service = CreateService(context);

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => service.BulkImportProductsAsync(
                new[] { ImportProduct("dup-1", "Uno"), ImportProduct("DUP-1", "Dos") },
                overwriteMerge: true));

        Assert.Contains("duplicados", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await context.Products.CountAsync());
    }

    [Fact]
    public async Task BulkImport_NormalizesAndUpdatesTheExistingRow()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);
        await using var context = database.CreateInventoryDbContext();
        var service = CreateService(context);

        await service.BulkImportProductsAsync(new[] { ImportProduct("coca-2l", "Primera") }, overwriteMerge: true);
        await service.BulkImportProductsAsync(new[] { ImportProduct("COCA-2L", "Segunda") }, overwriteMerge: true);

        var product = await context.Products.AsNoTracking().SingleAsync();
        Assert.Equal("COCA-2L", product.SKU);
        Assert.Equal("Segunda", product.Name);
    }

    [Fact]
    public async Task Migration_NormalizesAndSuffixesPreviousCaseCollisions()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: false);

        await using (var context = database.CreateInventoryDbContext())
        {
            var migrator = context.GetService<IMigrator>();
            await migrator.MigrateAsync(PreviousInventoryMigration);

            context.Products.AddRange(
                new Product { SKU = "abc-1", Name = "Primero" },
                new Product { SKU = "ABC-1", Name = "Segundo" });
            await context.SaveChangesAsync();

            await migrator.MigrateAsync();
        }

        await using (var verify = database.CreateInventoryDbContext())
        {
            var products = await verify.Products
                .AsNoTracking()
                .OrderBy(product => product.Id)
                .ToListAsync();

            Assert.Equal(2, products.Count);
            Assert.Equal("ABC-1", products[0].SKU);
            Assert.StartsWith("ABC-1-DUP-", products[1].SKU, StringComparison.Ordinal);
            Assert.NotEqual(products[0].SKU, products[1].SKU);

            verify.Products.Add(new Product { SKU = "abc-1", Name = "Nuevo duplicado" });
            await Assert.ThrowsAsync<DbUpdateException>(() => verify.SaveChangesAsync());
        }

        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var indexCommand = new NpgsqlCommand(
            "SELECT indexdef FROM pg_indexes WHERE indexname = 'IX_Products_SKU_Normalized'",
            connection);
        var indexDefinition = (string?)await indexCommand.ExecuteScalarAsync();
        Assert.NotNull(indexDefinition);
        Assert.Contains("upper", indexDefinition!, StringComparison.OrdinalIgnoreCase);
    }
}
