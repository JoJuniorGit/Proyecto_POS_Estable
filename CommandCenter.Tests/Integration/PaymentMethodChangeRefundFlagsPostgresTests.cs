using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CommandCenter.Tests.Integration;

// S2/S5: the additive AllowForChange/AllowForRefund migration applies on real PostgreSQL 18 and
// its provider-neutral backfill disables only card-like electronic methods while keeping cash,
// USD cash and transfers enabled. The database is migrated to the previous revision, rows are
// inserted with the old schema, and then the full chain (including the new migration) runs.
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public class PaymentMethodChangeRefundFlagsPostgresTests
{
    private const string PreviousMigration = "20261218180612_AddShiftOperationalLocks";

    private static readonly (string Name, bool IsCash, bool AllowForChange, bool AllowForRefund)[] Expected =
    {
        ("Efectivo Integración Flags", true, true, true),
        ("Divisas (USD) Integración Flags", true, true, true),
        ("Transferencia / Pago Móvil Integración Flags", false, true, true),
        ("Tarjeta Integración Flags", false, false, false),
        ("BioPago Integración Flags", false, false, false),
        ("Punto Integración Flags", false, false, false),
        ("TDD Integración Flags", false, false, false),
        ("TDC Integración Flags", false, false, false),
        ("POS Integración Flags", false, false, false)
    };

    [Fact]
    public async Task Migration_OnRealPostgres_AddsTrueDefaultsAndBackfillsCardLikeElectronicMethods()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: false);
        await using var context = database.CreateSalesDbContext();

        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration);

        // Existing rows written before the new columns exist (old schema). Explicit high Ids
        // keep the seeded identity sequence untouched.
        await using (var connection = new NpgsqlConnection(database.ConnectionString))
        {
            await connection.OpenAsync();
            int order = 20;
            for (int index = 0; index < Expected.Length; index++)
            {
                var method = Expected[index];
                await using var insert = new NpgsqlCommand(
                    "INSERT INTO \"PaymentMethods\" (\"Id\", \"Name\", \"IsCash\", \"IsActive\", \"RequiresReference\", "
                    + "\"AllowsRefundPayout\", \"DisplayOrder\", \"IsDeleted\", \"Currency\") "
                    + "VALUES (@id, @name, @isCash, true, false, false, @order, false, 'Bs.S')",
                    connection);
                insert.Parameters.AddWithValue("id", 9001 + index);
                insert.Parameters.AddWithValue("name", method.Name);
                insert.Parameters.AddWithValue("isCash", method.IsCash);
                insert.Parameters.AddWithValue("order", order++);
                await insert.ExecuteNonQueryAsync();
            }
        }

        // Apply the remaining chain, including AddPaymentMethodChangeRefundFlags.
        await context.Database.MigrateAsync();

        context.ChangeTracker.Clear();
        var methods = await context.PaymentMethods.AsNoTracking()
            .Where(method => method.Name.EndsWith("Integración Flags"))
            .ToListAsync();

        foreach (var expected in Expected)
        {
            var method = methods.Single(candidate => candidate.Name == expected.Name);
            Assert.Equal(expected.AllowForChange, method.AllowForChange);
            Assert.Equal(expected.AllowForRefund, method.AllowForRefund);
        }

        // HasData seed rows: cash keeps both capabilities; the English "Card" row loses both.
        var seededCash = await context.PaymentMethods.AsNoTracking().SingleAsync(method => method.Id == 1);
        Assert.True(seededCash.AllowForChange);
        Assert.True(seededCash.AllowForRefund);
        var seededCard = await context.PaymentMethods.AsNoTracking().SingleAsync(method => method.Id == 2);
        Assert.False(seededCard.AllowForChange);
        Assert.False(seededCard.AllowForRefund);

        // The database column default is true for rows inserted without the flags.
        await using (var connection = new NpgsqlConnection(database.ConnectionString))
        {
            await connection.OpenAsync();
            await using var insertDefault = new NpgsqlCommand(
                "INSERT INTO \"PaymentMethods\" (\"Id\", \"Name\", \"IsCash\", \"IsActive\", \"RequiresReference\", "
                + "\"AllowsRefundPayout\", \"DisplayOrder\", \"IsDeleted\", \"Currency\") "
                + "VALUES (9100, 'Default Flags Integración', false, true, false, false, 90, false, 'Bs.S')",
                connection);
            await insertDefault.ExecuteNonQueryAsync();
        }

        context.ChangeTracker.Clear();
        var defaultRow = await context.PaymentMethods.AsNoTracking()
            .SingleAsync(method => method.Name == "Default Flags Integración");
        Assert.True(defaultRow.AllowForChange);
        Assert.True(defaultRow.AllowForRefund);
    }
}
