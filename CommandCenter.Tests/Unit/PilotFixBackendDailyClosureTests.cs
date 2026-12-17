using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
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

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Bugs 3.2a/3.2b + strict Payments vs Refunds separation: electronic method expected totals are
/// incoming-only (never negative), refunds are reported separately (physical and electronic) by
/// preview, POST closure, GET closure and shift endpoints, and Report Z prints Devoluciones.
/// </summary>
public class PilotFixBackendDailyClosureTests
{
    private const int UserId = 77;
    private const decimal Rate = 50m;

    private static DailyClosureService CreateService(SalesDbContext context, decimal rate = Rate)
    {
        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rate);
        return new DailyClosureService(context, rateProvider.Object, new Mock<ICashDrawerService>().Object);
    }

    private static async Task<User> SeedUserAsync(SalesDbContext context, int id = UserId, string name = "Cajero Prueba")
    {
        var user = new User
        {
            Id = id,
            Cedula = $"V-{id:D8}",
            Username = $"usuario{id}",
            Name = name,
            FullName = name,
            Role = UserRole.Admin,
            IsActive = true
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();
        return user;
    }

    private static async Task SeedTransferMethodAsync(SalesDbContext context, int id = 90, string name = "Transferencia")
    {
        context.PaymentMethods.Add(new PaymentMethod
        {
            Id = id,
            Name = name,
            Currency = "Bs.S",
            IsCash = false,
            IsActive = true,
            IsDeleted = false,
            AllowsRefundPayout = true,
            DisplayOrder = 10
        });
        await context.SaveChangesAsync();
    }

    private static async Task SeedSaleWithPaymentAsync(
        SalesDbContext context,
        int saleId,
        int paymentMethodId,
        decimal local,
        decimal usd,
        decimal rate,
        DateTime createdAtUtc,
        int cashierId,
        string currencyCode = "Bs.S")
    {
        context.Sales.Add(new Sale
        {
            Id = saleId,
            InvoiceNumber = 1000 + saleId,
            Status = SaleStatus.Completed,
            Date = createdAtUtc,
            CashierId = cashierId,
            AppliedRate = rate,
            Subtotal = usd,
            SubtotalBsS = local,
            TotalUSD = usd,
            TotalBsS = local
        });
        context.SalePayments.Add(new SalePayment
        {
            SaleId = saleId,
            PaymentMethodId = paymentMethodId,
            Amount = usd,
            AmountBsS = local,
            ExchangeRate = rate,
            CreatedAt = createdAtUtc,
            CurrencyCode = currencyCode
        });
        await context.SaveChangesAsync();
    }

    private static async Task SeedRefundAsync(
        SalesDbContext context,
        int saleId,
        string returnNumber,
        int paymentMethodId,
        string paymentMethodName,
        decimal local,
        decimal usd,
        bool isPhysicalCash,
        string? referenceNumber,
        DateTime createdAtUtc,
        int userId,
        string currencyCode = "Bs.S")
    {
        context.SalesReturns.Add(new SalesReturn
        {
            ReturnNumber = returnNumber,
            OriginalOrderId = saleId,
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            RefundPayoutMethodId = paymentMethodId,
            RefundPayoutMethodName = paymentMethodName,
            RefundCurrencyCode = currencyCode,
            RefundReferenceNumber = referenceNumber,
            RefundedLocal = local,
            RefundedUsd = usd,
            RefundIsPhysicalCash = isPhysicalCash,
            CreatedByUserId = userId,
            AuthorizedByUserId = userId,
            CreatedAtUtc = createdAtUtc
        });
        await context.SaveChangesAsync();
    }

    private static void AssertRefundContractMatches(
        IReadOnlyList<ElectronicRefundClosureDto>? electronicRefunds,
        RefundsSummaryDto? summary,
        IReadOnlyList<RefundByMethodDto>? byMethod,
        IReadOnlyList<RefundItemDto>? items)
    {
        Assert.NotNull(summary);
        Assert.NotNull(byMethod);
        Assert.NotNull(items);
        var nonNullSummary = summary!;
        var nonNullByMethod = byMethod!;
        var nonNullItems = items!;
        Assert.Equal(nonNullSummary.ByMethod.Count, nonNullByMethod.Count);
        Assert.Equal(nonNullSummary.Items.Count, nonNullItems.Count);
        if (electronicRefunds is not null)
        {
            Assert.All(electronicRefunds, refund => Assert.False(refund.RefundedLocal < 0m));
        }
    }

    [Fact]
    public async Task TransferenciaSale1000_PlusRefund1500_ExpectedStays1000_AndRefundsAreSeparatedAcrossAllSurfaces()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var user = await SeedUserAsync(context);
        await SeedTransferMethodAsync(context, 90, "Transferencia");
        var now = DateTime.UtcNow;

        await SeedSaleWithPaymentAsync(context, 1, 90, local: 1000m, usd: 20m, rate: Rate, createdAtUtc: now, cashierId: user.Id);
        await SeedRefundAsync(context, 1, "DEV-00001", 90, "Transferencia", local: 1500m, usd: 30m, isPhysicalCash: false, referenceNumber: "REF-TR-1", createdAtUtc: now, userId: user.Id);

        var service = CreateService(context);

        var totals = await service.GetExpectedTotalsByPaymentMethodAsync(now);
        var transferExpected = totals.Single(total => total.PaymentMethodId == 90);
        Assert.Equal(1000m, transferExpected.ExpectedAmountBsS);

        var preview = await service.GetPreviewAsync(now);
        Assert.Equal(50m, preview.ExchangeRate);
        Assert.Equal(1000m, preview.ExpectedTotals.Single(total => total.PaymentMethodId == 90).ExpectedAmountBsS);
        var electronicRefund = Assert.Single(preview.ElectronicRefunds);
        Assert.Equal("DEV-00001", electronicRefund.ReturnNumber);
        Assert.Equal("Transferencia", electronicRefund.RefundPayoutMethodName);
        Assert.Equal("Bs.S", electronicRefund.RefundCurrencyCode);
        Assert.Equal("REF-TR-1", electronicRefund.RefundReferenceNumber);
        Assert.Equal(1500m, electronicRefund.RefundedLocal);
        Assert.Equal(30m, electronicRefund.RefundedUsd);

        var previewSummary = preview.RefundsSummary;
        Assert.Equal(1500m, previewSummary.TotalRefundsBsS);
        Assert.Equal(30m, previewSummary.TotalRefundsUsd);
        Assert.Equal(0m, previewSummary.PhysicalRefundsBsS);
        Assert.Equal(0m, previewSummary.PhysicalRefundsUsd);
        Assert.Equal(1500m, previewSummary.ElectronicRefundsBsS);
        Assert.Equal(30m, previewSummary.ElectronicRefundsUsd);
        AssertRefundContractMatches(preview.ElectronicRefunds, previewSummary, preview.RefundsByMethod, preview.RefundItems);

        var byMethod = Assert.Single(preview.RefundsByMethod);
        Assert.Equal(90, byMethod.PaymentMethodId);
        Assert.Equal("Transferencia", byMethod.PaymentMethodName);
        Assert.Equal("Bs.S", byMethod.CurrencyCode);
        Assert.False(byMethod.IsPhysicalCash);
        Assert.True(byMethod.IsElectronic);
        Assert.Equal(1, byMethod.Count);
        Assert.Equal(1500m, byMethod.TotalBsS);
        Assert.Equal(30m, byMethod.TotalUsd);

        var item = Assert.Single(preview.RefundItems);
        Assert.Equal("DEV-00001", item.ReturnNumber);
        Assert.Equal(1, item.SaleId);
        Assert.Equal(1001, item.InvoiceNumber);
        Assert.Equal(90, item.PaymentMethodId);
        Assert.Equal("Transferencia", item.PaymentMethodName);
        Assert.Equal("Bs.S", item.CurrencyCode);
        Assert.False(item.IsPhysicalCash);
        Assert.Equal("REF-TR-1", item.ReferenceNumber);
        Assert.Equal(1500m, item.AmountBsS);
        Assert.Equal(30m, item.AmountUsd);
        Assert.Equal(user.Name, item.CashierName);
        Assert.Equal(user.Name, item.AuthorizedByUserName);

        var command = new CreateClosureCommand(
            ClosureDateUtc: now,
            UserId: user.Id.ToString(),
            Observation: null,
            Declarations: new List<DeclaredPaymentAmount> { new(90, 1000m) });
        var result = await service.CreateClosureFromCommandAsync(command, CancellationToken.None);

        var declaredDetail = result.Details.Single(detail => detail.PaymentMethodId == 90);
        Assert.Equal(1000m, declaredDetail.DeclaredAmount);
        Assert.Equal(1000m, declaredDetail.SystemAmount);
        Assert.Equal(0m, declaredDetail.Difference);
        Assert.Single(result.ElectronicRefunds!);
        var resultSummary = result.RefundsSummary!;
        Assert.Equal(1500m, resultSummary.TotalRefundsBsS);
        Assert.Equal(1500m, resultSummary.ElectronicRefundsBsS);
        Assert.Single(result.RefundsByMethod!);
        Assert.Single(result.RefundItems!);

        var localDate = TimeZoneHelper.GetVenezuelaDate(now);
        var byDate = await service.GetClosureByDateAsync(localDate);
        Assert.NotNull(byDate);
        var loadedByDate = byDate!;
        Assert.Single(loadedByDate.ElectronicRefunds!);
        var byDateSummary = loadedByDate.RefundsSummary!;
        Assert.NotNull(loadedByDate.RefundsSummary);
        Assert.Equal(1500m, byDateSummary.TotalRefundsBsS);
        Assert.Equal(30m, byDateSummary.TotalRefundsUsd);
        Assert.Equal(1500m, byDateSummary.ElectronicRefundsBsS);
        Assert.Single(loadedByDate.RefundsByMethod!);
        Assert.Single(loadedByDate.RefundItems!);
        Assert.Equal(resultSummary.TotalRefundsBsS, byDateSummary.TotalRefundsBsS);
        Assert.Equal(result.RefundItems!.Count, loadedByDate.RefundItems!.Count);

        string receiptText = DailyClosureService.GenerateReceiptContent(loadedByDate, isBlind: false);
        Assert.Contains("DEVOLUCIONES / REEMBOLSOS", receiptText, StringComparison.Ordinal);
        Assert.Contains("DEVOLUCIONES ELECTRÓNICAS", receiptText, StringComparison.Ordinal);
        Assert.Contains("Transferencia", receiptText, StringComparison.Ordinal);
        Assert.Contains("1.500,00", receiptText, StringComparison.Ordinal);
        Assert.Contains("Electrónico", receiptText, StringComparison.Ordinal);
        Assert.Contains("DEV-00001", receiptText, StringComparison.Ordinal);
        Assert.Contains("Ref: REF-TR-1", receiptText, StringComparison.Ordinal);

        byte[] pdfBytes = ClosurePdfGenerator.GeneratePdf(loadedByDate, isBlind: false);
        string pdfAscii = Encoding.ASCII.GetString(pdfBytes);
        Assert.Contains("DEVOLUCIONES / REEMBOLSOS", pdfAscii, StringComparison.Ordinal);
        Assert.Contains("DEV-00001", pdfAscii, StringComparison.Ordinal);
        Assert.Contains("1.500,00", pdfAscii, StringComparison.Ordinal);
        Assert.Contains("REF-TR-1", pdfAscii, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PhysicalCashRefund_ReducesPhysicalExpected_AndIsListedAsPhysicalRefund()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var user = await SeedUserAsync(context, 78, "Cajero Físico");
        var now = DateTime.UtcNow;

        await SeedSaleWithPaymentAsync(context, 2, 2, local: 1000m, usd: 20m, rate: Rate, createdAtUtc: now, cashierId: user.Id);
        context.CashTransactions.Add(new CashTransaction
        {
            SessionId = 0,
            TransactionTime = now,
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.CreditRefund,
            AmountLocal = 300m,
            AmountUsd = 6m,
            ExchangeRate = Rate,
            IsPhysicalCash = true,
            PaymentMethodId = 2,
            SaleId = 2,
            CurrencyCode = "Bs.S"
        });
        await context.SaveChangesAsync();
        await SeedRefundAsync(context, 2, "DEV-PHYS-1", 2, "Efectivo Bs.S", local: 300m, usd: 6m, isPhysicalCash: true, referenceNumber: null, createdAtUtc: now, userId: user.Id);

        var service = CreateService(context);
        var totals = await service.GetExpectedTotalsByPaymentMethodAsync(now);
        Assert.Equal(700m, totals.Single(total => total.PaymentMethodId == 2).ExpectedAmountBsS);

        var preview = await service.GetPreviewAsync(now);
        Assert.Equal(700m, preview.ExpectedTotals.Single(total => total.PaymentMethodId == 2).ExpectedAmountBsS);
        Assert.Empty(preview.ElectronicRefunds);
        Assert.Equal(300m, preview.RefundsSummary.TotalRefundsBsS);
        Assert.Equal(300m, preview.RefundsSummary.PhysicalRefundsBsS);
        Assert.Equal(6m, preview.RefundsSummary.PhysicalRefundsUsd);
        Assert.Equal(0m, preview.RefundsSummary.ElectronicRefundsBsS);

        var byMethod = Assert.Single(preview.RefundsByMethod);
        Assert.True(byMethod.IsPhysicalCash);
        Assert.False(byMethod.IsElectronic);
        Assert.Equal("Efectivo Bs.S", byMethod.PaymentMethodName);
        var item = Assert.Single(preview.RefundItems);
        Assert.True(item.IsPhysicalCash);
        Assert.Null(item.ReferenceNumber);

        var command = new CreateClosureCommand(
            ClosureDateUtc: now,
            UserId: user.Id.ToString(),
            Observation: null,
            Declarations: new List<DeclaredPaymentAmount> { new(2, 700m) });
        var result = await service.CreateClosureFromCommandAsync(command, CancellationToken.None);
        Assert.Empty(result.ElectronicRefunds!);
        var physicalSummary = result.RefundsSummary!;
        Assert.Equal(300m, physicalSummary.PhysicalRefundsBsS);
        Assert.Equal(300m, physicalSummary.TotalRefundsBsS);
        Assert.Equal(700m, result.Details.Single(detail => detail.PaymentMethodId == 2).SystemAmount);
    }

    [Fact]
    public async Task UsdNativeDeclaration_OneDollar_ReconcilesExpectedAndActualWithoutDoubleMultiply()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var user = await SeedUserAsync(context, 79, "Cajero USD");
        var now = DateTime.UtcNow;

        await SeedSaleWithPaymentAsync(context, 3, 1, local: 939.92m, usd: 1m, rate: 939.92m, createdAtUtc: now, cashierId: user.Id, currencyCode: "USD");

        var service = CreateService(context, rate: 939.92m);
        var totals = await service.GetExpectedTotalsByPaymentMethodAsync(now);
        var usdExpected = totals.Single(total => total.PaymentMethodId == 1);
        Assert.Equal(939.92m, usdExpected.ExpectedAmountBsS);
        Assert.Equal(1m, usdExpected.ExpectedAmountUsd);

        var command = new CreateClosureCommand(
            ClosureDateUtc: now,
            UserId: user.Id.ToString(),
            Observation: null,
            Declarations: new List<DeclaredPaymentAmount> { new(1, 1.00m) });
        var result = await service.CreateClosureFromCommandAsync(command, CancellationToken.None);

        var detail = Assert.Single(result.Details, row => row.PaymentMethodId == 1);
        Assert.Equal(1.00m, detail.DeclaredAmount);
        Assert.Equal(1.00m, detail.SystemAmount);
        Assert.Equal(0m, detail.Difference);

        var saved = await context.DailyClosures.AsNoTracking()
            .Include(closure => closure.Details)
            .SingleAsync(closure => closure.Id == result.ClosureId);
        var savedDetail = saved.Details.Single(row => row.PaymentMethodId == 1);
        Assert.Equal(939.92m, savedDetail.ExpectedAmountBsS);
        Assert.Equal(939.92m, savedDetail.ActualAmountBsS);
        Assert.Equal(0m, savedDetail.DifferenceBsS);

        var loaded = await service.GetClosureAsync(result.ClosureId);
        Assert.NotNull(loaded);
        var reportDetail = Assert.Single(
            ShiftReportMapper.MapDetails(loaded!.Details, loaded.ExchangeRate),
            row => row.PaymentMethodId == 1);
        Assert.Equal(1.00m, reportDetail.SystemAmount);
        Assert.Equal(1.00m, reportDetail.DeclaredAmount);
        Assert.Equal(0m, reportDetail.Difference);
    }

    [Fact]
    public async Task DailyClosureController_Preview_ReturnsRefundsContract_AndValidatesDate()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var user = await SeedUserAsync(context, 80, "Cajero Preview");
        await SeedTransferMethodAsync(context, 90, "Transferencia");
        var now = DateTime.UtcNow;
        await SeedSaleWithPaymentAsync(context, 4, 90, local: 1000m, usd: 20m, rate: Rate, createdAtUtc: now, cashierId: user.Id);
        await SeedRefundAsync(context, 4, "DEV-PREV-1", 90, "Transferencia", local: 1500m, usd: 30m, isPhysicalCash: false, referenceNumber: "REF-PREV", createdAtUtc: now, userId: user.Id);

        var service = CreateService(context);
        var controller = new DailyClosureController(service, new Mock<ICurrentUserService>().Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var badResult = await controller.GetPreviewAsync(default, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(badResult.Result);

        var actionResult = await controller.GetPreviewAsync(now, CancellationToken.None);
        var okResult = Assert.IsType<OkObjectResult>(actionResult.Result);
        var preview = Assert.IsType<DailyClosurePreviewDto>(okResult.Value);
        Assert.Equal(50m, preview.ExchangeRate);
        Assert.Equal(1000m, preview.ExpectedTotals.Single(total => total.PaymentMethodId == 90).ExpectedAmountBsS);
        Assert.Single(preview.ElectronicRefunds);
        Assert.Equal(1500m, preview.RefundsSummary.TotalRefundsBsS);
        Assert.Single(preview.RefundsByMethod);
        Assert.Single(preview.RefundItems);
        Assert.Empty(preview.ElectronicChangeOutflows);
    }

    [Fact]
    public async Task ShiftsController_CloseAndReport_ExposeRefundsFields()
    {
        var summary = new RefundsSummaryDto(
            TotalRefundsBsS: 1500m,
            TotalRefundsUsd: 30m,
            PhysicalRefundsBsS: 0m,
            PhysicalRefundsUsd: 0m,
            ElectronicRefundsBsS: 1500m,
            ElectronicRefundsUsd: 30m,
            ByMethod: new List<RefundByMethodDto>
            {
                new(90, "Transferencia", "Bs.S", false, true, 1, 1500m, 30m)
            },
            Items: new List<RefundItemDto>
            {
                new(1, "DEV-00001", 1, 1001, DateTime.UtcNow, 90, "Transferencia", "Bs.S", false, "REF-TR-1", 1500m, 30m, "Cajero", "Admin")
            });
        var electronicRefunds = new List<ElectronicRefundClosureDto>
        {
            new("DEV-00001", 1, 1001, DateTime.UtcNow, "Transferencia", "Bs.S", "REF-TR-1", 30m, 1500m, "Cajero", "Admin")
        };
        var closeResult = new CloseShiftResult(
            1,
            "Admin",
            "V-00000001",
            DateTime.UtcNow,
            Rate,
            new List<ShiftReportDetailResult>
            {
                new(90, "Transferencia", "Bs.S", 1000m, 1000m, 0m, "Balanced")
            },
            ElectronicRefunds: electronicRefunds,
            RefundsSummary: summary,
            RefundsByMethod: summary.ByMethod,
            RefundItems: summary.Items);

        var closureService = new Mock<IDailyClosureService>();
        closureService
            .Setup(service => service.CreateClosureFromCommandAsync(It.IsAny<CreateClosureCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(closeResult);
        closureService
            .Setup(service => service.GetClosureAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DailyClosureResponseDto(
                1,
                DateTime.UtcNow,
                "1",
                Rate,
                1000m,
                1000m,
                0m,
                null,
                Array.Empty<ClosureDetailResponseDto>(),
                CashierName: "Admin",
                CashierCedula: "V-00000001",
                ElectronicRefunds: electronicRefunds,
                RefundsSummary: summary,
                RefundsByMethod: summary.ByMethod,
                RefundItems: summary.Items));

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(user => user.UserId).Returns("1");
        var controller = new ShiftsController(closureService.Object, currentUser.Object);
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "1"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"))
        };
        httpContext.Request.Headers["Idempotency-Key"] = "PILOT-SHIFT-" + Guid.NewGuid().ToString("N");
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var closeAction = await controller.CloseShiftAsync(
            new CloseShiftRequest
            {
                DeclaredAmounts = new List<DeclaredAmountDto> { new() { PaymentMethodId = 90, Amount = 1000m } }
            },
            CancellationToken.None);

        var closeOk = Assert.IsType<OkObjectResult>(closeAction);
        var closeReport = Assert.IsType<ShiftReportDto>(closeOk.Value);
        Assert.Single(closeReport.ElectronicRefunds!);
        var closeSummary = closeReport.RefundsSummary!;
        Assert.Equal(1500m, closeSummary.TotalRefundsBsS);
        Assert.Single(closeReport.RefundsByMethod!);
        Assert.Single(closeReport.RefundItems!);

        var reportAction = await controller.GetReportByIdAsync(1, CancellationToken.None);
        var reportOk = Assert.IsType<OkObjectResult>(reportAction);
        var report = Assert.IsType<ShiftReportDto>(reportOk.Value);
        Assert.Single(report.ElectronicRefunds!);
        Assert.Equal(1500m, report.RefundsSummary!.ElectronicRefundsBsS);
        Assert.Single(report.RefundsByMethod!);
        Assert.Single(report.RefundItems!);
    }
}
