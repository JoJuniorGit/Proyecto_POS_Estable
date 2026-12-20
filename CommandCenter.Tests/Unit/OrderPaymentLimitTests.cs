using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Interfaces;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;
using CashDrawerService = Sales.Module.Services.CashDrawerService;
using ISalesService = Desktop.Client.Services.ISalesService;
using SalesService = Sales.Module.Services.SalesService;
using WpfPaymentMethodDto = Desktop.Client.Services.PaymentMethodDto;

namespace CommandCenter.Tests.Unit;

public sealed class OrderPaymentLimitTests
{
    private const decimal Rate = 50m;
    private const int BsSCashMethodId = 2;

    private sealed class Harness : IDisposable
    {
        public SalesDbContext Context { get; }
        public SalesService Sales { get; }
        public CheckoutCalculationService Preview { get; }
        public CreditService Credit { get; }
        public CashDrawerService Drawer { get; }
        public Mock<IInventoryService> Inventory { get; }

        private Harness(
            SalesDbContext context,
            SalesService sales,
            CheckoutCalculationService preview,
            CreditService credit,
            CashDrawerService drawer,
            Mock<IInventoryService> inventory)
        {
            Context = context;
            Sales = sales;
            Preview = preview;
            Credit = credit;
            Drawer = drawer;
            Inventory = inventory;
        }

        public static async Task<Harness> CreateAsync()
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

            var drawer = new CashDrawerService(context);
            await drawer.OpenSessionAsync(5000m, Rate, openingBalanceUsd: 100m);

            var sales = new SalesService(context, inventory.Object, Mock.Of<IDomainEventDispatcher>(), drawer, settings.Object);
            var preview = new CheckoutCalculationService(sales, settings.Object);
            var rateProvider = new Mock<ITodayExchangeRateProvider>();
            rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
            var credit = new CreditService(context, rateProvider.Object);
            return new Harness(context, sales, preview, credit, drawer, inventory);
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
    public async Task CashCheckout_Allows20PaymentsAndRejects21()
    {
        using var h = await Harness.CreateAsync();
        int okSaleId = await h.SeedSaleAsync(501, 20m); // 1000 Bs.S
        var twenty = Enumerable.Range(0, 20)
            .Select(_ => new PaymentInfo(BsSCashMethodId, 0m, 50m, null))
            .ToList();

        int invoice = await h.Sales.CompleteSaleAsync(okSaleId, Rate, twenty);
        Assert.True(invoice > 0);

        int badSaleId = await h.SeedSaleAsync(502, 21m); // 1050 Bs.S
        var twentyOne = Enumerable.Range(0, 21)
            .Select(_ => new PaymentInfo(BsSCashMethodId, 0m, 50m, null))
            .ToList();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.Sales.CompleteSaleAsync(badSaleId, Rate, twentyOne));
        Assert.Equal(PaymentLimits.MaxPaymentsReachedMessage, ex.Message);
    }

    [Fact]
    public async Task ChangeLegs_DoNotConsumePaymentSlots()
    {
        using var h = await Harness.CreateAsync();
        int saleId = await h.SeedSaleAsync(503, 20m); // 1000 Bs.S
        var twenty = Enumerable.Range(0, 19)
            .Select(_ => new PaymentInfo(BsSCashMethodId, 0m, 50m, null))
            .Append(new PaymentInfo(BsSCashMethodId, 0m, 100m, null)) // total 1050 -> change 50
            .ToList();

        int invoice = await h.Sales.CompleteSaleAsync(
            saleId,
            Rate,
            twenty,
            changeLegs: new List<CheckoutChangeLegRequest> { new() { PaymentMethodId = BsSCashMethodId, Amount = 50m } });
        Assert.True(invoice > 0);
    }

