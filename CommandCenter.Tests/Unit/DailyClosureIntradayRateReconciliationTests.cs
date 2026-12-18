using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Single-rate USD drawer arqueo: when BCV moves intraday, both expected and declared Bs.S
/// equivalents use the closing rate so exact native USD counts reconcile to zero.
/// </summary>
public class DailyClosureIntradayRateReconciliationTests
{
    private const decimal OpeningRate = 939.92m;
    private const decimal ClosingRate = 940.78m;

    [Fact]
    public async Task AdminClose_UsdThreeDollarsAt939_92_ClosedAt940_78_ReconcilesExactNativeCount()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var now = DateTime.UtcNow;

        context.Sales.Add(new Sale
        {
            Id = 9001,
            Status = SaleStatus.Completed,
            Date = now,
            AppliedRate = OpeningRate,
            TotalUSD = 3m,
            TotalBsS = 2819.76m
        });
        context.SalePayments.Add(new SalePayment
        {
            SaleId = 9001,
            PaymentMethodId = 1,
            Amount = 3m,
            AmountBsS = 2819.76m,
            ExchangeRate = OpeningRate,
            CurrencyCode = "USD",
            CreatedAt = now
        });
        context.CashDrawerSessions.Add(new CashDrawerSession
        {
            Id = 1,
            OpenedAt = now.AddHours(-1),
            Status = CashDrawerStatus.Open,
            OpeningBalanceLocal = 0m,
            OpeningBalanceUsd = 0m,
            OpeningExchangeRate = OpeningRate
        });
        await context.SaveChangesAsync();

        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(provider => provider.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(ClosingRate);
        var drawer = new Mock<ICashDrawerService>();
        drawer.Setup(service => service.GetPhysicalBalanceAsync(
                1,
                PettyCashCurrency.Usd,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(3m);
        var service = new DailyClosureService(context, rateProvider.Object, drawer.Object);

        var totals = await service.GetExpectedTotalsByPaymentMethodAsync(now);
        var expectedUsd = totals.Single(total => total.PaymentMethodId == 1);
        Assert.Equal(3m, expectedUsd.ExpectedAmountUsd);
        Assert.Equal(2822.34m, expectedUsd.ExpectedAmountBsS);

        var preview = await service.GetPreviewAsync(now);
        Assert.Equal(ClosingRate, preview.ExchangeRate);
        var previewUsd = preview.ExpectedTotals.Single(total => total.PaymentMethodId == 1);
        Assert.Equal(3m, previewUsd.ExpectedAmountUsd);
        Assert.Equal(2822.34m, previewUsd.ExpectedAmountBsS);

        var result = await service.CreateClosureFromCommandAsync(
            new CreateClosureCommand(
                ClosureDateUtc: now,
                UserId: "Admin",
                Observation: null,
                Declarations: new[] { new DeclaredPaymentAmount(1, 3m) },
                ActualClosingBalanceUsd: 3m),
            CancellationToken.None);

        Assert.Equal(3m, result.ExpectedClosingBalanceUsd);
        Assert.Equal(3m, result.ActualClosingBalanceUsd);
        Assert.Equal(0m, result.DifferenceUsd);

        var reportDetail = result.Details.Single(detail => detail.PaymentMethodId == 1);
        Assert.Equal("USD", reportDetail.Currency);
        Assert.Equal(3m, reportDetail.DeclaredAmount);
        Assert.Equal(3m, reportDetail.SystemAmount);
        Assert.Equal(0m, reportDetail.Difference);
        Assert.Equal(ClosureStatus.Balanced, reportDetail.Status);

        var saved = await context.DailyClosures.AsNoTracking()
            .Include(closure => closure.Details)
            .SingleAsync(closure => closure.Id == result.ClosureId);
        Assert.Equal(ClosingRate, saved.ExchangeRate);
        var savedDetail = saved.Details.Single(detail => detail.PaymentMethodId == 1);
        Assert.Equal(2822.34m, savedDetail.ExpectedAmountBsS);
        Assert.Equal(2822.34m, savedDetail.ActualAmountBsS);
        Assert.Equal(0m, savedDetail.DifferenceBsS);
        Assert.Equal(2822.34m, saved.TotalExpectedBsS);
        Assert.Equal(saved.TotalExpectedBsS, saved.TotalActualBsS);
        Assert.Equal(0m, saved.TotalDifferenceBsS);

        var byDate = await service.GetClosureByDateAsync(TimeZoneHelper.GetVenezuelaDate(now));
        Assert.NotNull(byDate);
        Assert.Equal(2822.34m, byDate!.TotalExpectedBsS);
        Assert.Equal(2822.34m, byDate.TotalActualBsS);
        Assert.Equal(0m, byDate.TotalDifferenceBsS);
        var byDateUsd = byDate.Details.Single(detail => detail.PaymentMethodId == 1);
        Assert.Equal(2822.34m, byDateUsd.ExpectedAmountBsS);
        Assert.Equal(2822.34m, byDateUsd.ActualAmountBsS);
        Assert.Equal(0m, byDateUsd.DifferenceBsS);

        var loaded = await service.GetClosureAsync(result.ClosureId);
        Assert.NotNull(loaded);
        var nativeReportRow = ShiftReportMapper.MapDetails(loaded!.Details, loaded.ExchangeRate)
            .Single(detail => detail.PaymentMethodId == 1);
        Assert.Equal(3m, nativeReportRow.SystemAmount);
        Assert.Equal(3m, nativeReportRow.DeclaredAmount);
        Assert.Equal(0m, nativeReportRow.Difference);
        Assert.Equal(ClosureStatus.Balanced, nativeReportRow.Status);

        string receipt = DailyClosureService.GenerateReceiptContent(loaded, isBlind: false);
        Assert.Contains("ESTADO DE CAJA:   Cuadrado", receipt);
        Assert.Contains("2.822,34", receipt);
        Assert.DoesNotContain("2.819,76", receipt);
        Assert.DoesNotContain("Sobrante", receipt);

        string pdfText = Encoding.ASCII.GetString(ClosurePdfGenerator.GeneratePdf(loaded, isBlind: false));
        Assert.Contains("2.822,34", pdfText);
        Assert.DoesNotContain("2.819,76", pdfText);
        Assert.DoesNotContain("Sobrante", pdfText);
    }
}
