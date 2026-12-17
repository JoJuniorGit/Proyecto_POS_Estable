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

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Bug 2.3 (S1): customer change is never a RoundingAdjustment. Preview and persisted sale
/// compute the rounding residual after subtracting the change actually given, so large USD cash
/// overpayments complete cleanly without triggering the CompleteSaleRequest range guard.
/// </summary>
public class PilotFixBackendCheckoutRoundingTests
{
    private const decimal Rate = 939.92m;

    private sealed class CheckoutHarness : IDisposable
    {
        public SalesDbContext Context { get; }
        public SalesService Sales { get; }
        public CheckoutCalculationService Preview { get; }
        public Mock<IInventoryService> Inventory { get; }

        private CheckoutHarness(
            SalesDbContext context,
            SalesService sales,
            CheckoutCalculationService preview,
            Mock<IInventoryService> inventory)
        {
            Context = context;
            Sales = sales;
            Preview = preview;
            Inventory = inventory;
        }

        public static async Task<CheckoutHarness> CreateAsync()
        {
            var context = TestDatabaseFactory.CreateSalesDbContext();
            await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

            var inventory = new Mock<IInventoryService>();
            inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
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
            settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                    keys.Distinct().ToDictionary(key => key, key => (string?)null));

            var drawer = new CashDrawerService(context);
            await drawer.OpenSessionAsync(0m, Rate, openingBalanceUsd: 100m);

            var sales = new SalesService(
                context,
                inventory.Object,
                Mock.Of<IDomainEventDispatcher>(),
                drawer,
                settings.Object);
            var preview = new CheckoutCalculationService(sales, settings.Object);
            return new CheckoutHarness(context, sales, preview, inventory);
        }

        public async Task<int> CreateSaleAsync(int productId, decimal priceUsd)
        {
            var product = new SaleProductInfoDto
            {
                Id = productId,
                Name = $"Producto {productId}",
                IsActive = true,
                IsDeleted = false,
                PriceUSD = priceUsd,
                PriceRetailUSD = priceUsd,
                PriceWholesaleUSD = priceUsd,
                CostPriceUSD = Math.Round(priceUsd * 0.5m, 2, MidpointRounding.AwayFromZero),
                IsFractional = true
            };
            Inventory.Setup(i => i.GetSaleProductByIdAsync(productId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(product);
            Inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<SaleProductInfoDto> { product });

            var sale = await Sales.StartSaleAsync(cashierId: 1);
            await Sales.AddItemAsync(sale.Id, productId, 1m, Rate);
            return sale.Id;
        }

        public void Dispose() => Context.Dispose();
    }

    [Theory]
    [InlineData(10, 20, 10, 9399.20, 9399.20)]
    [InlineData(1, 10, 9, 939.92, 8459.28)]
    public async Task PreviewAndComplete_UsdCashOverpay_ComputesChangeAndZeroRoundingResidual(
        decimal priceUsd,
        decimal paidUsd,
        decimal changeUsd,
        decimal expectedTotalBsS,
        decimal expectedChangeBsS)
    {
        using var harness = await CheckoutHarness.CreateAsync();
        int productId = priceUsd == 10m ? 201 : 202;
        int saleId = await harness.CreateSaleAsync(productId, priceUsd);
        decimal paidBsS = paidUsd * Rate;

        var preview = await harness.Preview.CalculatePreviewAsync(saleId, new CheckoutPreviewRequest
        {
            ExchangeRate = Rate,
            Payments = new List<SalePaymentDto>
            {
                new() { PaymentMethodId = 1, Amount = paidUsd, AmountBsS = paidBsS, ExchangeRate = Rate }
            }
        });

        Assert.True(preview.IsFullyPaid);
        Assert.Equal(expectedTotalBsS, preview.TotalBsS);
        Assert.Equal(paidBsS, preview.TotalPaidBsS);
        Assert.Equal(expectedChangeBsS, preview.ChangeDueBsS);
        Assert.Equal(changeUsd, preview.ChangeDueUSD);
        Assert.Equal(0m, preview.RoundingAdjustment);

        int invoice = await harness.Sales.CompleteSaleAsync(
            saleId,
            Rate,
            new[] { new PaymentInfo(1, paidUsd, paidBsS, null) },
            changeLegs: new List<CheckoutChangeLegRequest>
            {
                new() { PaymentMethodId = 1, Amount = changeUsd }
            });

        Assert.True(invoice > 0);
        var savedSale = await harness.Context.Sales.AsNoTracking().SingleAsync(s => s.Id == saleId);
        Assert.Equal(SaleStatus.Completed, savedSale.Status);
        Assert.Equal(expectedTotalBsS, savedSale.TotalBsS);
        Assert.Equal(paidBsS, savedSale.FinalPaidAmountBsS);
        Assert.Equal(0m, savedSale.RoundingAdjustment);

        var changeTx = await harness.Context.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.SaleId == saleId
                && t.Type == CashTransactionType.Expense
                && t.Source == CashTransactionSource.SalePayment);
        Assert.True(changeTx.IsPhysicalCash);
        Assert.Equal(expectedChangeBsS, changeTx.AmountLocal);
        Assert.Equal(changeUsd, changeTx.AmountUsd);
    }
}
