using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Residual 8.187-8.188: el cierre diario WPF acepta un conteo USD opcional y muestra el arqueo
/// USD (esperado/diferencia) solo cuando el rol supervisor y el modo no ciego lo permiten.
/// </summary>
[Xunit.Collection(CommandCenter.Tests.CurrencyDisplayStateCollection.Name)]
public class DailyClosureUsdCountViewModelTests
{
    private readonly Mock<IDailyClosureClientService> _closureService = new();
    private readonly Mock<IDialogService> _dialogService = new();
    private readonly Mock<IFilePickerDialog> _filePicker = new();

    private DailyClosureViewModel CreateViewModel(UserRole? role = null, bool canCloseDailySales = true)
    {
        var session = new UserSession();
        if (role.HasValue)
        {
            // Model A (S3): Manager/Cashier actors carry the per-user daily-close grant by
            // default so these USD-count tests exercise their original intent; pass false to
            // assert the blocked path explicitly.
            session.CurrentUser = new UserDto
            {
                Id = 1,
                Name = "Usuario",
                Role = role.Value,
                CanCloseDailySales = canCloseDailySales
            };
        }

        _closureService
            .Setup(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()))
            .ReturnsAsync(new List<ExpectedTotalDto>
            {
                new() { PaymentMethodId = 1, PaymentMethodName = "Efectivo USD", ExpectedAmountBsS = 500m, PaymentMethodCurrency = "USD" }
            });
        _dialogService
            .Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(true);

