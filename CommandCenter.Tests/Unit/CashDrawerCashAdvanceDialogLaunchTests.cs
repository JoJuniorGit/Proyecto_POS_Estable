using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// WPF Caja de Tienda: "+ ADELANTO EFECTIVO" debe abrir estrictamente un diálogo modal.
/// Regresiones: el fallback legacy se disparaba al cancelar el diálogo method-aware y abría
/// una segunda ventana sin métodos físicos; además faltaba guarda de reentrada.
/// </summary>
[Collection(CurrencyDisplayStateCollection.Name)]
public class CashDrawerCashAdvanceDialogLaunchTests
{
    private const decimal LocalBalance = 51222m;

    private sealed class Harness : IDisposable
    {
        public Mock<ICashDrawerService> CashDrawer { get; } = new();
        public Mock<IExchangeRateService> Rate { get; } = new();
        public Mock<IDialogService> Dialog { get; } = new();
        public Mock<IPaymentService> Payments { get; } = new();
        public UserSession Session { get; } = new();
        public CashDrawerViewModel Vm { get; }

        public Harness()
        {
            CashDrawer
                .Setup(service => service.GetActiveSessionAsync())
                .ReturnsAsync(new CashDrawerSessionDto
                {
                    Id = 1,
                    Status = CashDrawerStatus.Open,
                    PhysicalMethodBalances = new List<PhysicalMethodBalanceClientDto>
                    {
                        new()
                        {
                            PaymentMethodId = 1,
                            Name = "Efectivo",
                            CurrencyCode = "VES",
                            CurrencySymbol = "Bs.S",
                            CurrentBalance = LocalBalance,
                            IsActive = true,
                            CanDispense = true
                        },
                        new()
                        {
                            PaymentMethodId = 2,
                            Name = "Efectivo USD",
                            CurrencyCode = "USD",
                            CurrencySymbol = "$",
                            CurrentBalance = 100m,
                            IsActive = true,
                            CanDispense = true
                        }
                    }
                });
            CashDrawer
                .Setup(service => service.GetHistoryAsync(It.IsAny<int>()))
                .ReturnsAsync(new List<CashTransactionDto>());
            CashDrawer
                .Setup(service => service.GetCurrentBalanceLocalAsync(1))
                .ReturnsAsync(LocalBalance);

            Rate.SetupGet(service => service.CurrentRate).Returns(50m);

            Payments
                .Setup(service => service.GetActiveMethodsAsync())
                .ReturnsAsync(new List<PaymentMethodDto>
                {
                    new()
                    {
                        Id = 4,
                        Name = "Pago Móvil",
                        Currency = "VES",
                        IsCash = false,
                        IsActive = true,
                        DisplayOrder = 1
                    }
                });

            Vm = new CashDrawerViewModel(
                CashDrawer.Object,
                Rate.Object,
                Dialog.Object,
                Payments.Object,
                Session);
            WeakReferenceMessenger.Default.UnregisterAll(Vm);
        }

        public async Task InitializeAsync(UserRole role = UserRole.Admin)
        {
            Session.SetUser(new UserDto { Id = 1, Name = "Admin", Cedula = "V-1", Role = role }, "token");
            await Vm.LoadSessionAsync();
        }

        public void Dispose() => Vm.Dispose();
    }

    private static void SetupMethodAware(Harness harness, Func<CashAdvanceRegisterDialogResult?> resultFactory)
    {
        harness.Dialog.SetupGet(dialog => dialog.SupportsMethodAwareCashAdvanceDialog).Returns(true);
        harness.Dialog
            .Setup(dialog => dialog.ShowCashAdvanceRegisterDialogWithMethodsAsync(
                It.IsAny<List<PaymentMethodDto>>(),
                It.IsAny<decimal?>(),
                It.IsAny<IReadOnlyList<PhysicalMethodBalanceClientDto>>()))
            .Returns(() => Task.FromResult(resultFactory()));
    }

