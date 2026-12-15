using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class CashAdvanceUsdSummaryWpfTests
{
    private static PhysicalMethodBalanceClientDto UsdPhysicalMethod() => new()
    {
        PaymentMethodId = 10,
        Name = "Efectivo USD",
        CurrencyCode = "USD",
        CurrencySymbol = "$",
        CurrentBalance = 500m,
        IsActive = true,
        CanDispense = true
    };

    private static PhysicalMethodBalanceClientDto LocalPhysicalMethod() => new()
    {
        PaymentMethodId = 1,
        Name = "Efectivo Bs.S",
        CurrencyCode = "VES",
        CurrencySymbol = "Bs.S",
        CurrentBalance = 20000m,
        IsActive = true,
        CanDispense = true
    };

    private static PaymentMethodDto LocalReceiverMethod() => new()
    {
        Id = 4,
        Name = "Pago Móvil",
        Currency = "VES",
        IsCash = false,
        IsActive = true,
        DisplayOrder = 1
    };

    private static PaymentMethodDto UsdReceiverMethod() => new()
    {
        Id = 8,
        Name = "Zelle",
        Currency = "USD",
        IsCash = false,
        IsActive = true,
        DisplayOrder = 2
    };

    [Fact]
    public async Task CashAdvanceRegister_UsdDispensedWithLocalReceiver_ComputesUsdCommissionAndConvertsTotalToLocal()
    {
        var cashDrawer = new Mock<ICashDrawerService>();
        cashDrawer
            .Setup(s => s.GetAdvanceCommissionAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(5m);

        var vm = new CashAdvanceRegisterViewModel(
            new List<PaymentMethodDto> { LocalReceiverMethod() },
            availableCashLocal: 20000m,
            exchangeRate: 40m,
            cashDrawer: cashDrawer.Object,
            physicalCashMethods: new[] { LocalPhysicalMethod(), UsdPhysicalMethod() });

        vm.SelectedDispensedCashMethod = vm.PhysicalCashMethods[1]; // Efectivo USD
        await vm.RefreshCommissionAsync();
        vm.RequestedAmountBsS = 100m;

        Assert.Equal("USD", vm.DispensedCurrencyCode);
        Assert.Equal(5.00m, vm.CommissionAmountDispensed);
        Assert.Equal(105.00m, vm.TotalToChargeDispensed);
        Assert.Equal(200.00m, vm.CommissionAmountBsS);
        Assert.Equal(4200.00m, vm.TotalToChargeBsS);
        Assert.Equal(4200.00m, vm.TotalToChargeReceiver);
        Assert.Equal(105.00m, vm.TotalToChargeUSD);
        Assert.Equal($"+ {CurrencyDisplay.FormatPrimary(5.00m)}", vm.CommissionAmountDisplay);
        Assert.Equal(CurrencyDisplay.FormatSecondary(4200.00m), vm.TotalToChargeLocalDisplay);
        Assert.DoesNotContain("Bs.S", vm.CommissionAmountDisplay);
        Assert.True(vm.CanConfirm);
    }

    [Fact]
    public async Task CashAdvanceRegister_UsdDispensedWithUsdReceiver_KeepsCollectionTotalInUsd()
    {
        var cashDrawer = new Mock<ICashDrawerService>();
        cashDrawer
            .Setup(s => s.GetAdvanceCommissionAsync(false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(5m);

        var vm = new CashAdvanceRegisterViewModel(
            new List<PaymentMethodDto> { UsdReceiverMethod() },
            availableCashLocal: 20000m,
            exchangeRate: 40m,
            cashDrawer: cashDrawer.Object,
            physicalCashMethods: new[] { UsdPhysicalMethod() });

        vm.SelectedDispensedCashMethod = vm.PhysicalCashMethods[0];
        await vm.RefreshCommissionAsync();
        vm.RequestedAmountBsS = 100m;

        Assert.Equal("USD", vm.DispensedCurrencyCode);
        Assert.Equal("USD", vm.ReceiverCurrencyCode);
        Assert.Equal(5.00m, vm.CommissionAmountDispensed);
        Assert.Equal(105.00m, vm.TotalToChargeDispensed);
        Assert.Equal(105.00m, vm.TotalToChargeReceiver);
        Assert.Equal(105.00m, vm.TotalToChargeUSD);
        Assert.Equal($"+ {CurrencyDisplay.FormatPrimary(5.00m)}", vm.CommissionAmountDisplay);
        Assert.Equal(CurrencyDisplay.FormatPrimary(105.00m), vm.TotalToChargeLocalDisplay);
        Assert.DoesNotContain("Bs.S", vm.TotalToChargeLocalDisplay);
    }

    [Fact]
    public async Task CashAdvanceRegister_LocalDispensedWithLocalReceiver_ComputesCommissionAndTotalInLocalCurrency()
    {
        var cashDrawer = new Mock<ICashDrawerService>();
        cashDrawer
            .Setup(s => s.GetAdvanceCommissionAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(5m);

        var vm = new CashAdvanceRegisterViewModel(
            new List<PaymentMethodDto> { LocalReceiverMethod() },
            availableCashLocal: 20000m,
            exchangeRate: 40m,
            cashDrawer: cashDrawer.Object,
            physicalCashMethods: new[] { LocalPhysicalMethod() });

        vm.SelectedDispensedCashMethod = vm.PhysicalCashMethods[0];
        await vm.RefreshCommissionAsync();
        vm.RequestedAmountBsS = 100m;

        Assert.Equal(CurrencyDisplay.LocalCurrencyCode, vm.DispensedCurrencyCode);
        Assert.Equal(5.00m, vm.CommissionAmountDispensed);
        Assert.Equal(105.00m, vm.TotalToChargeDispensed);
        Assert.Equal(5.00m, vm.CommissionAmountBsS);
        Assert.Equal(105.00m, vm.TotalToChargeBsS);
        Assert.Equal(105.00m, vm.TotalToChargeReceiver);
        Assert.Equal(105.00m / 40m, vm.TotalToChargeUSD);
        Assert.Equal($"+ {CurrencyDisplay.FormatSecondary(5.00m)}", vm.CommissionAmountDisplay);
        Assert.Equal(CurrencyDisplay.FormatSecondary(105.00m), vm.TotalToChargeLocalDisplay);
        Assert.True(vm.CanConfirm);
    }

    [Fact]
    public async Task CashAdvanceRegister_LocalDispensedWithUsdReceiver_ConvertsCollectionTotalToUsd()
    {
        var cashDrawer = new Mock<ICashDrawerService>();
        cashDrawer
            .Setup(s => s.GetAdvanceCommissionAsync(false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(5m);

        var vm = new CashAdvanceRegisterViewModel(
            new List<PaymentMethodDto> { UsdReceiverMethod() },
            availableCashLocal: 20000m,
            exchangeRate: 40m,
            cashDrawer: cashDrawer.Object,
            physicalCashMethods: new[] { LocalPhysicalMethod() });

        vm.SelectedDispensedCashMethod = vm.PhysicalCashMethods[0];
        await vm.RefreshCommissionAsync();
        vm.RequestedAmountBsS = 4000m;

        Assert.Equal(200.00m, vm.CommissionAmountDispensed);
        Assert.Equal(4200.00m, vm.TotalToChargeDispensed);
        Assert.Equal(105.00m, vm.TotalToChargeReceiver);
        Assert.Equal(105.00m, vm.TotalToChargeUSD);
        Assert.Equal($"+ {CurrencyDisplay.FormatSecondary(200.00m)}", vm.CommissionAmountDisplay);
        Assert.Equal(CurrencyDisplay.FormatPrimary(105.00m), vm.TotalToChargeLocalDisplay);
    }

    [Fact]
    public async Task CashDrawer_ProcessCashAdvance_UsdDispensed_ShowsUsdCurrencyInSuccessMessage()
    {
        var session = new UserSession();
        var cashDrawer = new Mock<ICashDrawerService>();
        var exchangeRate = new Mock<IExchangeRateService>();
        var dialog = new Mock<IDialogService>();

        exchangeRate.SetupGet(e => e.CurrentRate).Returns(40m);
        cashDrawer.Setup(s => s.GetActiveSessionAsync()).ReturnsAsync(new CashDrawerSessionDto
        {
            Id = 1,
            PhysicalMethodBalances = new List<PhysicalMethodBalanceClientDto>
            {
                LocalPhysicalMethod(),
                UsdPhysicalMethod()
            }
        });
        cashDrawer.Setup(s => s.GetHistoryAsync(It.IsAny<int>())).ReturnsAsync(new List<CashTransactionDto>());
        cashDrawer.Setup(s => s.GetCurrentBalanceLocalAsync(1)).ReturnsAsync(20000m);

        dialog
            .Setup(d => d.ShowCashAdvanceRegisterDialogWithMethodsAsync(
                It.IsAny<List<PaymentMethodDto>>(),
                It.IsAny<decimal?>(),
                It.IsAny<IReadOnlyList<PhysicalMethodBalanceClientDto>>()))
            .ReturnsAsync(new CashAdvanceRegisterDialogResult(
                Success: true,
                RequestedAmount: 100m,
                CommissionAmount: 200m,
                PaymentMethodId: 4,
                PaymentMethodName: "Pago Móvil",
                IsTransfer: true,
                DispensedCashPaymentMethodId: 10,
                DispensedAmount: 100m,
                ReceivedPaymentMethodId: 4));

        string? successMessage = null;
        dialog
            .Setup(d => d.ShowSuccessDialog(It.IsAny<string>(), It.IsAny<string?>()))
            .Callback<string, string?>((msg, _) => successMessage = msg)
            .Returns(true);

        using var vm = new CashDrawerViewModel(
            cashDrawer.Object,
            exchangeRate.Object,
            dialog.Object,
            userSession: session);

        session.SetUser(new UserDto { Id = 1, Name = "Admin", Role = UserRole.Admin }, "token");
        await vm.LoadSessionAsync();

        await vm.ProcessCashAdvanceCommand.ExecuteAsync(null);

        Assert.Equal(
            $"Adelanto de {CurrencyDisplay.FormatPrimary(100m)} procesado con éxito. Registrado en el Historial de Ventas.",
            successMessage);
        Assert.DoesNotContain("Bs.S", successMessage);
    }

    [Fact]
    public async Task CashDrawer_ProcessCashAdvance_LocalDispensed_ShowsLocalCurrencyInSuccessMessage()
    {
        var session = new UserSession();
        var cashDrawer = new Mock<ICashDrawerService>();
        var exchangeRate = new Mock<IExchangeRateService>();
        var dialog = new Mock<IDialogService>();

        exchangeRate.SetupGet(e => e.CurrentRate).Returns(40m);
        cashDrawer.Setup(s => s.GetActiveSessionAsync()).ReturnsAsync(new CashDrawerSessionDto
        {
            Id = 1,
            PhysicalMethodBalances = new List<PhysicalMethodBalanceClientDto>
            {
                LocalPhysicalMethod(),
                UsdPhysicalMethod()
            }
        });
        cashDrawer.Setup(s => s.GetHistoryAsync(It.IsAny<int>())).ReturnsAsync(new List<CashTransactionDto>());
        cashDrawer.Setup(s => s.GetCurrentBalanceLocalAsync(1)).ReturnsAsync(20000m);

        dialog
            .Setup(d => d.ShowCashAdvanceRegisterDialogWithMethodsAsync(
                It.IsAny<List<PaymentMethodDto>>(),
                It.IsAny<decimal?>(),
                It.IsAny<IReadOnlyList<PhysicalMethodBalanceClientDto>>()))
            .ReturnsAsync(new CashAdvanceRegisterDialogResult(
                Success: true,
                RequestedAmount: 100m,
                CommissionAmount: 5m,
                PaymentMethodId: 4,
                PaymentMethodName: "Pago Móvil",
                IsTransfer: true,
                DispensedCashPaymentMethodId: 1,
                DispensedAmount: 100m,
                ReceivedPaymentMethodId: 4));

        string? successMessage = null;
        dialog
            .Setup(d => d.ShowSuccessDialog(It.IsAny<string>(), It.IsAny<string?>()))
            .Callback<string, string?>((msg, _) => successMessage = msg)
            .Returns(true);

        using var vm = new CashDrawerViewModel(
            cashDrawer.Object,
            exchangeRate.Object,
            dialog.Object,
            userSession: session);

        session.SetUser(new UserDto { Id = 1, Name = "Admin", Role = UserRole.Admin }, "token");
        await vm.LoadSessionAsync();

        await vm.ProcessCashAdvanceCommand.ExecuteAsync(null);

        Assert.Equal(
            $"Adelanto de {CurrencyDisplay.FormatSecondary(100m)} procesado con éxito. Registrado en el Historial de Ventas.",
            successMessage);
    }
}
