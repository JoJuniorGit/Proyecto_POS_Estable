using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.TestHelpers;
using Core.DTOs;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.DTOs.Profitability;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Receipts;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Block B: cash rounding transparency in Profitability (accrued/realized), Daily Closure /
/// Reporte Z, Sales History mapping and non-fiscal receipt PDF. Nominal TotalBsS/SubtotalBsS
/// stay immutable; SettlementAdjustments reconcile nominal billing with real collected amounts.
/// </summary>
public class ProfitabilityRoundingAdjustmentTests
{
    private const string TimeZoneId = "Profitability/UTC-4";

    private static readonly TimeZoneInfo FixedTimeZone = TimeZoneInfo.CreateCustomTimeZone(
        TimeZoneId,
        TimeSpan.FromHours(-4),
        "Profitability UTC-4",
        "Profitability UTC-4");

    private static readonly DateTime FromUtc = new(2026, 11, 2, 4, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ToUtc = new(2026, 11, 3, 4, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime InWindow = new(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Single_763Nominal_757Collected_AccruedAndRealizedReflectExactRoundingWithoutPhantomProfit()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.PaymentMethods.Add(new PaymentMethod
        {
            Id = 3,
            Name = "Punto de Venta",
            IsCash = false,
            IsActive = true,
            DisplayOrder = 3,
            Currency = "Bs.S"
        });
        context.Sales.Add(CreateSale(
            id: 1,
            totalUsd: 15.26m,
            totalBsS: 763m,
            rate: 50m,
            roundingAdjustment: -6m,
            finalPaidAmountBsS: 757m,
            CreateItem(
                id: 1,
                productId: 10,
                quantity: 1m,
                subtotalUsd: 15.26m,
                subtotalBsS: 763m,
                unitCostUsd: 10m,
                unitCostLocal: 500m)));
        context.SalePayments.Add(CreatePayment(
            id: 1,
            saleId: 1,
            createdAt: InWindow,
            amountUsd: 15.14m,
            amountBsS: 757m,
            rate: 50m));
        await context.SaveChangesAsync();

        var summary = await CreateService(context, MonetaryMode.Single)
            .GetSummaryAsync(CreateWindowFilter());
        var accrued = summary.Accrued;
        var realized = summary.Realized;

        // Nominal totals stay immutable; settlement adjustment reconciles them with real cash.
        Assert.Equal(763m, accrued.GrossSales);
        Assert.Equal(-6m, accrued.SettlementAdjustments);
        Assert.Equal(757m, accrued.NetSales);
        Assert.Equal(763m, accrued.KnownCostRevenue);
        Assert.Equal(0m, accrued.UnknownCostRevenue);
        Assert.Equal(500m, accrued.Cogs);
        Assert.Equal(257m, accrued.GrossProfit);
        Assert.Equal(257m / 763m * 100m, accrued.GrossMarginPercent);
        Assert.Equal(257m, accrued.NetProfit);

        // Fully settled sale recognizes 100% of delivered COGS: 757 - 500 (not 757 * 500/763).
        Assert.Equal(757m, realized.CollectedRevenue);
        Assert.Equal(-6m, realized.SettlementAdjustments);
        Assert.Equal(757m, realized.KnownCostCollectedRevenue);
        Assert.Equal(500m, realized.RealizedCogs);
        Assert.Equal(257m, realized.RealizedGrossProfit);
        Assert.Equal(257m / 757m * 100m, realized.RealizedGrossMarginPercent);
        Assert.Equal(257m, realized.NetProfit);

        // Series and sellers stay reconciled with the headline blocks.
        var seriesPoint = Assert.Single(summary.Breakdown.Series);
        Assert.Equal(-6m, seriesPoint.SettlementAdjustments);
        Assert.Equal(757m, seriesPoint.AccruedNetSales);
        Assert.Equal(257m, seriesPoint.AccruedNetProfit);
        Assert.Equal(757m, seriesPoint.RealizedCollectedRevenue);
        Assert.Equal(257m, seriesPoint.RealizedNetProfit);

        var seller = Assert.Single(summary.Breakdown.Sellers);
        Assert.Equal(757m, seller.NetSales);
        Assert.Equal(257m, seller.GrossProfit);
        Assert.Equal(-6m, seller.SettlementAdjustments);
    }

    [Fact]
    public async Task DualUsd_763Nominal_757Collected_ConvertsRoundingAtImmutableRateAndReconciles()
    {
        const decimal rate = 940m;
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.PaymentMethods.Add(new PaymentMethod
        {
            Id = 3,
            Name = "Punto de Venta",
            IsCash = false,
            IsActive = true,
            DisplayOrder = 3,
            Currency = "Bs.S"
        });
        decimal subtotalUsd = Math.Round(763m / rate, 4, MidpointRounding.AwayFromZero);
        decimal unitCostUsd = Math.Round(500m / rate, 4, MidpointRounding.AwayFromZero);
        decimal collectedUsd = Math.Round(757m / rate, 4, MidpointRounding.AwayFromZero);
        context.Sales.Add(CreateSale(
            id: 1,
            totalUsd: 0.81m,
            totalBsS: 763m,
            rate: rate,
            roundingAdjustment: -6m,
            finalPaidAmountBsS: 757m,
            CreateItem(
                id: 1,
                productId: 10,
                quantity: 1m,
                subtotalUsd: subtotalUsd,
                subtotalBsS: 763m,
                unitCostUsd: unitCostUsd,
                unitCostLocal: 500m)));
        context.SalePayments.Add(CreatePayment(
            id: 1,
            saleId: 1,
            createdAt: InWindow,
            amountUsd: collectedUsd,
            amountBsS: 757m,
            rate: rate));
        await context.SaveChangesAsync();

        var summary = await CreateService(context, MonetaryMode.Dual)
            .GetSummaryAsync(CreateWindowFilter());
        var accrued = summary.Accrued;
        var realized = summary.Realized;

        decimal expectedSettlement = Math.Round(-6m / rate, 4, MidpointRounding.AwayFromZero);
        Assert.Equal(subtotalUsd, accrued.GrossSales);
        Assert.Equal(expectedSettlement, accrued.SettlementAdjustments);
        Assert.Equal(subtotalUsd + expectedSettlement, accrued.NetSales);
        Assert.Equal(0m, accrued.NetSales - accrued.KnownCostRevenue - accrued.UnknownCostRevenue - accrued.SettlementAdjustments);
        Assert.Equal(subtotalUsd - unitCostUsd + expectedSettlement, accrued.GrossProfit);

        Assert.Equal(collectedUsd, realized.CollectedRevenue);
        Assert.Equal(expectedSettlement, realized.SettlementAdjustments);
        Assert.Equal(unitCostUsd, Math.Round(realized.RealizedCogs, 4));
        Assert.Equal(collectedUsd - unitCostUsd, Math.Round(realized.RealizedGrossProfit, 4));
    }

    [Fact]
    public async Task CreditSaleWithOpenDebt_StillProratesRealizedCogsAndIgnoresFinancedRemainderAsRounding()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.PaymentMethods.Add(new PaymentMethod
        {
            Id = 3,
            Name = "Punto de Venta",
            IsCash = false,
            IsActive = true,
            DisplayOrder = 3,
            Currency = "Bs.S"
        });
        // Block A credit checkout stores the financed remainder (800 Bs.S) in RoundingAdjustment;
        // it is deferred revenue, never a cash-rounding settlement adjustment.
        context.Sales.Add(CreateSale(
            id: 1,
            totalUsd: 20m,
            totalBsS: 1000m,
            rate: 50m,
            roundingAdjustment: -800m,
            finalPaidAmountBsS: 200m,
            CreateItem(
                id: 1,
                productId: 10,
                quantity: 1m,
                subtotalUsd: 20m,
                subtotalBsS: 1000m,
                unitCostUsd: 8m,
                unitCostLocal: 400m)));
        context.Receivables.Add(new Receivable
        {
            Id = 1,
            SaleId = 1,
            CustomerId = 1,
            OriginalUSD = 16m,
            BalanceUSD = 12m,
            OriginalBsS = 800m,
            HistoricalRate = 50m,
            IssuedAtUtc = InWindow,
            DueDateUtc = InWindow.AddDays(30),
            Status = ReceivableStatus.Parcial
        });
        context.SalePayments.Add(CreatePayment(
            id: 1,
            saleId: 1,
            createdAt: InWindow,
            amountUsd: 4m,
            amountBsS: 200m,
            rate: 50m));
        await context.SaveChangesAsync();

        var summary = await CreateService(context, MonetaryMode.Single)
            .GetSummaryAsync(CreateWindowFilter());

        Assert.Equal(0m, summary.Accrued.SettlementAdjustments);
        Assert.Equal(1000m, summary.Accrued.NetSales);
        Assert.Equal(200m, summary.Realized.CollectedRevenue);
        Assert.Equal(80m, summary.Realized.RealizedCogs);
        Assert.Equal(120m, summary.Realized.RealizedGrossProfit);
    }

    [Fact]
    public async Task DailyClosure_ReporteZ_ReportsFacturadoRoundingAndCobradoWithoutAlteringDrawerExpected()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var now = DateTime.UtcNow;
        var saleDate = now.AddMinutes(-1);
        context.Sales.Add(CreateSale(
            id: 700,
            totalUsd: 15.26m,
            totalBsS: 763m,
            rate: 50m,
            roundingAdjustment: -6m,
            finalPaidAmountBsS: 757m,
            date: saleDate,
            invoiceNumber: 763,
            CreateItem(
                id: 1,
                productId: 10,
                quantity: 1m,
                subtotalUsd: 15.26m,
                subtotalBsS: 763m,
                unitCostUsd: 10m,
                unitCostLocal: 500m)));
        context.SalePayments.Add(CreatePayment(
            id: 1,
            saleId: 700,
            createdAt: saleDate,
            amountUsd: 15.14m,
            amountBsS: 757m,
            rate: 50m,
            paymentMethodId: 2));
        await context.SaveChangesAsync();

        var service = DailyClosureTestHelper.CreateService(context);
        var command = new CreateClosureCommand(
            now,
            "Admin",
            null,
            new[] { new DeclaredPaymentAmount(2, 757m) });
        var result = await service.CreateClosureFromCommandAsync(command, CancellationToken.None);

        Assert.Equal(763m, result.GrossInvoiceSalesBsS);
        Assert.Equal(-6m, result.NetRoundingAdjustmentBsS);
        Assert.Equal(0m, result.RoundingGainBsS);
        Assert.Equal(6m, result.RoundingShortfallBsS);
        Assert.Equal(15.26m, result.GrossInvoiceSalesUsd);
        Assert.Equal(-0.12m, result.NetRoundingAdjustmentUsd);
        Assert.Equal(result.GrossInvoiceSalesBsS + result.NetRoundingAdjustmentBsS, 757m);

        var loaded = await service.GetClosureAsync(result.ClosureId);
        Assert.NotNull(loaded);
        Assert.Equal(757m, loaded!.TotalExpectedBsS);
        Assert.Equal(757m, loaded.TotalActualBsS);
        Assert.Equal(0m, loaded.TotalDifferenceBsS);
        Assert.Equal(763m, loaded.GrossInvoiceSalesBsS);
        Assert.Equal(-6m, loaded.NetRoundingAdjustmentBsS);
        Assert.Equal(0m, loaded.RoundingGainBsS);
        Assert.Equal(6m, loaded.RoundingShortfallBsS);
        Assert.Equal(757m, loaded.GrossInvoiceSalesBsS + loaded.NetRoundingAdjustmentBsS);

        var breakdown = await service.GetCashierBreakdownByClosureIdAsync(result.ClosureId);
        Assert.NotNull(breakdown);
        var total = breakdown!.StoreGrandTotal;
        Assert.Equal(763m, total.GrossInvoiceSalesLocal);
        Assert.Equal(-6m, total.NetRoundingAdjustmentLocal);
        Assert.Equal(0m, total.RoundingGainLocal);
        Assert.Equal(6m, total.RoundingShortfallLocal);
        Assert.Equal(15.26m, total.GrossInvoiceSalesUsd);
        Assert.Equal(-0.12m, total.NetRoundingAdjustmentUsd);
        Assert.Equal(757m, total.GrossInvoiceSalesLocal + total.NetRoundingAdjustmentLocal);
        Assert.Equal(757m, total.NetExpectedLocal);
    }