    [Fact]
    public async Task HoldOrder_19PlusPartialRejected_19PlusSettlementAccepted()
    {
        using var h = await Harness.CreateAsync();
        int saleId = await h.SeedSaleAsync(504, 20m); // 1000 Bs.S
        var customer = await h.Context.Customers.FirstAsync();
        customer.IsDefault = false;
        customer.Name = "Cliente Real Prueba";
        customer.CedulaOrRif = "V-12345678";
        await h.Context.SaveChangesAsync();

        var nineteen = Enumerable.Range(0, 19)
            .Select(_ => new AddPaymentRequestDto { PaymentMethodId = BsSCashMethodId, AmountBsS = 20m, ExchangeRate = Rate })
            .ToList();
        await h.Sales.HoldSaleAsync(saleId, new HoldSaleRequestDto
        {
            CustomerId = customer.Id,
            ExchangeRate = Rate,
            InitialPayments = nineteen
        }, actingUserId: 1);

        var preview = await h.Preview.CalculatePreviewAsync(saleId, new CheckoutPreviewRequest { ExchangeRate = Rate });
        Assert.Equal(19, preview.CurrentPaymentCount);
        Assert.Equal(20, preview.MaxPaymentsPerOrder);
        Assert.Equal(1, preview.RemainingPaymentSlots);

        await h.Sales.ClaimSaleAsync(saleId, SaleClaimAction.Editing, actingUserId: 1);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.Sales.HoldSaleAsync(
                saleId,
                new HoldSaleRequestDto
                {
                    CustomerId = customer.Id,
                    ExchangeRate = Rate,
                    InitialPayments = new List<AddPaymentRequestDto>
                    {
                        new() { PaymentMethodId = BsSCashMethodId, AmountBsS = 10m, ExchangeRate = Rate }
                    }
                },
                actingUserId: 1));
        Assert.Equal(PaymentLimits.LastPaymentMustSettleHoldMessage, ex.Message);

