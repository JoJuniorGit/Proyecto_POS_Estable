using CommandCenter.Tests.Builders;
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
using SalesService = Sales.Module.Services.SalesService;

namespace CommandCenter.Tests.Unit;

public class CreditPaymentWalletDustTests
{
    private static (SalesService Service, Mock<ICashDrawerService> CashDrawer) CreateCreditHarness(
        SalesDbContext context,
        decimal bcvRate)
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(bcvRate);

        var cashDrawer = new Mock<ICashDrawerService>();
        cashDrawer.Setup(d => d.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

        var customerCreditService = new CustomerCreditService(context, cashDrawer.Object, inventory.Object);
        var service = new SalesService(
            context,
            inventory.Object,
            Mock.Of<IDomainEventDispatcher>(),
            cashDrawer.Object,
            settings.Object,
            creditService: new CreditService(context),
            customerCreditService: customerCreditService);

        return (service, cashDrawer);
    }

    private static async Task<Customer> SeedCreditCustomerAsync(SalesDbContext context)
    {
        var customer = new Customer
        {
            CedulaOrRif = "V-" + Guid.NewGuid().ToString("N")[..8],
            Name = "Cliente Billetera Dust",
            IsCreditEnabled = true,
            CreditLimitUSD = 1000m,
            PaymentTermDays = 30,
            CreditGraceDays = 0,
            CreditStatus = CreditStatus.Active,
            IsActive = true
        };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        return customer;
    }

