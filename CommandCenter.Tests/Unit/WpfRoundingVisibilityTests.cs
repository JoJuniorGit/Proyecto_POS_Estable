using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Presentation;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Block B (WPF): rounding transparency in Profitability, Daily Closure / Reporte Z and the
/// shared Sales History detail projection.
/// </summary>
public class WpfRoundingVisibilityTests
{
    [Fact]
    public async Task ProfitabilityViewModel_ExposesSignedSettlementAdjustmentsGainAndShortfall()
    {
        var service = new Mock<IProfitabilityClientService>();
        service
            .Setup(s => s.GetSummaryAsync(It.IsAny<ProfitabilityClientFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfitabilitySummaryClientDto
            {
                ReportCurrencySymbol = "$",
                Accrued = new ProfitabilityAccruedClientDto { SettlementAdjustments = -6m },
                Realized = new ProfitabilityRealizedClientDto { SettlementAdjustments = -0.12m }
            });

        var vm = CreateProfitabilityViewModel(service.Object);
        await vm.LoadAsync();

        Assert.Equal(-6m, vm.AccruedSettlementAdjustmentsValue);
        Assert.Equal(-0.12m, vm.RealizedSettlementAdjustmentsValue);
        Assert.True(vm.AjustesRedondeoIsNegative);
        Assert.False(vm.AjustesRedondeoIsPositive);
        Assert.StartsWith("-", vm.AjustesRedondeoDisplay, StringComparison.Ordinal);
        Assert.Contains("6", vm.AjustesRedondeoDisplay, StringComparison.Ordinal);

        service
            .Setup(s => s.GetSummaryAsync(It.IsAny<ProfitabilityClientFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfitabilitySummaryClientDto
            {
                ReportCurrencySymbol = "$",
                Accrued = new ProfitabilityAccruedClientDto { SettlementAdjustments = 1.5m }
            });

        await vm.LoadAsync();

        Assert.True(vm.AjustesRedondeoIsPositive);
        Assert.False(vm.AjustesRedondeoIsNegative);
        Assert.StartsWith("+", vm.AjustesRedondeoDisplay, StringComparison.Ordinal);
        Assert.Contains("1", vm.AjustesRedondeoDisplay, StringComparison.Ordinal);
    }

    [Fact]
    public void OrderDetailProjection_ShowsRoundingAdjustmentAndFinalPaidWhenNonZero()
    {
        WithDualProfile(() =>
        {
            var sale = new SaleHistoryDto
            {
                Id = 1,
                InvoiceNumber = 763,
                Status = "Completed",
                TotalBsS = 763m,
                FinalPaidAmountBsS = 757m,
                RoundingAdjustment = -6m,
                AppliedRate = 50m
            };

            var model = OrderDetailProjection.FromCompletedSale(sale);

            Assert.True(model.HasRoundingAdjustment);
            Assert.Equal(-6m, model.RoundingAdjustment);
            Assert.Equal("Ajuste de redondeo", model.RoundingAdjustmentLabel);
            Assert.StartsWith("-", model.RoundingAdjustmentFormatted, StringComparison.Ordinal);
            Assert.Contains("6", model.RoundingAdjustmentFormatted, StringComparison.Ordinal);
            Assert.Equal("Pago final", model.FinalPaidLabel);
            Assert.Equal(757m, model.FinalPaidAmountBsS);
            Assert.Contains("757", model.FinalPaidAmountFormatted, StringComparison.Ordinal);

            sale.RoundingAdjustment = 0m;
            var noAdjustment = OrderDetailProjection.FromCompletedSale(sale);
            Assert.False(noAdjustment.HasRoundingAdjustment);

            sale.IsCredit = true;
            sale.RoundingAdjustment = -6m;
            var creditSale = OrderDetailProjection.FromCompletedSale(sale);
            Assert.False(creditSale.HasRoundingAdjustment);
            Assert.Equal(0m, creditSale.RoundingAdjustment);
            Assert.Equal(string.Empty, creditSale.RoundingAdjustmentFormatted);
        });
    }

    [Fact]
    public async Task DailyClosure_AfterClose_ShowsFacturadoRoundingAndCobradoWithoutChangingDrawerExpected()
    {
        var closureService = new Mock<IDailyClosureClientService>();
        closureService
            .Setup(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()))
            .ReturnsAsync(new List<ExpectedTotalDto>
            {
                new() { PaymentMethodId = 2, PaymentMethodName = "Efectivo Bs.S", ExpectedAmountBsS = 757m }
            });
        closureService
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(new DailyClosureDto
            {
                Id = 9,
                ClosureId = 9,
                TotalExpectedBsS = 757m,
                TotalActualBsS = 757m,
                TotalDifferenceBsS = 0m,
                GrossInvoiceSalesBsS = 763m,
                GrossInvoiceSalesUsd = 15.26m,
                RoundingGainBsS = 0m,
                RoundingGainUsd = 0m,
                RoundingShortfallBsS = 6m,
                RoundingShortfallUsd = 0.12m,
                NetRoundingAdjustmentBsS = -6m,
                NetRoundingAdjustmentUsd = -0.12m
            });
        closureService
            .Setup(s => s.GetCashierBreakdownAsync(9, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DailyClosureCashierBreakdownClientDto
            {
                ClosureId = 9,
                Users = new List<DailyClosureCashierBreakdownUserClientDto>
                {
                    new()
                    {
                        UserId = 7,
                        CashierName = "Cajero Uno",
                        CashierCedula = "V-7",
                        SalesCount = 1,
                        GrossSalesLocal = 757m,
                        NetExpectedLocal = 757m,
                        GrossInvoiceSalesLocal = 763m,
                        GrossInvoiceSalesUsd = 15.26m,
                        RoundingGainLocal = 0m,
                        RoundingShortfallLocal = 6m,
                        RoundingShortfallUsd = 0.12m,
                        NetRoundingAdjustmentLocal = -6m,
                        NetRoundingAdjustmentUsd = -0.12m
                    }
                },
                Unattributed = new DailyClosureCashierBreakdownUserClientDto { CashierName = "Sin atribuir" },
                StoreGrandTotal = new DailyClosureCashierBreakdownTotalsClientDto
                {
                    SalesCount = 1,
                    GrossSalesLocal = 757m,
                    NetExpectedLocal = 757m,
                    GrossInvoiceSalesLocal = 763m,
                    GrossInvoiceSalesUsd = 15.26m,
                    RoundingGainLocal = 0m,
                    RoundingShortfallLocal = 6m,
                    RoundingShortfallUsd = 0.12m,
                    NetRoundingAdjustmentLocal = -6m,
                    NetRoundingAdjustmentUsd = -0.12m
                }
            });

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        var session = new UserSession();
        session.SetUser(new UserDto
        {
            Id = 1,
            Name = "Admin",
            Cedula = "V-1",
            Role = UserRole.Admin,
            IsActive = true
        });

        var vm = new DailyClosureViewModel(
            closureService.Object,
            dialog.Object,
            session,
            new Mock<IFilePickerDialog>().Object);

        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = 757m;

        // Pre-close stays blind: no rounding summary is exposed before the closure exists.
        Assert.False(vm.HasRoundingSummary);

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.True(vm.HasRoundingSummary);
        Assert.Contains("763", vm.FacturadoNominalDisplay, StringComparison.Ordinal);
        Assert.StartsWith("-", vm.AjustesRedondeoDisplay, StringComparison.Ordinal);
        Assert.Contains("6", vm.AjustesRedondeoDisplay, StringComparison.Ordinal);
        Assert.Contains("Ganancia", vm.AjustesRedondeoDetailDisplay, StringComparison.Ordinal);
        Assert.Contains("Faltante", vm.AjustesRedondeoDetailDisplay, StringComparison.Ordinal);
        Assert.Contains("757", vm.CobradoFacturadoDisplay, StringComparison.Ordinal);

        Assert.True(vm.HasCashierBreakdownRoundingSummary);
        Assert.Contains("763", vm.BreakdownFacturadoLocalDisplay, StringComparison.Ordinal);
        Assert.StartsWith("-", vm.BreakdownAjustesRedondeoLocalDisplay, StringComparison.Ordinal);
        Assert.Contains("757", vm.BreakdownCobradoLocalDisplay, StringComparison.Ordinal);

        var row = Assert.Single(vm.CashierBreakdownRows);
        Assert.Equal(763m, row.GrossInvoiceSalesLocal);
        Assert.Equal(-6m, row.NetRoundingAdjustmentLocal);
        Assert.Contains("763", row.FacturadoLocalDisplay, StringComparison.Ordinal);
        Assert.StartsWith("-", row.AjustesRedondeoLocalDisplay, StringComparison.Ordinal);
        Assert.Contains("757", row.CobradoLocalDisplay, StringComparison.Ordinal);
        // Informational only: physical/reported drawer expected stays at the real count.
        Assert.Equal(757m, vm.CashierBreakdown!.StoreGrandTotal!.NetExpectedLocal);
        Assert.Equal(757m, row.NetExpectedLocal);
    }

    private static ProfitabilityViewModel CreateProfitabilityViewModel(IProfitabilityClientService service)
    {
        var session = new UserSession();
        session.SetUser(new UserDto
        {
            Id = 1,
            Name = "Usuario Test",
            Role = UserRole.Admin,
            IsActive = true
        });
        return new ProfitabilityViewModel(
            service,
            new Mock<IFilePickerDialog>().Object,
            new Mock<IDialogService>().Object,
            session);
    }

    private static void WithDualProfile(Action action)
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            CurrencyDisplay.Current = Core.Helpers.MoneyDisplayFormat.Venezuelan;
            CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
            {
                Mode = MonetaryMode.Dual,
                PrimaryCurrencyCode = "USD",
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = "VES",
                SecondaryCurrencySymbol = "Bs.S",
                IsConfigured = true
            });
            action();
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }
}