        // Fresh sale: 19 + settlement succeeds
        int saleId2 = await h.SeedSaleAsync(505, 20m);
        await h.Sales.HoldSaleAsync(saleId2, new HoldSaleRequestDto
        {
            CustomerId = customer.Id,
            ExchangeRate = Rate,
            InitialPayments = nineteen
        }, actingUserId: 1);
        await h.Sales.ClaimSaleAsync(saleId2, SaleClaimAction.Editing, actingUserId: 1);
        var settled = await h.Sales.HoldSaleAsync(
            saleId2,
            new HoldSaleRequestDto
            {
                CustomerId = customer.Id,
                ExchangeRate = Rate,
                InitialPayments = new List<AddPaymentRequestDto>
                {
                    new() { PaymentMethodId = BsSCashMethodId, AmountBsS = 620m, ExchangeRate = Rate }
                }
            },
            actingUserId: 1);
        Assert.Equal("Completed", settled.Status);
    }

    [Fact]
    public async Task CreditReceivable_EnforcesPerOrderLimit_VoidFreesSlot_AndIsolatesOrders()
    {
        using var h = await Harness.CreateAsync();
        var customer = await h.Context.Customers.FirstAsync();
        customer.IsCreditEnabled = true;
        customer.CreditLimitUSD = 1000m;
        customer.IsDefault = false;
        customer.CedulaOrRif = "V-12345678";

        var saleA = new Sale { Date = DateTime.UtcNow, TotalUSD = 100m, TotalBsS = 5000m, AppliedRate = Rate, Status = SaleStatus.Completed, CustomerId = customer.Id };
        var saleB = new Sale { Date = DateTime.UtcNow, TotalUSD = 100m, TotalBsS = 5000m, AppliedRate = Rate, Status = SaleStatus.Completed, CustomerId = customer.Id };
        h.Context.Sales.AddRange(saleA, saleB);
        await h.Context.SaveChangesAsync();

        var recA = new Receivable
        {
            CustomerId = customer.Id,
            SaleId = saleA.Id,
            OriginalUSD = 100m,
            BalanceUSD = 100m,
            OriginalBsS = 5000m,
            HistoricalRate = Rate,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-2),
            DueDateUtc = DateTime.UtcNow.AddDays(10),
            Status = ReceivableStatus.Parcial
        };
        var recB = new Receivable
        {
            CustomerId = customer.Id,
            SaleId = saleB.Id,
            OriginalUSD = 100m,
            BalanceUSD = 100m,
            OriginalBsS = 5000m,
            HistoricalRate = Rate,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-1),
            DueDateUtc = DateTime.UtcNow.AddDays(10),
            Status = ReceivableStatus.Vigente
        };
        h.Context.Receivables.AddRange(recA, recB);
        await h.Context.SaveChangesAsync();

        // Seed 19 active allocations on order A
        for (int i = 0; i < 19; i++)
        {
            var pay = new ReceivablePayment
            {
                CustomerId = customer.Id,
                AmountUSD = 1m,
                AmountBsS = 50m,
                PaymentRate = Rate,
                PaymentMethodId = BsSCashMethodId,
                ReceivedAtUtc = DateTime.UtcNow.AddMinutes(-30 + i)
            };
            pay.Allocations.Add(new CreditPaymentAllocation { ReceivableId = recA.Id, AmountUSD = 1m, AmountBsS = 50m });
            h.Context.ReceivablePayments.Add(pay);
        }
        recA.BalanceUSD = 81m;
        await h.Context.SaveChangesAsync();

        // 19 + partial on A must fail
        var partialEx = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.Sales.RegisterCreditPaymentAsync(new CreditPaymentRequest
            {
                CustomerId = customer.Id,
                ReceivableIds = new List<int> { recA.Id },
                PaymentMethodId = BsSCashMethodId,
                AmountUSD = 1m
            }));
        Assert.Equal(PaymentLimits.LastPaymentMustSettleReceivableMessage, partialEx.Message);

        // 19 + full liquidation on A succeeds (20/20)
        await h.Sales.RegisterCreditPaymentAsync(new CreditPaymentRequest
        {
            CustomerId = customer.Id,
            ReceivableIds = new List<int> { recA.Id },
            PaymentMethodId = BsSCashMethodId,
            AmountUSD = 81m
        });

        // Order B of same customer still has 0/20 slots used
        var list = await h.Credit.GetCreditReceivablesAsync(new CreditReceivablesFilterDto { CustomerId = customer.Id });
        var dtoB = list.Items.Single(x => x.SaleId == saleB.Id);
        Assert.Equal(0, dtoB.CurrentPaymentCount);
        Assert.Equal(20, dtoB.RemainingPaymentSlots);

        await h.Sales.RegisterCreditPaymentAsync(new CreditPaymentRequest
        {
            CustomerId = customer.Id,
            ReceivableIds = new List<int> { recB.Id },
            PaymentMethodId = BsSCashMethodId,
            AmountUSD = 10m
        });
        var listAfter = await h.Credit.GetCreditReceivablesAsync(new CreditReceivablesFilterDto { CustomerId = customer.Id });
        Assert.Equal(1, listAfter.Items.Single(x => x.SaleId == saleB.Id).CurrentPaymentCount);

        // Voiding one payment on A frees a slot (20 -> 19)
        var voidTarget = await h.Context.ReceivablePayments
            .Where(p => p.Allocations.Any(a => a.ReceivableId == recA.Id))
            .OrderBy(p => p.Id)
            .FirstAsync();
        voidTarget.IsVoided = true;
        recA.BalanceUSD = 1m;
        recA.Status = ReceivableStatus.Parcial;
        await h.Context.SaveChangesAsync();

        var listAfterVoid = await h.Credit.GetCreditReceivablesAsync(new CreditReceivablesFilterDto { CustomerId = customer.Id });
        Assert.Equal(19, listAfterVoid.Items.Single(x => x.SaleId == saleA.Id).CurrentPaymentCount);
        Assert.Equal(1, listAfterVoid.Items.Single(x => x.SaleId == saleA.Id).RemainingPaymentSlots);
    }

    [Fact]
    public void WpfCreditPaymentDialog_ShowsCountAndLastSlotWarning()
    {
        var rec = new CreditReceivableClientItemDto
        {
            ReceivableId = 1,
            SaleId = 10,
            BalanceUSD = 50m,
            Status = "Parcial",
            CurrentPaymentCount = 19,
            MaxPaymentsPerOrder = 20,
            RemainingPaymentSlots = 1
        };
        using var vm = new CreditPaymentDialogViewModel(
            Mock.Of<ISalesService>(),
            Mock.Of<IDialogService>(),
            customerId: 1,
            customerName: "Ana",
            openReceivables: new[] { rec },
            methods: Array.Empty<WpfPaymentMethodDto>(),
            todayRate: Rate);

        Assert.True(vm.HasPaymentLimitBanner);
        Assert.Contains("Pagos: 19 / 20", vm.PaymentLimitBannerText);
        Assert.Contains("último cupo", vm.PaymentLimitBannerText);
    }
}