    [Fact]
    public void SaleReceiptPdf_PrintsRoundingAdjustmentOnlyWhenNonZero()
    {
        var sale = CreateSale(
            id: 1,
            totalUsd: 15.26m,
            totalBsS: 763m,
            rate: 50m,
            roundingAdjustment: -6m,
            finalPaidAmountBsS: 757m,
            CreateItem(
                id: 1,
                productId: 10,
                quantity: 1m,
                subtotalUsd: 15.26m,
                subtotalBsS: 763m,
                unitCostUsd: 10m,
                unitCostLocal: 500m));
        sale.Payments.Add(CreatePayment(
            id: 1,
            saleId: 1,
            createdAt: InWindow,
            amountUsd: 15.14m,
            amountBsS: 757m,
            rate: 50m));

        byte[] withAdjustment = SaleReceiptPdfGenerator.BuildPdf(
            SaleReceiptContext.CreateFrom(sale),
            ReceiptDocumentKind.NonFiscalSaleReceipt,
            MoneyDisplayFormat.Venezuelan);
        string textWithAdjustment = Encoding.ASCII.GetString(withAdjustment);
        Assert.Contains("Ajuste redondeo: -", textWithAdjustment);
        Assert.Contains("6,00", textWithAdjustment);

        sale.RoundingAdjustment = 0m;
        byte[] withoutAdjustment = SaleReceiptPdfGenerator.BuildPdf(
            SaleReceiptContext.CreateFrom(sale),
            ReceiptDocumentKind.NonFiscalSaleReceipt,
            MoneyDisplayFormat.Venezuelan);
        Assert.DoesNotContain("Ajuste redondeo", Encoding.ASCII.GetString(withoutAdjustment));
    }