    private static async Task<Receivable> SeedReceivableAsync(
        SalesDbContext context,
        int customerId,
        decimal balanceUsd,
        decimal historicalRate,
        int invoiceNumber)
    {
        var sale = new Sale
        {
            CustomerId = customerId,
            Status = SaleStatus.Completed,
            InvoiceNumber = invoiceNumber,
            Date = DateTime.UtcNow,
            AppliedRate = historicalRate,
            TotalUSD = balanceUsd,
            TotalBsS = Math.Round(balanceUsd * historicalRate, 2, MidpointRounding.AwayFromZero)
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var receivable = new Receivable
        {
            SaleId = sale.Id,
            CustomerId = customerId,
            OriginalUSD = balanceUsd,
            BalanceUSD = balanceUsd,
            OriginalBsS = Math.Round(balanceUsd * historicalRate, 2, MidpointRounding.AwayFromZero),
            HistoricalRate = historicalRate,
            IssuedAtUtc = DateTime.UtcNow,
            DueDateUtc = DateTime.UtcNow.AddDays(15),
            Status = ReceivableStatus.Vigente
        };
        context.Receivables.Add(receivable);
        await context.SaveChangesAsync();
        return receivable;
    }

    [Fact]
    public async Task RegisterCreditPaymentAsync_BolivaresWalletExceedingDebtByDust_DebitsExactTrimmedAmount()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var customer = await SeedCreditCustomerAsync(context);
        const decimal rate = 60m;

        // Deuda = 10.0000 USD (600.00 Bs.S). El cliente envía 600.20 Bs.S desde Saldo a Favor VES:
        // equivale a 10.0033 USD (polvo de 0.0033 USD <= 0.005 USD). El débito al bolsillo debe
        // ajustarse exactamente a 600.00 Bs.S, sin sobre-debitar los 0.20 Bs.S del polvo.
        var receivable = await SeedReceivableAsync(context, customer.Id, balanceUsd: 10.0000m, historicalRate: rate, invoiceNumber: 8101);
        context.CustomerCreditLots.Add(new CustomerCreditLot
        {
            ReceiptNumber = "ADV-DUST-1",
            CustomerId = customer.Id,
            Currency = "VES",
            OriginalAmount = 1000.00m,
            RemainingAmount = 1000.00m,
            ExchangeRateAtCreation = rate,
            Status = CustomerCreditLotStatus.Active,
            CreatedByUserId = 1,
            CreatedAtUtc = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        var (service, _) = CreateCreditHarness(context, bcvRate: rate);

        var result = await service.RegisterCreditPaymentAsync(new CreditPaymentRequest
        {
            CustomerId = customer.Id,
            AmountLocal = 600.20m,
            CustomerCreditCurrency = "VES"
        });

        Assert.Equal(10.0000m, result.AmountUSD);
        Assert.Equal(600.00m, result.AmountBsS);

        var movement = await context.CustomerCreditMovements
            .AsNoTracking()
            .SingleAsync(m => m.MovementType == CustomerCreditMovementType.CxcConsumption);
        Assert.Equal(-600.00m, movement.AmountSigned);
        Assert.Equal("VES", movement.Currency);
        Assert.Equal(result.PaymentId, movement.RelatedReceivablePaymentId);

        var lot = await context.CustomerCreditLots.AsNoTracking().SingleAsync();
        Assert.Equal(400.00m, lot.RemainingAmount);

        var payment = await context.ReceivablePayments.AsNoTracking().SingleAsync();
        Assert.Equal(10.0000m, payment.AmountUSD);
        Assert.Equal(600.00m, payment.AmountBsS);

        var updatedReceivable = await context.Receivables.AsNoTracking().SingleAsync(r => r.Id == receivable.Id);
        Assert.Equal(0m, updatedReceivable.BalanceUSD);
        Assert.Equal(ReceivableStatus.Pagada, updatedReceivable.Status);
    }

    [Fact]
    public async Task RegisterCreditPaymentAsync_MixedCashAndBolivaresWalletWithDust_DebitsExactTrimmedAllocation()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var customer = await SeedCreditCustomerAsync(context);
        const decimal rate = 60m;

        // Deuda = 19.9980 USD. Primer tender: $10.00 efectivo USD; segundo tender: 600.00 Bs.S
        // (10.0000 USD) de Saldo a Favor VES. Total = 20.0000 USD (polvo 0.0020 <= 0.005).
        // La asignación restante exacta es 9.9980 USD = 599.88 Bs.S; el débito al bolsillo debe ser 599.88 Bs.S.
        var receivable = await SeedReceivableAsync(context, customer.Id, balanceUsd: 19.9980m, historicalRate: rate, invoiceNumber: 8102);
        context.CustomerCreditLots.Add(new CustomerCreditLot
        {
            ReceiptNumber = "ADV-DUST-2",
            CustomerId = customer.Id,
            Currency = "VES",
            OriginalAmount = 1000.00m,
            RemainingAmount = 1000.00m,
            ExchangeRateAtCreation = rate,
            Status = CustomerCreditLotStatus.Active,
            CreatedByUserId = 1,
            CreatedAtUtc = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        var (service, _) = CreateCreditHarness(context, bcvRate: rate);

        var result = await service.RegisterCreditPaymentAsync(new CreditPaymentRequest
        {
            CustomerId = customer.Id,
            Payments = new List<CreditPaymentMethodLineRequest>
            {
                new() { PaymentMethodId = 1, AmountUSD = 10.00m },
                new() { CustomerCreditCurrency = "VES", AmountLocal = 600.00m }
            }
        });

        Assert.Equal(19.9980m, result.AmountUSD);
        Assert.Equal(1199.88m, result.AmountBsS);

        var movement = await context.CustomerCreditMovements
            .AsNoTracking()
            .SingleAsync(m => m.MovementType == CustomerCreditMovementType.CxcConsumption);
        Assert.Equal(-599.88m, movement.AmountSigned);

        var lot = await context.CustomerCreditLots.AsNoTracking().SingleAsync();
        Assert.Equal(400.12m, lot.RemainingAmount);

        var updatedReceivable = await context.Receivables.AsNoTracking().SingleAsync(r => r.Id == receivable.Id);
        Assert.Equal(0m, updatedReceivable.BalanceUSD);
        Assert.Equal(ReceivableStatus.Pagada, updatedReceivable.Status);
    }

    [Fact]
    public async Task RegisterCreditPaymentAsync_CommercialLocalTenderWithDust_RecomputesExplicitLocalAmount()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var customer = await SeedCreditCustomerAsync(context);
        const decimal rate = 60m;

        // Deuda = 10.0000 USD (600.00 Bs.S). Tender no-cash (Pago Móvil Id=4) con AmountLocal = 600.20 Bs.S
        // (polvo 0.0033 USD <= 0.005). El monto local persistido debe recortarse a 600.00 Bs.S.
        await SeedReceivableAsync(context, customer.Id, balanceUsd: 10.0000m, historicalRate: rate, invoiceNumber: 8103);
        var (service, _) = CreateCreditHarness(context, bcvRate: rate);

        var result = await service.RegisterCreditPaymentAsync(new CreditPaymentRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = 4,
            AmountLocal = 600.20m
        });

        Assert.Equal(10.0000m, result.AmountUSD);
        Assert.Equal(600.00m, result.AmountBsS);

        var payment = await context.ReceivablePayments.AsNoTracking().SingleAsync();
        Assert.Equal(10.0000m, payment.AmountUSD);
        Assert.Equal(600.00m, payment.AmountBsS);
    }
}
