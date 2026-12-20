using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.Constants;
using Core.DTOs;
using Core.Events;
using Core.Interfaces;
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

namespace CommandCenter.Tests.Unit;

public sealed class CheckoutToleranceSettingsTests
{
    private const decimal Rate = 50m;
    private const int UsdCashMethodId = 1;
    private const int BsSCashMethodId = 2;
    private const int PosMethodId = 3;

    private sealed class Harness : IDisposable
    {
        public SalesDbContext Context { get; }
        public SalesService Sales { get; }
        public CheckoutCalculationService Preview { get; }
        public CashDrawerService Drawer { get; }
        public Mock<IInventoryService> Inventory { get; }
        public Dictionary<string, string?> Store { get; } = new(StringComparer.Ordinal);
        public int SessionId { get; }

        private Harness(
            SalesDbContext context,
            SalesService sales,
            CheckoutCalculationService preview,
            CashDrawerService drawer,
            Mock<IInventoryService> inventory,
            int sessionId)
        {
            Context = context;
            Sales = sales;
            Preview = preview;
            Drawer = drawer;
            Inventory = inventory;
            SessionId = sessionId;
        }

        public static async Task<Harness> CreateAsync(
            decimal saleUnder = 1.00m,
            decimal saleOver = 1.00m,
            decimal changeShort = 1.00m,
            decimal changeOver = 1.00m,
            bool applyElectronic = false,
            decimal openingBsS = 5000m)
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
            var harness = new Harness(context, null!, null!, null!, inventory, 0);
            harness.Store[SettingKeys.Checkout.SaleUnderpaymentToleranceBsS] = saleUnder.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            harness.Store[SettingKeys.Checkout.SaleOverpaymentToleranceBsS] = saleOver.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            harness.Store[SettingKeys.Checkout.ChangeShortfallToleranceBsS] = changeShort.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            harness.Store[SettingKeys.Checkout.ChangeOverpaymentToleranceBsS] = changeOver.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            harness.Store[SettingKeys.Checkout.ApplySaleTolerancesToElectronicMethods] = applyElectronic.ToString();

            settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
                .ReturnsAsync((string key) => harness.Store.GetValueOrDefault(key));
            settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                    keys.Distinct().ToDictionary(key => key, key => harness.Store.GetValueOrDefault(key)));

            var drawer = new CashDrawerService(context);
            var session = await drawer.OpenSessionAsync(openingBsS, Rate, openingBalanceUsd: 100m);