        return new DailyClosureViewModel(
            _closureService.Object,
            _dialogService.Object,
            session,
            _filePicker.Object);
    }

    private static DailyClosureDto CreateUsdResult() => new()
    {
        Id = 5,
        TotalExpectedBsS = 500m,
        TotalActualBsS = 500m,
        ExpectedClosingBalanceUsd = 12.5m,
        ActualClosingBalanceUsd = 13.25m,
        DifferenceUsd = 0.75m
    };

    [Fact]
    public async Task ConfirmClosure_WithUsdCount_SendsOptionalFieldAndCapturesReconciliation()
    {
        _closureService
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(CreateUsdResult());

        var vm = CreateViewModel(UserRole.Admin);
        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = 500m;
        vm.ActualClosingBalanceUsdText = "13,25";

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        _closureService.Verify(s => s.CreateClosureAsync(It.Is<CreateClosureRequest>(request =>
            request.ActualClosingBalanceUsd == 13.25m), It.IsAny<string?>()), Times.Once);
        Assert.Equal(13.25m, vm.LastCreatedClosure?.ActualClosingBalanceUsd);
        Assert.Equal(12.5m, vm.LastCreatedClosure?.ExpectedClosingBalanceUsd);
        Assert.Equal(0.75m, vm.LastCreatedClosure?.DifferenceUsd);
    }

    [Fact]
    public async Task ConfirmClosure_WithUsdActivityAndNoUsdCount_IsBlockedAsMandatory()
    {
        var vm = CreateViewModel(UserRole.Admin);
        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = 500m;

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        _dialogService.Verify(d => d.ShowWarning("Advertencia", It.Is<string>(m => m.Contains("conteo"))), Times.Once);
        _closureService.Verify(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()), Times.Never);
        Assert.True(vm.HasUsdActivity);
        Assert.True(vm.ShowUsdCount);
    }

    [Fact]
    public async Task ConfirmClosure_WithoutUsdActivity_SendsNullAndKeepsLegacyBehavior()
    {
        _closureService
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(new DailyClosureDto { Id = 6 });

        var vm = CreateViewModel(UserRole.Admin);
        _closureService
            .Setup(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()))
            .ReturnsAsync(new List<ExpectedTotalDto>
            {
                new() { PaymentMethodId = 2, PaymentMethodName = "Pago Móvil", ExpectedAmountBsS = 500m, PaymentMethodCurrency = "VES" }
            });

        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = 500m;

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        _closureService.Verify(s => s.CreateClosureAsync(It.Is<CreateClosureRequest>(request =>
            request.ActualClosingBalanceUsd == null), It.IsAny<string?>()), Times.Once);
        Assert.False(vm.HasUsdActivity);
        Assert.False(vm.ShowUsdCount);
    }

    [Fact]
    public async Task ConfirmClosure_WithInvalidUsdCount_ShowsWarningAndDoesNotSubmit()
    {
        var vm = CreateViewModel(UserRole.Admin);
        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = 500m;
        vm.ActualClosingBalanceUsdText = "abc";

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        _dialogService.Verify(d => d.ShowWarning("Advertencia", It.Is<string>(m => m.Contains("USD"))), Times.Once);
        _closureService.Verify(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmClosure_WithNegativeUsdCount_ShowsWarningAndDoesNotSubmit()
    {
        var vm = CreateViewModel(UserRole.Admin);
        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = 500m;
        vm.ActualClosingBalanceUsdText = "-5";

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        _dialogService.Verify(d => d.ShowWarning("Advertencia", It.Is<string>(m => m.Contains("negativo"))), Times.Once);
        _closureService.Verify(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()), Times.Never);
    }

    [Theory]
    [InlineData("1.500", 1.5)]
    [InlineData("1,5", 1.5)]
    [InlineData("13,25", 13.25)]
    [InlineData("1.500,00", 1500)]
    public void TryGetActualClosingBalanceUsd_TreatsSingleSeparatorAsDecimal(string text, double expected)
    {
        var vm = CreateViewModel(UserRole.Admin);
        vm.ActualClosingBalanceUsdText = text;

        Assert.True(vm.TryGetActualClosingBalanceUsd(out var amount, out var error));
        Assert.Null(error);
        Assert.Equal((decimal)expected, amount);
    }

    [Fact]
    public async Task UsdReconciliation_Admin_ShowsExpectedAndDifference()
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            CurrencyDisplay.Current = MoneyDisplayFormat.Venezuelan;
            // Defaults preserve the legacy Dual USD/$ + VES/Bs.S profile.
            CurrencyDisplay.SetMonetaryProfile(null);

            _closureService
                .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
                .ReturnsAsync(CreateUsdResult());

            var vm = CreateViewModel(UserRole.Admin);
            await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
            vm.DetailRows[0].ActualAmountBsS = 500m;
            vm.ActualClosingBalanceUsdText = "13.25";

            await vm.ConfirmClosureCommand.ExecuteAsync(null);

            Assert.True(vm.CanViewUsdExpected);
            Assert.True(vm.ShowUsdReconciliation);
            Assert.Equal("$ 12,50", vm.ExpectedClosingBalanceUsdDisplay);
            Assert.Equal("+$ 0,75", vm.DifferenceUsdDisplay);
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }

    [Fact]
    public async Task UsdReconciliation_Manager_ShowsExpectedAndDifference()
    {
        _closureService
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(CreateUsdResult());

        var vm = CreateViewModel(UserRole.Manager);
        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = 500m;
        vm.ActualClosingBalanceUsdText = "13.25";

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.True(vm.CanViewUsdExpected);
        Assert.True(vm.ShowUsdReconciliation);
    }

    [Fact]
    public async Task UsdReconciliation_Cashier_StaysBlindEvenIfServerReturnsValues()
    {
        _closureService
            .Setup(s => s.GetCurrentShiftPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ShiftPaymentMethodClientDto>
            {
                new()
                {
                    Id = 1,
                    Name = "Efectivo USD",
                    Currency = "USD",
                    IsCash = true,
                    HasActivity = true,
                    ExchangeRate = 50m
                }
            });
        _closureService
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(CreateUsdResult());

        var vm = CreateViewModel(UserRole.Cashier);
        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = 13.25m;

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.True(vm.IsBlindClosing);
        Assert.True(vm.IsCashierBlindClosure);
        Assert.False(vm.ShowUsdCount);
        Assert.False(vm.CanViewUsdExpected);
        Assert.False(vm.ShowUsdReconciliation);
        Assert.Equal("—", vm.ExpectedClosingBalanceUsdDisplay);
        Assert.Equal("—", vm.DifferenceUsdDisplay);
        _closureService.Verify(s => s.CreateClosureAsync(
            It.Is<CreateClosureRequest>(request => request.ActualClosingBalanceUsd == 13.25m),
            It.IsAny<string?>()), Times.Once);
        _closureService.Verify(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()), Times.Never);
        _closureService.Verify(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmClosure_ManagerWithoutDailyGrant_IsBlockedWithPermissionMessage()
    {
        // Model A (S3): a Manager without the per-user grant cannot register the daily closure.
        var vm = CreateViewModel(UserRole.Manager, canCloseDailySales: false);
        vm.ActualClosingBalanceUsdText = "13.25";

        Assert.False(vm.CanConfirmClosure);
        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        _dialogService.Verify(d => d.ShowWarning("Advertencia", It.Is<string>(m => m.Contains("permiso"))), Times.Once);
        _closureService.Verify(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task UsdReconciliation_AdminCanHideItWithBlindToggle()
    {
        _closureService
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(CreateUsdResult());

        var vm = CreateViewModel(UserRole.Admin);
        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = 500m;
        vm.ActualClosingBalanceUsdText = "13.25";

        await vm.ConfirmClosureCommand.ExecuteAsync(null);
        vm.IsBlindClosing = true;

        Assert.False(vm.CanViewUsdExpected);
        Assert.False(vm.ShowUsdReconciliation);
        Assert.Equal("—", vm.ExpectedClosingBalanceUsdDisplay);
    }
}
