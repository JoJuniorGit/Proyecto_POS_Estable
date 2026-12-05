using System;
using System.Linq;
using System.Threading.Tasks;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Lote 12 (S6/S10): la mora serializa por cliente con el lock (3, customerId), no usa (4,0)/(5,0)
/// y un cliente en conflicto no aborta el resto del barrido.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public class Lote12CreditMoraPostgresTests
{
    [Fact]
    public async Task ConcurrentPayment_DoesNotLeavePhantomSuspension_AndOtherCustomersContinue()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync();
        var first = await SeedOverdueCustomerAsync(database, "Cliente mora uno");
        var second = await SeedOverdueCustomerAsync(database, "Cliente mora dos");

        await using var gate = new NpgsqlConnection(database.ConnectionString);
        await gate.OpenAsync();
        await using var gateTransaction = await gate.BeginTransactionAsync();

        // Simula un pago/return en curso: el cliente uno está tomado por el lock de cartera.
        await using (var customerLock = new NpgsqlCommand("SELECT pg_advisory_xact_lock(3, @customerId)", gate, gateTransaction))
        {
            customerLock.Parameters.AddWithValue("customerId", first.CustomerId);
            await customerLock.ExecuteScalarAsync();
        }

        // El barrido NO debe usar (4,0) ni (5,0): ambas clases quedan tomadas por otra sesión.
        await using var forbiddenLocks = new NpgsqlConnection(database.ConnectionString);
        await forbiddenLocks.OpenAsync();
        await using (var forbidden = new NpgsqlCommand(
            "SELECT pg_try_advisory_lock(4, 0) AND pg_try_advisory_lock(5, 0)", forbiddenLocks))
        {
            Assert.True((bool)(await forbidden.ExecuteScalarAsync())!);
        }

        try
        {
            var sweep = Task.Run(async () =>
            {
                await using var context = database.CreateSalesDbContextWithRetry();
                return await new CreditService(context).EvaluateOverdueAndMoraAsync();
            });

            bool blocked = await WaitForUngrantedAdvisoryLockAsync(
                database.ConnectionString,
                lockClass: 3,
                lockKey: first.CustomerId,
                TimeSpan.FromSeconds(20));
            Assert.True(blocked, "La mora debe esperar el lock (3, customerId) del pago en curso.");

            // El pago concurrente confirma: la obligación queda Pagada antes de que la mora lea.
            await using (var settle = new NpgsqlCommand(
                "UPDATE \"Receivables\" SET \"Status\" = 3, \"BalanceUSD\" = 0 WHERE \"Id\" = @id",
                gate,
                gateTransaction))
            {
                settle.Parameters.AddWithValue("id", first.ReceivableId);
                await settle.ExecuteNonQueryAsync();
            }
            await gateTransaction.CommitAsync();

            var result = await sweep.WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(1, result.SuspendedCount);
            Assert.Equal(0, result.ReactivatedCount);

            await using var verify = database.CreateSalesDbContext();
            var firstCustomer = await verify.Customers.AsNoTracking().SingleAsync(c => c.Id == first.CustomerId);
            var secondCustomer = await verify.Customers.AsNoTracking().SingleAsync(c => c.Id == second.CustomerId);

            Assert.Equal(CreditStatus.Active, firstCustomer.CreditStatus);
            Assert.Equal(CreditStatus.SuspendedByMora, secondCustomer.CreditStatus);
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock_all()", forbiddenLocks);
            await unlock.ExecuteScalarAsync();
        }
    }

    private static async Task<(int CustomerId, int ReceivableId)> SeedOverdueCustomerAsync(
        IsolatedPostgresDatabase database,
        string name)
    {
        await using var context = database.CreateSalesDbContext();

        var customer = new Customer
        {
            CedulaOrRif = "V-" + Guid.NewGuid().ToString("N")[..8],
            Name = name,
            IsCreditEnabled = true,
            CreditLimitUSD = 5000m,
            PaymentTermDays = 30,
            CreditGraceDays = 0,
            CreditStatus = CreditStatus.Active,
            IsActive = true
        };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();

        var sale = new Sale
        {
            CustomerId = customer.Id,
            Status = SaleStatus.Completed,
            Date = DateTime.UtcNow.AddDays(-20),
            AppliedRate = 50m,
            TotalUSD = 100m,
            TotalBsS = 5000m
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var receivable = new Receivable
        {
            SaleId = sale.Id,
            CustomerId = customer.Id,
            OriginalUSD = 100m,
            BalanceUSD = 100m,
            OriginalBsS = 5000m,
            HistoricalRate = 50m,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-20),
            DueDateUtc = DateTime.UtcNow.AddDays(-10),
            Status = ReceivableStatus.Vigente
        };
        context.Receivables.Add(receivable);
        await context.SaveChangesAsync();

        return (customer.Id, receivable.Id);
    }

    private static async Task<bool> WaitForUngrantedAdvisoryLockAsync(
        string connectionString,
        int lockClass,
        int lockKey,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT COUNT(*) FROM pg_locks " +
                "WHERE locktype = 'advisory' AND NOT granted AND objsubid = 2 " +
                "AND classid::bigint = @class AND objid::bigint = @key",
                connection);
            command.Parameters.AddWithValue("class", (long)lockClass);
            command.Parameters.AddWithValue("key", (long)lockKey);

            long waiting = (long)(await command.ExecuteScalarAsync())!;
            if (waiting > 0)
            {
                return true;
            }

            await Task.Delay(100);
        }

        return false;
    }
}
