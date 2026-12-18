using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using ISalesService = Desktop.Client.Services.ISalesService;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S9/S10 (WPF): unified closure control center operational locks — independent Sales/Cash
/// toggles with server payloads, Admin-only reasoned unlock, permission gating, rollover
/// auto-unlock refresh, SignalR bridge, CashDrawer monetary-close retirement + disabled cash
/// actions, and POS/Checkout banners and gates.
/// </summary>
public class WpfShiftOperationalLocksTests
{
    private static UserSession Session(UserRole role, bool canCloseDailySales = true)
    {
        var session = new UserSession();
        session.SetUser(new UserDto
        {
            Id = 1,
            Name = "Usuario Test",
            Cedula = "V-1",
            Role = role,
            CanCloseDailySales = canCloseDailySales
        });
        return session;
    }

    private static ShiftOperationalLocksClientDto Locks(
        int? sessionId = 5,
        bool cash = false,
        bool sales = false,
        string? cashBy = null,
        string? salesBy = null) => new()
    {
        SessionId = sessionId,
        IsCashOperationsLocked = cash,
        IsSalesLocked = sales,
        CashLockedAtUtc = cash ? new DateTime(2026, 12, 18, 15, 0, 0, DateTimeKind.Utc) : null,
        SalesLockedAtUtc = sales ? new DateTime(2026, 12, 18, 15, 0, 0, DateTimeKind.Utc) : null,
        CashLockedByName = cashBy,
        SalesLockedByName = salesBy
    };

    private static DailyClosureViewModel NewDailyVm(
        Mock<IDailyClosureClientService> closure,
        UserSession session,
        Mock<IDialogService> dialog) =>
        new(closure.Object, dialog.Object, session, new Mock<IFilePickerDialog>().Object);

