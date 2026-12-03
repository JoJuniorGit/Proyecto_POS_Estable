using System;
using System.Linq;
using System.Threading.Tasks;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Handoff 02 (S4): la migración real debe backfillear la versión 1 de cada producto existente
/// (incluidos los eliminados lógicos), apuntar ActivePriceVersionId, generar SyncId de categorías
/// y convertir la tasa histórica en eventos con EffectiveAtUtc/Source. Carril PostgreSQL aislado.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class CatalogSyncMigrationTests
{
    private const string PreviousInventoryMigration = "20261203183000_AddSyncCore";

    [Fact]
    public async Task Migration_BackfillsPriceVersionOne_ForExistingProducts()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: false);

        await using (var inventory = database.CreateInventoryDbContext())
        {
            var migrator = inventory.GetService<IMigrator>();
            await migrator.MigrateAsync(PreviousInventoryMigration);
        }

        await SeedLegacyRowsAsync(database.ConnectionString);

        await using (var inventory = database.CreateInventoryDbContext())
        {
            var migrator = inventory.GetService<IMigrator>();
            await migrator.MigrateAsync();

            var products = await inventory.Products
                .AsNoTracking()
                .Include(product => product.ActivePriceVersion)
                .OrderBy(product => product.Id)
                .ToListAsync();

            Assert.Equal(2, products.Count);
            Assert.All(products, product =>
            {
                Assert.NotNull(product.ActivePriceVersionId);
                Assert.NotNull(product.ActivePriceVersion);
                Assert.Equal(1, product.PriceVersionCounter);
                Assert.Equal(1, product.ActivePriceVersion!.VersionNumber);
                Assert.Equal(product.PriceRetailUSD, product.ActivePriceVersion.PriceRetailUsd);
                Assert.Equal(product.PriceWholesaleUSD, product.ActivePriceVersion.PriceWholesaleUsd);
                Assert.Equal(Core.Entities.ProductPriceVersionSource.Legacy, product.ActivePriceVersion.Source);
            });

            var deleted = Assert.Single(products, product => product.IsDeleted);
            Assert.NotNull(deleted.ActivePriceVersionId);

            var category = await inventory.Categories.AsNoTracking().SingleAsync();
            Assert.NotEqual(Guid.Empty, category.SyncId);

            var rate = await inventory.ExchangeRateHistory.AsNoTracking().SingleAsync();
            Assert.NotEqual(Guid.Empty, rate.SyncId);
            Assert.Equal("Legacy", rate.Source);
            Assert.NotEqual(default, rate.EffectiveAtUtc);
            Assert.NotEqual(default, rate.CreatedAtUtc);
        }

        await AssertIndexAsync(database.ConnectionString, "IX_ProductPriceVersions_SyncId");
        await AssertIndexAsync(database.ConnectionString, "IX_ProductPriceVersions_Product_VersionNumber");
        await AssertIndexAsync(database.ConnectionString, "IX_Products_ActivePriceVersionId");
        await AssertIndexAsync(database.ConnectionString, "IX_ExchangeRateHistory_SyncId");
        await AssertIndexAsync(database.ConnectionString, "IX_Categories_SyncId");
    }

    private static async Task SeedLegacyRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await using (var product = new NpgsqlCommand(
            "INSERT INTO \"Products\" (" +
            "\"Name\",\"SKU\",\"Description\",\"PriceUSD\",\"PriceRetailUSD\",\"PriceWholesaleUSD\",\"CostPriceUSD\"," +
            "\"ProfitMarginRetail\",\"ProfitMarginWholesale\",\"MinWholesaleQuantity\",\"HasWholesale\",\"IsFractional\"," +
            "\"UnitOfMeasure\",\"PriceBsS\",\"LastConversionRate\",\"Cost\",\"StockQuantity\",\"ProfitPercentage\"," +
            "\"LowStockThreshold\",\"IsActive\",\"IsDeleted\",\"IsCashAdvance\",\"ReservedQuantity\",\"IsGroupHeader\"," +
            "\"IsStockShared\",\"HasIndependentPricing\",\"ConversionFactor\",\"SyncId\",\"CreatedAt\") VALUES " +
            "('Legacy Activo','LEG-1','',10,12,9,5,100,80,6,false,false,'Und',600,50,5,10,100,0,true,false,false,0,false,false,false,1,gen_random_uuid(),NOW())," +
            "('Legacy Borrado','LEG-2','',7,8,7,4,100,80,6,false,false,'Und',400,50,4,0,100,0,false,true,false,0,false,false,false,1,gen_random_uuid(),NOW());",
            connection))
        {
            await product.ExecuteNonQueryAsync();
        }

        await using (var category = new NpgsqlCommand(
            "INSERT INTO \"Categories\" (\"Name\",\"NormalizedName\",\"CreatedAt\") VALUES ('Legacy Cat','LEGACY CAT',NOW());",
            connection))
        {
            await category.ExecuteNonQueryAsync();
        }

        await using var rate = new NpgsqlCommand(
            "INSERT INTO \"ExchangeRateHistory\" (\"Date\",\"Rate\",\"UpdatedAt\") VALUES (CURRENT_DATE, 50, NOW());",
            connection);
        await rate.ExecuteNonQueryAsync();
    }

    private static async Task AssertIndexAsync(string connectionString, string indexName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND indexname = @index",
            connection);
        command.Parameters.AddWithValue("index", indexName);
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
    }
}
