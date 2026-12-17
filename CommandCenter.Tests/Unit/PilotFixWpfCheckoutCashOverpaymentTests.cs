using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using ISalesService = Desktop.Client.Services.ISalesService;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S3 (1.7): WPF checkout accepts physical-cash overpayment (IsCash == true) to compute change
/// and trigger ChangeDistribution, while non-cash/electronic methods keep the Monto Excedido gate.
/// </summary>
public class PilotFixWpfCheckoutCashOverpaymentTests
{
    private const decimal Rate = 50m;
    private const decimal SaleTotalUsd = 1m;
    private const decimal SaleTotalBsS = 50m;

    private static readonly PaymentMethodDto UsdCashMethod = new()
    {
        Id = 1,
        Name = "Efectivo USD",
        Currency = "USD",
        IsCash = true,
        RequiresReference = false,
        IsActive = true
    };

    private static readonly PaymentMethodDto UsdElectronicMethod = new()
    {
        Id = 2,
        Name = "Transferencia USD",
        Currency = "USD",
        IsCash = false,
        RequiresReference = false,
        IsActive = true
    };

    private static readonly PaymentMethodDto BsSCashMethod = new()
    {
        Id = 3,
        Name = "Efectivo Bs.S",
        Currency = "VES",
        IsCash = true,
        RequiresReference = false,
        IsActive = true
    };

    private static readonly PaymentMethodDto BsSElectronicMethod = new()
    {
        Id = 4,
        Name = "Pago Móvil",
        Currency = "VES",
        IsCash = false,
        RequiresReference = false,
        IsActive = true
    };

    private static CheckoutPreviewClientDto BuildPreview(IEnumerable<SalePaymentDto> payments, decimal paidUsdOverride = -1m, decimal paidBsSOverride = -1m)
    {
        var list = payments.ToList();
        decimal paidUsd = 0m;
        decimal paidBsS = 0m;
        foreach (var payment in list)
        {
            decimal legUsd = payment.Amount;
            decimal legBsS = payment.AmountBsS;
            if (legUsd <= 0m && legBsS > 0m)
            {
                legUsd = PricingCalculator.ToUSD(legBsS, Rate);
            }
            else if (legBsS <= 0m && legUsd > 0m)
            {
                legBsS = PricingCalculator.ToBsS(legUsd, Rate);
            }

            paidUsd += legUsd;
            paidBsS += legBsS;
        }

        if (paidUsdOverride >= 0m) paidUsd = paidUsdOverride;
        if (paidBsSOverride >= 0m) paidBsS = paidBsSOverride;

        decimal excessBsS = Math.Max(0m, paidBsS - SaleTotalBsS);
        decimal excessUsd = Math.Max(0m, paidUsd - SaleTotalUsd);
        bool fullyPaid = paidUsd >= SaleTotalUsd - 0.05m && paidBsS >= SaleTotalBsS - 0.05m * Rate;

        return new CheckoutPreviewClientDto
        {
            TotalUSD = SaleTotalUsd,
            TotalBsS = SaleTotalBsS,
            TotalPaidUSD = paidUsd,
            TotalPaidBsS = paidBsS,
            RemainingBalanceUSD = Math.Max(0m, SaleTotalUsd - paidUsd),
            RemainingBalanceBsS = Math.Max(0m, SaleTotalBsS - paidBsS),
            // S1: rounding adjustment is only the rounding residual, never the change due.
            RoundingAdjustment = 0m,
            ChangeDueUSD = excessUsd,
            ChangeDueBsS = excessBsS,
            IsFullyPaid = fullyPaid,
            AutoBsSChangeEnabled = true
        };
    }