    [Fact]
    public void SaleHistoryMapping_ExposesRoundingAdjustment()
    {
        var sale = CreateSale(
            id: 1,
            totalUsd: 15.26m,
            totalBsS: 763m,
            rate: 50m,
            roundingAdjustment: -6m,
            finalPaidAmountBsS: 757m,
            CreateItem(
                id: 1,
                productId: 10,
                quantity: 1m,
                subtotalUsd: 15.26m,
                subtotalBsS: 763m,
                unitCostUsd: 10m,
                unitCostLocal: 500m));

        var history = SalesHistoryService.MapToHistoryDetail(sale);

        Assert.Equal(-6m, history.RoundingAdjustment);
        Assert.Equal(763m, history.TotalBsS);
        Assert.Equal(757m, history.FinalPaidAmountBsS);
    }

    [Fact]
    public async Task LegacyCreditSale_SuppressesRoundingAdjustmentInHistoryAndPdfReceipt()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.PaymentMethods.Add(new PaymentMethod
        {
            Id = 3,
            Name = "Punto de Venta",
            IsCash = false,
            IsActive = true,
            DisplayOrder = 3,
            Currency = "Bs.S"
        });
        var sale = CreateSale(
            id: 42,
            totalUsd: 20m,
            totalBsS: 1000m,
            rate: 50m,
            roundingAdjustment: -800m,
            finalPaidAmountBsS: 200m,
            CreateItem(
                id: 1,
                productId: 10,
                quantity: 1m,
                subtotalUsd: 20m,
                subtotalBsS: 1000m,
                unitCostUsd: 8m,
                unitCostLocal: 400m));
        sale.Payments.Add(CreatePayment(
            id: 1,
            saleId: 42,
            createdAt: InWindow,
            amountUsd: 4m,
            amountBsS: 200m,
            rate: 50m));
        context.Sales.Add(sale);
        context.Receivables.Add(new Receivable
        {
            Id = 1,
            SaleId = 42,
            CustomerId = 1,
            OriginalUSD = 16m,
            BalanceUSD = 16m,
            OriginalBsS = 800m,
            HistoricalRate = 50m,
            IssuedAtUtc = InWindow,
            DueDateUtc = InWindow.AddDays(30),
            Status = ReceivableStatus.Vigente
        });
        await context.SaveChangesAsync();

