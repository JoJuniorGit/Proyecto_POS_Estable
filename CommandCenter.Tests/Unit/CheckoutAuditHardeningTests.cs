using CommandCenter.Tests.Builders;
using Core.DTOs;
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

public class CheckoutAuditHardeningTests
{
    private const decimal DefaultRate = 50m;

    private static async Task<(SalesDbContext Context, SalesService SalesService, CheckoutCalculationService PreviewService, Mock<IInventoryService> Inventory, CashDrawerService Drawer)> CreateCheckoutHarnessAsync(
        decimal rate = DefaultRate,
        decimal openingBsS = 5000m,
        decimal openingUsd = 100m)
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var drawer = new CashDrawerService(context);
        await drawer.OpenSessionAsync(openingBsS, rate, openingBalanceUsd: openingUsd);

        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(rate);
        inventory.Setup(i => i.EnrollInTransactionAsync(It.IsAny<System.Data.Common.DbTransaction>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        inventory.Setup(i => i.DetachFromTransactionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        inventory.Setup(i => i.UpdateStockBatchAsync(
                It.IsAny<IEnumerable<StockDeductionRequest>>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

        var salesService = new SalesService(
            context,
            inventory.Object,
            Mock.Of<IDomainEventDispatcher>(),
            drawer,
            settings.Object);

        var previewService = new CheckoutCalculationService(salesService, settings.Object);
        return (context, salesService, previewService, inventory, drawer);
    }

    private static SaleProductInfoDto BuildProduct(int id = 10, string name = "Harina PAN", decimal priceUsd = 10m) => new()
    {
        Id = id,
        Name = name,
        PriceUSD = priceUsd,
        PriceRetailUSD = priceUsd,
        PriceWholesaleUSD = priceUsd,
        IsActive = true,
        IsDeleted = false,
        CostPriceUSD = priceUsd * 0.5m
    };

    [Fact]
    public async Task CompleteSaleAsync_WhenProductDeactivatedAfterAddItem_ThrowsInvalidOperationAndDoesNotComplete()
    {
        var (context, salesService, _, inventory, _) = await CreateCheckoutHarnessAsync();
        using var db = context;

        var activeProduct = BuildProduct(id: 10, name: "Harina PAN", priceUsd: 5m);
        var currentProduct = activeProduct;
        inventory.Setup(i => i.GetSaleProductByIdAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => currentProduct);
        inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new List<SaleProductInfoDto> { currentProduct });

        var sale = await salesService.StartSaleAsync(cashierId: 1);
        await salesService.AddItemAsync(sale.Id, 10, 1m, DefaultRate);

        currentProduct = activeProduct with { IsActive = false };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            salesService.CompleteSaleAsync(
                sale.Id,
                DefaultRate,
                new[] { new PaymentInfo(1, 5m, 250m, null) }));

        Assert.Contains("Harina PAN", ex.Message);
        Assert.Contains("no está disponible para la venta", ex.Message);
        inventory.Verify(i => i.UpdateStockBatchAsync(
            It.IsAny<IEnumerable<StockDeductionRequest>>(),
            It.IsAny<string?>(),
            It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Never);

        var persisted = await context.Sales.AsNoTracking().SingleAsync(s => s.Id == sale.Id);
        Assert.Equal(SaleStatus.Pending, persisted.Status);
        Assert.Null(persisted.InvoiceNumber);
    }

    [Fact]
    public async Task CompleteSaleAsync_WhenProductSoftDeletedAfterAddItem_ThrowsInvalidOperationAndDoesNotComplete()
    {
        var (context, salesService, _, inventory, _) = await CreateCheckoutHarnessAsync();
        using var db = context;

        var activeProduct = BuildProduct(id: 11, name: "Arroz Blanco", priceUsd: 5m);
        var currentProduct = activeProduct;
        inventory.Setup(i => i.GetSaleProductByIdAsync(11, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => currentProduct);
        inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new List<SaleProductInfoDto> { currentProduct });

        var sale = await salesService.StartSaleAsync(cashierId: 1);
        await salesService.AddItemAsync(sale.Id, 11, 1m, DefaultRate);

        currentProduct = activeProduct with { IsDeleted = true };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            salesService.CompleteSaleAsync(
                sale.Id,
                DefaultRate,
                new[] { new PaymentInfo(1, 5m, 250m, null) }));

        Assert.Contains("Arroz Blanco", ex.Message);
        Assert.Contains("no está disponible para la venta", ex.Message);
        inventory.Verify(i => i.UpdateStockBatchAsync(
            It.IsAny<IEnumerable<StockDeductionRequest>>(),
            It.IsAny<string?>(),
            It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Never);

        var persisted = await context.Sales.AsNoTracking().SingleAsync(s => s.Id == sale.Id);
        Assert.Equal(SaleStatus.Pending, persisted.Status);
        Assert.Null(persisted.InvoiceNumber);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompleteSaleAsync_WhenInventoryLookupReturnsEmptyOrNull_PreservesExistingBehaviorAndCompletes(bool returnEmptyList)
    {
        var (context, salesService, _, inventory, _) = await CreateCheckoutHarnessAsync();
        using var db = context;

        var sale = new SaleBuilder()
            .WithId(301)
            .WithAppliedRate(DefaultRate)
            .WithItem(999, "Producto Mockeado", 1m, 10m)
            .Build();
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        IReadOnlyList<SaleProductInfoDto> lookupResult = returnEmptyList
            ? Array.Empty<SaleProductInfoDto>()
            : null!;
        inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lookupResult);

        int invoice = await salesService.CompleteSaleAsync(
            sale.Id,
            DefaultRate,
            new[] { new PaymentInfo(3, 10m, 500m, null) });

        Assert.True(invoice > 0);
        var persisted = await context.Sales.AsNoTracking().SingleAsync(s => s.Id == sale.Id);
        Assert.Equal(SaleStatus.Completed, persisted.Status);
        Assert.Equal(invoice, persisted.InvoiceNumber);
    }

    [Fact]
    public async Task CompleteSaleAsync_WhenAlreadyCompleted_IdempotencyReplaySucceedsAfterProductDeactivated()
    {
        var (context, salesService, _, inventory, _) = await CreateCheckoutHarnessAsync();
        using var db = context;

        var activeProduct = BuildProduct(id: 12, name: "Azúcar", priceUsd: 5m);
        var currentProduct = activeProduct;
        inventory.Setup(i => i.GetSaleProductByIdAsync(12, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => currentProduct);
        inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new List<SaleProductInfoDto> { currentProduct });

        var sale = await salesService.StartSaleAsync(cashierId: 1);
        await salesService.AddItemAsync(sale.Id, 12, 1m, DefaultRate);

        int firstInvoice = await salesService.CompleteSaleAsync(
            sale.Id,
            DefaultRate,
            new[] { new PaymentInfo(3, 5m, 250m, null) });

        currentProduct = activeProduct with { IsActive = false };

        int replayInvoice = await salesService.CompleteSaleAsync(
            sale.Id,
            DefaultRate,
            new[] { new PaymentInfo(3, 5m, 250m, null) });

        Assert.Equal(firstInvoice, replayInvoice);
    }

    [Fact]
    public async Task PreviewAndComplete_LargeCashOverpayment_NoArbitraryCapAndBothRecordSameChange()
    {
        var (context, salesService, previewService, inventory, _) = await CreateCheckoutHarnessAsync();
        using var db = context;

        var product = BuildProduct(id: 20, name: "Café", priceUsd: 5m);
        inventory.Setup(i => i.GetSaleProductByIdAsync(20, It.IsAny<CancellationToken>()))
            .ReturnsAsync(product);
        inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto> { product });

        var sale = await salesService.StartSaleAsync(cashierId: 1);
        await salesService.AddItemAsync(sale.Id, 20, 1m, DefaultRate);

        // Pago local Bs.S de 10,000.00 por una venta de 250.00 -> vuelto 9,750.00 Bs.S
        // ($195 > $100 y > total): ya no existe el tope operacional arbitrario.
        var preview = await previewService.CalculatePreviewAsync(sale.Id, new CheckoutPreviewRequest
        {
            ExchangeRate = DefaultRate,
            Payments = new List<SalePaymentDto>
            {
                new() { PaymentMethodId = 2, Amount = 200m, AmountBsS = 10000m }
            }
        });
        Assert.Equal(9750m, preview.ChangeDueBsS);
        Assert.Equal(195m, preview.ChangeDueUSD);

        int invoice = await salesService.CompleteSaleAsync(
            sale.Id,
            DefaultRate,
            new[] { new PaymentInfo(2, 200m, 10000m, null) },
            changeLegs: new[] { new CheckoutChangeLegRequest { PaymentMethodId = 2, Amount = 9750m } });

        Assert.True(invoice > 0);
        var changeTx = await context.CashTransactions
            .AsNoTracking()
            .SingleAsync(t => t.SaleId == sale.Id && t.Type == CashTransactionType.Expense);
        Assert.Equal(preview.ChangeDueBsS, changeTx.AmountLocal);
        Assert.Equal(preview.ChangeDueUSD, changeTx.AmountUsd);
        var persisted = await context.Sales.AsNoTracking().SingleAsync(s => s.Id == sale.Id);
        Assert.Equal(SaleStatus.Completed, persisted.Status);
    }

    [Fact]
    public async Task PreviewAndComplete_MixedPaymentsWithSmallPhysicalCashOverpay_RetainsZeroChange()
    {
        var (context, salesService, previewService, inventory, _) = await CreateCheckoutHarnessAsync();
        using var db = context;

        var product = BuildProduct(id: 21, name: "Queso", priceUsd: 10m);
        inventory.Setup(i => i.GetSaleProductByIdAsync(21, It.IsAny<CancellationToken>()))
            .ReturnsAsync(product);
        inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto> { product });

        var sale = await salesService.StartSaleAsync(cashierId: 1);
        await salesService.AddItemAsync(sale.Id, 21, 1m, DefaultRate);

        // Venta = 10.00 USD / 500.00 Bs.S. POS cubre exacto 500.00 Bs.S y Efectivo Bs.S
        // entrega 0.50 Bs.S: el exceso físico <= 1.00 Bs.S se retiene como ajuste de redondeo.
        var preview = await previewService.CalculatePreviewAsync(sale.Id, new CheckoutPreviewRequest
        {
            ExchangeRate = DefaultRate,
            Payments = new List<SalePaymentDto>
            {
                new() { PaymentMethodId = 3, Amount = 0m, AmountBsS = 500.00m },
                new() { PaymentMethodId = 2, Amount = 0m, AmountBsS = 0.50m }
            }
        });

        Assert.True(preview.IsFullyPaid);
        Assert.Equal(0m, preview.ChangeDueBsS);
        Assert.Equal(0m, preview.ChangeDueUSD);
        Assert.Equal(0.50m, preview.RoundingAdjustment);

        int invoice = await salesService.CompleteSaleAsync(
            sale.Id,
            DefaultRate,
            new[]
            {
                new PaymentInfo(3, 0m, 500.00m, null),
                new PaymentInfo(2, 0m, 0.50m, null)
            });

        Assert.True(invoice > 0);
        var saved = await context.Sales.AsNoTracking().SingleAsync(s => s.Id == sale.Id);
        Assert.Equal(0.50m, saved.RoundingAdjustment);
        Assert.Equal(500.50m, saved.FinalPaidAmountBsS);
        Assert.Empty(await context.CashTransactions
            .AsNoTracking()
            .Where(t => t.SaleId == sale.Id && t.Type == CashTransactionType.Expense)
            .ToListAsync());
    }

    [Fact]
    public async Task PreviewAndComplete_MixedPaymentsAtPhysicalToleranceBoundary_ProduceZeroChange()
    {
        var (context, salesService, previewService, inventory, _) = await CreateCheckoutHarnessAsync();
        using var db = context;

        var product = BuildProduct(id: 22, name: "Aceite", priceUsd: 10m);
        inventory.Setup(i => i.GetSaleProductByIdAsync(22, It.IsAny<CancellationToken>()))
            .ReturnsAsync(product);
        inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto> { product });

        var sale = await salesService.StartSaleAsync(cashierId: 1);
        await salesService.AddItemAsync(sale.Id, 22, 1m, DefaultRate);

        // Exceso exacto igual a la tolerancia física Bs.S (1.00 Bs.S) => sin vuelto.
        var preview = await previewService.CalculatePreviewAsync(sale.Id, new CheckoutPreviewRequest
        {
            ExchangeRate = DefaultRate,
            Payments = new List<SalePaymentDto>
            {
                new() { PaymentMethodId = 3, Amount = 0m, AmountBsS = 490.00m },
                new() { PaymentMethodId = 2, Amount = 0m, AmountBsS = 11.00m }
            }
        });

        Assert.True(preview.IsFullyPaid);
        Assert.Equal(0m, preview.ChangeDueBsS);
        Assert.Equal(0m, preview.ChangeDueUSD);
        Assert.Equal(1.00m, preview.RoundingAdjustment);

        int invoice = await salesService.CompleteSaleAsync(
            sale.Id,
            DefaultRate,
            new[]
            {
                new PaymentInfo(3, 0m, 490.00m, null),
                new PaymentInfo(2, 0m, 11.00m, null)
            });

        Assert.True(invoice > 0);
        var saved = await context.Sales.AsNoTracking().SingleAsync(s => s.Id == sale.Id);
        Assert.Equal(1.00m, saved.RoundingAdjustment);
        Assert.Empty(await context.CashTransactions
            .AsNoTracking()
            .Where(t => t.SaleId == sale.Id && t.Type == CashTransactionType.Expense)
            .ToListAsync());
    }

