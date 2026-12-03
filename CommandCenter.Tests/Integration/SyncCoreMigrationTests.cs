using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Handoff 01 (S7): la migración debe aplicar sobre PostgreSQL real, backfillear SyncId único y
/// no nulo en filas existentes y dejar los índices únicos. Corre en una base aislada; sin
/// conexión el carril falla explícito (nunca silent-pass).
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class SyncCoreMigrationTests
{
    private const string PreviousSalesMigration = "20261203120000_AddInvoicingSwitchAndBusinessDay";
    private const string PreviousInventoryMigration = "20261125173504_AddStockCountProductScope";

    [Fact]
    public async Task Migration_BackfillsSyncIds_ForExistingRows_AndEnforcesUniqueness()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: false);

        await using (var sales = database.CreateSalesDbContext())
        {
            var migrator = sales.GetService<IMigrator>();
            await migrator.MigrateAsync(PreviousSalesMigration);
        }

        await using (var connection = new NpgsqlConnection(database.ConnectionString))
        {
            await connection.OpenAsync();
            await using var insert = new NpgsqlCommand(
                "INSERT INTO \"Customers\" (\"Id\",\"Name\",\"CedulaOrRif\",\"Phone\",\"CreditLimitUSD\",\"IsDefault\",\"IsActive\",\"CreatedAt\", " +
                "\"IsCreditEnabled\",\"PaymentTermDays\",\"CreditGraceDays\",\"CreditStatus\") VALUES " +
                "(1001,'Legacy One','V-10000001','',0,false,true,now(),false,30,0,0), " +
                "(1002,'Legacy Two','V-10000002','',0,false,true,now(),false,30,0,0)",
                connection);
            await insert.ExecuteNonQueryAsync();
        }

        await using (var sales = database.CreateSalesDbContext())
        {
            await sales.Database.MigrateAsync();

            var customers = await sales.Customers
                .AsNoTracking()
                .Where(customer => customer.Id == 1001 || customer.Id == 1002)
                .OrderBy(customer => customer.Id)
                .ToListAsync();

            Assert.Equal(2, customers.Count);
            Assert.All(customers, customer => Assert.NotEqual(Guid.Empty, customer.SyncId));
            Assert.Equal(2, customers.Select(customer => customer.SyncId).Distinct().Count());
        }

        await using (var inventory = database.CreateInventoryDbContext())
        {
            var migrator = inventory.GetService<IMigrator>();
            await migrator.MigrateAsync(PreviousInventoryMigration);
            await migrator.MigrateAsync();
        }

        foreach (var table in new[] { "Products", "Suppliers", "SupplierInvoices", "Sales", "Customers", "DailyClosures" })
        {
            await AssertSyncIdColumnAsync(database, table);
        }

        await AssertUniqueIndexAsync(database, "IX_SyncChanges_DeviceId_ClientChangeId");
        await AssertRelationExistsAsync(database, "SyncChanges");
        await AssertRelationExistsAsync(database, "SyncDevices");
        await AssertRelationExistsAsync(database, "SyncCursors");
        await AssertRelationExistsAsync(database, "SyncEntityAliases");
    }

    private static async Task AssertSyncIdColumnAsync(IsolatedPostgresDatabase database, string table)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();

        await using var column = new NpgsqlCommand(
            "SELECT data_type || ':' || is_nullable FROM information_schema.columns " +
            "WHERE table_schema = 'public' AND table_name = @table AND column_name = 'SyncId'",
            connection);
        column.Parameters.AddWithValue("table", table);
        var shape = (string?)(await column.ExecuteScalarAsync());
        Assert.Equal("uuid:NO", shape);

        await AssertUniqueIndexAsync(database, table switch
        {
            "Products" => "IX_Products_SyncId",
            "Suppliers" => "IX_Suppliers_SyncId",
            "SupplierInvoices" => "IX_SupplierInvoices_SyncId",
            "Sales" => "IX_Sales_SyncId",
            "Customers" => "IX_Customers_SyncId",
            "DailyClosures" => "IX_DailyClosures_SyncId",
            _ => throw new ArgumentOutOfRangeException(nameof(table), table, "Tabla sin índice SyncId esperado.")
        });
    }

    private static async Task AssertUniqueIndexAsync(IsolatedPostgresDatabase database, string indexName)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND indexname = @index AND indexdef ILIKE '%UNIQUE%'",
            connection);
        command.Parameters.AddWithValue("index", indexName);
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
    }

    private static async Task AssertRelationExistsAsync(IsolatedPostgresDatabase database, string table)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = @table",
            connection);
        command.Parameters.AddWithValue("table", table);
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
    }
}