    private static void SetupLegacySuccess(Harness harness)
    {
        harness.Dialog
            .Setup(dialog => dialog.ShowCashAdvanceRegisterDialogAsync(
                It.IsAny<List<PaymentMethodDto>>(),
                It.IsAny<decimal?>()))
            .ReturnsAsync(((bool success, decimal requestedAmount, decimal commissionAmount, int paymentMethodId, string paymentMethodName, bool isTransfer)?)
                (true, 100m, 5m, 4, "Pago Móvil", true));
    }

    private static void VerifyLegacyNeverOpened(Harness harness)
    {
        harness.Dialog.Verify(dialog => dialog.ShowCashAdvanceRegisterDialogAsync(
            It.IsAny<List<PaymentMethodDto>>(),
            It.IsAny<decimal?>()), Times.Never);
    }

    [Fact]
    public async Task ProcessCashAdvance_WhenMethodAwareDialogIsCancelled_DoesNotOpenLegacyDialog()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();
        SetupMethodAware(harness, () => null);
        SetupLegacySuccess(harness);

        await harness.Vm.ProcessCashAdvanceCommand.ExecuteAsync(null);

        harness.Dialog.Verify(dialog => dialog.ShowCashAdvanceRegisterDialogWithMethodsAsync(
            It.IsAny<List<PaymentMethodDto>>(),
            It.IsAny<decimal?>(),
            It.IsAny<IReadOnlyList<PhysicalMethodBalanceClientDto>>()), Times.Once);
        VerifyLegacyNeverOpened(harness);
    }

    [Fact]
    public async Task ProcessCashAdvance_RepeatedCallsWhileInFlight_OpenDialogOnce_AndGuardResetsAfterCompletion()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();

        var gate = new TaskCompletionSource<CashAdvanceRegisterDialogResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogCalls = 0;
        harness.Dialog.SetupGet(dialog => dialog.SupportsMethodAwareCashAdvanceDialog).Returns(true);
        harness.Dialog
            .Setup(dialog => dialog.ShowCashAdvanceRegisterDialogWithMethodsAsync(
                It.IsAny<List<PaymentMethodDto>>(),
                It.IsAny<decimal?>(),
                It.IsAny<IReadOnlyList<PhysicalMethodBalanceClientDto>>()))
            .Callback((List<PaymentMethodDto> methods, decimal? available, IReadOnlyList<PhysicalMethodBalanceClientDto> physical) => Interlocked.Increment(ref dialogCalls))
            .Returns(() => gate.Task);
        SetupLegacySuccess(harness);

        var first = harness.Vm.ProcessCashAdvanceCommand.ExecuteAsync(null);
        Assert.Equal(1, Volatile.Read(ref dialogCalls));

        // Re-entrant invocations while the dialog is loading/open must be ignored.
        await harness.Vm.ProcessCashAdvanceCommand.ExecuteAsync(null);
        await harness.Vm.ProcessCashAdvanceCommand.ExecuteAsync(null);
        Assert.Equal(1, Volatile.Read(ref dialogCalls));

        gate.SetResult(null); // operator cancels the single dialog
        await first;

        harness.Dialog.Verify(dialog => dialog.ShowCashAdvanceRegisterDialogWithMethodsAsync(
            It.IsAny<List<PaymentMethodDto>>(),
            It.IsAny<decimal?>(),
            It.IsAny<IReadOnlyList<PhysicalMethodBalanceClientDto>>()), Times.Once);
        VerifyLegacyNeverOpened(harness);

        // Guard releases in finally: a fresh click after closing opens exactly one new dialog.
        gate = new TaskCompletionSource<CashAdvanceRegisterDialogResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.SetResult(null);
        await harness.Vm.ProcessCashAdvanceCommand.ExecuteAsync(null);

        Assert.Equal(2, Volatile.Read(ref dialogCalls));
        VerifyLegacyNeverOpened(harness);
    }

    [Fact]
    public async Task ProcessCashAdvance_AcrossSessionResetCycles_OpensOneMethodAwareDialogPerCycle_NoLegacyFallback()
    {
        using var harness = new Harness();
        SetupMethodAware(harness, () => null);
        SetupLegacySuccess(harness);

        for (var cycle = 0; cycle < 2; cycle++)
        {
            await harness.InitializeAsync();
            await harness.Vm.ProcessCashAdvanceCommand.ExecuteAsync(null);
            harness.Vm.ResetForLogout();
        }

        harness.Dialog.Verify(dialog => dialog.ShowCashAdvanceRegisterDialogWithMethodsAsync(
            It.IsAny<List<PaymentMethodDto>>(),
            It.IsAny<decimal?>(),
            It.IsAny<IReadOnlyList<PhysicalMethodBalanceClientDto>>()), Times.Exactly(2));
        VerifyLegacyNeverOpened(harness);
    }

    [Fact]
    public async Task ProcessCashAdvance_SingleDialogReceivesInitializedPhysicalMethodsAndPreselectedLocalBalance()
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            CurrencyDisplay.Current = MoneyDisplayFormat.Venezuelan;
            CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
            {
                Mode = MonetaryMode.Dual,
                PrimaryCurrencyCode = "USD",
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = "VES",
                SecondaryCurrencySymbol = "Bs.S",
                IsConfigured = true
            });

            using var harness = new Harness();
            await harness.InitializeAsync();

            CashAdvanceRegisterViewModel? capturedVm = null;
            harness.Dialog.SetupGet(dialog => dialog.SupportsMethodAwareCashAdvanceDialog).Returns(true);
            harness.Dialog
                .Setup(dialog => dialog.ShowCashAdvanceRegisterDialogWithMethodsAsync(
                    It.IsAny<List<PaymentMethodDto>>(),
                    It.IsAny<decimal?>(),
                    It.IsAny<IReadOnlyList<PhysicalMethodBalanceClientDto>>()))
                .Returns((List<PaymentMethodDto> methods, decimal? availableCash, IReadOnlyList<PhysicalMethodBalanceClientDto> physicalMethods) =>
                {
                    capturedVm = new CashAdvanceRegisterViewModel(
                        methods,
                        availableCash,
                        exchangeRate: 50m,
                        cashDrawer: harness.CashDrawer.Object,
                        physicalCashMethods: physicalMethods);
                    return Task.FromResult<CashAdvanceRegisterDialogResult?>(null);
                });
            SetupLegacySuccess(harness);

            await harness.Vm.ProcessCashAdvanceCommand.ExecuteAsync(null);

            Assert.NotNull(capturedVm);
            Assert.Equal(LocalBalance, capturedVm!.AvailableCashLocal);
            Assert.Equal(2, capturedVm.PhysicalCashMethods.Count);
            Assert.True(capturedVm.HasPhysicalCashMethods);
            Assert.NotNull(capturedVm.SelectedDispensedCashMethod);
            Assert.Equal(1, capturedVm.SelectedDispensedCashMethod!.PaymentMethodId);
            Assert.Equal(LocalBalance, capturedVm.SelectedDispensedCashMethod.CurrentBalance);
            Assert.Equal("Efectivo (VES)", capturedVm.SelectedDispensedMethodDisplay);
            Assert.Equal("Bs.S51.222,00", capturedVm.DispensedAvailableDisplay);
            Assert.StartsWith("Existencia actual:", capturedVm.ProjectedBalanceDisplay, StringComparison.Ordinal);

            harness.Dialog.Verify(dialog => dialog.ShowCashAdvanceRegisterDialogWithMethodsAsync(
                It.IsAny<List<PaymentMethodDto>>(),
                It.IsAny<decimal?>(),
                It.IsAny<IReadOnlyList<PhysicalMethodBalanceClientDto>>()), Times.Once);
            VerifyLegacyNeverOpened(harness);
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }
}