    [Fact]
    public async Task PreviewAndComplete_NormalCashChange_ProduceIdenticalChange()
    {
        var (context, salesService, previewService, inventory, _) = await CreateCheckoutHarnessAsync();
        using var db = context;

        var product = BuildProduct(id: 23, name: "Leche", priceUsd: 10m);
        inventory.Setup(i => i.GetSaleProductByIdAsync(23, It.IsAny<CancellationToken>()))
            .ReturnsAsync(product);
        inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto> { product });

        var sale = await salesService.StartSaleAsync(cashierId: 1);
        await salesService.AddItemAsync(sale.Id, 23, 1m, DefaultRate);

        var preview = await previewService.CalculatePreviewAsync(sale.Id, new CheckoutPreviewRequest
        {
            ExchangeRate = DefaultRate,
            Payments = new List<SalePaymentDto>
            {
                new() { PaymentMethodId = 2, Amount = 20m, AmountBsS = 1000m }
            }
        });

        Assert.True(preview.IsFullyPaid);
        Assert.Equal(500m, preview.ChangeDueBsS);
        Assert.Equal(10m, preview.ChangeDueUSD);

        int invoice = await salesService.CompleteSaleAsync(
            sale.Id,
            DefaultRate,
            new[] { new PaymentInfo(2, 20m, 1000m, null) },
            changeLegs: new[] { new CheckoutChangeLegRequest { PaymentMethodId = 2, Amount = 500m } });

        Assert.True(invoice > 0);
        var changeTx = await context.CashTransactions
            .AsNoTracking()
            .SingleAsync(t => t.SaleId == sale.Id && t.Type == CashTransactionType.Expense);
        Assert.Equal(preview.ChangeDueBsS, changeTx.AmountLocal);
        Assert.Equal(preview.ChangeDueUSD, changeTx.AmountUsd);
    }

    [Fact]
    public void ComputeValidatedCashChange_WhenExcessWithoutPhysicalCash_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            CheckoutCalculationService.ComputeValidatedCashChange(
                excessBsS: 10m,
                cashPaidBsS: 0m,
                exchangeRate: DefaultRate,
                saleOverpaymentToleranceBsS: 1.00m,
                hasPhysicalBsSCashTender: false));

        Assert.Equal("El vuelto en efectivo solo puede provenir de efectivo físico entregado y no puede superar el efectivo recibido.", ex.Message);
    }
}
