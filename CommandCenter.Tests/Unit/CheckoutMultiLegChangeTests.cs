using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Events;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Http;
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

/// <summary>
/// Multi-leg Change (S1-S6): decimals without arbitrary caps, explicit change-leg validation
/// (currency/reference/exact physical balance/reconciliation), AutoBsSChangeEnabled setting,
/// Daily Closure separation and Sales History detail breakdown.
/// </summary>
public class CheckoutMultiLegChangeTests
{
    private sealed class CheckoutHarness : IDisposable
    {
        public SalesDbContext Context { get; }
        public SalesService Service { get; }
        public CheckoutCalculationService PreviewService { get; }
        public CashDrawerService Drawer { get; }
        public Mock<IInventoryService> Inventory { get; }
        public Mock<ISystemSettingsService> Settings { get; }
        public int SessionId { get; }
        public decimal Rate { get; }

        private CheckoutHarness(
            SalesDbContext context,
            SalesService salesService,
            CheckoutCalculationService previewService,
            CashDrawerService drawer,
            Mock<IInventoryService> inventory,
            Mock<ISystemSettingsService> settings,
            int sessionId,
            decimal rate)
        {
            Context = context;
            Service = salesService;
            PreviewService = previewService;
            Drawer = drawer;
            Inventory = inventory;
            Settings = settings;
            SessionId = sessionId;
            Rate = rate;
        }

        public static async Task<CheckoutHarness> CreateAsync(
            decimal rate = 50m,
            decimal openingBsS = 0m,
            decimal openingUsd = 0m,
            string? autoBsSChangeEnabled = null,
            Action<SalesDbContext>? configureMethods = null)
        {
            var context = TestDatabaseFactory.CreateSalesDbContext();
            await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
            configureMethods?.Invoke(context);
            await context.SaveChangesAsync();

            var inventory = new Mock<IInventoryService>();
            inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rate);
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

            var settingsStore = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (autoBsSChangeEnabled is not null)
            {
                settingsStore[Core.Constants.SettingKeys.Checkout.AutoBsSChangeEnabled] = autoBsSChangeEnabled;
            }

            var settings = new Mock<ISystemSettingsService>();
            settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
                .ReturnsAsync((string key) => settingsStore.GetValueOrDefault(key));
            settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                    keys.Distinct().ToDictionary(key => key, key => settingsStore.GetValueOrDefault(key)));

            var drawer = new CashDrawerService(context);
            var session = await drawer.OpenSessionAsync(openingBsS, rate, openingBalanceUsd: openingUsd);

