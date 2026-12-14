using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.Integration;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Audit finding #7: verifies that customer-credit advance receipt numbering uses
/// <c>customer_credit_advance_receipt_seq</c> on PostgreSQL (without full-table ANT- scans or
/// global advisory lock) and ignores non-numeric codes like ANT-EXP-01 on both Postgres and
/// non-Postgres fallback paths.
/// </summary>
[Collection(PostgresRealCollection.Name)]
public sealed class CustomerCreditAdvanceSequenceTests
{
    private static Mock<IMonetaryProfileService> CreateDualProfileMock()
    {
        var mock = new Mock<IMonetaryProfileService>();
        mock.Setup(m => m.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MonetaryProfileDto
            {
                Mode = MonetaryMode.Dual,
                PrimaryCurrencyCode = "USD",
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = "VES",
                SecondaryCurrencySymbol = "Bs.S",
                IsConfigured = true
            });
        return mock;
    }

    private static CustomerCreditService CreateService(SalesDbContext context)
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(50m);

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(SettingKeys.CustomerCredit.AdvanceExpirationDays))
            .ReturnsAsync("0");

        var profile = CreateDualProfileMock();
        var drawer = new CashDrawerService(context, profile.Object);
        return new CustomerCreditService(context, drawer, inventory.Object, settings.Object, profile.Object);
    }

    private static async Task<(int UserId, int CustomerId, int PaymentMethodId)> SeedNonPostgresHarnessAsync(
        SalesDbContext context,
        IMonetaryProfileService profile)
    {
        var user = new User
        {
            Id = 10,
            Username = "adv-seq-user",
            Name = "Cajero Secuencia",
            FullName = "Cajero Secuencia",
            Cedula = "V-10101010",
            Role = UserRole.Cashier,
            IsActive = true
        };
        context.Users.Add(user);

        var customer = new Customer
        {
            Id = 20,
            Name = "Cliente Secuencia",
            CedulaOrRif = "V-20202020",
            IsDefault = false,
            IsActive = true
        };
        context.Customers.Add(customer);

        var method = await context.PaymentMethods.FirstOrDefaultAsync(m => m.Id == 1);
        if (method is null)
        {
            method = new PaymentMethod
            {
                Id = 1,
                Name = "Efectivo USD",
                IsCash = true,
                IsActive = true,
                IsDeleted = false,
                Currency = "USD",
                DisplayOrder = 1
            };
            context.PaymentMethods.Add(method);
        }
        else
        {
            method.Name = "Efectivo USD";
            method.IsCash = true;
            method.IsActive = true;
            method.IsDeleted = false;
            method.Currency = "USD";
        }

        await context.SaveChangesAsync();

        var drawer = new CashDrawerService(context, profile);
        await drawer.OpenSessionAsync(500m, 50m, openingBalanceUsd: 100m);

        context.CustomerCreditLots.AddRange(
            new CustomerCreditLot
            {
                ReceiptNumber = "ANT-90003",
                CustomerId = customer.Id,
                Currency = "USD",
                OriginType = CustomerCreditOriginType.CashAdvance,
                OriginalAmount = 10m,
                RemainingAmount = 10m,
                Status = CustomerCreditLotStatus.Active,
                CreatedAtUtc = DateTime.UtcNow.AddMinutes(-10),
                CreatedByUserId = user.Id
            },
            new CustomerCreditLot
            {
                ReceiptNumber = "ANT-EXP-01",
                CustomerId = customer.Id,
                Currency = "USD",
                OriginType = CustomerCreditOriginType.CashAdvance,
                OriginalAmount = 15m,
                RemainingAmount = 15m,
                Status = CustomerCreditLotStatus.Active,
                CreatedAtUtc = DateTime.UtcNow.AddMinutes(-5),
                CreatedByUserId = user.Id
            });
        await context.SaveChangesAsync();

        return (user.Id, customer.Id, method.Id);
    }

    [Fact]
    public async Task RegisterAdvanceAsync_Sqlite_WithSeededNumericAndNonNumericLots_AdvancesToAnt90004()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using var _conn = connection;
        using var _ctx = context;

        var profile = CreateDualProfileMock().Object;
        var (userId, customerId, methodId) = await SeedNonPostgresHarnessAsync(context, profile);
        var service = CreateService(context);

        var first = await service.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customerId,
            PaymentMethodId = methodId,
            Amount = 25m
        }, userId);

        var second = await service.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customerId,
            PaymentMethodId = methodId,
            Amount = 30m
        }, userId);

        Assert.Equal("ANT-90004", first.Lot.ReceiptNumber);
        Assert.Equal("ANT-90005", second.Lot.ReceiptNumber);
    }

    [Fact]
    public async Task RegisterAdvanceAsync_InMemory_WithSeededNumericAndNonNumericLots_AdvancesToAnt90004()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var profile = CreateDualProfileMock().Object;
        var (userId, customerId, methodId) = await SeedNonPostgresHarnessAsync(context, profile);
        var service = CreateService(context);

        var first = await service.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customerId,
            PaymentMethodId = methodId,
            Amount = 25m
        }, userId);

        var second = await service.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customerId,
            PaymentMethodId = methodId,
            Amount = 30m
        }, userId);

        Assert.Equal("ANT-90004", first.Lot.ReceiptNumber);
        Assert.Equal("ANT-90005", second.Lot.ReceiptNumber);
    }

    [Fact]
    [Trait("Category", "RequiresDocker")]
    public async Task RegisterAdvanceAsync_Postgres_BackfillsSequenceOverMixedReceiptsAndGeneratesUniqueMonotonicConcurrently()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: false);

        int customerOneId;
        int customerTwoId;
        int userId = 1;
        const int usdCashMethodId = 1;

        await using (var seed = database.CreateSalesDbContext())
        {
            // Migrate up to the previous migration, seed existing ANT-90003 + non-numeric ANT-EXP-01,
            // then migrate forward so we prove the migration SQL regex + setval handles mixed data.
            var migrator = seed.GetService<IMigrator>();
            await migrator.MigrateAsync("20261213195800_AddMoneyRefundPayoutColumns");

            await TestDatabaseFactory.SeedStandardSalesDataAsync(seed);

            await seed.Database.ExecuteSqlRawAsync(
                "SELECT setval(pg_get_serial_sequence('\"Customers\"', 'Id')::regclass, " +
                "GREATEST((SELECT COALESCE(MAX(\"Id\"), 1) FROM \"Customers\"), 1));");
            await seed.Database.ExecuteSqlRawAsync(
                "SELECT setval(pg_get_serial_sequence('\"Users\"', 'Id')::regclass, " +
                "GREATEST((SELECT COALESCE(MAX(\"Id\"), 1) FROM \"Users\"), 1));");

            var customerOne = new Customer
            {
                CedulaOrRif = "V-71000001",
                Name = "Cliente Secuencia 1",
                IsDefault = false,
                IsActive = true
            };
            var customerTwo = new Customer
            {
                CedulaOrRif = "V-71000002",
                Name = "Cliente Secuencia 2",
                IsDefault = false,
                IsActive = true
            };
            seed.Customers.AddRange(customerOne, customerTwo);
            await seed.SaveChangesAsync();
            customerOneId = customerOne.Id;
            customerTwoId = customerTwo.Id;

            seed.CustomerCreditLots.AddRange(
                new CustomerCreditLot
                {
                    ReceiptNumber = "ANT-90003",
                    CustomerId = customerOneId,
                    Currency = "USD",
                    OriginType = CustomerCreditOriginType.CashAdvance,
                    OriginalAmount = 10m,
                    RemainingAmount = 10m,
                    Status = CustomerCreditLotStatus.Active,
                    CreatedAtUtc = DateTime.UtcNow.AddMinutes(-20),
                    CreatedByUserId = userId
                },
                new CustomerCreditLot
                {
                    ReceiptNumber = "ANT-EXP-01",
                    CustomerId = customerTwoId,
                    Currency = "USD",
                    OriginType = CustomerCreditOriginType.CashAdvance,
                    OriginalAmount = 20m,
                    RemainingAmount = 20m,
                    Status = CustomerCreditLotStatus.Active,
                    CreatedAtUtc = DateTime.UtcNow.AddMinutes(-10),
                    CreatedByUserId = userId
                },
                new CustomerCreditLot
                {
                    ReceiptNumber = "NC-99999",
                    CustomerId = customerTwoId,
                    Currency = "USD",
                    OriginType = CustomerCreditOriginType.ReturnCreditNote,
                    OriginalAmount = 5m,
                    RemainingAmount = 5m,
                    Status = CustomerCreditLotStatus.Active,
                    CreatedAtUtc = DateTime.UtcNow.AddMinutes(-5),
                    CreatedByUserId = userId
                });
            await seed.SaveChangesAsync();

            await seed.Database.MigrateAsync();

            var drawer = new CashDrawerService(seed, CreateDualProfileMock().Object);
            await drawer.OpenSessionAsync(500m, 50m, openingBalanceUsd: 100m);
        }

        const int concurrentAdvances = 6;
        var contexts = new List<SalesDbContext>(concurrentAdvances);
        try
        {
            var tasks = new List<Task<RegisterCustomerAdvanceResultDto>>(concurrentAdvances);
            for (int i = 0; i < concurrentAdvances; i++)
            {
                var ctx = database.CreateSalesDbContextWithRetry();
                contexts.Add(ctx);
                int targetCustomerId = (i % 2 == 0) ? customerOneId : customerTwoId;
                var service = CreateService(ctx);
                tasks.Add(service.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
                {
                    CustomerId = targetCustomerId,
                    PaymentMethodId = usdCashMethodId,
                    Amount = 10m + i
                }, userId));
            }

            var results = await Task.WhenAll(tasks);
            var generatedNumbers = results
                .Select(r => r.Lot.ReceiptNumber)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(
                new[] { "ANT-90004", "ANT-90005", "ANT-90006", "ANT-90007", "ANT-90008", "ANT-90009" },
                generatedNumbers);
        }
        finally
        {
            foreach (var ctx in contexts)
            {
                await ctx.DisposeAsync();
            }
        }
    }
}
