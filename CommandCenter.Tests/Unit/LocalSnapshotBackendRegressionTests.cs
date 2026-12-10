using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
using CashDrawerStatus = Sales.Module.Entities.CashDrawerStatus;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Regresión del caso exacto 1000,00 Bs.S @ 937,36: la pata local de una línea con precio manual
/// es la fuente de verdad y no puede re-derivarse de UnitPrice × tasa (1,0668 USD → 999,98).
/// Cubre alta, reemplazo, preview + cobro exacto y la pata USD canónica.
/// </summary>
public class LocalSnapshotBackendRegressionTests
{
    private const decimal Rate = 937.36m;
    private const int ProductId = 937;

    private static async Task<(SalesService Service, SalesDbContext Context)> CreateServiceAsync(decimal rate = Rate)
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(rate);
        var product = new ProductBuilder()
            .WithId(ProductId)
            .WithSku("SKU-937")
            .WithName("Producto Manual")
            .WithManualRetailPrice(10m)
            .BuildSaleProductInfo();
        inventory.Setup(i => i.GetSaleProductByIdAsync(ProductId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(product);
        inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto> { product });

        var cashDrawer = new Mock<ICashDrawerService>();
        cashDrawer.Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var service = new SalesService(
            context,
            inventory.Object,
            Mock.Of<IDomainEventDispatcher>(),
            cashDrawer.Object,
            Mock.Of<ISystemSettingsService>());

        return (service, context);
    }

    [Fact]
    public async Task AddItemAsync_WithLocalManualPriceAt93736_PreservesExact1000BsS()
    {
        var (service, _) = await CreateServiceAsync();
        var sale = await service.StartSaleAsync();

        var updated = await service.AddItemAsync(
            sale.Id,
            ProductId,
            1m,
            Rate,
            customUnitPriceUsd: null,
            customUnitPriceLocal: 1000.00m,
            isPriceOverrideAuthorized: true);

        var item = Assert.Single(updated.Items);
        Assert.Equal(1.0668m, item.UnitPrice);
        Assert.Equal(1000.00m, item.UnitPriceBsS);
        Assert.Equal(1000.00m, item.SubtotalBsS);
        Assert.Equal(1000.00m, updated.TotalBsS);
        Assert.NotEqual(999.98m, item.UnitPriceBsS);
        Assert.NotEqual(999.98m, updated.TotalBsS);
    }

    [Fact]
    public async Task AddItemAsync_WithLocalManualPriceAndQuantityTwo_TotalsAre2000BsS()
    {
        var (service, _) = await CreateServiceAsync();
        var sale = await service.StartSaleAsync();

        var updated = await service.AddItemAsync(
            sale.Id,
            ProductId,
            2m,
            Rate,
            customUnitPriceUsd: null,
            customUnitPriceLocal: 1000.00m,
            isPriceOverrideAuthorized: true);

        var item = Assert.Single(updated.Items);
        Assert.Equal(2m, item.Quantity);
        Assert.Equal(1000.00m, item.UnitPriceBsS);
        Assert.Equal(2000.00m, item.SubtotalBsS);
        Assert.Equal(2000.00m, updated.TotalBsS);
        Assert.NotEqual(1999.96m, updated.TotalBsS);
    }

    [Fact]
    public async Task AddItemAsync_ReplaceSaleItemIdWithLocalManualPrice_PreservesExact1000BsS()
    {
        var (service, _) = await CreateServiceAsync();
        var sale = await service.StartSaleAsync();
        var added = await service.AddItemAsync(sale.Id, ProductId, 1m, Rate);
        int itemId = Assert.Single(added.Items).Id;

        var replaced = await service.AddItemAsync(
            sale.Id,
            ProductId,
            1m,
            Rate,
            customUnitPriceUsd: null,
            customUnitPriceLocal: 1000.00m,
            isPriceOverrideAuthorized: true,
            replaceSaleItemId: itemId);

        var item = Assert.Single(replaced.Items);
        Assert.Equal(itemId, item.Id);
        Assert.True(item.IsCustomPrice);
        Assert.Equal(1000.00m, item.UnitPriceBsS);
        Assert.Equal(1000.00m, item.SubtotalBsS);
        Assert.Equal(1000.00m, replaced.TotalBsS);
    }

