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
using Npgsql;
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

    private static async Task<int> InsertPreMigrationCustomerAsync(
        SalesDbContext context,
        string cedulaOrRif,
        string name)
    {
        // The current EF Customer model maps Address (added after the cutoff migration), so
        // pre-migration rows must be inserted with raw SQL against the intermediate schema.
        await using var connection = new NpgsqlConnection(context.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO \"Customers\" (\"CedulaOrRif\", \"Name\", \"Phone\", \"CreditLimitUSD\", " +
            "\"IsDefault\", \"IsActive\", \"CreatedAt\", \"IsCreditEnabled\", \"PaymentTermDays\", " +
            "\"CreditGraceDays\", \"CreditStatus\") " +
            "VALUES (@cedulaOrRif, @name, '', 0, false, true, NOW(), false, 30, 0, 0) " +
            "RETURNING \"Id\"",
            connection);
        command.Parameters.AddWithValue("cedulaOrRif", cedulaOrRif);
        command.Parameters.AddWithValue("name", name);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task InsertPreMigrationLotAsync(
        SalesDbContext context,
        string receiptNumber,
        int customerId,
        CustomerCreditOriginType originType,
        decimal originalAmount,
        decimal remainingAmount,
        DateTime createdAtUtc,
        int createdByUserId)
    {
        await context.Database.ExecuteSqlRawAsync(
            "INSERT INTO \"CustomerCreditLots\" (\"ReceiptNumber\", \"CustomerId\", \"Currency\", " +
            "\"OriginType\", \"ExchangeRateAtCreation\", \"OriginalAmount\", \"RemainingAmount\", " +
            "\"Status\", \"CreatedAtUtc\", \"CreatedByUserId\") " +
            "VALUES ({0}, {1}, 'USD', {2}, 0, {3}, {4}, {5}, {6}, {7})",
            new object[]
            {
                receiptNumber,
                customerId,
                (int)originType,
                originalAmount,
                remainingAmount,
                (int)CustomerCreditLotStatus.Active,
                createdAtUtc,
                createdByUserId
            });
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
            // The sequence migration is the system under test: migrate to its immediate predecessor,
            // seed existing mixed receipts (ANT-90003 + non-numeric ANT-EXP-01 + NC-99999), then
            // migrate forward so we prove the migration SQL regex + setval handles mixed data.
            // The current EF model has columns added after this cutoff (e.g. Customer.Address), so
            // pre-migration rows are seeded with raw SQL instead of EF entities.
            var migrator = seed.GetService<IMigrator>();
            await migrator.MigrateAsync("20261213195800_AddMoneyRefundPayoutColumns");

            await TestDatabaseFactory.SeedStandardSalesDataAsync(seed);

            await seed.Database.ExecuteSqlRawAsync(
                "SELECT setval(pg_get_serial_sequence('\"Customers\"', 'Id')::regclass, " +
                "GREATEST((SELECT COALESCE(MAX(\"Id\"), 1) FROM \"Customers\"), 1));");
            await seed.Database.ExecuteSqlRawAsync(
                "SELECT setval(pg_get_serial_sequence('\"Users\"', 'Id')::regclass, " +
                "GREATEST((SELECT COALESCE(MAX(\"Id\"), 1) FROM \"Users\"), 1));");

            customerOneId = await InsertPreMigrationCustomerAsync(seed, "V-71000001", "Cliente Secuencia 1");
            customerTwoId = await InsertPreMigrationCustomerAsync(seed, "V-71000002", "Cliente Secuencia 2");

            await InsertPreMigrationLotAsync(
                seed,
                "ANT-90003",
                customerOneId,
                CustomerCreditOriginType.CashAdvance,
                originalAmount: 10m,
                remainingAmount: 10m,
                createdAtUtc: DateTime.UtcNow.AddMinutes(-20),
                createdByUserId: userId);
            await InsertPreMigrationLotAsync(
                seed,
                "ANT-EXP-01",
                customerTwoId,
                CustomerCreditOriginType.CashAdvance,
                originalAmount: 20m,
                remainingAmount: 20m,
                createdAtUtc: DateTime.UtcNow.AddMinutes(-10),
                createdByUserId: userId);
            await InsertPreMigrationLotAsync(
                seed,
                "NC-99999",
                customerTwoId,
                CustomerCreditOriginType.ReturnCreditNote,
                originalAmount: 5m,
                remainingAmount: 5m,
                createdAtUtc: DateTime.UtcNow.AddMinutes(-5),
                createdByUserId: userId);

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
