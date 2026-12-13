using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.TestHelpers;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Core.Events;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;
using SalesService = Sales.Module.Services.SalesService;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// T3b2 (F2b, Paso 11/12, S5/S7): anulación de venta a crédito SIN abonos. La anulación simple
/// solo procede sin movimientos de cartera (restituye stock y cupo, cero caja). Las devoluciones
/// CxC viven en el motor general de devoluciones (SalesReturnCashRefundTests).
/// </summary>
public class CreditReturnTests
{
    // ---------------------------------------------------------------- anulación sin abonos

    [Fact]
    public async Task CancelCreditSale_WithoutPayments_RestocksAllItemsCancelsSaleAndRestoresCredit()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = await SeedCustomerAsync(context, creditLimitUsd: 200m);
        var (sale, receivable) = await SeedCreditSaleAsync(
            context,
            customer.Id,
            rate: 50m,
            (101, "Harina Pan", 2m, 25m, 2500m),
            (102, "Arroz", 1m, 50m, 2500m));
        var (service, inventory, _) = CreateHarness(context);
        var stockRequests = CaptureStockRequests(inventory);

        var result = await service.CancelCreditSaleAsync(sale.Id, "Anulación autorizada por el cliente", actingUserId: 7);

        Assert.Equal(sale.Id, result.SaleId);
        Assert.Equal(receivable.Id, result.ReceivableId);
        Assert.Equal(customer.Id, result.CustomerId);
        Assert.Equal(100.0000m, result.CancelledOriginalUSD);
        Assert.Equal(ReceivableStatus.Anulada, result.Status);
        Assert.Equal(SaleStatus.Cancelled, result.SaleStatus);
        Assert.Equal("Anulación autorizada por el cliente", result.Reason);

        var persistedSale = await context.Sales.AsNoTracking().FirstAsync(candidate => candidate.Id == sale.Id);
        Assert.Equal(SaleStatus.Cancelled, persistedSale.Status);
        Assert.NotNull(persistedSale.CancelledAtUtc);

        var persistedReceivable = await context.Receivables.AsNoTracking().FirstAsync(candidate => candidate.Id == receivable.Id);
        Assert.Equal(ReceivableStatus.Anulada, persistedReceivable.Status);
        Assert.Equal(0m, persistedReceivable.BalanceUSD);

        // Restitución completa del stock por el camino de inventario, con motivo Return.
        Assert.Equal(2, stockRequests.Count);
        Assert.Contains(
            stockRequests,
            request => request.ProductId == 101
                && request.QuantityChange == 2m
                && request.SaleId == sale.Id
                && request.OriginType == StockMovementOriginType.System
                && request.ReasonCode == StockMovementReason.Return);
        Assert.Contains(
            stockRequests,
            request => request.ProductId == 102
                && request.QuantityChange == 1m
                && request.ReasonCode == StockMovementReason.Return);

        // Cero movimiento de caja: la anulación sin abonos no genera salidas inexistentes.
        Assert.Empty(await context.CashTransactions.AsNoTracking().ToListAsync());