    [Fact]
    public async Task AddItemAsync_ReplaceSaleItemIdWithQuantityTwo_TotalsAre2000BsS()
    {
        var (service, _) = await CreateServiceAsync();
        var sale = await service.StartSaleAsync();
        var added = await service.AddItemAsync(sale.Id, ProductId, 1m, Rate);
        int itemId = Assert.Single(added.Items).Id;

        var replaced = await service.AddItemAsync(
            sale.Id,
            ProductId,
            2m,
            Rate,
            customUnitPriceUsd: null,
            customUnitPriceLocal: 1000.00m,
            isPriceOverrideAuthorized: true,
            replaceSaleItemId: itemId);

        var item = Assert.Single(replaced.Items);
        Assert.Equal(2m, item.Quantity);
        Assert.Equal(2000.00m, item.SubtotalBsS);
        Assert.Equal(2000.00m, replaced.TotalBsS);
    }

    [Fact]
    public async Task CheckoutPreviewAndComplete_WithExactLocalPayment_LeavesZeroRemainingAndChange()
    {
        var (service, context) = await CreateServiceAsync();
        var sale = await service.StartSaleAsync();
        await service.AddItemAsync(
            sale.Id,
            ProductId,
            1m,
            Rate,
            customUnitPriceUsd: null,
            customUnitPriceLocal: 1000.00m,
            isPriceOverrideAuthorized: true);

        var checkout = new CheckoutCalculationService(service);
        var preview = await checkout.CalculatePreviewAsync(sale.Id, new CheckoutPreviewRequest
        {
            ExchangeRate = Rate,
            Payments = new List<SalePaymentDto>
            {
                new() { PaymentMethodId = 2, Amount = 0m, AmountBsS = 1000.00m }
            }
        });

        Assert.Equal(1000.00m, preview.TotalBsS);
        Assert.Equal(0m, preview.RemainingBalanceBsS);
        Assert.Equal(0m, preview.ChangeDueBsS);
        Assert.Equal(0m, preview.ChangeDueUSD);
        Assert.Equal(0m, Math.Round(preview.RemainingBalanceUSD, 2, MidpointRounding.AwayFromZero));
        Assert.True(preview.IsFullyPaid);

        int invoice = await service.CompleteSaleAsync(
            sale.Id,
            Rate,
            new[] { new PaymentInfo(2, 0m, 1000.00m, null) });

        Assert.True(invoice > 0);
        var completed = await context.Sales.AsNoTracking().SingleAsync(s => s.Id == sale.Id);
        Assert.Equal(SaleStatus.Completed, completed.Status);
        Assert.Equal(1000.00m, completed.TotalBsS);
        Assert.Equal(1000.00m, completed.FinalPaidAmountBsS);
        Assert.Equal(0m, completed.RoundingAdjustment);
    }

    [Fact]
    public async Task AddItemAsync_WithManualUsdOnlyAt93736_UsesCanonicalCeiling9373_60()
    {
        var (service, _) = await CreateServiceAsync();
        var sale = await service.StartSaleAsync();

        var updated = await service.AddItemAsync(
            sale.Id,
            ProductId,
            1m,
            Rate,
            customUnitPriceUsd: 10.00m,
            customUnitPriceLocal: null,
            isPriceOverrideAuthorized: true);

        var item = Assert.Single(updated.Items);
        Assert.Equal(10.00m, item.UnitPrice);
        Assert.Equal(9373.60m, item.UnitPriceBsS);
        Assert.Equal(9373.60m, updated.TotalBsS);
    }

    [Fact]
    public async Task AddItemAsync_WithContradictingManualPairsAt93736_IsRejected()
    {
        var (service, context) = await CreateServiceAsync();
        var sale = await service.StartSaleAsync();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.AddItemAsync(
            sale.Id,
            ProductId,
            1m,
            Rate,
            customUnitPriceUsd: 1.00m,
            customUnitPriceLocal: 100_000m,
            isPriceOverrideAuthorized: true));

        Assert.Equal("customUnitPriceLocal", ex.ParamName);
        Assert.Contains("no coincide con el precio en USD a la tasa de cambio vigente", ex.Message);
        Assert.Empty(await context.SaleItems.Where(i => i.SaleId == sale.Id).ToListAsync());
    }
}
