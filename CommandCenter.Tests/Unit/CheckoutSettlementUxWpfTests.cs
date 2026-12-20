using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using ISalesService = Desktop.Client.Services.ISalesService;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Block A WPF view-model UX alignment: neutral physical Bs.S rounding label instead of a red
/// unpaid warning, disabled CTA for electronic shortfalls, and tightened change-distribution
/// validation (0.01 exact / 1.00 Bs.S physical cash tolerance).
/// </summary>
public class CheckoutSettlementUxWpfTests
{
    private static readonly PaymentMethodDto PhysicalBsSCash = new()
    {
        Id = 2,
        Name = "Efectivo Bs.S",
        IsCash = true,
        RequiresReference = false,
        IsActive = true,
        Currency = "Bs.S"
    };

    private static readonly PaymentMethodDto ElectronicBsS = new()
    {
        Id = 4,
        Name = "Pago Móvil",
        IsCash = false,
        RequiresReference = false,
        IsActive = true,
        Currency = "Bs.S"
    };

    private static async Task<CheckoutViewModel> CreateCheckoutAsync(CheckoutPreviewClientDto preview, string amountText)
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetCheckoutPreviewAsync(
                It.IsAny<int>(),
                It.IsAny<decimal>(),
                It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync(preview);

        var sale = new SaleDto
        {
            Id = 42,
            Status = "Pending",
            TotalUSD = 0.81m,
            TotalBsS = 763m,
            AppliedRate = 940m,
            CustomerId = 1,
            CustomerName = "María Pérez"
        };

        var vm = new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto> { PhysicalBsSCash, ElectronicBsS },
            sales.Object,
            currentExchangeRate: 940m);
        WeakReferenceMessenger.Default.UnregisterAll(vm);

        vm.SelectedMethod = PhysicalBsSCash;
        vm.AmountBsSText = amountText;
        vm.AddPaymentCommand.Execute(null);
        if (vm.PendingPreview != null)
        {
            await vm.PendingPreview;
        }