        // Cupo restituido implícitamente (la obligación anulada deja de computar deuda).
        var profile = await new CreditService(context).GetCreditProfileAsync(customer.Id);
        Assert.Equal(0m, profile.CurrentDebtUSD);
        Assert.Equal(200m, profile.AvailableCreditUSD);
    }

    [Fact]
    public async Task CancelCreditSale_WithPayments_IsBlockedWithoutMovement()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = await SeedCustomerAsync(context);
        var (sale, receivable) = await SeedCreditSaleAsync(context, customer.Id, rate: 50m, (101, "Cemento", 1m, 100m, 5000m));
        await SeedCreditPaymentAsync(context, receivable, amountUsd: 40m, paymentRate: 60m);
        var (service, inventory, _) = CreateHarness(context);
        var stockRequests = CaptureStockRequests(inventory);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CancelCreditSaleAsync(sale.Id, "Intento con abonos", actingUserId: 7));

        Assert.Contains("abonos", ex.Message);
        Assert.Empty(stockRequests);
        Assert.Empty(await context.CashTransactions.AsNoTracking().ToListAsync());
        Assert.Equal(SaleStatus.Completed, (await context.Sales.AsNoTracking().FirstAsync(candidate => candidate.Id == sale.Id)).Status);

        var persistedReceivable = await context.Receivables.AsNoTracking().FirstAsync(candidate => candidate.Id == receivable.Id);
        Assert.Equal(ReceivableStatus.Parcial, persistedReceivable.Status);
        Assert.Equal(60.0000m, persistedReceivable.BalanceUSD);
    }

    [Fact]
    public async Task CancelCreditSale_MixedSaleWithInitialPaymentOnly_IsBlockedBecauseMoneyWasCollected()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = await SeedCustomerAsync(context);
        await SeedPaymentMethodsAsync(context);
        // Venta mixta: 100 USD totales con pago inicial de 40 USD; la obligación financia 60 USD.
        var (sale, receivable) = await SeedCreditSaleAsync(context, customer.Id, rate: 50m, (101, "Cemento", 1m, 100m, 5000m));
        await SeedMixedCreditSaleAsync(context, sale, receivable, rate: 50m, initialPaymentUsd: 40m, initialPaymentMethodId: 2);
        var (service, inventory, _) = CreateHarness(context);
        var stockRequests = CaptureStockRequests(inventory);

        // El pago inicial es dinero real: sin abonos imputados la anulación simple igual queda
        // bloqueada porque "cero movimiento de caja" solo es válido cuando NADA se pagó.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CancelCreditSaleAsync(sale.Id, "Intento de anulación con pago inicial", actingUserId: 7));

        Assert.Contains("pago inicial", ex.Message);
        Assert.Contains("flujo de devolución", ex.Message);
        Assert.Empty(stockRequests);
        Assert.Empty(await context.CashTransactions.AsNoTracking().ToListAsync());
        Assert.Equal(SaleStatus.Completed, (await context.Sales.AsNoTracking().FirstAsync(candidate => candidate.Id == sale.Id)).Status);

        var persistedReceivable = await context.Receivables.AsNoTracking().FirstAsync(candidate => candidate.Id == receivable.Id);
        Assert.Equal(ReceivableStatus.Vigente, persistedReceivable.Status);
        Assert.Equal(60.0000m, persistedReceivable.OriginalUSD);
        Assert.Equal(60.0000m, persistedReceivable.BalanceUSD);
    }

    [Fact]
    public async Task CancelCreditSale_WithoutReceivableOrUnknownSale_IsRejected()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = await SeedCustomerAsync(context);
        var cashSale = new Sale
        {
            CustomerId = customer.Id,
            Status = SaleStatus.Completed,
            InvoiceNumber = 7100,
            Date = DateTime.UtcNow,
            AppliedRate = 50m,
            TotalUSD = 10m,
            TotalBsS = 500m
        };
        context.Sales.Add(cashSale);
        await context.SaveChangesAsync();
        var (service, _, _) = CreateHarness(context);

        var noReceivable = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CancelCreditSaleAsync(cashSale.Id, null));
        Assert.Contains("cuenta por cobrar", noReceivable.Message);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.CancelCreditSaleAsync(999999, null));
    }
    // ---------------------------------------------------------------- endpoints

    [Fact]
    public async Task CreditCancelEndpoint_ForwardsReasonAndMapsNotFound()
    {
        var salesService = new Mock<ISalesService>();
        salesService
            .Setup(service => service.CancelCreditSaleAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreditCancelResultDto { SaleId = 5, ReceivableId = 9, Status = ReceivableStatus.Anulada, SaleStatus = SaleStatus.Cancelled });

        var controller = CreateController(salesService.Object, "12", "Admin");

        var ok = await controller.CancelCreditSaleAsync(5, new CreditCancelRequest { Reason = "Devolución total" }, CancellationToken.None);
        Assert.IsType<OkObjectResult>(ok.Result);

        salesService.Verify(
            service => service.CancelCreditSaleAsync(5, "Devolución total", 12, It.IsAny<CancellationToken>()),
            Times.Once);

        salesService
            .Setup(service => service.CancelCreditSaleAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KeyNotFoundException("Venta 404 no encontrada."));

        var missing = await controller.CancelCreditSaleAsync(404, new CreditCancelRequest(), CancellationToken.None);
        Assert.IsType<NotFoundObjectResult>(missing.Result);
    }
    // ---------------------------------------------------------------- harness

    private static (SalesService Service, Mock<IInventoryService> Inventory, Mock<ICashDrawerService> CashDrawer) CreateHarness(
        SalesDbContext context,
        decimal bcvRate = 60m,
        decimal drawerBalance = 1_000_000m,
        IMonetaryProfileService? monetaryProfileService = null)
    {
        var inventory = new Mock<IInventoryService>();
        inventory
            .Setup(inventoryService => inventoryService.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(bcvRate);
        inventory
            .Setup(inventoryService => inventoryService.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SaleProductInfoDto>());
        inventory
            .Setup(inventoryService => inventoryService.UpdateStockBatchAsync(It.IsAny<IEnumerable<StockDeductionRequest>>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var mediator = new Mock<IDomainEventDispatcher>();
        var cashDrawer = new Mock<ICashDrawerService>();
        cashDrawer
            .Setup(drawer => drawer.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });
        // El reembolso físico valida liquidez en la gaveta de su moneda: el harness simula fondo
        // suficiente para aislar la lógica de devolución.
        cashDrawer
            .Setup(drawer => drawer.GetPhysicalBalanceAsync(It.IsAny<int>(), It.IsAny<PettyCashCurrency>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(drawerBalance);
        var settings = new Mock<ISystemSettingsService>();

        var service = new SalesService(
            context,
            inventory.Object,
            mediator.Object,
            cashDrawer.Object,
            settings.Object,
            creditService: new CreditService(context),
            monetaryProfileService: monetaryProfileService);

        return (service, inventory, cashDrawer);
    }

    private static List<StockDeductionRequest> CaptureStockRequests(Mock<IInventoryService> inventory)
    {
        var captured = new List<StockDeductionRequest>();
        inventory
            .Setup(inventoryService => inventoryService.UpdateStockBatchAsync(It.IsAny<IEnumerable<StockDeductionRequest>>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<StockDeductionRequest>, string?, bool, CancellationToken>((items, _, _, _) => captured.AddRange(items))
            .Returns(Task.CompletedTask);
        return captured;
    }

    private static SalesController CreateController(ISalesService salesService, string userId, string role)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(service => service.UserId).Returns(userId);

        var controller = new SalesController(salesService, currentUser.Object);
        var claims = new List<System.Security.Claims.Claim>
        {
            new(System.Security.Claims.ClaimTypes.NameIdentifier, userId),
            new(System.Security.Claims.ClaimTypes.Role, role)
        };
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(claims, "mock"));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = user }
        };
        return controller;
    }

    private static async Task<Customer> SeedCustomerAsync(SalesDbContext context, decimal creditLimitUsd = 1000m)
    {
        var customer = new Customer
        {
            CedulaOrRif = "V-" + Guid.NewGuid().ToString("N")[..8],
            Name = "Cliente Devoluciones CxC",
            IsCreditEnabled = true,
            CreditLimitUSD = creditLimitUsd,
            PaymentTermDays = 30,
            CreditGraceDays = 3,
            CreditStatus = CreditStatus.Active,
            IsActive = true
        };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        return customer;
    }

    private static int _invoiceSequence = 8100;

    private static async Task<(Sale Sale, Receivable Receivable)> SeedCreditSaleAsync(
        SalesDbContext context,
        int customerId,
        decimal rate,
        params (int ProductId, string Name, decimal Quantity, decimal UnitPriceUsd, decimal SubtotalBsS)[] items)
    {
        var sale = new Sale
        {
            CustomerId = customerId,
            Status = SaleStatus.Completed,
            InvoiceNumber = System.Threading.Interlocked.Increment(ref _invoiceSequence),
            Date = DateTime.UtcNow,
            AppliedRate = rate,
            DeliveryStatus = SaleDeliveryStatus.Delivered
        };

        decimal subtotalUsd = 0m;
        decimal totalUsd = 0m;
        decimal totalBsS = 0m;
        foreach (var item in items)
        {
            decimal lineUsd = Math.Round(item.UnitPriceUsd * item.Quantity, 4, MidpointRounding.AwayFromZero);
            sale.Items.Add(new SaleItem
            {
                ProductId = item.ProductId,
                ProductName = item.Name,
                Quantity = item.Quantity,
                UnitPrice = item.UnitPriceUsd,
                Subtotal = lineUsd,
                UnitPriceBsS = Math.Round(item.UnitPriceUsd * rate, 4, MidpointRounding.AwayFromZero),
                SubtotalBsS = item.SubtotalBsS
            });
            subtotalUsd += lineUsd;
            totalUsd += Math.Round(item.UnitPriceUsd * item.Quantity, 2, MidpointRounding.AwayFromZero);
            totalBsS += item.SubtotalBsS;
        }

        sale.Subtotal = Math.Round(subtotalUsd, 4, MidpointRounding.AwayFromZero);
        sale.TotalUSD = Math.Round(totalUsd, 2, MidpointRounding.AwayFromZero);
        sale.TotalBsS = Math.Round(totalBsS, 2, MidpointRounding.AwayFromZero);

        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        decimal originalUsd = Math.Round(
            items.Sum(item => PricingCalculator.ToUSD(item.SubtotalBsS, rate, 4)),
            4,
            MidpointRounding.AwayFromZero);
        var receivable = new Receivable
        {
            SaleId = sale.Id,
            CustomerId = customerId,
            OriginalUSD = originalUsd,
            BalanceUSD = originalUsd,
            OriginalBsS = sale.TotalBsS,
            HistoricalRate = rate,
            IssuedAtUtc = DateTime.UtcNow,
            DueDateUtc = DateTime.UtcNow.AddDays(10),
            Status = ReceivableStatus.Vigente
        };
        context.Receivables.Add(receivable);
        await context.SaveChangesAsync();

        return (sale, receivable);
    }

    private static async Task SeedSalePaymentAsync(
        SalesDbContext context,
        int saleId,
        decimal amountUsd,
        decimal amountBsS,
        decimal exchangeRate,
        int paymentMethodId,
        DateTime? createdAtUtc = null)
    {
        context.SalePayments.Add(new SalePayment
        {
            SaleId = saleId,
            PaymentMethodId = paymentMethodId,
            Amount = amountUsd,
            AmountBsS = amountBsS,
            ExchangeRate = exchangeRate,
            CreatedAt = createdAtUtc ?? DateTime.UtcNow
        });
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// Convierte la venta sembrada en MIXTA (S2): registra el pago inicial (SalePayment, igual que
    /// el checkout) y deja la obligación financiando solo el remanente no cubierto.
    /// </summary>
    private static async Task SeedMixedCreditSaleAsync(
        SalesDbContext context,
        Sale sale,
        Receivable receivable,
        decimal rate,
        decimal initialPaymentUsd,
        int initialPaymentMethodId)
    {
        decimal initialPaymentBsS = Math.Round(initialPaymentUsd * rate, 2, MidpointRounding.AwayFromZero);
        await SeedSalePaymentAsync(
            context,
            sale.Id,
            initialPaymentUsd,
            initialPaymentBsS,
            rate,
            initialPaymentMethodId,
            createdAtUtc: DateTime.UtcNow.AddMinutes(-5));

        decimal financedUsd = Math.Round(receivable.OriginalUSD - initialPaymentUsd, 4, MidpointRounding.AwayFromZero);
        receivable.OriginalUSD = financedUsd;
        receivable.BalanceUSD = financedUsd;
        receivable.OriginalBsS = Math.Round(sale.TotalBsS - initialPaymentBsS, 2, MidpointRounding.AwayFromZero);
        await context.SaveChangesAsync();
    }

    private static async Task SeedCreditPaymentAsync(
        SalesDbContext context,
        Receivable receivable,
        decimal amountUsd,
        decimal paymentRate,
        int paymentMethodId = 1,
        DateTime? receivedAtUtc = null)
    {
        decimal amountBsS = Math.Round(amountUsd * paymentRate, 2, MidpointRounding.AwayFromZero);
        decimal historicalBsS = Math.Round(amountUsd * receivable.HistoricalRate, 2, MidpointRounding.AwayFromZero);

        var payment = new ReceivablePayment
        {
            CustomerId = receivable.CustomerId,
            AmountUSD = amountUsd,
            AmountBsS = amountBsS,
            PaymentRate = paymentRate,
            FxDifferenceBsS = amountBsS - historicalBsS,
            PaymentMethodId = paymentMethodId,
            ReceivedAtUtc = receivedAtUtc ?? DateTime.UtcNow
        };
        payment.Allocations.Add(new CreditPaymentAllocation
        {
            ReceivableId = receivable.Id,
            AmountUSD = amountUsd,
            AmountBsS = amountBsS,
            FxDifferenceBsS = amountBsS - historicalBsS
        });
        context.ReceivablePayments.Add(payment);

        var tracked = await context.Receivables.FirstAsync(candidate => candidate.Id == receivable.Id);
        tracked.BalanceUSD = Math.Round(tracked.BalanceUSD - amountUsd, 4, MidpointRounding.AwayFromZero);
        tracked.Status = tracked.BalanceUSD == 0m ? ReceivableStatus.Pagada : ReceivableStatus.Parcial;
        await context.SaveChangesAsync();
    }

    private static async Task SeedPaymentMethodsAsync(SalesDbContext context)
    {
        context.PaymentMethods.AddRange(
            new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true, IsActive = true, DisplayOrder = 1 },
            new PaymentMethod { Id = 2, Name = "Punto de Venta", IsCash = false, IsActive = true, DisplayOrder = 2 },
            new PaymentMethod { Id = 3, Name = "Efectivo Bs.S", IsCash = true, IsActive = true, DisplayOrder = 3 });
        await context.SaveChangesAsync();
    }
}
