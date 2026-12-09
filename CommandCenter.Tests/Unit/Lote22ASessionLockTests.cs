using System;
using System.Collections.Generic;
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
/// Lote 22A (S2): toda escritura de pago, incluida la electrónica, toma el lock de la sesión
/// antes de fijar su timestamp, de modo que nunca queda huérfana entre dos cierres.
/// </summary>
public class Lote22ASessionLockTests
{
    private static (SalesService Service, Mock<ICashDrawerService> Drawer) CreateSalesService(
        SalesDbContext context,
        decimal officialRate)
    {
        var drawer = new Mock<ICashDrawerService>();
        drawer.Setup(service => service.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });
        drawer.Setup(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });
        drawer.Setup(service => service.GetActiveSessionHeaderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionHeaderDto { Id = 1, Status = CashDrawerStatus.Open });

        return (CreateSalesService(context, officialRate, drawer.Object), drawer);
    }

    private static SalesService CreateSalesService(
        SalesDbContext context,
        decimal officialRate,
        ICashDrawerService drawer)
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(service => service.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(officialRate);

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

        return new SalesService(
            context,
            inventory.Object,
            new Mock<IDomainEventDispatcher>().Object,
            drawer,
            settings.Object,
            creditService: new CreditService(context));
    }

    private static void SeedElectronicMethod(SalesDbContext context)
        => context.PaymentMethods.Add(
            new PaymentMethod { Id = 3, Name = "Punto de Venta", Currency = "VES", IsCash = false, IsActive = true });

    private static Sale BuildOnHoldSale(int id)
    {
        var sale = new Sale
        {
            Id = id,
            Status = SaleStatus.OnHold,
            TotalUSD = 10m,
            Subtotal = 10m,
            TotalBsS = 300m,
            SubtotalBsS = 300m,
            AppliedRate = 30m,
            ClaimedByUserId = 1,
            ClaimedByUserName = "Cajero",
            ClaimAction = SaleClaimAction.Editing,
            ClaimedAtUtc = DateTime.UtcNow
        };
        sale.Items.Add(new SaleItem
        {
            ProductId = 1,
            ProductName = "Producto",
            Quantity = 1m,
            UnitPrice = 10m,
            UnitPriceBsS = 300m,
            Subtotal = 10m,
            SubtotalBsS = 300m
        });
        return sale;
    }

    [Fact]
    public async Task CompleteSale_ElectronicPayment_AcquiresSessionLockBeforeCreatedAt()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        SeedElectronicMethod(context);
        var sale = new Sale
        {
            Id = 1,
            Status = SaleStatus.Pending,
            TotalUSD = 10m,
            Subtotal = 10m,
            TotalBsS = 300m,
            SubtotalBsS = 300m,
            AppliedRate = 30m
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var (service, drawer) = CreateSalesService(context, officialRate: 30m);
        DateTime? lockedAt = null;
        drawer.Setup(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()))
            .Callback<int, CancellationToken>((_, _) => lockedAt = DateTime.UtcNow)
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        await service.CompleteSaleAsync(sale.Id, 30m, new[] { new PaymentInfo(3, 10m, 0m, null) });

        var payment = await context.SalePayments.AsNoTracking().SingleAsync(candidate => candidate.SaleId == sale.Id);
        Assert.NotNull(lockedAt);
        Assert.True(payment.CreatedAt >= lockedAt!.Value);
        drawer.Verify(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddPaymentToHoldSale_ElectronicTender_AcquiresSessionLockBeforeCreatedAt()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        SeedElectronicMethod(context);
        var sale = BuildOnHoldSale(2);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var (service, drawer) = CreateSalesService(context, officialRate: 30m);
        DateTime? lockedAt = null;
        drawer.Setup(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()))
            .Callback<int, CancellationToken>((_, _) => lockedAt = DateTime.UtcNow)
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        await service.AddPaymentToHoldSaleAsync(sale.Id, new AddPaymentRequestDto
        {
            PaymentMethodId = 3,
            AmountUSD = 5m,
            ExchangeRate = 30m
        }, actingUserId: 1);

        var payment = await context.SalePayments.AsNoTracking().SingleAsync(candidate => candidate.SaleId == sale.Id);
        Assert.NotNull(lockedAt);
        Assert.True(payment.CreatedAt >= lockedAt!.Value);
        Assert.Empty(await context.CashTransactions.AsNoTracking().ToListAsync());
        drawer.Verify(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddPaymentsBatchToHoldSale_ElectronicTenders_AcquireSessionLockBeforeCreatedAt()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        SeedElectronicMethod(context);
        var sale = BuildOnHoldSale(3);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var (service, drawer) = CreateSalesService(context, officialRate: 30m);
        DateTime? lockedAt = null;
        drawer.Setup(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()))
            .Callback<int, CancellationToken>((_, _) => lockedAt = DateTime.UtcNow)
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        await service.AddPaymentsBatchToHoldSaleAsync(sale.Id, new List<AddPaymentRequestDto>
        {
            new() { PaymentMethodId = 3, AmountUSD = 2.50m, ExchangeRate = 30m },
            new() { PaymentMethodId = 3, AmountUSD = 2.50m, ExchangeRate = 30m }
        }, actingUserId: 1);

        var payments = await context.SalePayments.AsNoTracking()
            .Where(candidate => candidate.SaleId == sale.Id)
            .ToListAsync();
        Assert.Equal(2, payments.Count);
        Assert.NotNull(lockedAt);
        Assert.All(payments, payment => Assert.True(payment.CreatedAt >= lockedAt!.Value));
        drawer.Verify(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HoldSale_ElectronicInitialPayment_AcquiresSessionLockBeforeCreatedAt()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        SeedElectronicMethod(context);
        context.Customers.Add(new Customer
        {
            Id = 8,
            CedulaOrRif = "V-55556666",
            Name = "Cliente Hold",
            IsActive = true,
            IsDefault = false
        });

        var sale = new Sale
        {
            Id = 4,
            Status = SaleStatus.Pending,
            TotalUSD = 10m,
            Subtotal = 10m,
            TotalBsS = 300m,
            SubtotalBsS = 300m,
            AppliedRate = 30m
        };
        sale.Items.Add(new SaleItem
        {
            ProductId = 1,
            ProductName = "Producto",
            Quantity = 1m,
            UnitPrice = 10m,
            UnitPriceBsS = 300m,
            Subtotal = 10m,
            SubtotalBsS = 300m
        });
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var (service, drawer) = CreateSalesService(context, officialRate: 30m);
        DateTime? lockedAt = null;
        drawer.Setup(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()))
            .Callback<int, CancellationToken>((_, _) => lockedAt = DateTime.UtcNow)
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var result = await service.HoldSaleAsync(sale.Id, new HoldSaleRequestDto
        {
            CustomerId = 8,
            ExchangeRate = 30m,
            InitialPayment = new AddPaymentRequestDto
            {
                PaymentMethodId = 3,
                AmountUSD = 5m,
                ExchangeRate = 30m
            }
        });

        var payment = await context.SalePayments.AsNoTracking().SingleAsync(candidate => candidate.SaleId == sale.Id);
        Assert.Equal(nameof(SaleStatus.OnHold), result.Status);
        Assert.NotNull(lockedAt);
        Assert.True(payment.CreatedAt >= lockedAt!.Value);
        Assert.Empty(await context.CashTransactions.AsNoTracking().ToListAsync());
        drawer.Verify(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RegisterCreditPayment_ElectronicTender_AcquiresSessionLockBeforeReceivedAtUtc()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        SeedElectronicMethod(context);

        var customer = new Customer
        {
            Id = 5,
            CedulaOrRif = "V-22223333",
            Name = "Cliente Abono",
            IsCreditEnabled = true,
            CreditLimitUSD = 1000m,
            CreditStatus = CreditStatus.Active,
            IsActive = true
        };
        context.Customers.Add(customer);
        var sale = new Sale
        {
            Id = 10,
            CustomerId = customer.Id,
            Status = SaleStatus.Completed,
            InvoiceNumber = 9001,
            Date = DateTime.UtcNow.AddDays(-1),
            AppliedRate = 30m,
            TotalUSD = 20m,
            TotalBsS = 600m
        };
        context.Sales.Add(sale);
        context.Receivables.Add(new Receivable
        {
            Id = 20,
            SaleId = sale.Id,
            CustomerId = customer.Id,
            OriginalUSD = 20m,
            BalanceUSD = 20m,
            OriginalBsS = 600m,
            HistoricalRate = 30m,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-1),
            DueDateUtc = DateTime.UtcNow.AddDays(10),
            Status = ReceivableStatus.Vigente
        });
        await context.SaveChangesAsync();

        var (service, drawer) = CreateSalesService(context, officialRate: 30m);
        DateTime? lockedAt = null;
        drawer.Setup(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()))
            .Callback<int, CancellationToken>((_, _) => lockedAt = DateTime.UtcNow)
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        await service.RegisterCreditPaymentAsync(new CreditPaymentRequest
        {
            CustomerId = customer.Id,
            AmountUSD = 20m,
            PaymentMethodId = 3
        });

        var payment = await context.ReceivablePayments.AsNoTracking().SingleAsync();
        Assert.NotNull(lockedAt);
        Assert.True(payment.ReceivedAtUtc >= lockedAt!.Value);
        Assert.Empty(await context.CashTransactions.AsNoTracking().ToListAsync());
        drawer.Verify(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task VoidCreditPayment_ElectronicTender_AcquiresSessionLockBeforeVoidTimestamp()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        SeedElectronicMethod(context);

        var customer = new Customer
        {
            Id = 6,
            CedulaOrRif = "V-33334444",
            Name = "Cliente Anulación",
            IsCreditEnabled = true,
            CreditLimitUSD = 1000m,
            CreditStatus = CreditStatus.Active,
            IsActive = true
        };
        context.Customers.Add(customer);
        var sale = new Sale
        {
            Id = 11,
            CustomerId = customer.Id,
            Status = SaleStatus.Completed,
            InvoiceNumber = 9002,
            Date = DateTime.UtcNow.AddDays(-1),
            AppliedRate = 30m,
            TotalUSD = 20m,
            TotalBsS = 600m
        };
        context.Sales.Add(sale);
        var receivable = new Receivable
        {
            Id = 21,
            SaleId = sale.Id,
            CustomerId = customer.Id,
            OriginalUSD = 20m,
            BalanceUSD = 0m,
            OriginalBsS = 600m,
            HistoricalRate = 30m,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-1),
            DueDateUtc = DateTime.UtcNow.AddDays(10),
            Status = ReceivableStatus.Pagada
        };
        context.Receivables.Add(receivable);
        var payment = new ReceivablePayment
        {
            Id = 31,
            CustomerId = customer.Id,
            PaymentMethodId = 3,
            AmountUSD = 20m,
            AmountBsS = 600m,
            PaymentRate = 30m,
            ReceivedAtUtc = DateTime.UtcNow.AddHours(-1)
        };
        context.ReceivablePayments.Add(payment);
        context.CreditPaymentAllocations.Add(new CreditPaymentAllocation
        {
            ReceivablePaymentId = payment.Id,
            ReceivableId = receivable.Id,
            AmountUSD = 20m,
            AmountBsS = 600m
        });
        await context.SaveChangesAsync();

        var (service, drawer) = CreateSalesService(context, officialRate: 30m);
        DateTime? lockedAt = null;
        drawer.Setup(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()))
            .Callback<int, CancellationToken>((_, _) => lockedAt = DateTime.UtcNow)
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        await service.VoidCreditPaymentAsync(payment.Id, "Error de captura", actingUserId: 1);

        var voided = await context.ReceivablePayments.AsNoTracking().SingleAsync(candidate => candidate.Id == payment.Id);
        Assert.True(voided.IsVoided);
        Assert.NotNull(lockedAt);
        Assert.True(voided.VoidedAtUtc >= lockedAt);
        drawer.Verify(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task VoidCreditPayment_ElectronicTender_WithoutOpenSession_AllowsVoidWithoutLock()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        SeedElectronicMethod(context);

        var customer = new Customer
        {
            Id = 6,
            CedulaOrRif = "V-33334444",
            Name = "Cliente Anulación Sin Sesión",
            IsCreditEnabled = true,
            CreditLimitUSD = 1000m,
            CreditStatus = CreditStatus.Active,
            IsActive = true
        };
        context.Customers.Add(customer);
        var sale = new Sale
        {
            Id = 11,
            CustomerId = customer.Id,
            Status = SaleStatus.Completed,
            InvoiceNumber = 9002,
            Date = DateTime.UtcNow.AddDays(-1),
            AppliedRate = 30m,
            TotalUSD = 20m,
            TotalBsS = 600m
        };
        context.Sales.Add(sale);
        var receivable = new Receivable
        {
            Id = 21,
            SaleId = sale.Id,
            CustomerId = customer.Id,
            OriginalUSD = 20m,
            BalanceUSD = 0m,
            OriginalBsS = 600m,
            HistoricalRate = 30m,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-1),
            DueDateUtc = DateTime.UtcNow.AddDays(10),
            Status = ReceivableStatus.Pagada
        };
        context.Receivables.Add(receivable);
        var payment = new ReceivablePayment
        {
            Id = 31,
            CustomerId = customer.Id,
            PaymentMethodId = 3,
            AmountUSD = 20m,
            AmountBsS = 600m,
            PaymentRate = 30m,
            ReceivedAtUtc = DateTime.UtcNow.AddHours(-1)
        };
        context.ReceivablePayments.Add(payment);
        context.CreditPaymentAllocations.Add(new CreditPaymentAllocation
        {
            ReceivablePaymentId = payment.Id,
            ReceivableId = receivable.Id,
            AmountUSD = 20m,
            AmountBsS = 600m
        });
        await context.SaveChangesAsync();

        var (service, drawer) = CreateSalesService(context, officialRate: 30m);
        drawer.Setup(service => service.GetActiveSessionHeaderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((CashDrawerSessionHeaderDto?)null);

        await service.VoidCreditPaymentAsync(payment.Id, "Error de captura", actingUserId: 1);

        var voided = await context.ReceivablePayments.AsNoTracking().SingleAsync(candidate => candidate.Id == payment.Id);
        Assert.True(voided.IsVoided);
        Assert.NotNull(voided.VoidedAtUtc);
        drawer.Verify(
            service => service.LockOpenSessionForWriteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
        drawer.Verify(
            service => service.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task VoidCreditPayment_CashTender_WithoutOpenSession_RejectsBeforeMutation()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();

        var customer = new Customer
        {
            Id = 9,
            CedulaOrRif = "V-66667777",
            Name = "Cliente Anulación Efectivo",
            IsCreditEnabled = true,
            CreditLimitUSD = 1000m,
            CreditStatus = CreditStatus.Active,
            IsActive = true
        };
        context.Customers.Add(customer);
        var sale = new Sale
        {
            Id = 13,
            CustomerId = customer.Id,
            Status = SaleStatus.Completed,
            InvoiceNumber = 9004,
            Date = DateTime.UtcNow.AddDays(-1),
            AppliedRate = 30m,
            TotalUSD = 20m,
            TotalBsS = 600m
        };
        context.Sales.Add(sale);
        var receivable = new Receivable
        {
            Id = 23,
            SaleId = sale.Id,
            CustomerId = customer.Id,
            OriginalUSD = 20m,
            BalanceUSD = 10m,
            OriginalBsS = 600m,
            HistoricalRate = 30m,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-1),
            DueDateUtc = DateTime.UtcNow.AddDays(10),
            Status = ReceivableStatus.Parcial
        };
        context.Receivables.Add(receivable);
        var cashTransaction = new CashTransaction
        {
            Id = 41,
            SessionId = 1,
            Type = CashTransactionType.Income,
            Source = CashTransactionSource.CreditPayment,
            AmountUsd = 10m,
            AmountLocal = 300m,
            ExchangeRate = 30m,
            IsPhysicalCash = true,
            CurrencyCode = "Bs.S",
            PaymentMethodId = 1,
            TransactionTime = DateTime.UtcNow.AddHours(-1),
            Description = "Abono efectivo"
        };
        context.CashTransactions.Add(cashTransaction);
        var payment = new ReceivablePayment
        {
            Id = 33,
            CustomerId = customer.Id,
            PaymentMethodId = 1,
            CashTransactionId = cashTransaction.Id,
            AmountUSD = 10m,
            AmountBsS = 300m,
            PaymentRate = 30m,
            ReceivedAtUtc = DateTime.UtcNow.AddHours(-1)
        };
        context.ReceivablePayments.Add(payment);
        context.CreditPaymentAllocations.Add(new CreditPaymentAllocation
        {
            ReceivablePaymentId = payment.Id,
            ReceivableId = receivable.Id,
            AmountUSD = 10m,
            AmountBsS = 300m
        });
        await context.SaveChangesAsync();

        var (service, drawer) = CreateSalesService(context, officialRate: 30m);
        drawer.Setup(service => service.GetActiveSessionHeaderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((CashDrawerSessionHeaderDto?)null);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.VoidCreditPaymentAsync(payment.Id, "Error de captura", actingUserId: 1));
        Assert.Contains("sesión de caja abierta", exception.Message, StringComparison.OrdinalIgnoreCase);

        var persistedPayment = await context.ReceivablePayments.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == payment.Id);
        Assert.False(persistedPayment.IsVoided);
        Assert.Null(persistedPayment.VoidedAtUtc);
        Assert.Null(persistedPayment.VoidReason);

        var persistedReceivable = await context.Receivables.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == receivable.Id);
        Assert.Equal(10m, persistedReceivable.BalanceUSD);
        Assert.Equal(ReceivableStatus.Parcial, persistedReceivable.Status);

        Assert.Equal(1, await context.CashTransactions.AsNoTracking().CountAsync());
        drawer.Verify(
            service => service.LockOpenSessionForWriteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
        drawer.Verify(
            service => service.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RegisterCreditPayment_ElectronicTender_AfterClosure_IsAnchoredToTheNewSession()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        SeedElectronicMethod(context);

        var drawer = new CashDrawerService(context);
        var firstSession = await drawer.OpenSessionAsync(1000m, 30m);
        context.DailyClosures.Add(new DailyClosure
        {
            SessionId = firstSession.Id,
            ClosureDate = DateTime.UtcNow,
            ExchangeRate = 30m
        });
        await context.SaveChangesAsync();
        var closed = await drawer.CloseSessionAsync(1000m, 30m);
        Assert.Equal(CashDrawerStatus.Closed, closed.Status);

        var customer = new Customer
        {
            Id = 7,
            CedulaOrRif = "V-44445555",
            Name = "Cliente Post Cierre",
            IsCreditEnabled = true,
            CreditLimitUSD = 1000m,
            CreditStatus = CreditStatus.Active,
            IsActive = true
        };
        context.Customers.Add(customer);
        var sale = new Sale
        {
            Id = 12,
            CustomerId = customer.Id,
            Status = SaleStatus.Completed,
            InvoiceNumber = 9003,
            Date = DateTime.UtcNow.AddDays(-1),
            AppliedRate = 30m,
            TotalUSD = 20m,
            TotalBsS = 600m
        };
        context.Sales.Add(sale);
        context.Receivables.Add(new Receivable
        {
            Id = 22,
            SaleId = sale.Id,
            CustomerId = customer.Id,
            OriginalUSD = 20m,
            BalanceUSD = 20m,
            OriginalBsS = 600m,
            HistoricalRate = 30m,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-1),
            DueDateUtc = DateTime.UtcNow.AddDays(10),
            Status = ReceivableStatus.Vigente
        });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context, officialRate: 30m, drawer);

        await service.RegisterCreditPaymentAsync(new CreditPaymentRequest
        {
            CustomerId = customer.Id,
            AmountUSD = 20m,
            PaymentMethodId = 3
        });

        var payment = await context.ReceivablePayments.AsNoTracking().SingleAsync();
        var newSession = await context.CashDrawerSessions.AsNoTracking()
            .SingleAsync(candidate => candidate.Status == CashDrawerStatus.Open);

        Assert.NotEqual(firstSession.Id, newSession.Id);
        Assert.True(payment.ReceivedAtUtc >= closed.ClosedAt!.Value);
        Assert.True(payment.ReceivedAtUtc >= newSession.OpenedAt,
            $"El abono electrónico quedó huérfano: received={payment.ReceivedAtUtc:O}, opened={newSession.OpenedAt:O}.");
    }
}