        var historyService = new SalesHistoryService(context);
        var (items, _) = await historyService.GetSalesHistoryAsync(1, 10, null, null, null, null, null);
        Assert.Equal(0m, Assert.Single(items).RoundingAdjustment);

        var detail = await historyService.GetSaleHistoryDetailAsync(42);
        Assert.Equal(0m, detail.RoundingAdjustment);
        Assert.Equal(0m, SalesHistoryService.MapToHistoryDetail(sale, isCreditSale: true).RoundingAdjustment);

        var receiptContext = SaleReceiptContext.CreateFrom(sale, isCreditSale: true);
        Assert.True(receiptContext.IsCreditSale);
        Assert.Equal(0m, receiptContext.RoundingAdjustment);

        byte[] pdf = SaleReceiptPdfGenerator.BuildPdf(
            receiptContext,
            ReceiptDocumentKind.NonFiscalSaleReceipt,
            MoneyDisplayFormat.Venezuelan);
        Assert.DoesNotContain("Ajuste redondeo", Encoding.ASCII.GetString(pdf));

        // Direct guard: even a manually built credit context with non-zero RoundingAdjustment omits the line.
        byte[] directPdf = SaleReceiptPdfGenerator.BuildPdf(
            new SaleReceiptContext
            {
                SaleId = 42,
                TotalBsS = 1000m,
                EffectiveTotalUSD = 20m,
                FinalPaidAmountBsS = 200m,
                AppliedRate = 50m,
                RoundingAdjustment = -800m,
                IsCreditSale = true
            },
            ReceiptDocumentKind.NonFiscalSaleReceipt,
            MoneyDisplayFormat.Venezuelan);
        Assert.DoesNotContain("Ajuste redondeo", Encoding.ASCII.GetString(directPdf));
    }

    private static ProfitabilityFilterDto CreateWindowFilter() => new()
    {
        Preset = ProfitabilityPeriodPreset.Custom,
        FromDate = new DateOnly(2026, 11, 2),
        ToDate = new DateOnly(2026, 11, 2)
    };

    private static ProfitabilityService CreateService(SalesDbContext context, MonetaryMode mode)
    {
        var profile = mode == MonetaryMode.Single
            ? new MonetaryProfileDto
            {
                Mode = MonetaryMode.Single,
                PrimaryCurrencyCode = "VES",
                PrimaryCurrencySymbol = "Bs.S",
                SecondaryCurrencyCode = null,
                SecondaryCurrencySymbol = null
            }
            : new MonetaryProfileDto
            {
                Mode = MonetaryMode.Dual,
                PrimaryCurrencyCode = "USD",
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = "VES",
                SecondaryCurrencySymbol = "Bs.S"
            };

        var profileService = new Mock<IMonetaryProfileService>();
        profileService
            .Setup(service => service.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(profile);

        return new ProfitabilityService(context, new StubTimeZoneProvider(), profileService.Object);
    }

    private static Sale CreateSale(
        int id,
        decimal totalUsd,
        decimal totalBsS,
        decimal rate,
        decimal roundingAdjustment,
        decimal finalPaidAmountBsS,
        params SaleItem[] items)
        => CreateSale(
            id,
            totalUsd,
            totalBsS,
            rate,
            roundingAdjustment,
            finalPaidAmountBsS,
            date: InWindow,
            invoiceNumber: id,
            items: items);

    private static Sale CreateSale(
        int id,
        decimal totalUsd,
        decimal totalBsS,
        decimal rate,
        decimal roundingAdjustment,
        decimal finalPaidAmountBsS,
        DateTime date,
        int? invoiceNumber,
        params SaleItem[] items)
    {
        var sale = new Sale
        {
            Id = id,
            InvoiceNumber = invoiceNumber,
            Date = date,
            Status = SaleStatus.Completed,
            SaleType = SaleType.Merchandise,
            TotalUSD = totalUsd,
            TotalBsS = totalBsS,
            Subtotal = totalUsd,
            SubtotalBsS = totalBsS,
            AppliedRate = rate,
            RoundingAdjustment = roundingAdjustment,
            FinalPaidAmountBsS = finalPaidAmountBsS,
            MonetaryMode = "Single",
            PrimaryCurrencyCode = "VES",
            SecondaryCurrencyCode = null
        };

        foreach (var item in items)
        {
            item.SaleId = id;
            sale.Items.Add(item);
        }

        return sale;
    }

    private static SaleItem CreateItem(
        int id,
        int productId,
        decimal quantity,
        decimal subtotalUsd,
        decimal subtotalBsS,
        decimal? unitCostUsd,
        decimal? unitCostLocal) => new()
    {
        Id = id,
        ProductId = productId,
        ProductName = $"Producto {productId}",
        Quantity = quantity,
        DeliveredQuantity = quantity,
        UnitPrice = quantity == 0m ? 0m : subtotalUsd / quantity,
        UnitPriceBsS = quantity == 0m ? 0m : subtotalBsS / quantity,
        Subtotal = subtotalUsd,
        SubtotalBsS = subtotalBsS,
        UnitCostUSD = unitCostUsd,
        UnitCostLocal = unitCostLocal
    };

    private static SalePayment CreatePayment(
        int id,
        int saleId,
        DateTime createdAt,
        decimal amountUsd,
        decimal amountBsS,
        decimal rate,
        int paymentMethodId = 3) => new()
    {
        Id = id,
        SaleId = saleId,
        PaymentMethodId = paymentMethodId,
        Amount = amountUsd,
        AmountBsS = amountBsS,
        ExchangeRate = rate,
        CreatedAt = createdAt,
        FeeConfigured = false
    };

    private sealed class StubTimeZoneProvider : ITimeZoneProvider
    {
        public Task<TimeZoneInfo> GetTimeZoneInfoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(FixedTimeZone);

        public Task<string> GetTimeZoneIdAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(TimeZoneId);

        public void Invalidate()
        {
        }
    }
}
