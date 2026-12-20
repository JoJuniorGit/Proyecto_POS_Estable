using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Backend.API.Jobs;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sales.Module.Data;
using Sales.Module.Entities;
using Xunit;

namespace CommandCenter.Tests.Integration;

[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public class PendingSaleCleanupPostgresTests
{
    [Fact]
    public async Task Cleanup_PurgesOldEmptyPendingSalesInPostgres_AndRespectsProtectedRows()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync();

        var now = DateTime.UtcNow;
        var oldDate = now.AddDays(-10);
        var recentDate = now.AddDays(-2);

        int purgeEmptyId;
        int keepRecentPendingId;
        int keepOnHoldId;
        int keepCompletedId;
        int keepWithPaymentId;
        int keepWithReceivableId;
        int keepWithPendingAuthId;

        await using (var seed = database.CreateSalesDbContext())
        {
            var user = new User
            {
                Cedula = "V-91111111",
                Name = "PgTester",
                Username = "pgtester",
                PasswordHash = "hash",
                FullName = "Postgres Tester",
                Role = UserRole.Admin
            };
            var customer = new Customer
            {
                CedulaOrRif = "V-92222222",
                Name = "Cliente PG",
                Phone = "0414-0000000"
            };
            seed.Users.Add(user);
            seed.Customers.Add(customer);
            await seed.SaveChangesAsync();

            var purgeEmpty = NewSale(SaleStatus.Pending, oldDate, withItem: true);
            var keepRecentPending = NewSale(SaleStatus.Pending, recentDate);
            var keepOnHold = NewSale(SaleStatus.OnHold, oldDate);
            var keepCompleted = NewSale(SaleStatus.Completed, oldDate);
            var keepWithPayment = NewSale(SaleStatus.Pending, oldDate);
            var keepWithReceivable = NewSale(SaleStatus.Pending, oldDate);
            var keepWithPendingAuth = NewSale(SaleStatus.Pending, oldDate);

            seed.Sales.AddRange(
                purgeEmpty,
                keepRecentPending,
                keepOnHold,
                keepCompleted,
                keepWithPayment,
                keepWithReceivable,
                keepWithPendingAuth);
            await seed.SaveChangesAsync();

            purgeEmptyId = purgeEmpty.Id;
            keepRecentPendingId = keepRecentPending.Id;
            keepOnHoldId = keepOnHold.Id;
            keepCompletedId = keepCompleted.Id;
            keepWithPaymentId = keepWithPayment.Id;
            keepWithReceivableId = keepWithReceivable.Id;
            keepWithPendingAuthId = keepWithPendingAuth.Id;

            seed.SalePayments.Add(new SalePayment
            {
                SaleId = keepWithPaymentId,
                Amount = 10m,
                AmountBsS = 500m,
                ExchangeRate = 50m,
                CreatedAt = oldDate
            });

            seed.Receivables.Add(new Receivable
            {
                SaleId = keepWithReceivableId,
                CustomerId = customer.Id,
                OriginalUSD = 10m,
                BalanceUSD = 10m,
                OriginalBsS = 500m,
                HistoricalRate = 50m,
                IssuedAtUtc = oldDate,
                DueDateUtc = now.AddDays(10)
            });

            seed.AuthorizationRequests.Add(new AuthorizationRequest
            {
                SaleId = keepWithPendingAuthId,
                RequestedByUserId = user.Id,
                RequestedByName = "Cashier",
                Status = AuthorizationStatus.Pending,
                CreatedAt = oldDate,
                ExpiresAt = now.AddMinutes(5)
            });

            await seed.SaveChangesAsync();
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["PendingSales:TtlDays"] = "7" })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<SalesDbContext>(options =>
            options.UseNpgsql(database.ConnectionString, npgsql => npgsql.EnableRetryOnFailure(3)));
        using var provider = services.BuildServiceProvider();

        var job = new PendingSaleCleanupJob(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<PendingSaleCleanupJob>>(),
            configuration);

        int purged = await job.RunCleanupCycleAsync();

        Assert.Equal(1, purged);

        await using var verify = database.CreateSalesDbContext();
        var remainingIds = await verify.Sales.AsNoTracking().Select(s => s.Id).ToListAsync();

        Assert.DoesNotContain(purgeEmptyId, remainingIds);
        Assert.Equal(0, await verify.SaleItems.AsNoTracking().CountAsync(i => i.SaleId == purgeEmptyId));

        foreach (var id in new[]
        {
            keepRecentPendingId,
            keepOnHoldId,
            keepCompletedId,
            keepWithPaymentId,
            keepWithReceivableId,
            keepWithPendingAuthId
        })
        {
            Assert.Contains(id, remainingIds);
        }
    }

    private static Sale NewSale(SaleStatus status, DateTime dateUtc, bool withItem = false)
    {
        var sale = new Sale
        {
            Status = status,
            Date = dateUtc,
            AppliedRate = 50m,
            Subtotal = 10m,
            TotalUSD = 10m,
            SubtotalBsS = 500m,
            TotalBsS = 500m
        };

        if (withItem)
        {
            sale.Items.Add(new SaleItem
            {
                ProductId = 1,
                ProductName = "Item",
                Quantity = 1m,
                UnitPrice = 10m,
                UnitPriceBsS = 500m,
                Subtotal = 10m,
                SubtotalBsS = 500m
            });
        }

        return sale;
    }
}
