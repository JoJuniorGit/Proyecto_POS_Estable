using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Interfaces;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace CommandCenter.Tests;

public class Sprint1PerformanceOptimizationTests
{
    private const int TestActorId = 42;

    private SalesDbContext GetInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .ConfigureWarnings(x => x.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new SalesDbContext(options);
    }

    private (SalesService service, SalesDbContext context, Mock<IInventoryService> mockInventory) CreateSalesService(SalesDbContext context)
    {
        var mockInventory = new Mock<IInventoryService>();
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<System.Threading.CancellationToken>())).ReturnsAsync(50m);
        var mockMediator = new Mock<IMediator>();
        var mockCashDrawer = new Mock<ICashDrawerService>();
        var mockSettings = new Mock<ISystemSettingsService>();

        mockCashDrawer
            .Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var service = new SalesService(context, mockInventory.Object, mockMediator.Object, mockCashDrawer.Object, mockSettings.Object);
        return (service, context, mockInventory);
    }

    [Fact]
    public async Task FullPosFlow_AddItem_UpdateQuantity_UpdateRate_CompleteSale_Succeeds()
    {
        using var context = GetInMemoryDbContext();
        var (service, _, mockInventory) = CreateSalesService(context);

        // Seed customer & payment method
        var customer = new Customer { Id = 1, Name = "Consumidor Final", CedulaOrRif = "V-00000000", IsDefault = true, IsActive = true };
        var paymentMethod = new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true };
        context.Customers.Add(customer);
        context.PaymentMethods.Add(paymentMethod);
        await context.SaveChangesAsync();

        var prod1 = new SaleProductInfoDto { Id = 101, Name = "Arroz 1kg", PriceUSD = 1.50m, PriceRetailUSD = 1.50m, IsActive = true };
        var prod2 = new SaleProductInfoDto { Id = 102, Name = "Harina PAN", PriceUSD = 1.20m, PriceRetailUSD = 1.20m, IsActive = true };

        mockInventory.Setup(i => i.GetSaleProductByIdAsync(101)).ReturnsAsync(prod1);
        mockInventory.Setup(i => i.GetSaleProductByIdAsync(102)).ReturnsAsync(prod2);
        mockInventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>()))
            .ReturnsAsync((IEnumerable<int> ids, CancellationToken _) => new List<SaleProductInfoDto> { prod1, prod2 }.Where(p => ids.Contains(p.Id)).ToList());

        // 1. Start Sale
        var saleDto = await service.StartSaleAsync();
        Assert.NotNull(saleDto);
        int saleId = saleDto.Id;

        // 2. Add items
        var updatedSale = await service.AddItemAsync(saleId, 101, 2m, 50m);
        Assert.Single(updatedSale.Items);
        Assert.Equal(3.00m, updatedSale.TotalUSD);
        Assert.Equal(150.00m, updatedSale.TotalBsS);

        updatedSale = await service.AddItemAsync(saleId, 102, 3m, 50m);
        Assert.Equal(2, updatedSale.Items.Count);
        Assert.Equal(6.60m, updatedSale.TotalUSD); // 2*1.50 + 3*1.20 = 3.00 + 3.60 = 6.60
        Assert.Equal(330.00m, updatedSale.TotalBsS); // 6.60 * 50 = 330.00

        // 3. Update quantity of item 1
        var item1 = updatedSale.Items.First(i => i.ProductId == 101);
        updatedSale = await service.UpdateItemQuantityAsync(saleId, item1.Id, 4m, 50m);
        Assert.Equal(9.60m, updatedSale.TotalUSD); // 4*1.50 + 3*1.20 = 6.00 + 3.60 = 9.60

        // 4. Update exchange rate to 60
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(60m);
        updatedSale = await service.UpdateExchangeRateAsync(saleId, 60m);
        Assert.Equal(9.60m, updatedSale.TotalUSD);
        Assert.Equal(576.00m, updatedSale.TotalBsS); // 9.60 * 60 = 576.00

        // 5. Complete Sale
        var payments = new List<PaymentInfo>
        {
            new PaymentInfo(1, 9.60m, 576.00m, null)
        };

        int invoiceNumber = await service.CompleteSaleAsync(saleId, 60m, payments, 0m);
        Assert.True(invoiceNumber > 0);

        var savedSale = await context.Sales.Include(s => s.Payments).Include(s => s.Items).FirstAsync(s => s.Id == saleId);
        Assert.Equal(SaleStatus.Completed, savedSale.Status);
        Assert.Equal(9.60m, savedSale.TotalUSD);
        Assert.Equal(invoiceNumber, savedSale.InvoiceNumber);
    }

    [Fact]
    public async Task UpdateSaleItemsAsync_UsesBatchProductFetch_AndReplacesItemsCorrectly()
    {
        using var context = GetInMemoryDbContext();
        var (service, _, mockInventory) = CreateSalesService(context);

        var customer = new Customer { Id = 2, Name = "Juan Perez", CedulaOrRif = "V-12345678", IsActive = true };
        var paymentMethod = new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true };
        context.Customers.Add(customer);
        context.PaymentMethods.Add(paymentMethod);
        await context.SaveChangesAsync();

        var prod1 = new SaleProductInfoDto { Id = 201, Name = "Aceite 1L", PriceUSD = 3.00m, PriceRetailUSD = 3.00m, IsActive = true };
        var prod2 = new SaleProductInfoDto { Id = 202, Name = "Azúcar 1kg", PriceUSD = 1.00m, PriceRetailUSD = 1.00m, IsActive = true };
        var prod3 = new SaleProductInfoDto { Id = 203, Name = "Café 500g", PriceUSD = 4.50m, PriceRetailUSD = 4.50m, IsActive = true };

        mockInventory.Setup(i => i.GetSaleProductByIdAsync(201)).ReturnsAsync(prod1);
        mockInventory.Setup(i => i.GetSaleProductByIdAsync(202)).ReturnsAsync(prod2);
        mockInventory.Setup(i => i.GetSaleProductByIdAsync(203)).ReturnsAsync(prod3);
        mockInventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>()))
            .ReturnsAsync((IEnumerable<int> ids, CancellationToken _) => new List<SaleProductInfoDto> { prod1, prod2, prod3 }.Where(p => ids.Contains(p.Id)).ToList());

        // Create an on-hold sale with prod1
        var sale = new Sale
        {
            Status = SaleStatus.OnHold,
            Date = DateTime.UtcNow,
            CustomerId = 2,
            CustomerName = "Juan Perez",
            CustomerCedula = "V-12345678",
            AppliedRate = 50m,
            TotalUSD = 3.00m,
            Subtotal = 3.00m,
            TotalBsS = 150m,
            SubtotalBsS = 150m,
            Items = new List<SaleItem>
            {
                new SaleItem { ProductId = 201, ProductName = "Aceite 1L", Quantity = 1m, UnitPrice = 3.00m, Subtotal = 3.00m }
            }
        };
        sale.ClaimedByUserId = TestActorId;
        sale.ClaimAction = SaleClaimAction.Editing;
        sale.ClaimedByUserName = "Test Actor";
        sale.ClaimedAtUtc = DateTime.UtcNow;
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var request = new UpdateSaleItemsRequestDto
        {
            Items = new List<UpdateSaleItemDto>
            {
                new UpdateSaleItemDto { ProductId = 202, Quantity = 2m, UnitPrice = 1.00m },
                new UpdateSaleItemDto { ProductId = 203, Quantity = 1m, UnitPrice = 4.50m }
            }
        };

        var result = await service.UpdateSaleItemsAsync(sale.Id, request, actingUserId: TestActorId);

        Assert.Equal(2, result.Items.Count);
        Assert.Contains(result.Items, i => i.ProductId == 202 && i.Quantity == 2m);
        Assert.Contains(result.Items, i => i.ProductId == 203 && i.Quantity == 1m);
        Assert.Equal(6.50m, result.TotalUSD); // 2*1.00 + 1*4.50 = 6.50
        Assert.Equal(325.00m, result.TotalBsS); // 6.50 * 50 = 325.00

        // Verify batch method was called
        mockInventory.Verify(i => i.GetSaleProductsByIdsAsync(It.Is<IEnumerable<int>>(ids => ids.Contains(202) && ids.Contains(203))), Times.AtLeastOnce());
    }

    [Fact]
    public async Task AddItemAsync_WhenRateExact_RoundsAppliedRateToCeiling2Decimals()
    {
        using var context = GetInMemoryDbContext();
        var (service, _, mockInventory) = CreateSalesService(context);

        context.Customers.Add(new Customer { Id = 1, Name = "Consumidor Final", CedulaOrRif = "V-00000000", IsDefault = true, IsActive = true });
        await context.SaveChangesAsync();

        var prod1 = new SaleProductInfoDto { Id = 301, Name = "Arroz 1kg", PriceUSD = 1.50m, PriceRetailUSD = 1.50m, IsActive = true };
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(36.51m);
        mockInventory.Setup(i => i.GetSaleProductByIdAsync(301)).ReturnsAsync(prod1);
        mockInventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>()))
            .ReturnsAsync((IEnumerable<int> ids, CancellationToken _) => new List<SaleProductInfoDto> { prod1 }.Where(p => ids.Contains(p.Id)).ToList());

        var saleDto = await service.StartSaleAsync();
        var updatedSale = await service.AddItemAsync(saleDto.Id, 301, 1m, 36.502175m);

        Assert.Equal(36.51m, updatedSale.AppliedRate);
        Assert.Equal(54.77m, updatedSale.Items.Single(i => i.ProductId == 301).UnitPriceBsS);
    }

    [Fact]
    public async Task UpdateExchangeRateAsync_WhenRateExact_RoundsAppliedRateToCeiling2Decimals()
    {
        using var context = GetInMemoryDbContext();
        var (service, _, mockInventory) = CreateSalesService(context);

        context.Customers.Add(new Customer { Id = 1, Name = "Consumidor Final", CedulaOrRif = "V-00000000", IsDefault = true, IsActive = true });
        await context.SaveChangesAsync();

        var prod1 = new SaleProductInfoDto { Id = 302, Name = "Harina PAN", PriceUSD = 1.20m, PriceRetailUSD = 1.20m, IsActive = true };
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(36.51m);
        mockInventory.Setup(i => i.GetSaleProductByIdAsync(302)).ReturnsAsync(prod1);
        mockInventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>()))
            .ReturnsAsync((IEnumerable<int> ids, CancellationToken _) => new List<SaleProductInfoDto> { prod1 }.Where(p => ids.Contains(p.Id)).ToList());

        var saleDto = await service.StartSaleAsync();
        await service.AddItemAsync(saleDto.Id, 302, 2m, 36.5022m);

        var updatedSale = await service.UpdateExchangeRateAsync(saleDto.Id, 36.502175m);

        Assert.Equal(36.51m, updatedSale.AppliedRate);

        var savedSale = await context.Sales.FirstAsync(s => s.Id == saleDto.Id);
        Assert.Equal(36.51m, savedSale.AppliedRate);
    }

    [Fact]
    public async Task CompleteSaleAsync_WhenRateExact_RoundsAppliedRateToCeiling2Decimals()
    {
        using var context = GetInMemoryDbContext();
        var (service, _, mockInventory) = CreateSalesService(context);

        context.Customers.Add(new Customer { Id = 1, Name = "Consumidor Final", CedulaOrRif = "V-00000000", IsDefault = true, IsActive = true });
        var paymentMethod = new PaymentMethod { Id = 3, Name = "Punto de Venta", IsCash = false };
        context.PaymentMethods.Add(paymentMethod);
        await context.SaveChangesAsync();

        var prod1 = new SaleProductInfoDto { Id = 303, Name = "Aceite 1L", PriceUSD = 1.50m, PriceRetailUSD = 1.50m, IsActive = true };
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(36.51m);
        mockInventory.Setup(i => i.GetSaleProductByIdAsync(303)).ReturnsAsync(prod1);
        mockInventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>()))
            .ReturnsAsync((IEnumerable<int> ids, CancellationToken _) => new List<SaleProductInfoDto> { prod1 }.Where(p => ids.Contains(p.Id)).ToList());

        var saleDto = await service.StartSaleAsync();
        await service.AddItemAsync(saleDto.Id, 303, 1m, 36.5022m);

        var amountLocal = Math.Round(1.50m * 36.51m, 2, MidpointRounding.AwayFromZero);
        var payments = new List<PaymentInfo> { new PaymentInfo(3, 1.50m, amountLocal, null) };

        int invoiceNumber = await service.CompleteSaleAsync(saleDto.Id, 36.502175m, payments, 0m);
        Assert.True(invoiceNumber > 0);

        var savedSale = await context.Sales.FirstAsync(s => s.Id == saleDto.Id);
        Assert.Equal(36.51m, savedSale.AppliedRate);
    }
}