        return vm;
    }

    [Fact]
    public async Task PhysicalCashForgiveness_ShowsNeutralRoundingLabel_AndEnablesFinalize()
    {
        var preview = new CheckoutPreviewClientDto
        {
            TotalUSD = 0.81m,
            TotalBsS = 763m,
            TotalPaidUSD = 0.81m,
            TotalPaidBsS = 762m,
            RemainingBalanceUSD = 0m,
            RemainingBalanceBsS = 0m,
            RoundingAdjustment = -1.00m,
            IsFullyPaid = true,
            AutoBsSChangeEnabled = true
        };
        using var vm = await CreateCheckoutAsync(preview, "762,00");

        Assert.True(vm.IsFullLiquidation);
        Assert.True(vm.CanFinalize);
        Assert.True(vm.IsRemainingCovered);
        Assert.True(vm.HasCashRoundingAdjustment);
        Assert.Null(vm.ValidationHelperMessage);
        Assert.Contains("Ajuste por impago tolerado: -", vm.RoundingAdjustmentDisplay);
        Assert.Contains("1,00", vm.RoundingAdjustmentDisplay);
    }

    [Fact]
    public async Task PhysicalCashForgiveness_UsesServerConfiguredToleranceFromPreview()
    {
        var withinCustomTolerance = new CheckoutPreviewClientDto
        {
            TotalUSD = 0.81m,
            TotalBsS = 763m,
            TotalPaidUSD = 0.81m,
            TotalPaidBsS = 761.50m,
            RemainingBalanceUSD = 0m,
            RemainingBalanceBsS = 0m,
            RoundingAdjustment = -1.50m,
            CashBsSSettlementToleranceBsS = 2.00m,
            SaleUnderpaymentToleranceBsS = 2.00m,
            IsFullyPaid = true,
            AutoBsSChangeEnabled = true
        };
        using var allowedVm = await CreateCheckoutAsync(withinCustomTolerance, "761,50");
        Assert.True(allowedVm.HasCashRoundingAdjustment);

        var aboveTightTolerance = new CheckoutPreviewClientDto
        {
            TotalUSD = 0.81m,
            TotalBsS = 763m,
            TotalPaidUSD = 0.81m,
            TotalPaidBsS = 762m,
            RemainingBalanceUSD = 0m,
            RemainingBalanceBsS = 0m,
            RoundingAdjustment = -1.00m,
            CashBsSSettlementToleranceBsS = 0.50m,
            SaleUnderpaymentToleranceBsS = 0.50m,
            IsFullyPaid = true,
            AutoBsSChangeEnabled = true
        };
        using var hiddenVm = await CreateCheckoutAsync(aboveTightTolerance, "762,00");
        Assert.False(hiddenVm.HasCashRoundingAdjustment);
    }

    [Fact]
    public async Task ElectronicShortfall_KeepsFinalizeDisabled_AndShowsRemainingBalance()
    {
        var preview = new CheckoutPreviewClientDto
        {
            TotalUSD = 0.81m,
            TotalBsS = 763m,
            TotalPaidUSD = 0.81m,
            TotalPaidBsS = 762.50m,
            RemainingBalanceUSD = 0m,
            RemainingBalanceBsS = 0.50m,
            RoundingAdjustment = 0m,
            IsFullyPaid = false,
            AutoBsSChangeEnabled = true
        };
        using var vm = await CreateCheckoutAsync(preview, "762,50");

        Assert.False(vm.IsFullLiquidation);
        Assert.False(vm.CanFinalize);
        Assert.False(vm.IsRemainingCovered);
        Assert.False(vm.HasCashRoundingAdjustment);
        Assert.Equal(0.50m, vm.RemainingBalanceLocal);
        Assert.Contains("no cubre el 100%", vm.ValidationHelperMessage);
    }

    [Fact]
    public void ChangeDistribution_ElectronicLeg_UsesConfiguredAsymmetricTolerances()
    {
        var vm = new ChangeDistributionViewModel(
            new[] { ElectronicBsS },
            totalChangeBsS: 500m,
            totalChangeUsd: 10m,
            exchangeRate: 50m,
            paymentsAreBsSOnly: true,
            changeShortfallToleranceBsS: 0.00m,
            changeOverpaymentToleranceBsS: 0.50m);

        vm.SelectedMethod = ElectronicBsS;
        vm.AmountText = "499.99";
        Assert.True(vm.CanAddLeg);
        vm.AddLegCommand.Execute(null);
        Assert.False(vm.CanConfirm);
        Assert.True(vm.IsToleranceNoticeError);

        var overOk = new ChangeDistributionViewModel(
            new[] { ElectronicBsS },
            totalChangeBsS: 500m,
            totalChangeUsd: 10m,
            exchangeRate: 50m,
            paymentsAreBsSOnly: true,
            changeShortfallToleranceBsS: 0.00m,
            changeOverpaymentToleranceBsS: 0.50m);
        overOk.SelectedMethod = ElectronicBsS;
        overOk.AmountText = "500.50";
        Assert.True(overOk.CanAddLeg);
        overOk.AddLegCommand.Execute(null);
        Assert.True(overOk.CanConfirm);
        Assert.False(overOk.IsToleranceNoticeError);
        Assert.Contains("Sobre-vuelto dentro de tolerancia", overOk.ToleranceNoticeText);
    }

    [Fact]
    public void ChangeDistribution_PhysicalBsSCash_AllowsAtMostOneBsSRoundingShortfall()
    {
        var vm = new ChangeDistributionViewModel(
            new[] { PhysicalBsSCash },
            totalChangeBsS: 512.34m,
            totalChangeUsd: 14.04m,
            exchangeRate: 36.50m,
            paymentsAreBsSOnly: true);

        vm.SelectedMethod = PhysicalBsSCash;
        vm.AmountText = "511.34";
        vm.AddLegCommand.Execute(null);
        Assert.True(vm.CanConfirm);

        var beyond = new ChangeDistributionViewModel(
            new[] { PhysicalBsSCash },
            totalChangeBsS: 512.34m,
            totalChangeUsd: 14.04m,
            exchangeRate: 36.50m,
            paymentsAreBsSOnly: true);
        beyond.SelectedMethod = PhysicalBsSCash;
        beyond.AmountText = "511.33";
        beyond.AddLegCommand.Execute(null);
        Assert.False(beyond.CanConfirm);
    }
}
