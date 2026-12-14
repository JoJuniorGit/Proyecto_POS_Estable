using System;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Wave 2 Finding #18: verifies that customer-pocket advisory and row-lock entry points fail
/// closed on Npgsql when no database transaction is active, while remaining compatible with
/// non-Npgsql test providers (SQLite/InMemory).
/// </summary>
public sealed class CustomerCreditTransactionGuardTests
{
    private static SalesDbContext CreateNpgsqlContextWithoutConnection()
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=unused")
            .Options;
        return new SalesDbContext(options);
    }

    private static CustomerCreditService CreateService(SalesDbContext context)
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        return new CustomerCreditService(context, Mock.Of<ICashDrawerService>(), inventory.Object);
    }

    [Fact]
    public async Task DebitPocketInTransactionAsync_OnNpgsqlWithoutActiveTransaction_ThrowsInvalidOperationException()
    {
        using var context = CreateNpgsqlContextWithoutConnection();
        var service = CreateService(context);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.DebitPocketInTransactionAsync(
                customerId: 1,
                requestedCurrency: "USD",
                amountInPocketCurrency: 10m,
                movementType: CustomerCreditMovementType.PosConsumption,
                exchangeRateApplied: 50m,
                actorUserId: 1));

        Assert.Contains("transacción activa", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReverseConsumptionInTransactionAsync_OnNpgsqlWithoutActiveTransaction_ThrowsInvalidOperationException()
    {
        using var context = CreateNpgsqlContextWithoutConnection();
        var service = CreateService(context);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReverseConsumptionInTransactionAsync(
                new[] { 1 },
                actorUserId: 1,
                reason: "Anulación"));

        Assert.Contains("transacción activa", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LockActivePocketLotsAsync_OnNpgsqlWithoutActiveTransaction_ThrowsInvalidOperationException()
    {
        using var context = CreateNpgsqlContextWithoutConnection();
        var service = CreateService(context);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.LockActivePocketLotsAsync(
                customerId: 1,
                pocketCurrency: "USD",
                nowUtc: DateTime.UtcNow,
                cancellationToken: CancellationToken.None));

        Assert.Contains("transacción activa", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreditPocketInTransactionAsync_OnNpgsqlWithoutActiveTransaction_ThrowsInvalidOperationException()
    {
        using var context = CreateNpgsqlContextWithoutConnection();
        var service = CreateService(context);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreditPocketInTransactionAsync(
                customerId: 1,
                requestedCurrency: "VES",
                amountInPocketCurrency: 100m,
                originType: CustomerCreditOriginType.ReturnCreditNote,
                originReferenceId: 1,
                movementType: CustomerCreditMovementType.ReturnCreditDeposit,
                exchangeRateApplied: 50m,
                actorUserId: 1));

        Assert.Contains("transacción activa", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NonNpgsqlProvider_WithoutExplicitTransaction_StillExecutesCreditDebitAndReversal()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using (connection)
        using (context)
        {
            var customer = new Customer
            {
                CedulaOrRif = "V-12345678",
                Name = "Cliente Registrado",
                IsDefault = false,
                IsActive = true
            };
            var user = new User
            {
                Name = "Cajero",
                FullName = "Cajero",
                Cedula = "V-99999999",
                PasswordHash = "x",
                Role = UserRole.Cashier
            };
            context.Customers.Add(customer);
            context.Users.Add(user);
            await context.SaveChangesAsync();

            var service = CreateService(context);

            var deposit = await service.CreditPocketInTransactionAsync(
                customer.Id,
                "VES",
                100m,
                CustomerCreditOriginType.ReturnCreditNote,
                originReferenceId: 10,
                CustomerCreditMovementType.ReturnCreditDeposit,
                exchangeRateApplied: 50m,
                actorUserId: user.Id);
            Assert.Equal(100m, deposit.BalanceAfter);

            var debit = await service.DebitPocketInTransactionAsync(
                customer.Id,
                "VES",
                40m,
                CustomerCreditMovementType.PosConsumption,
                exchangeRateApplied: 50m,
                actorUserId: user.Id);
            Assert.Equal(60m, debit.BalanceAfter);

            await service.ReverseConsumptionInTransactionAsync(
                new[] { debit.PrimaryMovementId },
                actorUserId: user.Id,
                reason: "Reversión de prueba");

            var balances = await service.GetCustomerBalancesAsync(customer.Id);
            Assert.Equal(100m, balances.BalanceLocal);
        }
    }
}
