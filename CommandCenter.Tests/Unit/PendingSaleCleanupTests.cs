using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Backend.API.Jobs;
using Core.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sales.Module.Data;
using Sales.Module.Entities;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class PendingSaleCleanupTests
{
    [Fact]
    public async Task PendingSaleCleanupJob_PurgesOldEmptyPendingSales_AndRespectsStatusesAndProtectedChildren()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseSqlite(connection)
            .Options;

        var now = DateTime.UtcNow;
        var oldDate = now.AddDays(-10);
        var recentDate = now.AddDays(-2);

        int purgeEmptyId;
        int purgeWithResolvedAuthId;
        int keepRecentPendingId;
        int keepOnHoldId;
        int keepCompletedId;
        int keepWithPaymentId;
        int keepWithCashTxId;
        int keepWithReceivableId;
        int keepWithCreditReturnId;
        int keepWithCreditMovementId;
        int keepWithDeliveryId;
        int keepWithReturnOriginalId;
        int keepWithReturnExchangeId;
        int keepWithPendingAuthId;

        using (var seed = new SalesDbContext(options))
        {
            await seed.Database.EnsureCreatedAsync();

            var user = new User
            {
                Cedula = "V-11111111",
                Name = "Tester",
                Username = "tester",
                PasswordHash = "hash",
                FullName = "Tester User",
                Role = UserRole.Admin
            };
            var customer = new Customer
            {
                CedulaOrRif = "V-22222222",
                Name = "Cliente Test",
                Phone = "0414-0000000"
            };
            var session = new CashDrawerSession
            {
                OpenedAt = oldDate,
                Status = CashDrawerStatus.Open,
                OpeningBalanceLocal = 0m,
                OpeningExchangeRate = 50m,
                OpeningBalanceUsd = 0m
            };
            seed.Users.Add(user);
            seed.Customers.Add(customer);
            seed.CashDrawerSessions.Add(session);
            await seed.SaveChangesAsync();

            var purgeEmpty = NewSale(SaleStatus.Pending, oldDate, withItem: true);
            var purgeWithResolvedAuth = NewSale(SaleStatus.Pending, oldDate);
            var keepRecentPending = NewSale(SaleStatus.Pending, recentDate);
            var keepOnHold = NewSale(SaleStatus.OnHold, oldDate);
            var keepCompleted = NewSale(SaleStatus.Completed, oldDate);
            var keepWithPayment = NewSale(SaleStatus.Pending, oldDate);
            var keepWithCashTx = NewSale(SaleStatus.Pending, oldDate);
            var keepWithReceivable = NewSale(SaleStatus.Pending, oldDate);
            var keepWithCreditReturn = NewSale(SaleStatus.Pending, oldDate);
            var keepWithCreditMovement = NewSale(SaleStatus.Pending, oldDate);
            var keepWithDelivery = NewSale(SaleStatus.Pending, oldDate);
            var keepWithReturnOriginal = NewSale(SaleStatus.Pending, oldDate);
            var keepWithReturnExchange = NewSale(SaleStatus.Pending, oldDate);
            var keepWithPendingAuth = NewSale(SaleStatus.Pending, oldDate);

            seed.Sales.AddRange(
                purgeEmpty,
                purgeWithResolvedAuth,
                keepRecentPending,
                keepOnHold,
                keepCompleted,
                keepWithPayment,
                keepWithCashTx,
                keepWithReceivable,
                keepWithCreditReturn,
                keepWithCreditMovement,
                keepWithDelivery,
                keepWithReturnOriginal,
                keepWithReturnExchange,
                keepWithPendingAuth);
            await seed.SaveChangesAsync();

            purgeEmptyId = purgeEmpty.Id;
            purgeWithResolvedAuthId = purgeWithResolvedAuth.Id;
            keepRecentPendingId = keepRecentPending.Id;
            keepOnHoldId = keepOnHold.Id;
            keepCompletedId = keepCompleted.Id;
            keepWithPaymentId = keepWithPayment.Id;
            keepWithCashTxId = keepWithCashTx.Id;
            keepWithReceivableId = keepWithReceivable.Id;
            keepWithCreditReturnId = keepWithCreditReturn.Id;
            keepWithCreditMovementId = keepWithCreditMovement.Id;
            keepWithDeliveryId = keepWithDelivery.Id;
            keepWithReturnOriginalId = keepWithReturnOriginal.Id;
            keepWithReturnExchangeId = keepWithReturnExchange.Id;
            keepWithPendingAuthId = keepWithPendingAuth.Id;

            seed.SalePayments.Add(new SalePayment
            {
                SaleId = keepWithPaymentId,
                Amount = 10m,
                AmountBsS = 500m,
                ExchangeRate = 50m,
                CreatedAt = oldDate
            });

            seed.CashTransactions.Add(new CashTransaction
            {
                SessionId = session.Id,
                SaleId = keepWithCashTxId,
                Type = CashTransactionType.Income,
                Source = CashTransactionSource.SalePayment,
                AmountUsd = 10m,
                ExchangeRate = 50m,
                AmountLocal = 500m,
                Description = "Test"
            });

            var receivableForReturn = new Receivable
            {
                SaleId = keepWithCreditReturnId,
                CustomerId = customer.Id,
                OriginalUSD = 10m,
                BalanceUSD = 10m,
                OriginalBsS = 500m,
                HistoricalRate = 50m,
                IssuedAtUtc = oldDate,
                DueDateUtc = now.AddDays(10)
            };
            seed.Receivables.AddRange(
                new Receivable
                {
                    SaleId = keepWithReceivableId,
                    CustomerId = customer.Id,
                    OriginalUSD = 10m,
                    BalanceUSD = 10m,
                    OriginalBsS = 500m,
                    HistoricalRate = 50m,
                    IssuedAtUtc = oldDate,
                    DueDateUtc = now.AddDays(10)
                },
                receivableForReturn);
            await seed.SaveChangesAsync();

            seed.CreditReturns.Add(new CreditReturn
            {
                SaleId = keepWithCreditReturnId,
                ReceivableId = receivableForReturn.Id,
                CustomerId = customer.Id,
                ReturnedUSD = 5m,
                RefundedUSD = 0m,
                RefundedBsS = 0m,
                CreatedAtUtc = oldDate
            });

            var lot = new CustomerCreditLot
            {
                ReceiptNumber = "ANT-0001",
                CustomerId = customer.Id,
                Currency = "VES",
                ExchangeRateAtCreation = 50m,
                OriginalAmount = 100m,
                RemainingAmount = 50m,
                CreatedByUserId = user.Id
            };
            seed.CustomerCreditLots.Add(lot);
            await seed.SaveChangesAsync();

            seed.CustomerCreditMovements.Add(new CustomerCreditMovement
            {
                CustomerId = customer.Id,
                LotId = lot.Id,
                Currency = "VES",
                AmountSigned = -50m,
                BalanceBefore = 100m,
                BalanceAfter = 50m,
                ExchangeRateApplied = 50m,
                RelatedSaleId = keepWithCreditMovementId,
                UserId = user.Id
            });

            seed.SaleDeliveries.Add(new SaleDelivery
            {
                SaleId = keepWithDeliveryId,
                DeliveredAt = oldDate,
                DeliveredByName = "Driver"
            });

            seed.SalesReturns.Add(new SalesReturn
            {
                ReturnNumber = "DEV-0001",
                OriginalOrderId = keepWithReturnOriginalId,
                ExchangeOrderId = keepWithReturnExchangeId,
                TotalReturnedBsS = 100m,
                TotalReturnedUsd = 2m,
                OriginalExchangeRate = 50m,
                CreatedAtUtc = oldDate
            });

            seed.AuthorizationRequests.AddRange(
                new AuthorizationRequest
                {
                    SaleId = keepWithPendingAuthId,
                    RequestedByUserId = user.Id,
                    RequestedByName = "Cashier",
                    Status = AuthorizationStatus.Pending,
                    CreatedAt = oldDate,
                    ExpiresAt = now.AddMinutes(5)
                },
                new AuthorizationRequest
                {
                    SaleId = purgeWithResolvedAuthId,
                    RequestedByUserId = user.Id,
                    RequestedByName = "Cashier",
                    Status = AuthorizationStatus.Rejected,
                    CreatedAt = oldDate,
                    ExpiresAt = oldDate.AddMinutes(5)
                });

            await seed.SaveChangesAsync();
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["PendingSales:TtlDays"] = "7" })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new SalesDbContext(options));
        using var provider = services.BuildServiceProvider();

        var job = new PendingSaleCleanupJob(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<PendingSaleCleanupJob>>(),
            configuration);

        int purged = await job.RunCleanupCycleAsync();

        Assert.Equal(2, purged);

        using var verify = new SalesDbContext(options);
        var remainingIds = await verify.Sales.AsNoTracking().Select(s => s.Id).ToListAsync();

        Assert.DoesNotContain(purgeEmptyId, remainingIds);
        Assert.DoesNotContain(purgeWithResolvedAuthId, remainingIds);

        Assert.Equal(0, await verify.SaleItems.AsNoTracking().CountAsync(i => i.SaleId == purgeEmptyId));

        var expectedRemaining = new[]
        {
            keepRecentPendingId,
            keepOnHoldId,
            keepCompletedId,
            keepWithPaymentId,
            keepWithCashTxId,
            keepWithReceivableId,
            keepWithCreditReturnId,
            keepWithCreditMovementId,
            keepWithDeliveryId,
            keepWithReturnOriginalId,
            keepWithReturnExchangeId,
            keepWithPendingAuthId
        };
        foreach (var id in expectedRemaining)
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