            var salesService = new SalesService(
                context,
                inventory.Object,
                Mock.Of<IDomainEventDispatcher>(),
                drawer,
                settings.Object);
            var previewService = new CheckoutCalculationService(salesService, settings.Object);
            return new CheckoutHarness(
                context,
                salesService,
                previewService,
                drawer,
                inventory,
                settings,
                session.Id,
                rate);
        }

        public void Dispose()
        {
            Context.Dispose();
        }
    }

    private static async Task<int> CreateSaleAsync(
        CheckoutHarness harness,
        int productId,
        decimal priceUsd,
        decimal quantity = 1m)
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

        harness.Inventory.Setup(i => i.GetSaleProductByIdAsync(productId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(product);
        harness.Inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto> { product });

        var sale = await harness.Service.StartSaleAsync(cashierId: 1);
        await harness.Service.AddItemAsync(sale.Id, productId, quantity, harness.Rate);
        return sale.Id;
    }

    private static void ConfigurePagoMovilRequiresReference(SalesDbContext context)
    {
        var pagoMovil = context.PaymentMethods.Single(method => method.Id == 4);
        pagoMovil.RequiresReference = true;
    }

    private static async Task AssertSaleAndLedgerNotPersistedAsync(
        CheckoutHarness harness,
        int saleId)
    {
        harness.Context.ChangeTracker.Clear();
        var sale = await harness.Context.Sales.AsNoTracking().SingleAsync(s => s.Id == saleId);
        Assert.Equal(SaleStatus.Pending, sale.Status);
        Assert.Null(sale.InvoiceNumber);
        Assert.False(await harness.Context.SalePayments.AsNoTracking().AnyAsync(p => p.SaleId == saleId));
        Assert.False(await harness.Context.CashTransactions.AsNoTracking().AnyAsync(t => t.SaleId == saleId));
    }

    [Fact]
    public async Task Checkout_OneDollarSalePaidWithTenUsdCash_Returns8460BsSChangeWithoutCap()
    {
        using var harness = await CheckoutHarness.CreateAsync(rate: 940m, openingBsS: 10000m, openingUsd: 100m);
        var saleId = await CreateSaleAsync(harness, productId: 1, priceUsd: 1m);

        int invoice = await harness.Service.CompleteSaleAsync(
            saleId,
            harness.Rate,
            new[] { new PaymentInfo(1, 10m, 9400m, null) },
            changeLegs: new List<CheckoutChangeLegRequest>
            {
                new() { PaymentMethodId = 2, Amount = 8460m }
            });

        Assert.True(invoice > 0);
        var savedSale = await harness.Context.Sales.AsNoTracking().SingleAsync(s => s.Id == saleId);
        Assert.Equal(SaleStatus.Completed, savedSale.Status);

        var payment = await harness.Context.SalePayments.AsNoTracking().SingleAsync(p => p.SaleId == saleId);
        Assert.Equal(10m, payment.Amount);
        Assert.Equal(9400m, payment.AmountBsS);

        var changeTx = await harness.Context.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.SaleId == saleId && t.Type == CashTransactionType.Expense && t.Source == CashTransactionSource.SalePayment);
        Assert.Equal(CashTransactionType.Expense, changeTx.Type);
        Assert.Equal(CashTransactionSource.SalePayment, changeTx.Source);
        Assert.Equal(2, changeTx.PaymentMethodId);
        Assert.True(changeTx.IsPhysicalCash);
        Assert.Equal("Bs.S", changeTx.CurrencyCode);
        Assert.Equal(9m, changeTx.AmountUsd);
        Assert.Equal(8460m, changeTx.AmountLocal);
        Assert.Equal($"Vuelto — Venta POS — Factura N° {invoice}", changeTx.Description);
    }

    [Fact]
    public async Task Checkout_MixedUsdCashAndElectronicBsSChange_SeparatesDrawerAndClosureReporting()
    {
        using var harness = await CheckoutHarness.CreateAsync(
            rate: 940m,
            openingBsS: 0m,
            openingUsd: 100m,
            configureMethods: ConfigurePagoMovilRequiresReference);
        var saleId = await CreateSaleAsync(harness, productId: 2, priceUsd: 1m);

        var missingReference = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Service.CompleteSaleAsync(
                saleId,
                harness.Rate,
                new[] { new PaymentInfo(1, 10m, 9400m, null) },
                changeLegs: new List<CheckoutChangeLegRequest>
                {
                    new() { PaymentMethodId = 1, Amount = 1m },
                    new() { PaymentMethodId = 4, Amount = 7520m }
                }));
        Assert.Contains("Pago Móvil", missingReference.Message);
        Assert.Contains("requiere un número de referencia", missingReference.Message);
        await AssertSaleAndLedgerNotPersistedAsync(harness, saleId);

        int invoice = await harness.Service.CompleteSaleAsync(
            saleId,
            harness.Rate,
            new[] { new PaymentInfo(1, 10m, 9400m, null) },
            changeLegs: new List<CheckoutChangeLegRequest>
            {
                new() { PaymentMethodId = 1, Amount = 1m },
                new() { PaymentMethodId = 4, Amount = 7520m, ReferenceNumber = "  PM-REF-123  " }
            });

        Assert.True(invoice > 0);
        var changeTransactions = await harness.Context.CashTransactions.AsNoTracking()
            .Where(t => t.SaleId == saleId && t.Type == CashTransactionType.Expense && t.Source == CashTransactionSource.SalePayment)
            .OrderBy(t => t.Id)
            .ToListAsync();
        Assert.Equal(2, changeTransactions.Count);

        var usdLeg = Assert.Single(changeTransactions, t => t.PaymentMethodId == 1);
        Assert.True(usdLeg.IsPhysicalCash);
        Assert.Equal("USD", usdLeg.CurrencyCode);
        Assert.Equal(1m, usdLeg.AmountUsd);
        Assert.Equal(940m, usdLeg.AmountLocal);
        Assert.Null(usdLeg.ReferenceNumber);
        Assert.Equal($"Vuelto — Venta POS — Factura N° {invoice}", usdLeg.Description);

        var electronicLeg = Assert.Single(changeTransactions, t => t.PaymentMethodId == 4);
        Assert.False(electronicLeg.IsPhysicalCash);
        Assert.Equal("Bs.S", electronicLeg.CurrencyCode);
        Assert.Equal(8m, electronicLeg.AmountUsd);
        Assert.Equal(7520m, electronicLeg.AmountLocal);
        Assert.Equal("PM-REF-123", electronicLeg.ReferenceNumber);
        Assert.Equal($"Vuelto — Venta POS — Factura N° {invoice}", electronicLeg.Description);

        // Physical drawers: USD 100 opening + 10 income - 1 change = 109; Bs.S stayed untouched at 0.
        Assert.Equal(109m, await harness.Drawer.GetPhysicalBalanceAsync(harness.SessionId, PettyCashCurrency.Usd));
        Assert.Equal(0m, await harness.Drawer.GetPhysicalBalanceAsync(harness.SessionId, PettyCashCurrency.BsS));

        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(harness.Rate);
        var closureService = new DailyClosureService(
            harness.Context,
            rateProvider.Object,
            harness.Drawer,
            harness.Settings.Object);

        var expectedTotals = await closureService.GetExpectedTotalsByPaymentMethodAsync(DateTime.UtcNow);
        var localCashExpected = expectedTotals.Single(t => t.PaymentMethodId == 2);
        Assert.Equal(0m, localCashExpected.ExpectedAmountBsS);
        var usdCashExpected = expectedTotals.Single(t => t.PaymentMethodId == 1);
        Assert.Equal(8460m, usdCashExpected.ExpectedAmountBsS);
        Assert.Equal(9m, usdCashExpected.ExpectedAmountUsd!.Value);
        var electronicExpected = expectedTotals.Single(t => t.PaymentMethodId == 4);
        // Strict Payments vs Refunds separation: electronic methods are incoming-only and never
        // go negative from change outflows; the outflow stays in its dedicated audit list below.
        Assert.Equal(0m, electronicExpected.ExpectedAmountBsS);

        var closure = new DailyClosure
        {
            ClosureDate = DateTime.UtcNow,
            UserId = "1",
            ExchangeRate = harness.Rate,
            Details =
            {
                new ClosureDetail
                {
                    PaymentMethodId = 2,
                    PaymentMethodName = "Efectivo Bs.S",
                    ExpectedAmountBsS = 0m,
                    ActualAmountBsS = 0m,
                    DifferenceBsS = 0m
                }
            }
        };
        harness.Context.DailyClosures.Add(closure);
        await harness.Context.SaveChangesAsync();

        var loadedClosure = await closureService.GetClosureAsync(closure.Id);
        Assert.NotNull(loadedClosure);
        var outflow = Assert.Single(loadedClosure!.ElectronicChangeOutflows!);
        Assert.Equal(saleId, outflow.SaleId);
        Assert.Equal(invoice, outflow.InvoiceNumber.GetValueOrDefault());
        Assert.Equal("Pago Móvil", outflow.PaymentMethodName);
        Assert.Equal("Bs.S", outflow.CurrencyCode);
        Assert.Equal("PM-REF-123", outflow.ReferenceNumber);
        Assert.Equal(8m, outflow.AmountUsd);
        Assert.Equal(7520m, outflow.AmountBsS);
        Assert.DoesNotContain(loadedClosure.Details, detail => detail.PaymentMethodId == 4 && detail.ExpectedAmountBsS < 0m);
    }

    [Fact]
    public async Task Checkout_BsSOnlyPayment_AllowsPhysicalAndElectronicBsSChangeLegs()
    {
        using var harness = await CheckoutHarness.CreateAsync(rate: 50m, openingBsS: 0m, openingUsd: 0m);
        var saleId = await CreateSaleAsync(harness, productId: 3, priceUsd: 10m);

        int invoice = await harness.Service.CompleteSaleAsync(
            saleId,
            harness.Rate,
            new[] { new PaymentInfo(2, 20m, 1000m, null) },
            changeLegs: new List<CheckoutChangeLegRequest>
            {
                new() { PaymentMethodId = 2, Amount = 300m },
                new() { PaymentMethodId = 4, Amount = 200m, ReferenceNumber = "PM-200" }
            });

        Assert.True(invoice > 0);
        var changeTransactions = await harness.Context.CashTransactions.AsNoTracking()
            .Where(t => t.SaleId == saleId && t.Type == CashTransactionType.Expense && t.Source == CashTransactionSource.SalePayment)
            .OrderBy(t => t.Id)
            .ToListAsync();
        Assert.Equal(2, changeTransactions.Count);
        var physical = Assert.Single(changeTransactions, t => t.PaymentMethodId == 2);
        Assert.True(physical.IsPhysicalCash);
        Assert.Equal(6m, physical.AmountUsd);
        Assert.Equal(300m, physical.AmountLocal);
        var electronic = Assert.Single(changeTransactions, t => t.PaymentMethodId == 4);
        Assert.False(electronic.IsPhysicalCash);
        Assert.Equal(4m, electronic.AmountUsd);
        Assert.Equal(200m, electronic.AmountLocal);
        Assert.Equal("PM-200", electronic.ReferenceNumber);

        var grossPayment = await harness.Context.SalePayments.AsNoTracking().SingleAsync(p => p.SaleId == saleId);
        Assert.Equal(1000m, grossPayment.AmountBsS);
    }

    [Fact]
    public async Task Checkout_BsSOnlyPayment_RejectsUsdChangeLegWithExactMessage()
    {
        using var harness = await CheckoutHarness.CreateAsync(rate: 50m, openingBsS: 0m, openingUsd: 100m);
        var saleId = await CreateSaleAsync(harness, productId: 4, priceUsd: 10m);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Service.CompleteSaleAsync(
                saleId,
                harness.Rate,
                new[] { new PaymentInfo(2, 20m, 1000m, null) },
                changeLegs: new List<CheckoutChangeLegRequest>
                {
                    new() { PaymentMethodId = 1, Amount = 10m }
                }));

        Assert.Equal("Los pagos en Bs.S solo permiten entregar vuelto en métodos en Bs.S.", ex.Message);
        await AssertSaleAndLedgerNotPersistedAsync(harness, saleId);
    }

    [Fact]
    public async Task Checkout_DecimalBsSCashTenderAndChange_PreserveTwoDecimals()
    {
        using var harness = await CheckoutHarness.CreateAsync(rate: 50m, openingBsS: 0m, openingUsd: 0m);
        var saleId = await CreateSaleAsync(harness, productId: 5, priceUsd: 3.09m);

        int invoice = await harness.Service.CompleteSaleAsync(
            saleId,
            harness.Rate,
            new[] { new PaymentInfo(2, 0m, 157.46m, null) },
            changeLegs: new List<CheckoutChangeLegRequest>
            {
                new() { PaymentMethodId = 2, Amount = 2.96m }
            });

        Assert.True(invoice > 0);
        var payment = await harness.Context.SalePayments.AsNoTracking().SingleAsync(p => p.SaleId == saleId);
        Assert.Equal(157.46m, payment.AmountBsS);
        var changeTx = await harness.Context.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.SaleId == saleId && t.Type == CashTransactionType.Expense);
        Assert.Equal(2.96m, changeTx.AmountLocal);
        Assert.Equal(0.06m, changeTx.AmountUsd);
    }

    [Fact]
    public async Task Checkout_DecimalUsdTenderAndDollarChangeLeg_PreserveTwoDecimals()
    {
        using var harness = await CheckoutHarness.CreateAsync(rate: 50m, openingBsS: 0m, openingUsd: 0m);
        var saleId = await CreateSaleAsync(harness, productId: 6, priceUsd: 1m);

        int invoice = await harness.Service.CompleteSaleAsync(
            saleId,
            harness.Rate,
            new[] { new PaymentInfo(1, 3.50m, 175m, null) },
            changeLegs: new List<CheckoutChangeLegRequest>
            {
                new() { PaymentMethodId = 1, Amount = 2.50m }
            });

        Assert.True(invoice > 0);
        var payment = await harness.Context.SalePayments.AsNoTracking().SingleAsync(p => p.SaleId == saleId);
        Assert.Equal(3.50m, payment.Amount);
        Assert.Equal(175m, payment.AmountBsS);
        var changeTx = await harness.Context.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.SaleId == saleId && t.Type == CashTransactionType.Expense);
        Assert.Equal(2.50m, changeTx.AmountUsd);
        Assert.Equal(125m, changeTx.AmountLocal);
        Assert.Equal("USD", changeTx.CurrencyCode);
        Assert.True(changeTx.IsPhysicalCash);
    }

    // Paridad de tasa: el preview expone la tasa anclada exacta (4 decimales) y $50 USD + el resto
    // exacto en Bs.S calculado con ella cuadran el vuelto de USD 85.00 con diferencia 0.00.
    [Fact]
    public async Task Checkout_FourDecimalRate_UsdLegPlusExactBsSRemainder_BalancesWithoutGap()
    {
        const decimal rate = 947.3788m;
        using var harness = await CheckoutHarness.CreateAsync(rate: rate, openingBsS: 200000m, openingUsd: 200m);
        var saleId = await CreateSaleAsync(harness, productId: 21, priceUsd: 15m);

        var preview = await harness.PreviewService.CalculatePreviewAsync(
            saleId, new CheckoutPreviewRequest { ExchangeRate = rate });
        Assert.Equal(rate, preview.AppliedRate);

        decimal paidBsS = PricingCalculator.ToBsS(100m, preview.AppliedRate);
        decimal changeBsS = paidBsS - preview.TotalBsS;
        decimal usdLegBsS = PricingCalculator.ToBsS(50m, preview.AppliedRate);
        decimal bsLeg = changeBsS - usdLegBsS;

        int invoice = await harness.Service.CompleteSaleAsync(
            saleId,
            rate,
            new[] { new PaymentInfo(1, 100m, paidBsS, null) },
            changeLegs: new List<CheckoutChangeLegRequest>
            {
                new() { PaymentMethodId = 1, Amount = 50m },
                new() { PaymentMethodId = 2, Amount = bsLeg }
            });

        Assert.True(invoice > 0);
        var legs = await harness.Context.CashTransactions.AsNoTracking()
            .Where(t => t.SaleId == saleId && t.Type == CashTransactionType.Expense).ToListAsync();
        Assert.Equal(changeBsS, legs.Sum(t => t.AmountLocal));
    }

    [Fact]
    public async Task Checkout_FourDecimalRate_GenuinelyShortChange_IsStillRejected()
    {
        const decimal rate = 947.3788m;
        using var harness = await CheckoutHarness.CreateAsync(rate: rate, openingBsS: 200000m, openingUsd: 200m);
        var saleId = await CreateSaleAsync(harness, productId: 22, priceUsd: 15m);

        var preview = await harness.PreviewService.CalculatePreviewAsync(
            saleId, new CheckoutPreviewRequest { ExchangeRate = rate });
        decimal paidBsS = PricingCalculator.ToBsS(100m, rate);
        decimal bsLeg = paidBsS - preview.TotalBsS - PricingCalculator.ToBsS(50m, rate) - 1.56m;

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.CompleteSaleAsync(
            saleId,
            rate,
            new[] { new PaymentInfo(1, 100m, paidBsS, null) },
            changeLegs: new List<CheckoutChangeLegRequest>
            {
                new() { PaymentMethodId = 1, Amount = 50m },
                new() { PaymentMethodId = 2, Amount = bsLeg }
            }));

        Assert.Contains("La distribución del vuelto no coincide con el vuelto requerido", ex.Message);
        await AssertSaleAndLedgerNotPersistedAsync(harness, saleId);
    }

    [Fact]
    public async Task Checkout_AutoBsSChangeEnabledTrueAndBsSOnly_SucceedsWithoutChangeLegs()
    {
        using var harness = await CheckoutHarness.CreateAsync(rate: 50m, openingBsS: 0m, openingUsd: 0m);
        var saleId = await CreateSaleAsync(harness, productId: 7, priceUsd: 1m);

        int invoice = await harness.Service.CompleteSaleAsync(
            saleId,
            harness.Rate,
            new[] { new PaymentInfo(2, 0m, 100m, null) });

        Assert.True(invoice > 0);
        var changeTx = await harness.Context.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.SaleId == saleId && t.Type == CashTransactionType.Expense);
        Assert.Equal(50m, changeTx.AmountLocal);
        Assert.Equal(1m, changeTx.AmountUsd);
        Assert.Equal($"Vuelto — Venta POS — Factura N° {invoice}", changeTx.Description);

        var detail = await harness.Service.GetSaleHistoryDetailAsync(saleId);
        Assert.Single(detail.ChangeLegs);
        Assert.Equal(50m, detail.TotalChangeBsS);
        Assert.Equal(1m, detail.TotalChangeUSD);
    }

    [Fact]
    public async Task Checkout_AutoBsSChangeEnabledFalse_RejectsMissingChangeLegsWithoutPartialCommit()
    {
        using var harness = await CheckoutHarness.CreateAsync(
            rate: 50m,
            openingBsS: 0m,
            openingUsd: 0m,
            autoBsSChangeEnabled: "False");
        var saleId = await CreateSaleAsync(harness, productId: 8, priceUsd: 1m);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Service.CompleteSaleAsync(
                saleId,
                harness.Rate,
                new[] { new PaymentInfo(2, 0m, 100m, null) }));

        Assert.Contains("vuelto", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ChangeLegs", ex.Message);
        await AssertSaleAndLedgerNotPersistedAsync(harness, saleId);
    }

    [Fact]
    public async Task Checkout_UsdPayment_RejectsMissingChangeLegsEvenWhenAutoEnabled()
    {
        using var harness = await CheckoutHarness.CreateAsync(rate: 50m, openingBsS: 0m, openingUsd: 100m);
        var saleId = await CreateSaleAsync(harness, productId: 9, priceUsd: 1m);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Service.CompleteSaleAsync(
                saleId,
                harness.Rate,
                new[] { new PaymentInfo(1, 2m, 100m, null) }));

        Assert.Contains("vuelto", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ChangeLegs", ex.Message);
        await AssertSaleAndLedgerNotPersistedAsync(harness, saleId);
    }

    [Fact]
    public async Task Checkout_ExplicitPhysicalLegWithInsufficientMethodBalance_RejectsWithoutPartialCommit()
    {
        using var harness = await CheckoutHarness.CreateAsync(rate: 50m, openingBsS: 0m, openingUsd: 100m);
        var saleId = await CreateSaleAsync(harness, productId: 10, priceUsd: 1m);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Service.CompleteSaleAsync(
                saleId,
                harness.Rate,
                new[] { new PaymentInfo(1, 2m, 100m, null) },
                changeLegs: new List<CheckoutChangeLegRequest>
                {
                    new() { PaymentMethodId = 2, Amount = 50m }
                }));

        Assert.Contains("Saldo de efectivo en caja insuficiente", ex.Message);

        Assert.DoesNotContain("isponible", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Efectivo Bs.S", ex.Message);
        await AssertSaleAndLedgerNotPersistedAsync(harness, saleId);
    }

    [Fact]
    public async Task Checkout_ChangeLegMismatchAndZeroChangeWithLegs_AreRejected()
    {
        using var harness = await CheckoutHarness.CreateAsync(rate: 50m, openingBsS: 100m, openingUsd: 0m);
        var saleId = await CreateSaleAsync(harness, productId: 11, priceUsd: 1m);

        var mismatch = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Service.CompleteSaleAsync(
                saleId,
                harness.Rate,
                new[] { new PaymentInfo(2, 0m, 100m, null) },
                changeLegs: new List<CheckoutChangeLegRequest>
                {
                    new() { PaymentMethodId = 2, Amount = 40m }
                }));
        Assert.Contains("no coincide", mismatch.Message);
        Assert.Contains("requerido", mismatch.Message);
        await AssertSaleAndLedgerNotPersistedAsync(harness, saleId);

        var exactSaleId = await CreateSaleAsync(harness, productId: 12, priceUsd: 1m);
        var zeroChange = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Service.CompleteSaleAsync(
                exactSaleId,
                harness.Rate,
                new[] { new PaymentInfo(2, 0m, 50m, null) },
                changeLegs: new List<CheckoutChangeLegRequest>
                {
                    new() { PaymentMethodId = 2, Amount = 10m }
                }));
        Assert.Contains("No hay vuelto a entregar", zeroChange.Message);
        await AssertSaleAndLedgerNotPersistedAsync(harness, exactSaleId);
    }

    [Fact]
    public async Task Checkout_InactiveChangeMethod_IsRejectedWithoutPartialCommit()
    {
        using var harness = await CheckoutHarness.CreateAsync(
            rate: 50m,
            openingBsS: 0m,
            openingUsd: 100m,
            configureMethods: context =>
            {
                var inactive = context.PaymentMethods.Single(method => method.Id == 4);
                inactive.IsActive = false;
            });
        var saleId = await CreateSaleAsync(harness, productId: 13, priceUsd: 1m);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Service.CompleteSaleAsync(
                saleId,
                harness.Rate,
                new[] { new PaymentInfo(1, 2m, 100m, null) },
                changeLegs: new List<CheckoutChangeLegRequest>
                {
                    new() { PaymentMethodId = 4, Amount = 50m, ReferenceNumber = "PM-X" }
                }));

        Assert.Contains("inválido o inactivo", ex.Message);
        await AssertSaleAndLedgerNotPersistedAsync(harness, saleId);
    }

    [Fact]
    public async Task Checkout_ChangeLegMethodWithAllowForChangeFalse_IsRejectedWithExactMessage()
    {
        using var harness = await CheckoutHarness.CreateAsync(
            rate: 50m,
            openingBsS: 0m,
            openingUsd: 0m,
            configureMethods: context =>
            {
                context.PaymentMethods.Single(method => method.Id == 4).AllowForChange = false;
            });
        var saleId = await CreateSaleAsync(harness, productId: 31, priceUsd: 10m);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Service.CompleteSaleAsync(
                saleId,
                harness.Rate,
                new[] { new PaymentInfo(2, 0m, 1000m, null) },
                changeLegs: new List<CheckoutChangeLegRequest>
                {
                    new() { PaymentMethodId = 4, Amount = 500m }
                }));

        Assert.Equal("El método de pago 'Pago Móvil' no está habilitado para entregar vueltos.", ex.Message);
        await AssertSaleAndLedgerNotPersistedAsync(harness, saleId);
    }

    [Fact]
    public async Task Checkout_AutomaticLocalCashChange_WithCashMethodAllowForChangeFalse_IsRejected()
    {
        using var harness = await CheckoutHarness.CreateAsync(
            rate: 50m,
            openingBsS: 0m,
            openingUsd: 0m,
            autoBsSChangeEnabled: "true",
            configureMethods: context =>
            {
                context.PaymentMethods.Single(method => method.Id == 2).AllowForChange = false;
            });
        var saleId = await CreateSaleAsync(harness, productId: 32, priceUsd: 1m);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Service.CompleteSaleAsync(
                saleId,
                harness.Rate,
                new[] { new PaymentInfo(2, 0m, 100m, null) }));

        Assert.Equal("El método de pago 'Efectivo Bs.S' no está habilitado para entregar vueltos.", ex.Message);
        await AssertSaleAndLedgerNotPersistedAsync(harness, saleId);
    }

    [Fact]
    public async Task Checkout_IncomingPaymentWithDisabledChangeAndRefundFlags_IsNotBlocked()
    {
        using var harness = await CheckoutHarness.CreateAsync(
            rate: 50m,
            openingBsS: 0m,
            openingUsd: 0m,
            configureMethods: context =>
            {
                var method = context.PaymentMethods.Single(candidate => candidate.Id == 2);
                method.AllowForChange = false;
                method.AllowForRefund = false;
            });
        var saleId = await CreateSaleAsync(harness, productId: 33, priceUsd: 1m);

        int invoice = await harness.Service.CompleteSaleAsync(
            saleId,
            harness.Rate,
            new[] { new PaymentInfo(2, 0m, 50m, null) });

        Assert.True(invoice > 0);
        var payment = await harness.Context.SalePayments.AsNoTracking().SingleAsync(p => p.SaleId == saleId);
        Assert.Equal(50m, payment.AmountBsS);
    }

    [Fact]
    public async Task SalesHistoryDetail_ReturnsChangeLegsAndTotals_WithGrossSalePayments()
    {
        using var harness = await CheckoutHarness.CreateAsync(
            rate: 50m,
            openingBsS: 0m,
            openingUsd: 10m,
            configureMethods: ConfigurePagoMovilRequiresReference);
        var saleId = await CreateSaleAsync(harness, productId: 14, priceUsd: 1m);

        int invoice = await harness.Service.CompleteSaleAsync(
            saleId,
            harness.Rate,
            new[] { new PaymentInfo(1, 2m, 100m, null) },
            changeLegs: new List<CheckoutChangeLegRequest>
            {
                new() { PaymentMethodId = 1, Amount = 0.50m },
                new() { PaymentMethodId = 4, Amount = 25m, ReferenceNumber = "PM-HIST-1" }
            });

        Assert.True(invoice > 0);
        var detail = await harness.Service.GetSaleHistoryDetailAsync(saleId);

        Assert.Equal(2, detail.ChangeLegs.Count);
        var usdLeg = Assert.Single(detail.ChangeLegs, leg => leg.MethodName == "Efectivo USD");
        Assert.Equal("USD", usdLeg.CurrencyCode);
        Assert.Equal(25m, usdLeg.AmountBsS);
        Assert.Equal(0.50m, usdLeg.AmountUSD);
        Assert.Null(usdLeg.Reference);
        Assert.True(usdLeg.IsCash);

        var electronicLeg = Assert.Single(detail.ChangeLegs, leg => leg.MethodName == "Pago Móvil");
        Assert.Equal("Bs.S", electronicLeg.CurrencyCode);
        Assert.Equal(25m, electronicLeg.AmountBsS);
        Assert.Equal(0.50m, electronicLeg.AmountUSD);
        Assert.Equal("PM-HIST-1", electronicLeg.Reference);
        Assert.False(electronicLeg.IsCash);

        Assert.Equal(50m, detail.TotalChangeBsS);
        Assert.Equal(1m, detail.TotalChangeUSD);

        // Gross inflow stays intact; change lives only in ChangeLegs.
        var payment = Assert.Single(detail.Payments);
        Assert.Equal(100m, payment.AmountBsS);

        string json = JsonSerializer.Serialize(detail, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        Assert.Contains("\"changeLegs\"", json);
        Assert.Contains("\"totalChangeBsS\"", json);
        Assert.Contains("\"totalChangeUSD\"", json);
        Assert.Contains("\"amountBsS\"", json);
        Assert.Contains("\"amountUSD\"", json);
        Assert.Contains("\"isCash\"", json);
    }

    [Fact]
    public async Task CheckoutPreview_ExposesAutoBsSChangeEnabledFromSettings()
    {
        using var defaultHarness = await CheckoutHarness.CreateAsync(rate: 50m);
        var defaultSaleId = await CreateSaleAsync(defaultHarness, productId: 15, priceUsd: 1m);
        var defaultPreview = await defaultHarness.PreviewService.CalculatePreviewAsync(
            defaultSaleId,
            new CheckoutPreviewRequest { ExchangeRate = defaultHarness.Rate });
        Assert.True(defaultPreview.AutoBsSChangeEnabled);

        using var disabledHarness = await CheckoutHarness.CreateAsync(
            rate: 50m,
            autoBsSChangeEnabled: "False");
        var disabledSaleId = await CreateSaleAsync(disabledHarness, productId: 16, priceUsd: 1m);
        var disabledPreview = await disabledHarness.PreviewService.CalculatePreviewAsync(
            disabledSaleId,
            new CheckoutPreviewRequest { ExchangeRate = disabledHarness.Rate });
        Assert.False(disabledPreview.AutoBsSChangeEnabled);
    }

    [Fact]
    public async Task Settings_AutoBsSChangeEnabled_DefaultsTrueAndRoundTrips()
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        using var db = new InventoryDbContext(options);

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(user => user.CanMutateSettings).Returns(true);
        var controller = ControllerFactory.CreateSettingsPricingController(currentUser.Object, new SystemSettingsService(db));

        var initialResult = await controller.GetAutoBsSChangeEnabledAsync();
        var initialOk = Assert.IsType<OkObjectResult>(initialResult.Result);
        var initialDto = Assert.IsType<AutoBsSChangeEnabledResponseDto>(initialOk.Value);
        Assert.True(initialDto.AutoBsSChangeEnabled);

        var setResult = await controller.SetAutoBsSChangeEnabledAsync(new SetAutoBsSChangeEnabledRequest
        {
            AutoBsSChangeEnabled = false
        });
        var setOk = Assert.IsType<OkObjectResult>(setResult.Result);
        var setDto = Assert.IsType<AutoBsSChangeEnabledResponseDto>(setOk.Value);
        Assert.False(setDto.AutoBsSChangeEnabled);

        var afterResult = await controller.GetAutoBsSChangeEnabledAsync();
        var afterOk = Assert.IsType<OkObjectResult>(afterResult.Result);
        var afterDto = Assert.IsType<AutoBsSChangeEnabledResponseDto>(afterOk.Value);
        Assert.False(afterDto.AutoBsSChangeEnabled);

        string json = JsonSerializer.Serialize(afterDto, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        Assert.Contains("\"autoBsSChangeEnabled\":false", json);
    }

    [Fact]
    public async Task Settings_AutoBsSChangeEnabled_WithoutMutationPermission_ReturnsForbidden()
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        using var db = new InventoryDbContext(options);

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(user => user.CanMutateSettings).Returns(false);
        var controller = ControllerFactory.CreateSettingsPricingController(currentUser.Object, new SystemSettingsService(db));

        var result = await controller.SetAutoBsSChangeEnabledAsync(new SetAutoBsSChangeEnabledRequest
        {
            AutoBsSChangeEnabled = true
        });

        var forbidden = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
    }
}
