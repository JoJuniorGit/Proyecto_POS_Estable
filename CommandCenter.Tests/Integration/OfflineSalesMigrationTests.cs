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
/// Handoff 03: la migración real debe backfillear StockMovements.SyncId con UUIDs únicos antes
/// de crear el índice único, y dejar SaleSyncId nullable. Carril PostgreSQL aislado.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class OfflineSalesMigrationTests
{
    private const string PreviousInventoryMigration = "20261203183000_AddSyncCore";

    [Fact]
    public async Task Migration_BackfillsStockMovementSyncIds_ForExistingRows_AndEnforcesUniqueness()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: false);

        await using (var inventory = database.CreateInventoryDbContext())
        {
            var migrator = inventory.GetService<IMigrator>();
            await migrator.MigrateAsync(PreviousInventoryMigration);
        }

        await SeedLegacyStockAsync(database.ConnectionString);

        await using (var inventory = database.CreateInventoryDbContext())
        {
            var migrator = inventory.GetService<IMigrator>();
            await migrator.MigrateAsync();

            var movements = await inventory.StockMovements
                .AsNoTracking()
                .OrderBy(movement => movement.Id)
                .ToListAsync();

            Assert.Equal(2, movements.Count);
            Assert.All(movements, movement => Assert.NotEqual(Guid.Empty, movement.SyncId));
            Assert.Equal(2, movements.Select(movement => movement.SyncId).Distinct().Count());
            Assert.All(movements, movement => Assert.Null(movement.SaleSyncId));
        }

        await AssertUniqueIndexAsync(database.ConnectionString, "IX_StockMovements_SyncId");
        await AssertIndexAsync(database.ConnectionString, "IX_StockMovements_SaleSyncId");
    }

    private static async Task SeedLegacyStockAsync(string connectionString)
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
            "('Legacy Stock','LEG-STOCK','',10,10,9,5,100,80,6,false,false,'Und',500,50,5,7,100,0,true,false,false,0,false,false,false,1,gen_random_uuid(),NOW());",
            connection))
        {
            await product.ExecuteNonQueryAsync();
        }

        await using (var movement = new NpgsqlCommand(
            "INSERT INTO \"StockMovements\" (\"ProductId\",\"QuantityChange\",\"NewStockLevel\",\"Reason\",\"MovementDate\",\"CreatedAt\") " +
            "SELECT \"Id\", 5, 7, 'Carga legada', NOW(), NOW() FROM \"Products\" WHERE \"SKU\" = 'LEG-STOCK'; " +
            "INSERT INTO \"StockMovements\" (\"ProductId\",\"QuantityChange\",\"NewStockLevel\",\"Reason\",\"MovementDate\",\"CreatedAt\") " +
            "SELECT \"Id\", -3, 4, 'Venta legada', NOW(), NOW() FROM \"Products\" WHERE \"SKU\" = 'LEG-STOCK';",
            connection))
        {
            await movement.ExecuteNonQueryAsync();
        }
    }

    private static async Task AssertUniqueIndexAsync(string connectionString, string indexName)
        => await AssertIndexAsync(connectionString, indexName, expectUnique: true);

    private static async Task AssertIndexAsync(string connectionString, string indexName, bool expectUnique = false)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT indexdef FROM pg_indexes WHERE schemaname = 'public' AND indexname = @index",
            connection);
        command.Parameters.AddWithValue("index", indexName);
        var definition = (string?)(await command.ExecuteScalarAsync());
        Assert.NotNull(definition);
        Assert.Equal(expectUnique, definition!.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase));
    }
}