    private static Mock<ICashDrawerService> ActiveCashDrawer()
    {
        var cash = new Mock<ICashDrawerService>();
        cash.Setup(s => s.GetActiveSessionAsync())
            .ReturnsAsync(new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Open });
        cash.Setup(s => s.GetHistoryAsync(It.IsAny<int>())).ReturnsAsync(new List<CashTransactionDto>());
        cash.Setup(s => s.GetCurrentBalanceLocalAsync(3)).ReturnsAsync(1000m);
        return cash;
    }

    private static CheckoutPreviewClientDto BuildPreview(IEnumerable<SalePaymentDto> payments, decimal rate = 50m)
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
                legUsd = Core.Helpers.PricingCalculator.ToUSD(legBsS, rate);
            }
            else if (legBsS <= 0m && legUsd > 0m)
            {
                legBsS = Core.Helpers.PricingCalculator.ToBsS(legUsd, rate);
            }

            paidUsd += legUsd;
            paidBsS += legBsS;
        }

        const decimal totalUsd = 20m;
        const decimal totalBsS = 1000m;
        bool fullyPaid = paidUsd >= totalUsd - 0.05m && paidBsS >= totalBsS - 0.05m * rate;
        return new CheckoutPreviewClientDto
        {
            TotalUSD = totalUsd,
            TotalBsS = totalBsS,
            TotalPaidUSD = paidUsd,
            TotalPaidBsS = paidBsS,
            RemainingBalanceUSD = Math.Max(0m, totalUsd - paidUsd),
            RemainingBalanceBsS = Math.Max(0m, totalBsS - paidBsS),
            RoundingAdjustment = 0m,
            ChangeDueUSD = 0m,
            ChangeDueBsS = 0m,
            IsFullyPaid = fullyPaid,
            AutoBsSChangeEnabled = true
        };
    }

    private static Mock<ISalesService> SalesServiceWithPreview()
    {
        var salesService = new Mock<ISalesService>();
        salesService
            .Setup(s => s.GetCheckoutPreviewAsync(
                It.IsAny<int>(),
                It.IsAny<decimal>(),
                It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync((int _, decimal _, IEnumerable<SalePaymentDto> payments) => BuildPreview(payments));
        return salesService;
    }

    private static async Task AwaitCheckoutAsync(CheckoutViewModel vm)
    {
        var pendingPreview = vm.PendingPreview;
        if (pendingPreview != null)
        {
            await pendingPreview;
        }

        var pendingLocks = vm.PendingOperationalLocksRefresh;
        if (pendingLocks != null)
        {
            await pendingLocks;
        }
    }

    [Fact]
    public async Task DailyClosure_TogglesSalesAndCashLocksIndependently_WithExactPayload()
    {
        var closure = new Mock<IDailyClosureClientService>();
        closure.Setup(s => s.GetCurrentOperationalLocksAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks());
        closure.Setup(s => s.SetOperationalLockAsync(
                ShiftOperationalLockConstants.LockTypeSales, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks(sales: true, salesBy: "Cajero Uno"));
        closure.Setup(s => s.SetOperationalLockAsync(
                ShiftOperationalLockConstants.LockTypeCash, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks(cash: true, sales: true, cashBy: "Cajero Uno"));
        var dialog = new Mock<IDialogService>();
        using var vm = NewDailyVm(closure, Session(UserRole.Cashier), dialog);

        await vm.RefreshOperationalLocksAsync();

        Assert.False(vm.IsSalesLocked);
        Assert.False(vm.IsCashOperationsLocked);
        Assert.Equal("Ventas abiertas", vm.SalesLockBadgeText);
        Assert.Equal("Efectivo operativo", vm.CashOperationsLockBadgeText);

        await vm.ToggleSalesLockCommand.ExecuteAsync(null);

        Assert.True(vm.IsSalesLocked);
        Assert.False(vm.IsCashOperationsLocked);
        Assert.Equal("Ventas cerradas", vm.SalesLockBadgeText);
        Assert.Equal("Efectivo operativo", vm.CashOperationsLockBadgeText);
        Assert.Equal("Desbloquear", vm.SalesLockActionText);
        Assert.Contains("Cajero Uno", vm.SalesLockMetaDisplay);
        Assert.False(vm.CanToggleSalesLock);
        closure.Verify(
            s => s.SetOperationalLockAsync(
                ShiftOperationalLockConstants.LockTypeSales, true, null, It.IsAny<CancellationToken>()),
            Times.Once);
        dialog.Verify(d => d.ShowTextInputAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

        await vm.ToggleCashOperationsLockCommand.ExecuteAsync(null);

        Assert.True(vm.IsCashOperationsLocked);
        Assert.Equal("Efectivo bloqueado", vm.CashOperationsLockBadgeText);
        closure.Verify(
            s => s.SetOperationalLockAsync(
                ShiftOperationalLockConstants.LockTypeCash, true, null, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DailyClosure_AdminUnlock_RejectsBlankReasonLocally_ThenSendsTrimmedReason()
    {
        string? dialogResponse = "   ";
        var closure = new Mock<IDailyClosureClientService>();
        closure.Setup(s => s.GetCurrentOperationalLocksAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks(sales: true, salesBy: "Cajero Uno"));
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowTextInputAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(() => Task.FromResult<string?>(dialogResponse));
        using var vm = NewDailyVm(closure, Session(UserRole.Admin), dialog);

        await vm.RefreshOperationalLocksAsync();
        Assert.True(vm.IsSalesLocked);
        Assert.True(vm.CanToggleSalesLock);
        Assert.Equal("Desbloquear", vm.SalesLockActionText);

        await vm.ToggleSalesLockCommand.ExecuteAsync(null);

        Assert.True(vm.IsSalesLocked);
        Assert.True(vm.IsOperationalLocksError);
        Assert.Equal(
            ShiftOperationalLockConstants.UnlockReasonRequiredMessage,
            vm.OperationalLocksMessage);
        dialog.Verify(
            d => d.ShowWarning("Motivo Obligatorio", ShiftOperationalLockConstants.UnlockReasonRequiredMessage),
            Times.Once);
        closure.Verify(
            s => s.SetOperationalLockAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        dialogResponse = "  Conteo corregido  ";
        closure.Setup(s => s.SetOperationalLockAsync(
                ShiftOperationalLockConstants.LockTypeSales, false, "Conteo corregido", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks(sales: false));

        await vm.ToggleSalesLockCommand.ExecuteAsync(null);

        Assert.False(vm.IsSalesLocked);
        Assert.False(vm.IsOperationalLocksError);
        Assert.Equal("Ventas abiertas", vm.SalesLockBadgeText);
        closure.Verify(
            s => s.SetOperationalLockAsync(
                ShiftOperationalLockConstants.LockTypeSales, false, "Conteo corregido", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DailyClosure_NonAdminLocked_ReadOnlyNotice_AndNoUnlockCommandExecutes()
    {
        var closure = new Mock<IDailyClosureClientService>();
        closure.Setup(s => s.GetCurrentOperationalLocksAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks(cash: true, sales: true, cashBy: "Admin", salesBy: "Admin"));
        var dialog = new Mock<IDialogService>();
        using var vm = NewDailyVm(closure, Session(UserRole.Manager), dialog);

        await vm.RefreshOperationalLocksAsync();

        Assert.True(vm.IsSalesLocked);
        Assert.True(vm.IsCashOperationsLocked);
        Assert.False(vm.CanToggleSalesLock);
        Assert.False(vm.CanToggleCashOperationsLock);
        Assert.True(vm.ShowAdminOnlyUnlockNotice);
        Assert.True(vm.ShowSalesAdminOnlyUnlockNotice);
        Assert.True(vm.ShowCashAdminOnlyUnlockNotice);
        Assert.Equal("Solo un Administrador puede desbloquear antes del cierre", vm.AdminOnlyUnlockNotice);

        await vm.ToggleSalesLockCommand.ExecuteAsync(null);
        await vm.ToggleCashOperationsLockCommand.ExecuteAsync(null);

        closure.Verify(
            s => s.SetOperationalLockAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        dialog.Verify(d => d.ShowTextInputAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(UserRole.Admin, false, true)]
    [InlineData(UserRole.Manager, true, true)]
    [InlineData(UserRole.Manager, false, false)]
    [InlineData(UserRole.Cashier, true, true)]
    [InlineData(UserRole.Cashier, false, false)]
    public async Task DailyClosure_LockPermission_MatchesClosingGrant(UserRole role, bool grant, bool expected)
    {
        var closure = new Mock<IDailyClosureClientService>();
        closure.Setup(s => s.GetCurrentOperationalLocksAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks());
        closure.Setup(s => s.SetOperationalLockAsync(
                ShiftOperationalLockConstants.LockTypeSales, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks(sales: true));
        var dialog = new Mock<IDialogService>();
        using var vm = NewDailyVm(closure, Session(role, canCloseDailySales: grant), dialog);

        await vm.RefreshOperationalLocksAsync();

        Assert.Equal(expected, vm.CanManageOperationalLocks);
        Assert.Equal(expected, vm.CanToggleSalesLock);
        await vm.ToggleSalesLockCommand.ExecuteAsync(null);
        closure.Verify(
            s => s.SetOperationalLockAsync(
                ShiftOperationalLockConstants.LockTypeSales, true, null, It.IsAny<CancellationToken>()),
            expected ? Times.Once() : Times.Never());
        dialog.Verify(d => d.ShowTextInputAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task DailyClosure_AfterClosureRefresh_ShowsNewUnlockedRolloverShift()
    {
        var currentLocks = Locks(cash: true, sales: true, cashBy: "Admin", salesBy: "Admin");
        var closure = new Mock<IDailyClosureClientService>();
        closure.Setup(s => s.GetCurrentOperationalLocksAsync(It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(currentLocks));
        closure.Setup(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DailyClosurePreviewClientDto
            {
                DateUtc = DateTime.UtcNow,
                ExchangeRate = 50m,
                ExpectedTotals = new List<ExpectedTotalDto>
                {
                    new()
                    {
                        PaymentMethodId = 1,
                        PaymentMethodName = "Efectivo Bs.S",
                        ExpectedAmountBsS = 500m,
                        IsCash = true,
                        PaymentMethodCurrency = "Bs.S"
                    }
                }
            });
        closure.Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(new DailyClosureDto { Id = 9, ClosureId = 9, ExchangeRate = 50m });
        closure.Setup(s => s.GetCashierBreakdownAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DailyClosureCashierBreakdownClientDto?)null);
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        using var vm = NewDailyVm(closure, Session(UserRole.Admin), dialog);

        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);

        Assert.True(vm.IsSalesLocked);
        Assert.True(vm.IsCashOperationsLocked);
        Assert.Equal("Ventas cerradas", vm.SalesLockBadgeText);
        Assert.Equal("Efectivo bloqueado", vm.CashOperationsLockBadgeText);

        currentLocks = Locks(sessionId: 6);
        vm.DetailRows[0].ActualAmountBsS = 500m;
        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.False(vm.IsSalesLocked);
        Assert.False(vm.IsCashOperationsLocked);
        Assert.Equal("Ventas abiertas", vm.SalesLockBadgeText);
        Assert.Equal("Efectivo operativo", vm.CashOperationsLockBadgeText);
        closure.Verify(
            s => s.GetCurrentOperationalLocksAsync(It.IsAny<CancellationToken>()),
            Times.AtLeast(2));
        closure.Verify(
            s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()),
            Times.Once);
    }

    [Fact]
    public async Task DailyClosure_ToggleFailure_SurfacesExactServerMessage()
    {
        const string serverMessage = "No se pudo bloquear el turno en este momento.";
        var closure = new Mock<IDailyClosureClientService>();
        closure.Setup(s => s.GetCurrentOperationalLocksAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks());
        closure.Setup(s => s.SetOperationalLockAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(serverMessage));
        var dialog = new Mock<IDialogService>();
        using var vm = NewDailyVm(closure, Session(UserRole.Admin), dialog);

        await vm.RefreshOperationalLocksAsync();
        await vm.ToggleCashOperationsLockCommand.ExecuteAsync(null);

        Assert.True(vm.IsOperationalLocksError);
        Assert.Equal(serverMessage, vm.OperationalLocksMessage);
        Assert.False(vm.IsCashOperationsLocked);
        dialog.Verify(d => d.ShowError("Cerrar ventas", serverMessage), Times.Once);
    }

    [Fact]
    public async Task DailyClosure_ReceivesSignalRMessage_UpdatesFlagsAndBadges()
    {
        var closure = new Mock<IDailyClosureClientService>();
        closure.Setup(s => s.GetCurrentOperationalLocksAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks());
        using var vm = NewDailyVm(closure, Session(UserRole.Cashier), new Mock<IDialogService>());
        await vm.RefreshOperationalLocksAsync();

        WeakReferenceMessenger.Default.Send(new ShiftOperationalLocksChangedMessage(5, true, true));

        Assert.True(vm.IsCashOperationsLocked);
        Assert.True(vm.IsSalesLocked);
        Assert.Equal("Ventas cerradas", vm.SalesLockBadgeText);
        Assert.Equal("Efectivo bloqueado", vm.CashOperationsLockBadgeText);

        WeakReferenceMessenger.Default.Send(new ShiftOperationalLocksChangedMessage(5, false, false));

        Assert.False(vm.IsCashOperationsLocked);
        Assert.False(vm.IsSalesLocked);
    }

    [Fact]
    public async Task DailyClosureClient_ReadsAndWritesOperationalLocks_AndSurfacesProblemDetails()
    {
        const string dtoJson = """
            { "sessionId": 5, "isCashOperationsLocked": true, "cashLockedAtUtc": "2026-12-18T15:00:00Z",
              "cashLockedByUserId": 1, "cashLockedByName": "Admin Uno",
              "isSalesLocked": true, "salesLockedAtUtc": "2026-12-18T15:05:00Z",
              "salesLockedByUserId": 1, "salesLockedByName": "Admin Uno" }
            """;
        var handler = new ScriptedHttpHandler(_ => JsonResponse(HttpStatusCode.OK, dtoJson));
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new DailyClosureClientService(client);

        var locks = await service.GetCurrentOperationalLocksAsync();

        Assert.Equal(HttpMethod.Get, handler.LastRequest!.Method);
        Assert.Equal("/api/shifts/current/locks", handler.LastRequest.RequestUri!.AbsolutePath);
        Assert.Equal(5, locks.SessionId);
        Assert.True(locks.IsCashOperationsLocked);
        Assert.True(locks.IsSalesLocked);
        Assert.Equal("Admin Uno", locks.CashLockedByName);
        Assert.Equal("Admin Uno", locks.SalesLockedByName);
        Assert.NotNull(locks.CashLockedAtUtc);
        Assert.NotNull(locks.SalesLockedAtUtc);

        handler.Respond = _ => JsonResponse(HttpStatusCode.OK, dtoJson);
        await service.SetOperationalLockAsync(ShiftOperationalLockConstants.LockTypeSales, false, "  Motivo X  ");
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("/api/shifts/current/operational-locks", handler.LastRequest.RequestUri!.AbsolutePath);
        Assert.NotNull(handler.LastBody);
        Assert.Contains("\"lockType\":\"Sales\"", handler.LastBody!, StringComparison.Ordinal);
        Assert.Contains("\"locked\":false", handler.LastBody!, StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"Motivo X\"", handler.LastBody!, StringComparison.Ordinal);

        handler.Respond = _ => JsonResponse(
            HttpStatusCode.Forbidden,
            """{"message":"Solo un Administrador puede desbloquear antes del cierre."}""");
        var forbidden = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SetOperationalLockAsync(ShiftOperationalLockConstants.LockTypeSales, false, "x"));
        Assert.Equal("Solo un Administrador puede desbloquear antes del cierre.", forbidden.Message);

        handler.Respond = _ => JsonResponse(
            HttpStatusCode.BadRequest,
            """{"title":"Bad Request","detail":"Debe indicar un motivo para desbloquear manualmente antes del cierre."}""");
        var badRequest = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SetOperationalLockAsync(ShiftOperationalLockConstants.LockTypeCash, false, ""));
        Assert.Equal(
            "Debe indicar un motivo para desbloquear manualmente antes del cierre.",
            badRequest.Message);

        handler.Respond = _ => JsonResponse(
            (HttpStatusCode)423,
            """{"code":"CASH_OPERATIONS_LOCKED","detail":"Las operaciones en efectivo están bloqueadas en este turno desde la sección de Cierre."}""");
        var locked = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SetOperationalLockAsync(ShiftOperationalLockConstants.LockTypeCash, true, null));
        Assert.Equal(ShiftOperationalLockConstants.CashOperationsLockedMessage, locked.Message);
    }

    [Fact]
    public async Task CashDrawer_LoadsLocks_AndDisablesCashActionsUnderCashLock()
    {
        var cash = ActiveCashDrawer();
        var lockService = new Mock<IDailyClosureClientService>();
        lockService.Setup(s => s.GetCurrentOperationalLocksAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks(cash: true));
        var dialog = new Mock<IDialogService>();
        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);
        using var vm = new CashDrawerViewModel(
            cash.Object,
            rate.Object,
            dialog.Object,
            new Mock<IPaymentService>().Object,
            Session(UserRole.Admin),
            lockService: lockService.Object);

        await vm.LoadSessionAsync();

        Assert.True(vm.IsCashOperationsLocked);
        Assert.False(vm.IsSalesLocked);
        Assert.True(vm.ShowOperationalLockBanners);
        Assert.True(vm.ShowCashOperationsLockedBanner);
        Assert.Equal("Operaciones en efectivo bloqueadas desde Cierre", vm.CashOperationsLockedBannerTitle);
        Assert.Equal(ShiftOperationalLockConstants.CashOperationsLockedMessage, vm.CashOperationsLockedBannerDetail);
        Assert.False(vm.CanProcessCashIn);
        Assert.False(vm.CanProcessCashOut);
        Assert.False(vm.CanProcessCashAdvance);
        Assert.False(vm.CanUsePettyCash);

        await vm.ProcessCashInCommand.ExecuteAsync(null);
        await vm.ProcessCashOutCommand.ExecuteAsync(null);
        await vm.ProcessCashAdvanceCommand.ExecuteAsync(null);
        await vm.TogglePettyCashPanelCommand.ExecuteAsync(null);
        await vm.RegisterPettyCashExpenseCommand.ExecuteAsync(null);

        dialog.Verify(d => d.ShowCashTransactionDialogAsync(
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<int?>()), Times.Never);
        dialog.Verify(d => d.ShowCashAdvanceRegisterDialogWithMethodsAsync(
            It.IsAny<List<PaymentMethodDto>>(), It.IsAny<decimal?>(), It.IsAny<IReadOnlyList<PhysicalMethodBalanceClientDto>>()), Times.Never);
        dialog.Verify(d => d.ShowPettyCashExpenseDialogAsync(It.IsAny<PettyCashExpenseDialogViewModel>()), Times.Never);
        dialog.Verify(
            d => d.ShowWarning("Operaciones en Efectivo Bloqueadas", ShiftOperationalLockConstants.CashOperationsLockedMessage),
            Times.Exactly(3));
        dialog.Verify(
            d => d.ShowWarning("Caja Chica", ShiftOperationalLockConstants.CashOperationsLockedMessage),
            Times.Exactly(2));
        Assert.False(vm.IsPettyCashPanelOpen);
        cash.Verify(
            s => s.CloseSessionAsync(
                It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<int?>(),
                It.IsAny<decimal?>(), It.IsAny<decimal?>()),
            Times.Never);
    }

    [Fact]
    public async Task CashDrawer_SalesLockOnly_ShowsBanner_KeepsCashOperationsUsable()
    {
        var cash = ActiveCashDrawer();
        var lockService = new Mock<IDailyClosureClientService>();
        lockService.Setup(s => s.GetCurrentOperationalLocksAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks(sales: true));
        var dialog = new Mock<IDialogService>();
        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);
        using var vm = new CashDrawerViewModel(
            cash.Object,
            rate.Object,
            dialog.Object,
            new Mock<IPaymentService>().Object,
            Session(UserRole.Admin),
            lockService: lockService.Object);

        await vm.LoadSessionAsync();

        Assert.True(vm.IsSalesLocked);
        Assert.False(vm.IsCashOperationsLocked);
        Assert.True(vm.ShowOperationalLockBanners);
        Assert.True(vm.ShowSalesLockedBanner);
        Assert.False(vm.ShowCashOperationsLockedBanner);
        Assert.Equal("Ventas cerradas desde Cierre", vm.SalesLockedBannerTitle);
        Assert.Equal(ShiftOperationalLockConstants.SalesLockedMessage, vm.SalesLockedBannerDetail);
        Assert.True(vm.CanProcessCashIn);
        Assert.True(vm.CanProcessCashOut);
        Assert.True(vm.CanProcessCashAdvance);
        Assert.True(vm.CanUsePettyCash);
    }

    [Fact]
    public async Task CashDrawer_NavigationAndNoMonetaryClose_ForAdmin()
    {
        var cash = ActiveCashDrawer();
        var dialog = new Mock<IDialogService>();
        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);
        using var vm = new CashDrawerViewModel(
            cash.Object,
            rate.Object,
            dialog.Object,
            new Mock<IPaymentService>().Object,
            Session(UserRole.Admin));

        Assert.Null(typeof(CashDrawerViewModel).GetProperty("CloseCashDrawerCommand"));
        await vm.LoadSessionAsync();
        Assert.True(vm.ShowNavigateToDailyClosureAction);

        var sink = new WpfBlindDailyClosureTests.NavigateToDailyClosureSink();
        WeakReferenceMessenger.Default.Register<NavigateToDailyClosureMessage>(sink);
        try
        {
            await vm.NavigateToDailyClosureCommand.ExecuteAsync(null);
            Assert.True(sink.Received);
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<NavigateToDailyClosureMessage>(sink);
        }

        dialog.Verify(d => d.ShowCashDrawerCloseDialogAsync(
            It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<bool>()), Times.Never);
        cash.Verify(s => s.CloseSessionAsync(
            It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<int?>(),
            It.IsAny<decimal?>(), It.IsAny<decimal?>()), Times.Never);
    }

    [Fact]
    public async Task CashDrawer_ReceivesSignalRMessage_TogglesBannersAndCashActions()
    {
        var cash = ActiveCashDrawer();
        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);
        using var vm = new CashDrawerViewModel(
            cash.Object,
            rate.Object,
            new Mock<IDialogService>().Object,
            new Mock<IPaymentService>().Object,
            Session(UserRole.Admin));
        await vm.LoadSessionAsync();

        WeakReferenceMessenger.Default.Send(new ShiftOperationalLocksChangedMessage(5, true, true));

        Assert.True(vm.IsCashOperationsLocked);
        Assert.True(vm.IsSalesLocked);
        Assert.False(vm.CanProcessCashIn);
        Assert.False(vm.CanUsePettyCash);

        WeakReferenceMessenger.Default.Send(new ShiftOperationalLocksChangedMessage(5, false, false));

        Assert.False(vm.IsCashOperationsLocked);
        Assert.False(vm.IsSalesLocked);
        Assert.True(vm.CanProcessCashIn);
        Assert.True(vm.CanUsePettyCash);
    }

    [Fact]
    public async Task PosViewModel_SalesLock_FreezesStartHoldCheckout_AndShowsBanner()
    {
        var sales = new Mock<ISalesService>();
        var products = new Mock<IProductService>();
        var payments = new Mock<IPaymentService>();
        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);
        var dialog = new Mock<IDialogService>();
        var lockService = new Mock<IDailyClosureClientService>();
        lockService.Setup(s => s.GetCurrentOperationalLocksAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks(sales: true));
        var cart = new CartViewModel(sales.Object, rate.Object);
        WeakReferenceMessenger.Default.UnregisterAll(cart);
        using var vm = new PosViewModel(
            sales.Object,
            products.Object,
            payments.Object,
            rate.Object,
            cart,
            Session(UserRole.Cashier),
            dialog.Object,
            lockService: lockService.Object);

        await vm.RefreshOperationalLocksAsync();

        Assert.True(vm.IsSalesLocked);
        Assert.False(vm.IsCashOperationsLocked);
        Assert.True(vm.ShowSalesLockedBanner);
        Assert.False(vm.ShowCashOperationsLockedBanner);
        Assert.Equal("Ventas cerradas desde Cierre", vm.SalesLockedBannerText);
        Assert.Equal(ShiftOperationalLockConstants.SalesLockedMessage, vm.SalesLockedBannerDetail);

        cart.CurrentSale = new SaleDto { Id = 1, TotalUSD = 10m, Status = "Draft" };
        await vm.CheckoutCommand.ExecuteAsync(null);
        await vm.HoldOrderCommand.ExecuteAsync(null);
        await vm.AddSelectedSuggestionCommand.ExecuteAsync(new ProductQuickInfoDto
        {
            Id = 5,
            Name = "Harina",
            SKU = "HAR-1",
            PriceUSD = 10m,
            IsActive = true
        });

        dialog.Verify(
            d => d.ShowWarning("Ventas Cerradas", ShiftOperationalLockConstants.SalesLockedMessage),
            Times.Exactly(3));
        dialog.Verify(d => d.ShowModalAsync(It.IsAny<object>(), It.IsAny<string?>()), Times.Never);
        dialog.Verify(d => d.ShowHoldSaleDialogAsync(
            It.IsAny<CustomerDto?>(), It.IsAny<decimal>(), It.IsAny<decimal>()), Times.Never);
        sales.Verify(s => s.StartSaleAsync(It.IsAny<int?>()), Times.Never);
        sales.Verify(s => s.HoldSaleAsync(It.IsAny<int>(), It.IsAny<HoldSaleRequestDto>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task PosViewModel_CashLock_ShowsElectronicOnlyBanner_WithoutSalesFreeze()
    {
        var sales = new Mock<ISalesService>();
        var products = new Mock<IProductService>();
        var payments = new Mock<IPaymentService>();
        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);
        var dialog = new Mock<IDialogService>();
        var lockService = new Mock<IDailyClosureClientService>();
        lockService.Setup(s => s.GetCurrentOperationalLocksAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Locks(cash: true));
        var cart = new CartViewModel(sales.Object, rate.Object);
        WeakReferenceMessenger.Default.UnregisterAll(cart);
        using var vm = new PosViewModel(
            sales.Object,
            products.Object,
            payments.Object,
            rate.Object,
            cart,
            Session(UserRole.Cashier),
            dialog.Object,
            lockService: lockService.Object);

        await vm.RefreshOperationalLocksAsync();

        Assert.False(vm.IsSalesLocked);
        Assert.True(vm.IsCashOperationsLocked);
        Assert.False(vm.ShowSalesLockedBanner);
        Assert.True(vm.ShowCashOperationsLockedBanner);
        Assert.Equal(
            "Operaciones en efectivo bloqueadas desde Cierre — solo pagos electrónicos",
            vm.CashOperationsLockedBannerText);
        Assert.Equal(ShiftOperationalLockConstants.CashOperationsLockedMessage, vm.CashOperationsLockedBannerDetail);
    }

    [Fact]
    public async Task PosViewModel_ReceivesSignalRMessage_UpdatesBanners()
    {
        var sales = new Mock<ISalesService>();
        var rate = new Mock<IExchangeRateService>();
        var cart = new CartViewModel(sales.Object, rate.Object);
        WeakReferenceMessenger.Default.UnregisterAll(cart);
        using var vm = new PosViewModel(
            sales.Object,
            new Mock<IProductService>().Object,
            new Mock<IPaymentService>().Object,
            rate.Object,
            cart,
            Session(UserRole.Cashier));

        WeakReferenceMessenger.Default.Send(new ShiftOperationalLocksChangedMessage(5, true, true));

        Assert.True(vm.IsCashOperationsLocked);
        Assert.True(vm.IsSalesLocked);
        Assert.True(vm.ShowSalesLockedBanner);
        Assert.True(vm.ShowCashOperationsLockedBanner);

        WeakReferenceMessenger.Default.Send(new ShiftOperationalLocksChangedMessage(5, false, false));

        Assert.False(vm.IsCashOperationsLocked);
        Assert.False(vm.IsSalesLocked);
    }

    [Fact]
    public async Task CheckoutViewModel_CashLock_HidesCashTenders_KeepsElectronicPaymentsUsable()
    {
        var salesService = SalesServiceWithPreview();
        var dialog = new Mock<IDialogService>();
        var cashMethod = new PaymentMethodDto
        {
            Id = 11, Name = "Efectivo Bs.S", Currency = "VES", IsCash = true, IsActive = true, RequiresReference = false
        };
        var electronicMethod = new PaymentMethodDto
        {
            Id = 12, Name = "Pago Móvil", Currency = "VES", IsCash = false, IsActive = true, RequiresReference = false
        };
        var sale = new SaleDto
        {
            Id = 1,
            Status = "Draft",
            TotalUSD = 20m,
            TotalBsS = 1000m,
            AppliedRate = 50m,
            CustomerId = 1,
            CustomerName = "Cliente Prueba"
        };
        using var vm = new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto> { cashMethod, electronicMethod },
            salesService.Object,
            50m,
            new UserSession(),
            overrideSale: null,
            dialogService: dialog.Object,
            lockService: null,
            isSalesLocked: false,
            isCashOperationsLocked: true);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        await AwaitCheckoutAsync(vm);

        Assert.True(vm.ShowCashOperationsLockedBanner);
        Assert.False(vm.ShowSalesLockedBanner);
        Assert.Equal(
            "Operaciones en efectivo bloqueadas desde Cierre — solo pagos electrónicos",
            vm.CashOperationsLockedBannerText);
        Assert.Equal(ShiftOperationalLockConstants.CashOperationsLockedMessage, vm.CashOperationsLockedBannerDetail);
        var selectable = vm.SelectablePaymentMethods.ToList();
        Assert.DoesNotContain(selectable, method => method.IsCash);
        Assert.Contains(selectable, method => method.Id == electronicMethod.Id);

        vm.SelectedMethod = cashMethod;
        vm.AmountBsSText = "100";
        Assert.False(vm.CanAddPayment);

        vm.SelectedMethod = electronicMethod;
        vm.AmountBsSText = "1000";
        Assert.True(vm.CanAddPayment);
        vm.AddPaymentCommand.Execute(null);
        Assert.Single(vm.Payments);
        Assert.False(vm.Payments[0].IsCash);
    }

    [Fact]
    public async Task CheckoutViewModel_SalesLock_BlocksFinalize_AndShowsBanner()
    {
        var salesService = SalesServiceWithPreview();
        var dialog = new Mock<IDialogService>();
        var sale = new SaleDto
        {
            Id = 2,
            Status = "Draft",
            TotalUSD = 20m,
            TotalBsS = 1000m,
            AppliedRate = 50m,
            CustomerId = 1,
            CustomerName = "Cliente Prueba"
        };
        using var vm = new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto>(),
            salesService.Object,
            50m,
            new UserSession(),
            overrideSale: null,
            dialogService: dialog.Object,
            lockService: null,
            isSalesLocked: true,
            isCashOperationsLocked: false);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        await AwaitCheckoutAsync(vm);

        Assert.True(vm.ShowSalesLockedBanner);
        Assert.False(vm.ShowCashOperationsLockedBanner);
        Assert.Equal("Ventas cerradas desde Cierre", vm.SalesLockedBannerText);
        Assert.Equal(ShiftOperationalLockConstants.SalesLockedMessage, vm.SalesLockedBannerDetail);
        Assert.False(vm.CanFinalize);
        Assert.Equal(ShiftOperationalLockConstants.SalesLockedMessage, vm.ValidationHelperMessage);
        Assert.False(vm.FinalizeSaleCommand.CanExecute(null));

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        dialog.Verify(
            d => d.ShowWarning("Ventas Cerradas", ShiftOperationalLockConstants.SalesLockedMessage),
            Times.Once);
        salesService.Verify(
            s => s.CompleteSaleAsync(
                It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>(),
                It.IsAny<decimal>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()),
            Times.Never);
    }

    [Fact]
    public async Task CheckoutViewModel_RaceRejection423_SurfacesExactSpanishMessage()
    {
        var salesService = SalesServiceWithPreview();
        var dialog = new Mock<IDialogService>();
        var electronicMethod = new PaymentMethodDto
        {
            Id = 12, Name = "Pago Móvil", Currency = "VES", IsCash = false, IsActive = true, RequiresReference = false
        };
        var sale = new SaleDto
        {
            Id = 5,
            Status = "Draft",
            TotalUSD = 20m,
            TotalBsS = 1000m,
            AppliedRate = 50m,
            CustomerId = 1,
            CustomerName = "Cliente Prueba"
        };
        using var vm = new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto> { electronicMethod },
            salesService.Object,
            50m,
            new UserSession(),
            overrideSale: null,
            dialogService: dialog.Object);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        await AwaitCheckoutAsync(vm);

        vm.SelectedMethod = electronicMethod;
        vm.AmountBsSText = "1000";
        vm.AddPaymentCommand.Execute(null);
        await AwaitCheckoutAsync(vm);
        Assert.True(vm.CanFinalize);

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
            .ThrowsAsync(new InvalidOperationException(ShiftOperationalLockConstants.CashOperationsLockedMessage));

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        dialog.Verify(
            d => d.ShowError("Operaciones Bloqueadas", ShiftOperationalLockConstants.CashOperationsLockedMessage),
            Times.Once);
    }

    [Fact]
    public async Task CheckoutViewModel_ReceivesSignalRMessage_UpdatesBannersAndGate()
    {
        var salesService = SalesServiceWithPreview();
        using var vm = new CheckoutViewModel(
            new SaleDto { Id = 6, TotalUSD = 20m, TotalBsS = 1000m, AppliedRate = 50m },
            new ObservableCollection<PaymentMethodDto>(),
            salesService.Object,
            50m,
            new UserSession());
        await AwaitCheckoutAsync(vm);

        WeakReferenceMessenger.Default.Send(new ShiftOperationalLocksChangedMessage(5, true, true));

        Assert.True(vm.IsCashOperationsLocked);
        Assert.True(vm.IsSalesLocked);
        Assert.True(vm.ShowSalesLockedBanner);
        Assert.True(vm.ShowCashOperationsLockedBanner);
        Assert.False(vm.CanFinalize);
        Assert.Equal(ShiftOperationalLockConstants.SalesLockedMessage, vm.ValidationHelperMessage);

        WeakReferenceMessenger.Default.Send(new ShiftOperationalLocksChangedMessage(5, false, false));

        Assert.False(vm.IsCashOperationsLocked);
        Assert.False(vm.IsSalesLocked);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) => new(statusCode)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class ScriptedHttpHandler : HttpMessageHandler
    {
        public ScriptedHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            Respond = responder;
        }

        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; }
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return Respond(request);
        }
    }
}
