using System;
using System.Collections.Generic;
using System.Linq;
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
using SalesService = Sales.Module.Services.SalesService;
using ICashDrawerService = Sales.Module.Interfaces.ICashDrawerService;
using CashDrawerStatus = Sales.Module.Entities.CashDrawerStatus;
using CashTransactionType = Sales.Module.Entities.CashTransactionType;
using CashTransactionSource = Sales.Module.Entities.CashTransactionSource;

namespace CommandCenter.Tests.Unit;

public class SalesServiceUnitTests
{
    private (SalesService service, SalesDbContext context, Mock<IInventoryService> inventoryMock, Mock<IDomainEventDispatcher> mediatorMock, Mock<ICashDrawerService> cashDrawerMock) CreateService(
        ITimeZoneProvider? timeZoneProvider = null)
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        var inventoryMock = new Mock<IInventoryService>();
        inventoryMock.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        var mediatorMock = new Mock<IDomainEventDispatcher>();
        var cashDrawerMock = new Mock<ICashDrawerService>();
        var settingsMock = new Mock<ISystemSettingsService>();

        cashDrawerMock
            .Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var service = new SalesService(context, inventoryMock.Object, mediatorMock.Object, cashDrawerMock.Object, settingsMock.Object, timeZoneProvider: timeZoneProvider);
        return (service, context, inventoryMock, mediatorMock, cashDrawerMock);
    }

    [Fact]
    public async Task StartSaleAsync_AssignsDefaultCustomer_AndPendingStatus()
    {
        var (service, context, _, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var sale = await service.StartSaleAsync(5);

        Assert.NotNull(sale);
        Assert.True(sale.Id > 0);
        Assert.Equal("Pending", sale.Status);
        Assert.Equal("Consumidor Final", sale.CustomerName);
    }

    [Fact]
    public async Task AddItemAsync_CalculatesSubtotalAndTotalsCorrectly()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var product = new ProductBuilder().WithId(10).WithSku("SKU-10").WithName("Harina").WithCostAndMargin(2.00m, 25.00m).BuildSaleProductInfo();
        inventoryMock.Setup(i => i.GetSaleProductByIdAsync(10)).ReturnsAsync(product);

        var sale = await service.StartSaleAsync();
        var updated = await service.AddItemAsync(sale.Id, 10, 3, 50.00m);

        Assert.Single(updated.Items);
        var item = updated.Items.First();
        Assert.Equal(3, item.Quantity);
        Assert.Equal(product.PriceRetailUSD, item.UnitPrice);
        Assert.Equal(Math.Round(3 * product.PriceRetailUSD, 2, MidpointRounding.AwayFromZero), updated.TotalUSD);
        Assert.Equal(Math.Round(updated.TotalUSD * 50.00m, 2, MidpointRounding.AwayFromZero), updated.TotalBsS);
    }

    [Fact]
    public async Task RemoveItemAsync_RecalculatesTotals_ToZeroWhenEmpty()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var product = new ProductBuilder().WithId(11).WithCostAndMargin(10m, 20m).BuildSaleProductInfo();
        inventoryMock.Setup(i => i.GetSaleProductByIdAsync(11)).ReturnsAsync(product);

        var sale = await service.StartSaleAsync();
        var addedSale = await service.AddItemAsync(sale.Id, 11, 2, 50m);
        int itemId = addedSale.Items.First().Id;

        var result = await service.RemoveItemAsync(sale.Id, itemId, 50m);

        Assert.Empty(result.Items);
        Assert.Equal(0m, result.TotalUSD);
        Assert.Equal(0m, result.TotalBsS);
    }

    [Fact]
    public async Task UpdateItemQuantityAsync_UpdatesSubtotalsAndGrandTotals()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var product = new ProductBuilder().WithId(12).WithCostAndMargin(5m, 20m).BuildSaleProductInfo();
        inventoryMock.Setup(i => i.GetSaleProductByIdAsync(12)).ReturnsAsync(product);

        var sale = await service.StartSaleAsync();
        await service.AddItemAsync(sale.Id, 12, 1, 50m);

        var saleEntity = await context.Sales.Include(s => s.Items).FirstAsync(s => s.Id == sale.Id);
        int itemId = saleEntity.Items.First().Id;

        var result = await service.UpdateItemQuantityAsync(sale.Id, itemId, 4, 50m);

        var item = result.Items.First();
        Assert.Equal(4, item.Quantity);
        Assert.Equal(Math.Round(4 * product.PriceRetailUSD, 2, MidpointRounding.AwayFromZero), result.TotalUSD);
    }

    [Fact]
    public async Task UpdatePriceListAsync_SwitchesBetweenRetailAndWholesale()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var product = new ProductBuilder()
            .WithId(13)
            .WithCostAndMargin(10m, 30m)
            .WithWholesale(minQty: 6m, wholesaleMargin: 10m)
            .BuildSaleProductInfo();

        inventoryMock.Setup(i => i.GetSaleProductByIdAsync(13)).ReturnsAsync(product);
        inventoryMock.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>())).ReturnsAsync(new List<SaleProductInfoDto> { product });

        var sale = await service.StartSaleAsync();
        await service.AddItemAsync(sale.Id, 13, 10, 50m);

        // Cambiar a precio mayorista
        var wholesaleSale = await service.UpdatePriceListAsync(sale.Id, "Wholesale");
        var wholesaleItem = wholesaleSale.Items.First();
        Assert.Equal(product.PriceWholesaleUSD, wholesaleItem.UnitPrice);

        // Cambiar de vuelta a minorista
        var retailSale = await service.UpdatePriceListAsync(sale.Id, "Retail");
        var retailItem = retailSale.Items.First();
        Assert.Equal(product.PriceRetailUSD, retailItem.UnitPrice);
    }

    [Fact]
    public async Task CancelSaleAsync_SetsStatusToCancelled()
    {
        var (service, context, _, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var sale = await service.StartSaleAsync();
        var saleEntity = await context.Sales.FindAsync(sale.Id);
        saleEntity!.DeliveryStatus = SaleDeliveryStatus.PendingPickup;
        await context.SaveChangesAsync();

        await service.CancelSaleAsync(sale.Id);

        var saved = await context.Sales.FindAsync(sale.Id);
        Assert.NotNull(saved);
        Assert.Equal(SaleStatus.Cancelled, saved.Status);
    }

    [Fact]
    public async Task CompleteSaleAsync_WithOverpayment_CompletesSaleAndLogsInfo()
    {
        var (service, context, _, mediatorMock, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var sale = new SaleBuilder().WithId(20).WithAppliedRate(50m).WithItem(1, "Prod", 2, 25m).Build();
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        // Total USD = 50. Pago = 60 USD (sobrepago de 10 USD)
        var payments = new List<PaymentInfo>
        {
            new PaymentInfo(1, 60m, 3000m, null)
        };

        int invoiceNum = await service.CompleteSaleAsync(20, 50m, payments);

        var saved = await context.Sales.FindAsync(20);
        Assert.NotNull(saved);
        Assert.Equal(SaleStatus.Completed, saved.Status);
        Assert.True(invoiceNum > 0);
        mediatorMock.Verify(m => m.DispatchAsync(It.IsAny<SaleMadeEvent>(), default), Times.Once);
    }

    [Fact]
    public async Task CompleteSaleAsync_WithZeroAppliedRate_ThrowsInvalidOperationException()
    {
        var (service, context, _, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var sale = new SaleBuilder().WithId(21).WithItem(1, "Prod", 1, 10m).Build();
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var payments = new List<PaymentInfo> { new PaymentInfo(1, 10m, 500m, null) };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CompleteSaleAsync(21, 0m, payments));
        Assert.Contains("Tasa de cambio AppliedRate inválida", ex.Message);
    }

    [Fact]
    public async Task HoldSaleAsync_WithIdentifiedCustomer_SetsOnHold()
    {
        var (service, context, _, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var customer = new CustomerBuilder().WithId(100).WithCedula("V-99999999").WithName("Pedro Perez").Build();
        context.Customers.Add(customer);

        var sale = new SaleBuilder().WithId(30).WithAppliedRate(50m).WithItem(1, "Item", 2, 20m).Build();
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var request = new HoldSaleRequestDto
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m
        };

        var result = await service.HoldSaleAsync(30, request);

        Assert.Equal("OnHold", result.Status);
        Assert.Equal(customer.Name, result.CustomerName);
    }

    [Fact]
    public async Task HoldSaleAsync_WithDefaultCustomer_ThrowsInvalidOperationException()
    {
        var (service, context, _, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var sale = new SaleBuilder().WithId(31).WithItem(1, "Item", 1, 10m).Build();
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var request = new HoldSaleRequestDto
        {
            CustomerId = 1, // Consumidor Final
            ExchangeRate = 50m
        };

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.HoldSaleAsync(31, request));
        Assert.Contains("Las ventas en espera requieren un cliente real identificable", ex.Message);
    }

    [Fact]
    public async Task RecalculateOnHoldSalesAsync_UpdatesPricesWithNewRate_PreservingPayments()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var product = new ProductBuilder().WithId(50).WithCostAndMargin(10m, 50m).BuildSaleProductInfo();
        inventoryMock.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>())).ReturnsAsync(new List<SaleProductInfoDto> { product });

        var sale = new SaleBuilder()
            .WithId(40)
            .WithStatus(SaleStatus.OnHold)
            .WithAppliedRate(40m)
            .WithItem(50, "Prod 50", 1, 15m)
            .WithPayment(1, 5m, 200m)
            .Build();

        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        int updatedCount = await service.RecalculateOnHoldSalesAsync(60m);

        Assert.Equal(1, updatedCount);
        var updated = await context.Sales.Include(s => s.Payments).FirstAsync(s => s.Id == 40);
        Assert.Equal(60m, updated.AppliedRate);
        Assert.Single(updated.Payments);
        Assert.Equal(5m, updated.Payments[0].Amount); // Pagos previos intactos
    }

    [Fact]
    public async Task ConfirmPickupAsync_SetsDeliveredStatus_AndPickupDate()
    {
        var (service, context, _, mediatorMock, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var customer = new CustomerBuilder().WithId(200).WithName("Lucia").Build();
        context.Customers.Add(customer);

        var sale = new SaleBuilder()
            .WithId(50)
            .WithCustomer(200, "Lucia", "V-200")
            .WithStatus(SaleStatus.Completed)
            .WithDeliveryStatus(SaleDeliveryStatus.PendingPickup)
            .WithItem(1, "Custodia Prod", 1, 10m)
            .Build();

        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var detail = await service.ConfirmPickupAsync(50);

        Assert.Equal("Delivered", detail.DeliveryStatus);
        Assert.NotNull(detail.PickupDate);
        mediatorMock.Verify(m => m.DispatchAsync(It.IsAny<SaleMadeEvent>(), default), Times.Never);
    }

    [Fact]
    public async Task ConfirmPickupAsync_UsesConfiguredTimeZoneForDateLocal()
    {
        var (service, context, _, _, _) = CreateService(new FixedTimeZoneProvider(PlusTwoZone));

        context.Customers.Add(new Customer
        {
            Id = 210,
            Name = "Lucia",
            CedulaOrRif = "V-210",
            IsDefault = false
        });

        var sale = new Sale
        {
            Id = 51,
            InvoiceNumber = 902,
            CustomerId = 210,
            Date = new DateTime(2026, 1, 15, 22, 30, 0, DateTimeKind.Utc),
            AppliedRate = 50m,
            Status = SaleStatus.Completed,
            DeliveryStatus = SaleDeliveryStatus.PendingPickup,
            TotalUSD = 10m,
            TotalBsS = 500m,
            Items = new List<SaleItem>
            {
                new()
                {
                    Id = 1,
                    SaleId = 51,
                    ProductId = 1,
                    ProductName = "Custodia Prod",
                    Quantity = 1m,
                    UnitPrice = 10m,
                    UnitPriceBsS = 500m,
                    Subtotal = 10m,
                    SubtotalBsS = 500m
                }
            }
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var detail = await service.ConfirmPickupAsync(51);

        Assert.Equal(16, detail.DateLocal.Day);
        Assert.Equal(0, detail.DateLocal.Hour);
        Assert.Equal(30, detail.DateLocal.Minute);
    }

    [Fact]
    public async Task CompleteSale_WithCashAdvanceProduct_DoesNotDeductStockOrThrow()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var advProduct = new SaleProductInfoDto
        {
            Id = 99,
            Name = "Adelanto de Efectivo",
            IsCashAdvance = true,
            IsActive = true,
            PriceUSD = 10m,
            PriceRetailUSD = 10m
        };

        inventoryMock.Setup(i => i.GetSaleProductByIdAsync(99)).ReturnsAsync(advProduct);
        inventoryMock.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<System.Collections.Generic.IEnumerable<int>>()))
            .ReturnsAsync(new List<SaleProductInfoDto> { advProduct });
        inventoryMock.Setup(i => i.GetTodayExchangeRateAsync()).ReturnsAsync(50m);

        var sale = await service.StartSaleAsync();

        // 8.149 (SEC-02): AddItemAsync ya rechaza adelantos; el flujo legítimo
        // (CashAdvanceCoordinator → CreateCashAdvanceSaleAsync) crea el SaleItem directamente.
        var saleEntity = await context.Sales.Include(s => s.Items).FirstAsync(s => s.Id == sale.Id);
        saleEntity.Items.Add(new SaleItem
        {
            ProductId = 99,
            ProductName = "Adelanto de Efectivo",
            Quantity = 1m,
            UnitPrice = 10m,
            UnitPriceBsS = 500m,
            Subtotal = 10m,
            SubtotalBsS = 500m,
            IsCustomPrice = true
        });
        await context.SaveChangesAsync();

        var payments = new List<PaymentInfo>
        {
            new PaymentInfo(1, 10m, 500m, null)
        };

        int invoiceNum = await service.CompleteSaleAsync(sale.Id, 50m, payments);
        Assert.True(invoiceNum > 0);

        var completed = await context.Sales.FindAsync(sale.Id);
        Assert.NotNull(completed);
        Assert.Equal(SaleStatus.Completed, completed.Status);

        // Verify that stock is not deducted for cash advance products (skip spec-mandated, REQ-ADB-11)
        inventoryMock.Verify(i => i.UpdateStockBatchAsync(
            It.IsAny<System.Collections.Generic.IEnumerable<StockDeductionRequest>>(),
            It.IsAny<string?>(),
            It.IsAny<bool>(),
            It.IsAny<System.Threading.CancellationToken>()), Times.Never);
        inventoryMock.Verify(i => i.UpdateStockAsync(99, It.IsAny<decimal>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task AddItemAsync_WithCustomPrice_PreservesUnitPriceAndExplicitLocalAfterRecalculate()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var product = new ProductBuilder().WithId(60)
            .WithSku("SKU-60")
            .WithName("Producto Negociable")
            .WithCostAndMargin(20.00m, 25.00m)
            .BuildSaleProductInfo();
        inventoryMock.Setup(i => i.GetSaleProductByIdAsync(60)).ReturnsAsync(product);
        inventoryMock.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50.00m);

        var sale = await service.StartSaleAsync();
        var itemAdded = await service.AddItemAsync(sale.Id, 60, 2, 50.00m, customUnitPriceUsd: 15.00m, customUnitPriceLocal: 750.00m, isPriceOverrideAuthorized: true);

        Assert.NotNull(itemAdded);
        var addedItem = itemAdded.Items.Single(i => i.ProductId == 60);
        Assert.Equal(15.00m, addedItem.UnitPrice);
        Assert.True(addedItem.IsCustomPrice);

        inventoryMock.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(62.00m);
        var recalculated = await service.UpdateExchangeRateAsync(sale.Id, 62.00m);

        var recalculatedItem = recalculated.Items.Single(i => i.ProductId == 60);
        Assert.Equal(15.00m, recalculatedItem.UnitPrice);
        Assert.True(recalculatedItem.IsCustomPrice);
        Assert.Equal(Math.Round(2 * 15.00m, 2, MidpointRounding.AwayFromZero), recalculated.TotalUSD);
        // Lote 10 (S6): el monto local explicito aprobado (750 c/u) se conserva ante el cambio de tasa.
        Assert.Equal(750.00m, recalculatedItem.UnitPriceBsS);
        Assert.Equal(1500.00m, recalculated.TotalBsS);
    }

    [Fact]
    public async Task AddItemAsync_WithoutCustomPrice_UsesCatalogPriceAfterRecalculate()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var product = new ProductBuilder().WithId(61)
            .WithSku("SKU-61")
            .WithName("Producto Catalogo")
            .WithCostAndMargin(10.00m, 50.00m)
            .BuildSaleProductInfo();
        inventoryMock.Setup(i => i.GetSaleProductByIdAsync(61)).ReturnsAsync(product);

        var sale = await service.StartSaleAsync();
        await service.AddItemAsync(sale.Id, 61, 1, 50.00m);

        inventoryMock.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(62.00m);
        var recalculated = await service.UpdateExchangeRateAsync(sale.Id, 62.00m);

        var item = recalculated.Items.Single(i => i.ProductId == 61);
        Assert.False(item.IsCustomPrice);
        Assert.Equal(product.PriceRetailUSD, item.UnitPrice);
        Assert.Equal(Math.Round(item.UnitPrice * 62.00m, 2, MidpointRounding.AwayFromZero), item.UnitPriceBsS);
    }

    [Fact]
    public void GetUtcRange_CalculatesVenezuelaDayBoundsCorrectly()
    {
        var testDate = new DateTime(2026, 9, 4, 0, 0, 0, DateTimeKind.Unspecified);
        var (startUtc, endExclusiveUtc) = Core.Helpers.TimeZoneHelper.GetUtcRange(testDate, testDate);

        Assert.NotNull(startUtc);
        Assert.NotNull(endExclusiveUtc);

        // Venezuela is UTC-4: 2026-09-04 00:00:00 local is 2026-09-04 04:00:00 UTC
        Assert.Equal(new DateTime(2026, 9, 4, 4, 0, 0, DateTimeKind.Utc), startUtc.Value);
        // End of day is 2026-09-05 00:00:00 local, which is 2026-09-05 04:00:00 UTC
        Assert.Equal(new DateTime(2026, 9, 5, 4, 0, 0, DateTimeKind.Utc), endExclusiveUtc.Value);
    }

    [Fact]
    public void GetUtcRange_WithNullEndDate_DefaultsToEndOfToday()
    {
        var testDate = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var (startUtc, endExclusiveUtc) = Core.Helpers.TimeZoneHelper.GetUtcRange(testDate, null, defaultEndDateToToday: true);

        Assert.NotNull(startUtc);
        Assert.NotNull(endExclusiveUtc);

        var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
        var expectedTomorrowUtc = Core.Helpers.TimeZoneHelper.ToVenezuelaTime(DateTime.UtcNow).Date.AddDays(1);
        var tz = Core.Helpers.TimeZoneHelper.GetVenezuelaTimeZone();
        var expectedEndUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(expectedTomorrowUtc, DateTimeKind.Unspecified), tz);

        Assert.Equal(expectedEndUtc, endExclusiveUtc.Value);
    }

    [Fact]
    public async Task GetSalesHistoryAsync_IncludesLateNightSales_Between8pmAndMidnight()
    {
        var (service, context, _, _, _) = CreateService();

        // 1. Venta nocturna a las 10:45 PM hora local (2026-09-04 22:45 VET = 2026-09-05 02:45 UTC)
        var lateNightSale = new Sale
        {
            Id = 101,
            InvoiceNumber = 216,
            Date = new DateTime(2026, 9, 5, 2, 45, 0, DateTimeKind.Utc),
            Status = SaleStatus.Completed,
            TotalUSD = 10m,
            TotalBsS = 500m,
            FinalPaidAmountBsS = 500m,
            AppliedRate = 50m
        };

        // 2. Venta matutina a las 10:00 AM hora local (2026-09-04 10:00 VET = 2026-09-04 14:00 UTC)
        var morningSale = new Sale
        {
            Id = 102,
            InvoiceNumber = 215,
            Date = new DateTime(2026, 9, 4, 14, 0, 0, DateTimeKind.Utc),
            Status = SaleStatus.Completed,
            TotalUSD = 20m,
            TotalBsS = 1000m,
            FinalPaidAmountBsS = 1000m,
            AppliedRate = 50m
        };

        // 3. Venta del día anterior (2026-09-03 23:55 VET = 2026-09-04 03:55 UTC)
        var previousDaySale = new Sale
        {
            Id = 103,
            InvoiceNumber = 214,
            Date = new DateTime(2026, 9, 4, 3, 55, 0, DateTimeKind.Utc),
            Status = SaleStatus.Completed,
            TotalUSD = 5m,
            TotalBsS = 250m,
            FinalPaidAmountBsS = 250m,
            AppliedRate = 50m
        };

        // 4. Venta del día posterior (2026-09-05 00:05 VET = 2026-09-05 04:05 UTC)
        var nextDaySale = new Sale
        {
            Id = 104,
            InvoiceNumber = 217,
            Date = new DateTime(2026, 9, 5, 4, 5, 0, DateTimeKind.Utc),
            Status = SaleStatus.Completed,
            TotalUSD = 15m,
            TotalBsS = 750m,
            FinalPaidAmountBsS = 750m,
            AppliedRate = 50m
        };

        context.Sales.AddRange(lateNightSale, morningSale, previousDaySale, nextDaySale);
        await context.SaveChangesAsync();

        // Filtrar por el día 4 de septiembre de 2026
        var filterDate = new DateTime(2026, 9, 4);
        var (items, totalCount) = await service.GetSalesHistoryAsync(1, 20, filterDate, filterDate);

        var list = items.ToList();
        Assert.Equal(2, totalCount);
        Assert.Equal(2, list.Count);
        Assert.Contains(list, s => s.InvoiceNumber == 216); // Venta nocturna incluida!
        Assert.Contains(list, s => s.InvoiceNumber == 215); // Venta matutina incluida!
        Assert.DoesNotContain(list, s => s.InvoiceNumber == 214); // Día anterior excluida!
        Assert.DoesNotContain(list, s => s.InvoiceNumber == 217); // Día siguiente excluida!

        // Comprobar que DateLocal devuelve la hora local de Venezuela (22:45 VET)
        var retrievedLateNight = list.First(s => s.InvoiceNumber == 216);
        Assert.Equal(22, retrievedLateNight.DateLocal.Hour);
        Assert.Equal(45, retrievedLateNight.DateLocal.Minute);
        Assert.Equal(4, retrievedLateNight.DateLocal.Day);
        Assert.Equal(9, retrievedLateNight.DateLocal.Month);
    }

    [Fact]
    public void SaleHistoryDto_DateLocal_FallsBackToVenezuelaAndAcceptsExplicitOverride()
    {
        var dto = new SaleHistoryDto
        {
            Date = new DateTime(2026, 1, 15, 22, 30, 0, DateTimeKind.Utc)
        };

        Assert.Equal(new DateTime(2026, 1, 15, 18, 30, 0), dto.DateLocal);

        var overridden = new DateTime(2026, 1, 16, 0, 30, 0);
        dto.DateLocal = overridden;

        Assert.Equal(overridden, dto.DateLocal);
    }

    [Fact]
    public async Task GetSalesHistoryAsync_UsesConfiguredTimeZoneForDateLocal()
    {
        var (service, context, _, _, _) = CreateService(new FixedTimeZoneProvider(PlusTwoZone));
        context.Sales.Add(new Sale
        {
            Id = 201,
            InvoiceNumber = 900,
            Date = new DateTime(2026, 1, 15, 22, 30, 0, DateTimeKind.Utc),
            Status = SaleStatus.Completed,
            TotalUSD = 10m,
            TotalBsS = 500m,
            FinalPaidAmountBsS = 500m,
            AppliedRate = 50m
        });
        await context.SaveChangesAsync();

        var (items, _) = await service.GetSalesHistoryAsync(1, 20, null, null);

        var dto = items.Single(s => s.InvoiceNumber == 900);
        Assert.Equal(16, dto.DateLocal.Day);
        Assert.Equal(0, dto.DateLocal.Hour);
        Assert.Equal(30, dto.DateLocal.Minute);
    }

    [Fact]
    public async Task GetSaleHistoryDetailAsync_UsesConfiguredTimeZoneForDateLocal()
    {
        var (service, context, _, _, _) = CreateService(new FixedTimeZoneProvider(PlusTwoZone));
        context.Sales.Add(new Sale
        {
            Id = 202,
            InvoiceNumber = 901,
            Date = new DateTime(2026, 1, 15, 22, 30, 0, DateTimeKind.Utc),
            Status = SaleStatus.Completed,
            TotalUSD = 10m,
            TotalBsS = 500m,
            FinalPaidAmountBsS = 500m,
            AppliedRate = 50m
        });
        await context.SaveChangesAsync();

        var detail = await service.GetSaleHistoryDetailAsync(202);

        Assert.Equal(16, detail.DateLocal.Day);
        Assert.Equal(0, detail.DateLocal.Hour);
        Assert.Equal(30, detail.DateLocal.Minute);
    }

    private static readonly TimeZoneInfo PlusTwoZone =
        TimeZoneInfo.CreateCustomTimeZone("Test+02", TimeSpan.FromHours(2), "Test +02", "Test +02");

    private sealed class FixedTimeZoneProvider : ITimeZoneProvider
    {
        private readonly TimeZoneInfo _timeZone;

        public FixedTimeZoneProvider(TimeZoneInfo timeZone)
        {
            _timeZone = timeZone;
        }

        public Task<TimeZoneInfo> GetTimeZoneInfoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_timeZone);

        public Task<string> GetTimeZoneIdAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_timeZone.Id);

        public void Invalidate()
        {
        }
    }

    [Fact]
    public async Task SalesHistoryViewModel_WhenSelectedSaleChanges_PreloadsImmediately_ThenLoadsFullDetails()
    {
        var mockClientSalesService = new Mock<Desktop.Client.Services.ISalesService>();
        var sampleDetail = new Desktop.Client.Services.SaleHistoryDto
        {
            Id = 218,
            InvoiceNumber = 218,
            AppliedRate = 813.74m,
            TotalUSD = 0.81m,
            TotalBsS = 659.13m,
            Date = new DateTime(2026, 9, 4, 22, 44, 0, DateTimeKind.Utc),
            Items = new List<Desktop.Client.Services.SaleItemHistoryDto>
            {
                new() { Id = 1, ProductName = "Papas Lays", Quantity = 1, UnitPrice = 0.81m, UnitPriceBsS = 659.13m, SubtotalBsS = 659.13m }
            },
            Payments = new List<Desktop.Client.Services.PaymentDetailDto>
            {
                new() { MethodName = "Punto de Venta", AmountBsS = 659.13m, Reference = "1234" }
            }
        };

        mockClientSalesService.Setup(s => s.GetSaleHistoryDetailAsync(218, It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(sampleDetail);

        // Inyección de dispatcher síncrono para pruebas unitarias sin dependencias de Application.Current
        bool dispatcherInvoked = false;
        Action<Action> testDispatcher = act =>
        {
            dispatcherInvoked = true;
            act();
        };

        var vm = new Desktop.Client.ViewModels.SalesHistoryViewModel(mockClientSalesService.Object, testDispatcher);
        var selectedItem = new Desktop.Client.Services.SaleHistoryDto
        {
            Id = 218,
            InvoiceNumber = 218,
            AppliedRate = 813.74m,
            TotalUSD = 0.81m,
            TotalBsS = 659.13m,
            Date = new DateTime(2026, 9, 4, 22, 44, 0, DateTimeKind.Utc)
        };

        // 1. Asignar selección: verificar precarga inmediata
        vm.SelectedSale = selectedItem;

        Assert.Equal(813.74m, vm.DetailAppliedRate);
        Assert.Equal(0.81m, vm.DetailTotalUSD);
        Assert.Equal(659.13m, vm.DetailTotalBsS);
        Assert.False(string.IsNullOrWhiteSpace(vm.DetailDateLocalFormatted));
        Assert.Equal(0, vm.DetailSubtotalBsS); // Subtotal de items en 0 hasta recibir respuesta completa
        Assert.True(dispatcherInvoked);

        // 2. Esperar debounce de 200ms + llamada a la API
        var detailWaitWatch = System.Diagnostics.Stopwatch.StartNew();
        while ((vm.IsDetailDebouncing || vm.IsDetailFetching || vm.SelectedSaleItems.Count == 0)
               && vm.DetailErrorMessage == null
               && detailWaitWatch.ElapsedMilliseconds < 2500)
        {
            await Task.Delay(25);
        }

        Assert.NotEmpty(vm.SelectedSaleItems);
        Assert.Single(vm.SelectedSaleItems);
        Assert.Equal("Papas Lays", vm.SelectedSaleItems[0].ProductName);
        Assert.NotEmpty(vm.SelectedSalePayments);
        Assert.Equal(659.13m, vm.DetailSubtotalBsS);
        Assert.Equal(813.74m, vm.DetailAppliedRate);
        Assert.False(vm.IsDetailFetching);

        // 3. Deseleccionar: verificar que se limpia todo el estado de detalle
        vm.SelectedSale = null;
        Assert.Empty(vm.SelectedSaleItems);
        Assert.Empty(vm.SelectedSalePayments);
        Assert.Equal(0, vm.DetailAppliedRate);
        Assert.Equal(0, vm.DetailTotalUSD);
        Assert.Equal(0, vm.DetailTotalBsS);
        Assert.Equal(string.Empty, vm.DetailDateLocalFormatted);
    }

    [Fact]
    public async Task AddItemAsync_WhenExistingLineHasCustomPrice_CreatesSeparateStandardLineInsteadOfMerging()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var product = new ProductBuilder().WithId(10).WithSku("SKU-10").WithName("Harina").WithCostAndMargin(8.00m, 25.00m).BuildSaleProductInfo();
        inventoryMock.Setup(i => i.GetSaleProductByIdAsync(10)).ReturnsAsync(product);

        var sale = await service.StartSaleAsync();
        var saleEntity = await context.Sales.Include(s => s.Items).FirstAsync(s => s.Id == sale.Id);
        saleEntity.Items.Add(new SaleItem
        {
            SaleId = sale.Id,
            ProductId = 10,
            ProductName = product.Name,
            Quantity = 1m,
            UnitPrice = 1.00m,
            UnitPriceBsS = 50.00m,
            Subtotal = 1.00m,
            SubtotalBsS = 50.00m,
            IsCustomPrice = true,
            IsWholesaleApplied = false,
            UnitOfMeasure = UnitOfMeasureType.Und
        });
        await context.SaveChangesAsync();

        var updated = await service.AddItemAsync(sale.Id, 10, 5m, 50.00m);

        Assert.Equal(2, updated.Items.Count);
        var customLine = updated.Items.Single(i => i.IsCustomPrice);
        var standardLine = updated.Items.Single(i => !i.IsCustomPrice);
        Assert.Equal(1m, customLine.Quantity);
        Assert.Equal(1.00m, customLine.UnitPrice);
        Assert.Equal(5m, standardLine.Quantity);
        Assert.Equal(product.PriceRetailUSD, standardLine.UnitPrice);
    }

    [Fact]
    public async Task UpdateItemQuantityAsync_WhenLineHasCustomPrice_ThrowsUnauthorizedAccessException()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var product = new ProductBuilder().WithId(10).WithSku("SKU-10").WithName("Harina").WithCostAndMargin(8.00m, 25.00m).BuildSaleProductInfo();
        inventoryMock.Setup(i => i.GetSaleProductByIdAsync(10)).ReturnsAsync(product);

        var sale = await service.StartSaleAsync();
        var saleEntity = await context.Sales.Include(s => s.Items).FirstAsync(s => s.Id == sale.Id);
        var customItem = new SaleItem
        {
            SaleId = sale.Id,
            ProductId = 10,
            ProductName = product.Name,
            Quantity = 1m,
            UnitPrice = 1.00m,
            UnitPriceBsS = 50.00m,
            Subtotal = 1.00m,
            SubtotalBsS = 50.00m,
            IsCustomPrice = true,
            IsWholesaleApplied = false,
            UnitOfMeasure = UnitOfMeasureType.Und
        };
        saleEntity.Items.Add(customItem);
        await context.SaveChangesAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.UpdateItemQuantityAsync(sale.Id, customItem.Id, 10m, 50.00m));
    }

    [Fact]
    public async Task AddItemAsync_NonFractionalProduct_RejectsFractionalQuantityWithoutRounding()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var product = new ProductBuilder().WithId(20).WithCostAndMargin(2.00m, 25.00m).BuildSaleProductInfo();
        inventoryMock.Setup(i => i.GetSaleProductByIdAsync(20)).ReturnsAsync(product);
        var sale = await service.StartSaleAsync();

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.AddItemAsync(sale.Id, 20, 0.5m, 50.00m));

        Assert.Contains("número entero", exception.Message);
        Assert.Empty(await context.Sales.AsNoTracking().Include(s => s.Items).Where(s => s.Id == sale.Id).SelectMany(s => s.Items).ToListAsync());
    }

    [Fact]
    public async Task UpdateExchangeRateAsync_PreservesExplicitLocalPriceOfManualLine()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var product = new ProductBuilder().WithId(21).WithCostAndMargin(2.00m, 25.00m).BuildSaleProductInfo();
        inventoryMock.Setup(i => i.GetSaleProductByIdAsync(21)).ReturnsAsync(product);
        var sale = await service.StartSaleAsync();

        var added = await service.AddItemAsync(
            sale.Id, 21, 2m, 50m,
            customUnitPriceUsd: 12m,
            customUnitPriceLocal: 600m,
            isPriceOverrideAuthorized: true);

        var manualItem = added.Items.Single();
        Assert.Equal(600m, manualItem.UnitPriceBsS);

        // Lote 10 (S6): cambiar la tasa no puede mover el monto local que el supervisor aprobo.
        var updated = await service.UpdateExchangeRateAsync(sale.Id, 60m);

        Assert.Equal(600m, updated.Items.Single().UnitPriceBsS);
        Assert.Equal(12m, updated.Items.Single().UnitPrice);
    }

    [Fact]
    public async Task UpdateExchangeRateAsync_OnHold_WhenNewTotalBelowPaid_ThrowsArgumentException()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        const int actorId = 42;
        var sale = new Sale
        {
            Id = 901,
            Status = SaleStatus.OnHold,
            AppliedRate = 50m,
            Subtotal = 100m,
            SubtotalBsS = 5000m,
            TotalUSD = 100m,
            TotalBsS = 5000m,
            PriceListType = "Retail",
            CustomerId = 1,
            CustomerName = "Consumidor Final",
            ClaimedByUserId = actorId,
            ClaimAction = SaleClaimAction.Editing,
            ClaimedByUserName = "Actor 42",
            ClaimedAtUtc = DateTime.UtcNow
        };
        sale.Items.Add(new SaleItem
        {
            ProductId = 22,
            ProductName = "Producto Tarifa",
            Quantity = 1m,
            UnitPrice = 100m,
            UnitPriceBsS = 5000m,
            Subtotal = 100m,
            SubtotalBsS = 5000m,
            IsCustomPrice = false
        });
        sale.Payments.Add(new SalePayment
        {
            PaymentMethodId = 1,
            Amount = 60m,
            AmountBsS = 3000m,
            ExchangeRate = 50m
        });
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var repricedProduct = new ProductBuilder()
            .WithId(22)
            .WithSku("SKU-22")
            .WithName("Producto Tarifa")
            .WithCostAndMargin(20m, 100m)
            .BuildSaleProductInfo(); // PriceRetailUSD = 40m (< 60m paid)
        inventoryMock
            .Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(60m);
        inventoryMock
            .Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto> { repricedProduct });

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.UpdateExchangeRateAsync(sale.Id, 60m, actingUserId: actorId));

        Assert.Contains("no puede ser menor al monto que ya ha sido abonado", ex.Message);

        context.ChangeTracker.Clear();
        var persisted = await context.Sales.AsNoTracking().FirstAsync(s => s.Id == sale.Id);
        Assert.Equal(50m, persisted.AppliedRate);
        Assert.Equal(100m, persisted.TotalUSD);
        Assert.Equal(5000m, persisted.TotalBsS);
    }

    [Fact]
    public async Task UpdateExchangeRateAsync_OnHold_WhenNewTotalAtOrAbovePaid_Succeeds()
    {
        var (service, context, inventoryMock, _, _) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        const int actorId = 42;
        var sale = new Sale
        {
            Id = 902,
            Status = SaleStatus.OnHold,
            AppliedRate = 50m,
            Subtotal = 100m,
            SubtotalBsS = 5000m,
            TotalUSD = 100m,
            TotalBsS = 5000m,
            PriceListType = "Retail",
            CustomerId = 1,
            CustomerName = "Consumidor Final",
            ClaimedByUserId = actorId,
            ClaimAction = SaleClaimAction.Editing,
            ClaimedByUserName = "Actor 42",
            ClaimedAtUtc = DateTime.UtcNow
        };
        sale.Items.Add(new SaleItem
        {
            ProductId = 23,
            ProductName = "Producto Tarifa",
            Quantity = 1m,
            UnitPrice = 100m,
            UnitPriceBsS = 5000m,
            Subtotal = 100m,
            SubtotalBsS = 5000m,
            IsCustomPrice = false
        });
        sale.Payments.Add(new SalePayment
        {
            PaymentMethodId = 1,
            Amount = 60m,
            AmountBsS = 3000m,
            ExchangeRate = 50m
        });
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var repricedProduct = new ProductBuilder()
            .WithId(23)
            .WithSku("SKU-23")
            .WithName("Producto Tarifa")
            .WithCostAndMargin(30m, 100m)
            .BuildSaleProductInfo(); // PriceRetailUSD = 60m (== 60m paid)
        inventoryMock
            .Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(60m);
        inventoryMock
            .Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto> { repricedProduct });

        var updated = await service.UpdateExchangeRateAsync(sale.Id, 60m, actingUserId: actorId);

        Assert.Equal(60m, updated.AppliedRate);
        Assert.Equal(60m, updated.TotalUSD);
        Assert.Equal(3600m, updated.TotalBsS);

        context.ChangeTracker.Clear();
        var persisted = await context.Sales.AsNoTracking().FirstAsync(s => s.Id == sale.Id);
        Assert.Equal(60m, persisted.AppliedRate);
        Assert.Equal(60m, persisted.TotalUSD);
        Assert.Equal(3600m, persisted.TotalBsS);
    }
}

