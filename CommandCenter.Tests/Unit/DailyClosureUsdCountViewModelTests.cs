using System;
using System.Collections.Generic;
using System.Linq;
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
/// S3: WPF Daily Closure has no standalone editable USD input for any role. The physical USD
/// count sent on close is derived from the physical USD payment method rows (IsCash && USD),
/// matching the unified Web behavior.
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
                new()
                {
                    PaymentMethodId = 1,
                    PaymentMethodName = "Divisas (USD)",
                    ExpectedAmountBsS = 500m,
                    ExpectedAmountUsd = 10m,
                    PaymentMethodCurrency = "USD",
                    IsCash = true
                }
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

    private static DailyClosurePreviewClientDto CreatePreview(
        decimal exchangeRate,
        params ExpectedTotalDto[] totals) => new()
    {
        DateUtc = DateTime.UtcNow,
        ExchangeRate = exchangeRate,
        ExpectedTotals = new List<ExpectedTotalDto>(totals)
    };

    private static ExpectedTotalDto UsdTotal(
        int id = 1,
        string name = "Divisas (USD)",
        decimal expectedBsS = 150m,
        decimal? expectedUsd = 3m,
        bool isCash = true) => new()
    {
        PaymentMethodId = id,
        PaymentMethodName = name,
        ExpectedAmountBsS = expectedBsS,
        ExpectedAmountUsd = expectedUsd,
        PaymentMethodCurrency = "USD",
        IsCash = isCash
    };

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
    public async Task ConfirmClosure_AdminWithPhysicalUsdRow_SendsDerivedCountAndCapturesReconciliation()
    {
        _closureService
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(CreateUsdResult());

        var vm = CreateViewModel(UserRole.Admin);
        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = 13.25m;

        Assert.False(vm.ShowUsdCount);
        Assert.True(vm.HasPhysicalUsdRow);
        Assert.Equal(13.25m, vm.DerivedPhysicalUsdTotal);

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        _closureService.Verify(s => s.CreateClosureAsync(It.Is<CreateClosureRequest>(request =>
            request.ActualClosingBalanceUsd == 13.25m), It.IsAny<string?>()), Times.Once);
        Assert.Equal(13.25m, vm.LastCreatedClosure?.ActualClosingBalanceUsd);
        Assert.Equal(12.5m, vm.LastCreatedClosure?.ExpectedClosingBalanceUsd);
        Assert.Equal(0.75m, vm.LastCreatedClosure?.DifferenceUsd);
    }

    [Fact]
    public async Task ConfirmClosure_AdminWithUsdActivityAndNoDeclaredUsd_SendsDerivedZeroWithoutBlocking()
    {
        _closureService
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(new DailyClosureDto { Id = 5 });

        var vm = CreateViewModel(UserRole.Admin);
        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.True(vm.HasUsdActivity);
        Assert.False(vm.ShowUsdCount);
        Assert.Equal(0m, vm.DerivedPhysicalUsdTotal);
        _dialogService.Verify(d => d.ShowWarning(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _closureService.Verify(s => s.CreateClosureAsync(It.Is<CreateClosureRequest>(request =>
            request.ActualClosingBalanceUsd == 0m), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task ConfirmClosure_WithoutPhysicalUsdActivity_SendsNullAndKeepsLegacyBehavior()
    {
        _closureService
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(new DailyClosureDto { Id = 6 });

        var vm = CreateViewModel(UserRole.Admin);
        _closureService
            .Setup(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()))
            .ReturnsAsync(new List<ExpectedTotalDto>
            {
                new() { PaymentMethodId = 2, PaymentMethodName = "Pago Móvil", ExpectedAmountBsS = 500m, PaymentMethodCurrency = "VES", IsCash = false }
            });

        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = 500m;

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        _closureService.Verify(s => s.CreateClosureAsync(It.Is<CreateClosureRequest>(request =>
            request.ActualClosingBalanceUsd == null), It.IsAny<string?>()), Times.Once);
        Assert.False(vm.HasUsdActivity);
        Assert.False(vm.ShowUsdCount);
        Assert.False(vm.HasPhysicalUsdRow);
    }

    [Fact]
    public async Task ConfirmClosure_PhysicalUsdRowNegativeDeclaration_ClampsToZeroAndSubmitsWithoutWarning()
    {
        _closureService
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(new DailyClosureDto { Id = 7 });

        var vm = CreateViewModel(UserRole.Admin);
        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = -5m;

        Assert.Equal(0m, vm.DetailRows[0].ActualAmountBsS);
        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        _dialogService.Verify(d => d.ShowWarning(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _closureService.Verify(s => s.CreateClosureAsync(It.Is<CreateClosureRequest>(request =>
            request.ActualClosingBalanceUsd == 0m), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task DerivedPhysicalUsdTotal_SumsOnlyPhysicalUsdRows_NativeAmounts()
    {
        _closureService
            .Setup(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreatePreview(
                50m,
                UsdTotal(1, "Divisas (USD)", 150m, 3m),
                UsdTotal(2, "Efectivo USD Caja 2", 100m, 2m),
                UsdTotal(3, "Zelle USD", 1000m, 20m, isCash: false),
                new ExpectedTotalDto
                {
                    PaymentMethodId = 4,
                    PaymentMethodName = "Pago Móvil",
                    ExpectedAmountBsS = 50m,
                    PaymentMethodCurrency = "VES",
                    IsCash = false
                }));
        CreateClosureRequest? captured = null;
        _closureService
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .Callback<CreateClosureRequest, string?>((request, _) => captured = request)
            .ReturnsAsync(new DailyClosureDto { Id = 8, ExchangeRate = 50m });

        var vm = CreateViewModel(UserRole.Admin);
        await vm.LoadExpectedTotalsAsync();
        var physicalUsdRows = vm.DetailRows.Where(row => row.IsPhysicalCash && row.IsUsd).ToList();
        Assert.Equal(2, physicalUsdRows.Count);
        physicalUsdRows[0].ActualAmountBsS = 3m;
        physicalUsdRows[1].ActualAmountBsS = 2m;
        vm.DetailRows.Single(row => row.PaymentMethodId == 3).ActualAmountBsS = 20m;

        Assert.Equal(5m, vm.DerivedPhysicalUsdTotal);
        Assert.True(vm.ShowDerivedPhysicalUsdTotal);
        Assert.False(vm.ShowUsdCount);

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(5m, captured!.ActualClosingBalanceUsd);
    }

    [Fact]
    public async Task Admin_SinglePhysicalUsdRow_HidesRedundantRow_AndEqualizeAllReconcilesDerivedUsd()
    {
        _closureService
            .Setup(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreatePreview(50m, UsdTotal()));
        CreateClosureRequest? captured = null;
        _closureService
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .Callback<CreateClosureRequest, string?>((request, _) => captured = request)
            .ReturnsAsync(new DailyClosureDto { Id = 9, ExchangeRate = 50m });

        var vm = CreateViewModel(UserRole.Admin);
        await vm.LoadExpectedTotalsAsync();

        Assert.True(vm.HasPhysicalUsdRow);
        Assert.False(vm.ShowDerivedPhysicalUsdTotal);
        Assert.False(vm.ShowUsdCount);
        Assert.Equal(0m, vm.DerivedPhysicalUsdTotal);

        vm.EqualizeAllCommand.Execute(null);

        Assert.Equal(3m, vm.DetailRows.Single().ActualAmountBsS);
        Assert.Equal(3m, vm.DerivedPhysicalUsdTotal);
        Assert.Equal(150m, vm.TotalExpectedBsS);
        Assert.Equal(150m, vm.TotalActualBsS);
        Assert.Equal(0m, vm.TotalDifferenceBsS);

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(3m, captured!.ActualClosingBalanceUsd);
    }

    [Fact]
    public async Task Admin_PerRowEqualize_UsdRowReconcilesDerivedPhysicalUsdCount()
    {
        _closureService
            .Setup(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreatePreview(50m, UsdTotal()));

        var vm = CreateViewModel(UserRole.Admin);
        await vm.LoadExpectedTotalsAsync();
        var usdRow = vm.DetailRows.Single(row => row.IsUsd);

        vm.EqualizeRowCommand.Execute(usdRow);

        Assert.Equal(3m, usdRow.ActualAmountBsS);
        Assert.Equal(3m, vm.DerivedPhysicalUsdTotal);
        Assert.Equal("$ 3,00", vm.DerivedPhysicalUsdTotalDisplay);
        Assert.Equal(0m, vm.TotalDifferenceBsS);
    }

    [Fact]
    public async Task Admin_TypingUsdRow_UpdatesDerivedTotalAndVariance_AndEnablesConfirm()
    {
        _closureService
            .Setup(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreatePreview(50m, UsdTotal(expectedUsd: 5m, expectedBsS: 250m)));

        var vm = CreateViewModel(UserRole.Admin);
        await vm.LoadExpectedTotalsAsync();
        var usdRow = vm.DetailRows.Single(row => row.IsUsd);

        usdRow.ActualAmountBsS = 3m;

        Assert.Equal(3m, vm.DerivedPhysicalUsdTotal);
        Assert.Equal(150m, vm.TotalActualBsS);
        Assert.Equal(-100m, vm.TotalDifferenceBsS);
        Assert.True(vm.ConfirmClosureCommand.CanExecute(null));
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
            vm.DetailRows[0].ActualAmountBsS = 13.25m;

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
        vm.DetailRows[0].ActualAmountBsS = 13.25m;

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
                    Name = "Divisas (USD)",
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

        Assert.True(vm.HasPhysicalUsdRow);
        Assert.Equal(13.25m, vm.DerivedPhysicalUsdTotal);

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
        vm.DetailRows[0].ActualAmountBsS = 13.25m;

        await vm.ConfirmClosureCommand.ExecuteAsync(null);
        vm.IsBlindClosing = true;

        Assert.False(vm.CanViewUsdExpected);
        Assert.False(vm.ShowUsdReconciliation);
        Assert.Equal("—", vm.ExpectedClosingBalanceUsdDisplay);
    }
}
