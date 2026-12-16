using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S3 (#13): Admin/Manager complete over-limit credit sales directly (matching the manual-price
/// direct-override rule), while Cashier still requires a supervisor authorization token. Any
/// non-over-limit blocker and an unknown actor remain fail-closed.
/// </summary>
public class CreditOverLimitAuthorizationTests
{
    private const decimal Rate = 50m;
    private const int CustomerId = 55;
    private const int ActorId = 70;

    private static async Task<Customer> SeedCustomerAsync(
        SalesDbContext context,
        CreditStatus status = CreditStatus.Active,
        decimal creditLimitUsd = 50m)
    {
        var customer = new Customer
        {
            Id = CustomerId,
            CedulaOrRif = "V-00000055",
            Name = "Cliente Crédito Unit",
            IsActive = true,
            IsCreditEnabled = true,
            CreditLimitUSD = creditLimitUsd,
            PaymentTermDays = 30,
            CreditGraceDays = 3,
            CreditStatus = status
        };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        return customer;
    }

    private static async Task<User> SeedUserAsync(SalesDbContext context, UserRole role)
    {
        var user = new User
        {
            Id = ActorId,
            Cedula = "V-00000070",
            Name = $"Actor {role}",
            Username = $"actor_{role}_{ActorId}".ToLowerInvariant(),
            FullName = $"Actor {role}",
            Role = role,
            IsActive = true
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();
        return user;
    }

    private static async Task<Sale> SeedPendingSaleAsync(
        SalesDbContext context,
        int customerId,
        int? cashierId,
        decimal unitPriceUsd = 100m)
    {
        var sale = new Sale
        {
            CustomerId = customerId,
            CashierId = cashierId,
            Status = SaleStatus.Pending,
            DeliveryStatus = SaleDeliveryStatus.PendingPickup,
            PriceListType = "Retail"
        };
        sale.Items.Add(new SaleItem
        {
            ProductId = 101,
            ProductName = "Harina Pan",
            Quantity = 1m,
            UnitPrice = unitPriceUsd,
            IsCustomPrice = false
        });
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        return sale;
    }

    private static SalesService CreateSalesService(SalesDbContext context)
    {
        var inventory = new Mock<IInventoryService>();
        inventory
            .Setup(instance => instance.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Rate);

        var cashDrawer = new Mock<ICashDrawerService>();
        cashDrawer
            .Setup(drawer => drawer.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        return new SalesService(
            context,
            inventory.Object,
            new Mock<IDomainEventDispatcher>().Object,
            cashDrawer.Object,
            new Mock<ISystemSettingsService>().Object,
            creditService: new CreditService(context));
    }

    [Theory]
    [InlineData(UserRole.Admin)]
    [InlineData(UserRole.Manager)]
    public async Task CompleteCreditSaleAsync_OverLimit_ElevatedRoleCompletesWithoutSupervisorToken(UserRole role)
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = await SeedCustomerAsync(context);
        var actor = await SeedUserAsync(context, role);
        var sale = await SeedPendingSaleAsync(context, customer.Id, actor.Id);
        var service = CreateSalesService(context);

        int invoiceNumber = await service.CompleteCreditSaleAsync(
            sale.Id,
            new CreditSaleRequest { ExchangeRate = Rate },
            actingUserId: actor.Id);

        Assert.True(invoiceNumber > 0);
        var persisted = await context.Sales.AsNoTracking().SingleAsync(candidate => candidate.Id == sale.Id);
        Assert.Equal(SaleStatus.Completed, persisted.Status);
        Assert.Equal(invoiceNumber, persisted.InvoiceNumber);

        var receivable = await context.Receivables.AsNoTracking().SingleAsync(candidate => candidate.SaleId == sale.Id);
        Assert.Equal(customer.Id, receivable.CustomerId);
        Assert.Equal(100m, receivable.OriginalUSD);
        Assert.Equal(100m, receivable.BalanceUSD);
        Assert.Equal(5000m, receivable.OriginalBsS);
        Assert.Equal(Rate, receivable.HistoricalRate);
        Assert.Equal(ReceivableStatus.Vigente, receivable.Status);
    }

    [Fact]
    public async Task CompleteCreditSaleAsync_OverLimit_CashierWithoutTokenIsRejected()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = await SeedCustomerAsync(context);
        var cashier = await SeedUserAsync(context, UserRole.Cashier);
        var sale = await SeedPendingSaleAsync(context, customer.Id, cashier.Id);
        var service = CreateSalesService(context);

        var ex = await Assert.ThrowsAsync<CreditOverLimitRequiresAuthorizationException>(() =>
            service.CompleteCreditSaleAsync(
                sale.Id,
                new CreditSaleRequest { ExchangeRate = Rate },
                actingUserId: cashier.Id));

        Assert.Equal(sale.Id, ex.SaleId);
        Assert.Equal(customer.Id, ex.CustomerId);
        Assert.Contains("Crédito insuficiente", ex.Message);
        Assert.Equal(0, await context.Receivables.AsNoTracking().CountAsync());
        Assert.Equal(
            SaleStatus.Pending,
            (await context.Sales.AsNoTracking().SingleAsync(candidate => candidate.Id == sale.Id)).Status);
    }

    [Theory]
    [InlineData(UserRole.Admin)]
    [InlineData(UserRole.Manager)]
    public async Task CompleteCreditSaleAsync_NonOverLimitBlocker_ElevatedRoleIsStillRejected(UserRole role)
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = await SeedCustomerAsync(context, CreditStatus.ManuallyBlocked, creditLimitUsd: 1000m);
        var actor = await SeedUserAsync(context, role);
        var sale = await SeedPendingSaleAsync(context, customer.Id, actor.Id);
        var service = CreateSalesService(context);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CompleteCreditSaleAsync(
                sale.Id,
                new CreditSaleRequest { ExchangeRate = Rate },
                actingUserId: actor.Id));

        Assert.Contains("bloqueado manualmente", ex.Message);
        Assert.Equal(0, await context.Receivables.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task CompleteCreditSaleAsync_OverLimit_UnknownActorFailsClosed()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = await SeedCustomerAsync(context);
        var sale = await SeedPendingSaleAsync(context, customer.Id, cashierId: null);
        var service = CreateSalesService(context);

        await Assert.ThrowsAsync<CreditOverLimitRequiresAuthorizationException>(() =>
            service.CompleteCreditSaleAsync(
                sale.Id,
                new CreditSaleRequest { ExchangeRate = Rate },
                actingUserId: 999));
    }
}