            var sales = new SalesService(context, inventory.Object, Mock.Of<IDomainEventDispatcher>(), drawer, settings.Object);
            var preview = new CheckoutCalculationService(sales, settings.Object);
            return new Harness(context, sales, preview, drawer, inventory, session.Id)
            {
                StoreCopyFrom = harness.Store
            };
        }

        private Dictionary<string, string?> StoreCopyFrom
        {
            init
            {
                foreach (var kv in value)
                {
                    Store[kv.Key] = kv.Value;
                }
            }
        }

        public async Task<int> SeedSaleAsync(int productId, decimal priceUsd)
        {
            var product = new SaleProductInfoDto
            {
                Id = productId,
                Name = $"Prod {productId}",
                IsActive = true,
                IsDeleted = false,
                PriceUSD = priceUsd,
                PriceRetailUSD = priceUsd,
                PriceWholesaleUSD = priceUsd,
                CostPriceUSD = Math.Round(priceUsd * 0.5m, 2, MidpointRounding.AwayFromZero),
                IsFractional = true
            };
            Inventory.Setup(i => i.GetSaleProductByIdAsync(productId, It.IsAny<CancellationToken>())).ReturnsAsync(product);
            Inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<SaleProductInfoDto> { product });

            var sale = await Sales.StartSaleAsync(cashierId: 1);
            await Sales.AddItemAsync(sale.Id, productId, 1m, Rate);
            return sale.Id;
        }

        public void Dispose() => Context.Dispose();
    }

    [Fact]
    public async Task SettingsController_GetAndPutCheckoutTolerances_EnforcesRbacRangeAndAlias()
    {
        var store = new Dictionary<string, string?>(StringComparer.Ordinal);
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync((string key) => store.GetValueOrDefault(key));
        settings.Setup(s => s.SetSettingsAsync(It.IsAny<IReadOnlyDictionary<string, string>>()))
            .Callback<IReadOnlyDictionary<string, string>>(values =>
            {
                foreach (var kv in values)
                {
                    store[kv.Key] = kv.Value;
                }
            })
            .Returns(Task.CompletedTask);

        var admin = new Mock<ICurrentUserService>();
        admin.SetupGet(u => u.CanMutateSettings).Returns(true);
        var controller = new SettingsPricingController(settings.Object, admin.Object);

        // Invalid stored value falls back to default 1.00 / false
        store[SettingKeys.Checkout.SaleUnderpaymentToleranceBsS] = "99.00";
        var initial = await controller.GetCheckoutTolerancesAsync();
        var initialDto = Assert.IsType<CheckoutToleranceSettingsDto>(Assert.IsType<OkObjectResult>(initial.Result).Value);
        Assert.Equal(1.00m, initialDto.SaleUnderpaymentToleranceBsS);
        Assert.Equal(1.00m, initialDto.SaleOverpaymentToleranceBsS);
        Assert.Equal(1.00m, initialDto.ChangeShortfallToleranceBsS);
        Assert.Equal(1.00m, initialDto.ChangeOverpaymentToleranceBsS);
        Assert.False(initialDto.ApplySaleTolerancesToElectronicMethods);

        // Out of range rejected
        var bad = await controller.SetCheckoutTolerancesAsync(new CheckoutToleranceSettingsDto
        {
            SaleUnderpaymentToleranceBsS = 50.01m
        });
        Assert.IsType<BadRequestObjectResult>(bad.Result);

        // Valid save persists all 5 keys + alias
        var savedResult = await controller.SetCheckoutTolerancesAsync(new CheckoutToleranceSettingsDto
        {
            SaleUnderpaymentToleranceBsS = 2.00m,
            SaleOverpaymentToleranceBsS = 1.50m,
            ChangeShortfallToleranceBsS = 3.00m,
            ChangeOverpaymentToleranceBsS = 0.50m,
            ApplySaleTolerancesToElectronicMethods = true
        });
        var savedDto = Assert.IsType<CheckoutToleranceSettingsDto>(Assert.IsType<OkObjectResult>(savedResult.Result).Value);
        Assert.Equal(2.00m, savedDto.SaleUnderpaymentToleranceBsS);
        Assert.Equal(1.50m, savedDto.SaleOverpaymentToleranceBsS);
        Assert.Equal(3.00m, savedDto.ChangeShortfallToleranceBsS);
        Assert.Equal(0.50m, savedDto.ChangeOverpaymentToleranceBsS);
        Assert.True(savedDto.ApplySaleTolerancesToElectronicMethods);
        Assert.Equal("2.00", store[SettingKeys.Checkout.CashBsSSettlementToleranceBsS]);

        // Non-admin forbidden
        var nonAdmin = new Mock<ICurrentUserService>();
        nonAdmin.SetupGet(u => u.CanMutateSettings).Returns(false);
        var forbiddenController = new SettingsPricingController(settings.Object, nonAdmin.Object);
        var forbidden = await forbiddenController.SetCheckoutTolerancesAsync(savedDto);
        var obj = Assert.IsType<ObjectResult>(forbidden.Result);
        Assert.Equal(403, obj.StatusCode);
    }

    [Fact]
    public async Task FourIndependentTolerances_AcceptAtBoundaryAndRejectOneCentBeyond()
    {
        // 1) Sale underpayment = 2.00 -> accept 498.00 (-2.00), reject 497.99
        using (var h = await Harness.CreateAsync(saleUnder: 2.00m, saleOver: 1.50m, changeShort: 3.00m, changeOver: 0.50m))
        {
            int okSaleId = await h.SeedSaleAsync(101, 10m); // 500.00 Bs.S
            var preview = await h.Preview.CalculatePreviewAsync(okSaleId, new CheckoutPreviewRequest
            {
                ExchangeRate = Rate,
                Payments = new[] { new SalePaymentDto { PaymentMethodId = BsSCashMethodId, AmountBsS = 498.00m } }
            });
            Assert.True(preview.IsFullyPaid);
            Assert.Equal(-2.00m, preview.RoundingAdjustment);
            Assert.Equal(2.00m, preview.SaleUnderpaymentToleranceBsS);
            Assert.Equal(1.50m, preview.SaleOverpaymentToleranceBsS);
            Assert.Equal(3.00m, preview.ChangeShortfallToleranceBsS);
            Assert.Equal(0.50m, preview.ChangeOverpaymentToleranceBsS);

            await h.Sales.CompleteSaleAsync(okSaleId, Rate, new[] { new PaymentInfo(BsSCashMethodId, 0m, 498.00m, null) });
            var saved = await h.Context.Sales.AsNoTracking().SingleAsync(s => s.Id == okSaleId);
            Assert.Equal(500.00m, saved.TotalBsS);
            Assert.Equal(-2.00m, saved.RoundingAdjustment);

            int badSaleId = await h.SeedSaleAsync(102, 10m);
            await Assert.ThrowsAsync<ArgumentException>(() =>
                h.Sales.CompleteSaleAsync(badSaleId, Rate, new[] { new PaymentInfo(BsSCashMethodId, 0m, 497.99m, null) }));
        }

        // 2) Sale overpayment = 1.50 -> accept 501.50 with 0 change (+1.50), 501.51 requires full change
        using (var h = await Harness.CreateAsync(saleUnder: 2.00m, saleOver: 1.50m, changeShort: 3.00m, changeOver: 0.50m))
        {
            int okSaleId = await h.SeedSaleAsync(103, 10m);
            var preview = await h.Preview.CalculatePreviewAsync(okSaleId, new CheckoutPreviewRequest
            {
                ExchangeRate = Rate,
                Payments = new[] { new SalePaymentDto { PaymentMethodId = BsSCashMethodId, AmountBsS = 501.50m } }
            });
            Assert.True(preview.IsFullyPaid);
            Assert.Equal(0m, preview.ChangeDueBsS);
            Assert.Equal(1.50m, preview.RoundingAdjustment);

            await h.Sales.CompleteSaleAsync(okSaleId, Rate, new[] { new PaymentInfo(BsSCashMethodId, 0m, 501.50m, null) });
            var saved = await h.Context.Sales.AsNoTracking().SingleAsync(s => s.Id == okSaleId);
            Assert.Equal(1.50m, saved.RoundingAdjustment);

            int overSaleId = await h.SeedSaleAsync(104, 10m);
            var overPreview = await h.Preview.CalculatePreviewAsync(overSaleId, new CheckoutPreviewRequest
            {
                ExchangeRate = Rate,
                Payments = new[] { new SalePaymentDto { PaymentMethodId = BsSCashMethodId, AmountBsS = 501.51m } }
            });
            Assert.Equal(1.51m, overPreview.ChangeDueBsS);
        }

        // 3) Change shortfall = 3.00 -> accept 47.00 of 50.00 (+3.00), reject 46.99
        using (var h = await Harness.CreateAsync(saleUnder: 2.00m, saleOver: 1.50m, changeShort: 3.00m, changeOver: 0.50m))
        {
            int okSaleId = await h.SeedSaleAsync(105, 10m);
            await h.Sales.CompleteSaleAsync(
                okSaleId,
                Rate,
                new[] { new PaymentInfo(BsSCashMethodId, 0m, 550.00m, null) },
                changeLegs: new List<CheckoutChangeLegRequest> { new() { PaymentMethodId = BsSCashMethodId, Amount = 47.00m } });
            var saved = await h.Context.Sales.AsNoTracking().SingleAsync(s => s.Id == okSaleId);
            Assert.Equal(3.00m, saved.RoundingAdjustment);

            int badSaleId = await h.SeedSaleAsync(106, 10m);
            var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
                h.Sales.CompleteSaleAsync(
                    badSaleId,
                    Rate,
                    new[] { new PaymentInfo(BsSCashMethodId, 0m, 550.00m, null) },
                    changeLegs: new List<CheckoutChangeLegRequest> { new() { PaymentMethodId = BsSCashMethodId, Amount = 46.99m } }));
            Assert.Contains("Vuelto faltante fuera de tolerancia", ex.Message);
        }

        // 4) Change overpayment = 0.50 -> accept 50.50 of 50.00 (-0.50 + real CashTransaction Expense), reject 50.51
        using (var h = await Harness.CreateAsync(saleUnder: 2.00m, saleOver: 1.50m, changeShort: 3.00m, changeOver: 0.50m))
        {
            int okSaleId = await h.SeedSaleAsync(107, 10m);
            await h.Sales.CompleteSaleAsync(
                okSaleId,
                Rate,
                new[] { new PaymentInfo(BsSCashMethodId, 0m, 550.00m, null) },
                changeLegs: new List<CheckoutChangeLegRequest> { new() { PaymentMethodId = BsSCashMethodId, Amount = 50.50m } });
            var saved = await h.Context.Sales.AsNoTracking().SingleAsync(s => s.Id == okSaleId);
            Assert.Equal(-0.50m, saved.RoundingAdjustment);

            var changeTx = await h.Context.CashTransactions.AsNoTracking()
                .SingleAsync(t => t.SaleId == okSaleId && t.Type == CashTransactionType.Expense);
            Assert.Equal(50.50m, changeTx.AmountLocal);

            // Check netPaidLocal cap in returns matches actual paid minus actual change given
            var returnService = new SalesReturnService(
                h.Context,
                h.Inventory.Object,
                h.Drawer,
                Mock.Of<ICustomerCreditService>(),
                Mock.Of<ISystemSettingsService>());
            var netPaid = await returnService.ComputeNetPaidBySaleAsync(saved, null, CancellationToken.None);
            Assert.Equal(499.50m, netPaid.NetPaidLocal);

            int badSaleId = await h.SeedSaleAsync(108, 10m);
            var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
                h.Sales.CompleteSaleAsync(
                    badSaleId,
                    Rate,
                    new[] { new PaymentInfo(BsSCashMethodId, 0m, 550.00m, null) },
                    changeLegs: new List<CheckoutChangeLegRequest> { new() { PaymentMethodId = BsSCashMethodId, Amount = 50.51m } }));
            Assert.Contains("Sobre-vuelto fuera de tolerancia", ex.Message);
        }
    }

    [Fact]
    public async Task ZeroTolerances_EnforceStrictExactSettlementAndChange()
    {
        using var h = await Harness.CreateAsync(saleUnder: 0m, saleOver: 0m, changeShort: 0m, changeOver: 0m);

        int underSaleId = await h.SeedSaleAsync(201, 10m);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            h.Sales.CompleteSaleAsync(underSaleId, Rate, new[] { new PaymentInfo(BsSCashMethodId, 0m, 499.99m, null) }));

        int overSaleId = await h.SeedSaleAsync(202, 10m);
        var overPreview = await h.Preview.CalculatePreviewAsync(overSaleId, new CheckoutPreviewRequest
        {
            ExchangeRate = Rate,
            Payments = new[] { new SalePaymentDto { PaymentMethodId = BsSCashMethodId, AmountBsS = 500.01m } }
        });
        Assert.Equal(0.01m, overPreview.ChangeDueBsS);

        int shortChangeSaleId = await h.SeedSaleAsync(203, 10m);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            h.Sales.CompleteSaleAsync(
                shortChangeSaleId,
                Rate,
                new[] { new PaymentInfo(BsSCashMethodId, 0m, 550.00m, null) },
                changeLegs: new List<CheckoutChangeLegRequest> { new() { PaymentMethodId = BsSCashMethodId, Amount = 49.99m } }));

        int overChangeSaleId = await h.SeedSaleAsync(204, 10m);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            h.Sales.CompleteSaleAsync(
                overChangeSaleId,
                Rate,
                new[] { new PaymentInfo(BsSCashMethodId, 0m, 550.00m, null) },
                changeLegs: new List<CheckoutChangeLegRequest> { new() { PaymentMethodId = BsSCashMethodId, Amount = 50.01m } }));
    }

    [Fact]
    public async Task ElectronicFlag_ControlsElectronicTolerancesWithoutEnablingPhysicalChange()
    {
        // Flag = false -> electronic short & over rejected
        using (var h = await Harness.CreateAsync(saleUnder: 2.00m, saleOver: 1.50m, applyElectronic: false))
        {
            int saleId = await h.SeedSaleAsync(301, 10m);
            await Assert.ThrowsAsync<ArgumentException>(() =>
                h.Sales.CompleteSaleAsync(saleId, Rate, new[] { new PaymentInfo(PosMethodId, 0m, 499.00m, null) }));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                h.Sales.CompleteSaleAsync(saleId, Rate, new[] { new PaymentInfo(PosMethodId, 0m, 501.00m, null) }));
        }

        // Flag = true -> electronic within tolerance accepted without change, above rejected
        using (var h = await Harness.CreateAsync(saleUnder: 2.00m, saleOver: 1.50m, applyElectronic: true))
        {
            int underId = await h.SeedSaleAsync(302, 10m);
            await h.Sales.CompleteSaleAsync(underId, Rate, new[] { new PaymentInfo(PosMethodId, 0m, 498.00m, null) });
            var savedUnder = await h.Context.Sales.AsNoTracking().SingleAsync(s => s.Id == underId);
            Assert.Equal(-2.00m, savedUnder.RoundingAdjustment);

            int overId = await h.SeedSaleAsync(303, 10m);
            await h.Sales.CompleteSaleAsync(overId, Rate, new[] { new PaymentInfo(PosMethodId, 0m, 501.50m, null) });
            var savedOver = await h.Context.Sales.AsNoTracking().SingleAsync(s => s.Id == overId);
            Assert.Equal(1.50m, savedOver.RoundingAdjustment);
            Assert.Empty(await h.Context.CashTransactions.AsNoTracking()
                .Where(t => t.SaleId == overId && t.Type == CashTransactionType.Expense).ToListAsync());

            int badOverId = await h.SeedSaleAsync(304, 10m);
            await Assert.ThrowsAsync<ArgumentException>(() =>
                h.Sales.CompleteSaleAsync(badOverId, Rate, new[] { new PaymentInfo(PosMethodId, 0m, 501.51m, null) }));
        }
    }

    [Fact]
    public async Task SplitTender_81Legs_StillRejectedWithHigherTolerances()
    {
        using var h = await Harness.CreateAsync(saleUnder: 5.00m, saleOver: 5.00m, applyElectronic: true);
        int saleId = await h.SeedSaleAsync(401, 10m);
        var payments = Enumerable.Range(0, 81)
            .Select(_ => new PaymentInfo(PosMethodId, 0m, 4.70m, null))
            .ToList();

        await Assert.ThrowsAsync<ArgumentException>(() => h.Sales.CompleteSaleAsync(saleId, Rate, payments));
    }
}