    private static Mock<ISalesService> CreateSalesService()
    {
        var salesService = new Mock<ISalesService>();
        salesService
            .Setup(s => s.GetCheckoutPreviewAsync(It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync((int _, decimal _, IEnumerable<SalePaymentDto> payments) => BuildPreview(payments));
        return salesService;
    }

    private static CheckoutViewModel CreateViewModel(Mock<ISalesService> salesService, Mock<IDialogService>? dialog = null)
    {
        var sale = new SaleDto
        {
            Id = 1,
            Status = "Draft",
            TotalUSD = SaleTotalUsd,
            TotalBsS = SaleTotalBsS,
            AppliedRate = Rate,
            CustomerId = 1,
            CustomerName = "Cliente Prueba"
        };

        var vm = new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto>
            {
                UsdCashMethod,
                UsdElectronicMethod,
                BsSCashMethod,
                BsSElectronicMethod
            },
            salesService.Object,
            Rate,
            new UserSession(),
            overrideSale: null,
            dialogService: dialog?.Object);

        WeakReferenceMessenger.Default.UnregisterAll(vm);
        return vm;
    }

    private static async Task AwaitPreviewAsync(CheckoutViewModel vm)
    {
        var pending = vm.PendingPreview;
        if (pending != null)
        {
            await pending;
        }
    }

    [Fact]
    public async Task AddPayment_UsdPhysicalCashOverpayment_AllowsOverpayAndComputesChangeDue()
    {
        var salesService = CreateSalesService();
        var dialog = new Mock<IDialogService>();
        using var vm = CreateViewModel(salesService, dialog);
        await AwaitPreviewAsync(vm);

        vm.SelectedMethod = UsdCashMethod;
        vm.AmountBsSText = "10";
        vm.AddPaymentCommand.Execute(null);
        await AwaitPreviewAsync(vm);

        dialog.Verify(d => d.ShowWarning("Monto Excedido", It.IsAny<string>()), Times.Never);
        var payment = Assert.Single(vm.Payments);
        Assert.Equal(10m, payment.Dto.Amount);
        Assert.Equal(0m, payment.Dto.AmountBsS);
        Assert.Equal(10m, payment.AmountUsd);

        Assert.True(vm.HasChange);
        Assert.Equal(450m, vm.ChangeDueLocal);
        Assert.Equal(9m, vm.ChangeDueUsd);
        Assert.Equal(0m, vm.RoundingAdjustment);
        Assert.True(vm.CanFinalize);
    }

    [Fact]
    public async Task AddPayment_BsSPhysicalCashOverpayment_AllowsOverpayAndComputesChangeDue()
    {
        var salesService = CreateSalesService();
        var dialog = new Mock<IDialogService>();
        using var vm = CreateViewModel(salesService, dialog);
        await AwaitPreviewAsync(vm);

        vm.SelectedMethod = BsSCashMethod;
        vm.AmountBsSText = "100";
        vm.AddPaymentCommand.Execute(null);
        await AwaitPreviewAsync(vm);

        dialog.Verify(d => d.ShowWarning("Monto Excedido", It.IsAny<string>()), Times.Never);
        var payment = Assert.Single(vm.Payments);
        Assert.Equal(100m, payment.Dto.AmountBsS);
        Assert.Equal(0m, payment.Dto.Amount);

        Assert.True(vm.HasChange);
        Assert.Equal(50m, vm.ChangeDueLocal);
        Assert.Equal(1m, vm.ChangeDueUsd);
        Assert.True(vm.CanFinalize);
    }

    [Fact]
    public async Task AddPayment_UsdNonCashOverpayment_KeepsMontoExcedidoGate()
    {
        var salesService = CreateSalesService();
        var dialog = new Mock<IDialogService>();
        using var vm = CreateViewModel(salesService, dialog);
        await AwaitPreviewAsync(vm);

        vm.SelectedMethod = UsdElectronicMethod;
        vm.AmountBsSText = "10";
        vm.AddPaymentCommand.Execute(null);
        await AwaitPreviewAsync(vm);

        Assert.Empty(vm.Payments);
        dialog.Verify(d => d.ShowWarning("Monto Excedido", It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task AddPayment_BsSNonCashOverpayment_KeepsMontoExcedidoGate()
    {
        var salesService = CreateSalesService();
        var dialog = new Mock<IDialogService>();
        using var vm = CreateViewModel(salesService, dialog);
        await AwaitPreviewAsync(vm);

        vm.SelectedMethod = BsSElectronicMethod;
        vm.AmountBsSText = "100";
        vm.AddPaymentCommand.Execute(null);
        await AwaitPreviewAsync(vm);

        Assert.Empty(vm.Payments);
        dialog.Verify(d => d.ShowWarning("Monto Excedido", It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task FinalizeSale_UsdCashOverpayment_OpensChangeDistributionAndSendsPreviewRoundingAdjustment()
    {
        var salesService = CreateSalesService();
        var dialog = new Mock<IDialogService>();
        var expectedLegs = new List<ChangeLegRequestDto>
        {
            new() { PaymentMethodId = BsSCashMethod.Id, Amount = 450m, ReferenceNumber = null }
        };
        dialog
            .Setup(d => d.ShowChangeDistributionDialogAsync(It.IsAny<ChangeDistributionViewModel>()))
            .Returns(() => Task.FromResult<IReadOnlyList<ChangeLegRequestDto>?>(expectedLegs));

        decimal? capturedRounding = null;
        IReadOnlyList<ChangeLegRequestDto>? capturedLegs = null;
        salesService
            .Setup(s => s.CompleteSaleAsync(
                It.IsAny<int>(),
                It.IsAny<decimal>(),
                It.IsAny<IEnumerable<SalePaymentDto>>(),
                It.IsAny<decimal>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
            .Callback<int, decimal, IEnumerable<SalePaymentDto>, decimal, int?, bool, string?, CancellationToken, IReadOnlyList<ChangeLegRequestDto>?>(
                (_, _, _, rounding, _, _, _, _, legs) =>
                {
                    capturedRounding = rounding;
                    capturedLegs = legs;
                })
            .ReturnsAsync(501);

        using var vm = CreateViewModel(salesService, dialog);
        await AwaitPreviewAsync(vm);

        vm.SelectedMethod = UsdCashMethod;
        vm.AmountBsSText = "10";
        vm.AddPaymentCommand.Execute(null);
        await AwaitPreviewAsync(vm);

        Assert.True(vm.CanFinalize);
        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        dialog.Verify(d => d.ShowChangeDistributionDialogAsync(It.Is<ChangeDistributionViewModel>(modal =>
            modal.TotalChangeBsS == 450m && modal.TotalChangeUsd == 9m)), Times.Once);
        salesService.Verify(s => s.CompleteSaleAsync(
            It.IsAny<int>(),
            It.IsAny<decimal>(),
            It.IsAny<IEnumerable<SalePaymentDto>>(),
            It.IsAny<decimal>(),
            It.IsAny<int?>(),
            It.IsAny<bool>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()), Times.Once);
        Assert.Equal(0m, capturedRounding);
        Assert.Same(expectedLegs, capturedLegs);
        dialog.Verify(d => d.CloseCurrentModal(501), Times.Once);
    }
}
