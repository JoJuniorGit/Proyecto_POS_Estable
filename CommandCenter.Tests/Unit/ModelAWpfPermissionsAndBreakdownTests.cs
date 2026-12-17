using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Model A (S1-S4, WPF): per-user close permissions on the session/editor, Admin-only cash
/// visibility fetches, next-shift opening funds forwarded on both closures, and the
/// Admin-only per-user breakdown with unattributed row and store grand total.
/// </summary>
public class ModelAWpfPermissionsAndBreakdownTests
{
    private static UserSession Session(UserRole role, bool canCloseCashDrawer = false, bool canCloseDailySales = false)
    {
        var session = new UserSession();
        session.SetUser(new UserDto
        {
            Id = 1,
            Name = "Usuario Test",
            Cedula = "V-1",
            Role = role,
            CanCloseCashDrawer = canCloseCashDrawer,
            CanCloseDailySales = canCloseDailySales
        });
        return session;
    }

    private static UsersManagementViewModel NewUsersViewModel(UserSession session)
    {
        var customerVm = new CustomerManagementViewModel(
            new Mock<ISalesService>().Object,
            session,
            new Mock<IDialogService>().Object);
        return new UsersManagementViewModel(new Mock<IUserService>().Object, session, customerVm);
    }

    private static CashDrawerViewModel NewCashDrawerViewModel(
        Mock<ICashDrawerService> cash,
        Mock<IExchangeRateService> rate,
        Mock<IDialogService> dialog,
        UserSession session)
    {
        var vm = new CashDrawerViewModel(cash.Object, rate.Object, dialog.Object, new Mock<IPaymentService>().Object, session);
        CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.UnregisterAll(vm);
        return vm;
    }

    [Fact]
    public void UserSession_ClosePermissions_AdminAlwaysTrue_DriverAlwaysFalse_FlagsOnlyForManagerCashier()
    {
        var admin = Session(UserRole.Admin, canCloseCashDrawer: false, canCloseDailySales: false);
        Assert.True(admin.CanCloseCashDrawer);
        Assert.True(admin.CanCloseDailySales);

        var driver = Session(UserRole.Driver, canCloseCashDrawer: true, canCloseDailySales: true);
        Assert.False(driver.CanCloseCashDrawer);
        Assert.False(driver.CanCloseDailySales);

        var cashier = Session(UserRole.Cashier, canCloseCashDrawer: true, canCloseDailySales: false);
        Assert.True(cashier.CanCloseCashDrawer);
        Assert.False(cashier.CanCloseDailySales);

        var manager = Session(UserRole.Manager, canCloseCashDrawer: false, canCloseDailySales: true);
        Assert.False(manager.CanCloseCashDrawer);
        Assert.True(manager.CanCloseDailySales);
    }

    private static UserService UserServiceReturningMe(string meJson)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(meJson, Encoding.UTF8, "application/json")
        });
        return new UserService(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });
    }

    [Fact]
    public async Task CheckSessionStatus_RestoredManager_MeProfileRestoresGrantedCloseFlags()
    {
        // Verifier probe (S3): a JWT-restored Manager starts with both flags false; the startup
        // /me validation must restore the granted permissions into the session.
        var session = Session(UserRole.Manager, canCloseCashDrawer: false, canCloseDailySales: false);
        Assert.False(session.CanCloseCashDrawer);
        Assert.False(session.CanCloseDailySales);

        var service = UserServiceReturningMe("""
            { "id": 1, "cedula": "V-1", "name": "Usuario Test", "role": 2, "isActive": true,
              "canCloseCashDrawer": true, "canCloseDailySales": true }
            """);

        var isValid = await service.CheckSessionStatusAsync(session);

        Assert.True(isValid);
        Assert.True(session.CanCloseCashDrawer);
        Assert.True(session.CanCloseDailySales);
    }

    [Fact]
    public async Task CheckSessionStatus_RestoredCashier_MeProfileRestoresOnlyGrantedFlags()
    {
        var session = Session(UserRole.Cashier, canCloseCashDrawer: false, canCloseDailySales: false);

        var service = UserServiceReturningMe("""
            { "id": 1, "cedula": "V-1", "name": "Usuario Test", "role": 1, "isActive": true,
              "canCloseCashDrawer": false, "canCloseDailySales": true }
            """);

        Assert.True(await service.CheckSessionStatusAsync(session));
        Assert.False(session.CanCloseCashDrawer);
        Assert.True(session.CanCloseDailySales);
    }

    [Fact]
    public async Task CheckSessionStatus_AdminProfile_ForcesCloseFlagsTrueEvenFromFalseDto()
    {
        var session = Session(UserRole.Admin, canCloseCashDrawer: false, canCloseDailySales: false);

        var service = UserServiceReturningMe("""
            { "id": 1, "cedula": "V-1", "name": "Root", "role": 3, "isActive": true,
              "canCloseCashDrawer": false, "canCloseDailySales": false }
            """);

        Assert.True(await service.CheckSessionStatusAsync(session));
        Assert.True(session.CanCloseCashDrawer);
        Assert.True(session.CanCloseDailySales);
    }

    [Fact]
    public async Task CheckSessionStatus_DriverProfile_ForcesCloseFlagsFalseEvenFromTrueDto()
    {
        var session = Session(UserRole.Driver, canCloseCashDrawer: true, canCloseDailySales: true);

        var service = UserServiceReturningMe("""
            { "id": 1, "cedula": "V-1", "name": "Conductor", "role": 4, "isActive": true,
              "canCloseCashDrawer": true, "canCloseDailySales": true }
            """);

        Assert.True(await service.CheckSessionStatusAsync(session));
        Assert.False(session.CanCloseCashDrawer);
        Assert.False(session.CanCloseDailySales);
    }

    [Fact]
    public void UserEditor_NewManagerCashier_DefaultFalseAndEditable_AdminLocksTrue_DriverLocksFalse()
    {
        var vm = NewUsersViewModel(Session(UserRole.Admin));

        vm.NewUserCommand.Execute(null);
        Assert.Equal(UserRole.Cashier, vm.Role);
        Assert.False(vm.CanCloseCashDrawer);
        Assert.False(vm.CanCloseDailySales);
        Assert.True(vm.CanEditClosePermissions);

        vm.Role = UserRole.Manager;
        Assert.False(vm.CanCloseCashDrawer);
        Assert.False(vm.CanCloseDailySales);
        Assert.True(vm.CanEditClosePermissions);

        vm.CanCloseCashDrawer = true;
        vm.CanCloseDailySales = true;
        Assert.True(vm.CanCloseCashDrawer);
        Assert.True(vm.CanCloseDailySales);

        vm.Role = UserRole.Admin;
        Assert.True(vm.CanCloseCashDrawer);
        Assert.True(vm.CanCloseDailySales);
        Assert.False(vm.CanEditClosePermissions);
        vm.CanCloseCashDrawer = false;
        vm.CanCloseDailySales = false;
        Assert.True(vm.CanCloseCashDrawer);
        Assert.True(vm.CanCloseDailySales);

        vm.Role = UserRole.Driver;
        Assert.False(vm.CanCloseCashDrawer);
        Assert.False(vm.CanCloseDailySales);
        Assert.False(vm.CanEditClosePermissions);
        vm.CanCloseCashDrawer = true;
        vm.CanCloseDailySales = true;
        Assert.False(vm.CanCloseCashDrawer);
        Assert.False(vm.CanCloseDailySales);

        vm.Role = UserRole.Cashier;
        Assert.True(vm.CanEditClosePermissions);
    }

    [Fact]
    public void UserEditor_SelectedUser_LoadsEffectiveClosePermissionsByRole()
    {
        var vm = NewUsersViewModel(Session(UserRole.Admin));

        vm.SelectedUser = new UserDto
        {
            Id = 2, Cedula = "V-2", Name = "Cajero", Role = UserRole.Cashier,
            CanCloseCashDrawer = true, CanCloseDailySales = true
        };
        Assert.True(vm.CanCloseCashDrawer);
        Assert.True(vm.CanCloseDailySales);

        vm.SelectedUser = new UserDto
        {
            Id = 3, Cedula = "V-3", Name = "Root", Role = UserRole.Admin,
            CanCloseCashDrawer = false, CanCloseDailySales = false
        };
        Assert.True(vm.CanCloseCashDrawer);
        Assert.True(vm.CanCloseDailySales);
        Assert.False(vm.CanEditClosePermissions);

        vm.SelectedUser = new UserDto
        {
            Id = 4, Cedula = "V-4", Name = "Conductor", Role = UserRole.Driver,
            CanCloseCashDrawer = true, CanCloseDailySales = true
        };
        Assert.False(vm.CanCloseCashDrawer);
        Assert.False(vm.CanCloseDailySales);
        Assert.False(vm.CanEditClosePermissions);
    }

    [Fact]
    public async Task LoadSessionAsync_NonAdmin_NeverFetchesHistoryOrPettyList()
    {
        var cash = new Mock<ICashDrawerService>();
        cash.Setup(s => s.GetActiveSessionAsync())
            .ReturnsAsync(new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Open });

        var vm = NewCashDrawerViewModel(cash, new Mock<IExchangeRateService>(), new Mock<IDialogService>(), Session(UserRole.Cashier));
        await vm.LoadSessionAsync();
        await vm.LoadPettyCashAsync();

        cash.Verify(s => s.GetHistoryAsync(It.IsAny<int>()), Times.Never);
        cash.Verify(s => s.GetPettyCashExpensesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        cash.Verify(s => s.GetCurrentBalanceLocalAsync(It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task LoadSessionAsync_NonAdmin_ClearsStalePettyCashCache()
    {
        var cash = new Mock<ICashDrawerService>();
        cash.Setup(s => s.GetActiveSessionAsync())
            .ReturnsAsync(new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Open });

        var vm = NewCashDrawerViewModel(cash, new Mock<IExchangeRateService>(), new Mock<IDialogService>(), Session(UserRole.Cashier));
        vm.PettyCashExpenses.Add(new PettyCashExpenseRowViewModel(new PettyCashExpenseClientDto
        {
            Id = 1,
            VoucherNumber = 1,
            SessionId = 3,
            Status = PettyCashStatusClient.Active,
            Concept = "Detergente",
            Beneficiary = "Limpieza",
            CreatedAtUtc = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc)
        }));
        Assert.Single(vm.PettyCashExpenses);

        await vm.LoadSessionAsync();

        Assert.Empty(vm.PettyCashExpenses);
        Assert.Equal(0, vm.PettyCashActiveCount);
        Assert.Equal(0m, vm.PettyCashPhysicalBalanceBsS);
        Assert.Equal(0m, vm.PettyCashPhysicalBalanceUsd);
    }

    [Fact]
    public async Task CloseCashDrawer_ManagerWithGrant_ForwardsNextOpeningFunds()
    {
        var cash = new Mock<ICashDrawerService>();
        cash.Setup(s => s.GetActiveSessionAsync())
            .ReturnsAsync(new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Open });
        cash.Setup(s => s.CloseSessionAsync(700m, 50m, 25.5m, 3, 100m, 10m))
            .ReturnsAsync(new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Closed });

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCashDrawerCloseDialogAsync(It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<bool>()))
            .ReturnsAsync(new CashDrawerCloseResult(700m, 25.5m));

        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);

        var vm = NewCashDrawerViewModel(cash, rate, dialog, Session(UserRole.Manager, canCloseCashDrawer: true));
        vm.ActiveSession = new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Open };
        vm.NextOpeningFundLocalText = "100";
        vm.NextOpeningFundUsdText = "10";

        await vm.CloseCashDrawerCommand.ExecuteAsync(null);

        // Non-Admin closers get a blind dialog: expected/available cash strip stays hidden.
        dialog.Verify(d => d.ShowCashDrawerCloseDialogAsync(
            It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<decimal?>(), false), Times.Once);
        cash.Verify(s => s.CloseSessionAsync(700m, 50m, 25.5m, 3, 100m, 10m), Times.Once);
    }

    [Fact]
    public async Task CloseCashDrawer_DialogResultFunds_WinOverVmTexts_SingleForward()
    {
        var cash = new Mock<ICashDrawerService>();
        cash.Setup(s => s.GetActiveSessionAsync())
            .ReturnsAsync(new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Open });
        cash.Setup(s => s.CloseSessionAsync(700m, 50m, 25.5m, 3, 250m, 5m))
            .ReturnsAsync(new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Closed });

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCashDrawerCloseDialogAsync(It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<bool>()))
            .ReturnsAsync(new CashDrawerCloseResult(700m, 25.5m, NextOpeningFundLocal: 250m, NextOpeningFundUsd: 5m));

        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);

        var vm = NewCashDrawerViewModel(cash, rate, dialog, Session(UserRole.Manager, canCloseCashDrawer: true));
        vm.ActiveSession = new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Open };
        // Stale VM fallback texts must not win over (or double-send with) the dialog result.
        vm.NextOpeningFundLocalText = "100";
        vm.NextOpeningFundUsdText = "10";

        await vm.CloseCashDrawerCommand.ExecuteAsync(null);

        cash.Verify(s => s.CloseSessionAsync(700m, 50m, 25.5m, 3, 250m, 5m), Times.Once);
        cash.Verify(s => s.CloseSessionAsync(
            It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<int?>(),
            It.IsAny<decimal?>(), It.IsAny<decimal?>()), Times.Once);
    }

    [Fact]
    public async Task CloseCashDrawer_ManagerRole_UsesManualDialogAndClosesSession()
    {
        var cash = new Mock<ICashDrawerService>();
        cash.Setup(s => s.GetActiveSessionAsync())
            .ReturnsAsync(new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Open });
        cash.Setup(s => s.CloseSessionAsync(700m, 50m, null, 3, null, null))
            .ReturnsAsync(new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Closed });
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCashDrawerCloseDialogAsync(50m, 0m, null, false))
            .ReturnsAsync(new CashDrawerCloseResult(700m, null));
        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);

        var vm = NewCashDrawerViewModel(cash, rate, dialog, Session(UserRole.Manager));
        vm.ActiveSession = new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Open };

        await vm.CloseCashDrawerCommand.ExecuteAsync(null);

        dialog.Verify(d => d.ShowWarning("Cierre de Caja", It.IsAny<string>()), Times.Never);
        dialog.Verify(d => d.ShowCashDrawerCloseDialogAsync(50m, 0m, null, false), Times.Once);
        cash.Verify(s => s.CloseSessionAsync(700m, 50m, null, 3, null, null), Times.Once);
    }

    private static (DailyClosureViewModel Vm, Mock<IDailyClosureClientService> Closure, Mock<IDialogService> Dialog)
        NewDailyViewModel(UserSession session)
    {
        var closure = new Mock<IDailyClosureClientService>();
        closure.Setup(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()))
            .ReturnsAsync(new List<ExpectedTotalDto>
            {
                new() { PaymentMethodId = 1, PaymentMethodName = "Efectivo", ExpectedAmountBsS = 500m }
            });
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        var vm = new DailyClosureViewModel(closure.Object, dialog.Object, session, new Mock<IFilePickerDialog>().Object);
        return (vm, closure, dialog);
    }

    [Fact]
    public async Task ConfirmClosure_ManagerWithDailyGrant_ForwardsNextOpeningFunds()
    {
        var (vm, closure, _) = NewDailyViewModel(Session(UserRole.Manager, canCloseDailySales: true));
        closure.Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(new DailyClosureDto { Id = 9 });

        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = 500m;
        vm.NextOpeningFundLocalText = "250";
        vm.NextOpeningFundUsdText = "5";

        Assert.True(vm.CanConfirmClosure);
        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        closure.Verify(s => s.CreateClosureAsync(It.Is<CreateClosureRequest>(r =>
            r.NextOpeningFundLocal == 250m && r.NextOpeningFundUsd == 5m), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task ConfirmClosure_CashierWithoutDailyGrant_BlockedWithPermissionMessage()
    {
        var (vm, closure, dialog) = NewDailyViewModel(Session(UserRole.Cashier));

        // Model A (S3 advisory): without the grant, LoadExpectedTotals skips the server call.
        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        closure.Verify(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()), Times.Never);
        closure.Verify(s => s.GetCurrentShiftPaymentMethodsAsync(It.IsAny<CancellationToken>()), Times.Never);
        vm.DetailRows.Add(new ClosureDetailRow(1, "Efectivo", 500m, () => { }));
        vm.DetailRows[0].ActualAmountBsS = 500m;

        Assert.False(vm.CanConfirmClosure);
        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        dialog.Verify(d => d.ShowWarning("Advertencia", It.Is<string>(m => m.Contains("permiso"))), Times.Once);
        closure.Verify(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task LoadExpectedTotals_WithoutDailyGrant_FlagsNoticeAndClearsStaleState()
    {
        var (vm, closure, _) = NewDailyViewModel(Session(UserRole.Cashier));
        vm.DetailRows.Add(new ClosureDetailRow(1, "Efectivo", 500m, () => { }));
        vm.NextOpeningFundLocalText = "100";
        vm.NextOpeningFundUsdText = "5";

        Assert.True(vm.IsDailyClosurePermissionDenied);
        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);

        Assert.True(vm.IsDailyClosurePermissionDenied);
        Assert.Empty(vm.DetailRows);
        Assert.Equal(string.Empty, vm.NextOpeningFundLocalText);
        Assert.Equal(string.Empty, vm.NextOpeningFundUsdText);
        closure.Verify(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()), Times.Never);
        closure.Verify(s => s.GetCurrentShiftPaymentMethodsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void LoggedOutSession_FailsClosedForDailyClosure()
    {
        var (vm, _, _) = NewDailyViewModel(new UserSession());
        Assert.True(vm.IsDailyClosurePermissionDenied);
        Assert.False(vm.CanConfirmClosure);
    }

    [Fact]
    public async Task ConfirmClosure_Admin_LoadsBreakdownByClosureIdFromPost_AndClearsFunds()
    {
        var (vm, closure, _) = NewDailyViewModel(Session(UserRole.Admin));
        closure.Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(new DailyClosureDto { ClosureId = 9 });
        closure.Setup(s => s.GetCashierBreakdownAsync(9, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SampleBreakdown());

        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);
        vm.DetailRows[0].ActualAmountBsS = 500m;
        vm.NextOpeningFundLocalText = "250";
        vm.NextOpeningFundUsdText = "5";

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        closure.Verify(s => s.GetCashierBreakdownAsync(9, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Single(vm.CashierBreakdownRows);
        Assert.True(vm.HasCashierBreakdown);
        Assert.Equal(string.Empty, vm.NextOpeningFundLocalText);
        Assert.Equal(string.Empty, vm.NextOpeningFundUsdText);
    }

    private static DailyClosureCashierBreakdownClientDto SampleBreakdown() => new()
    {
        ClosureId = 9,
        ClosureDate = new DateTime(2026, 12, 15),
        WindowStartUtc = new DateTime(2026, 12, 15, 8, 0, 0, DateTimeKind.Utc),
        WindowEndUtc = new DateTime(2026, 12, 15, 20, 0, 0, DateTimeKind.Utc),
        Users = new List<DailyClosureCashierBreakdownUserClientDto>
        {
            new()
            {
                UserId = 7, CashierName = "Cajero Uno", CashierCedula = "V-7", SalesCount = 3,
                GrossSalesLocal = 1000m, GrossSalesUsd = 20m,
                CollectionsLocal = 200m, CollectionsUsd = 4m,
                ReturnsCount = 1, ReturnsLocal = 100m, ReturnsUsd = 2m,
                PettyCashLocal = 50m, PettyCashUsd = 1m,
                NetExpectedLocal = 1050m, NetExpectedUsd = 21m
            }
        },
        Unattributed = new DailyClosureCashierBreakdownUserClientDto
        {
            CashierName = "Sin atribuir", SalesCount = 1,
            GrossSalesLocal = 100m, NetExpectedLocal = 100m
        },
        StoreGrandTotal = new DailyClosureCashierBreakdownTotalsClientDto
        {
            SalesCount = 4, GrossSalesLocal = 1100m, GrossSalesUsd = 22m,
            CollectionsLocal = 200m, CollectionsUsd = 4m,
            ReturnsLocal = 100m, ReturnsUsd = 2m,
            PettyCashLocal = 50m, PettyCashUsd = 1m,
            NetExpectedLocal = 1150m, NetExpectedUsd = 23m
        }
    };

    [Fact]
    public async Task LoadCashierBreakdown_Admin_LoadsRowsUnattributedAndStoreGrandTotal()
    {
        var (vm, closure, _) = NewDailyViewModel(Session(UserRole.Admin));
        closure.Setup(s => s.GetCashierBreakdownByDateAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SampleBreakdown());

        await vm.LoadCashierBreakdownCommand.ExecuteAsync(null);

        var row = Assert.Single(vm.CashierBreakdownRows);
        Assert.Equal("Cajero Uno", row.CashierName);
        Assert.Equal(1050m, row.NetExpectedLocal);
        Assert.Equal(21m, row.NetExpectedUsd);
        Assert.True(vm.HasCashierBreakdown);
        Assert.True(vm.HasUnattributedBreakdown);
        Assert.Equal("Sin atribuir", vm.UnattributedBreakdownRow!.CashierName);
        Assert.Equal(1150m, vm.CashierBreakdown!.StoreGrandTotal!.NetExpectedLocal);
        Assert.Equal(23m, vm.CashierBreakdown.StoreGrandTotal.NetExpectedUsd);
        Assert.NotEqual("—", vm.StoreGrandTotalLocalDisplay);
    }

    [Fact]
    public async Task LoadCashierBreakdown_NonAdmin_NeverCallsBreakdownEndpoints()
    {
        var (vm, closure, _) = NewDailyViewModel(Session(UserRole.Cashier, canCloseDailySales: true));

        Assert.False(vm.CanViewCashierBreakdown);
        await vm.LoadCashierBreakdownCommand.ExecuteAsync(null);

        closure.Verify(s => s.GetCashierBreakdownAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        closure.Verify(s => s.GetCashierBreakdownByDateAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(vm.CashierBreakdownRows);
    }

    [Fact]
    public async Task DailyClosureClient_BreakdownEndpoints_ParseUnattributedAndStoreGrandTotal()
    {
        const string json = """
            {
              "closureId": 9,
              "closureDate": "2026-12-15T00:00:00Z",
              "windowStartUtc": "2026-12-15T08:00:00Z",
              "windowEndUtc": "2026-12-15T20:00:00Z",
              "users": [
                { "userId": 7, "cashierName": "Cajero Uno", "cashierCedula": "V-7", "salesCount": 3,
                  "grossSalesLocal": 1000, "grossSalesUsd": 20, "collectionsLocal": 200, "collectionsUsd": 4,
                  "returnsCount": 1, "returnsLocal": 100, "returnsUsd": 2,
                  "pettyCashLocal": 50, "pettyCashUsd": 1,
                  "netExpectedLocal": 1050, "netExpectedUsd": 21, "methodBreakdown": [] }
              ],
              "unattributed": { "cashierName": "Sin atribuir", "salesCount": 1,
                "grossSalesLocal": 100, "grossSalesUsd": 0, "collectionsLocal": 0, "collectionsUsd": 0,
                "returnsCount": 0, "returnsLocal": 0, "returnsUsd": 0,
                "pettyCashLocal": 0, "pettyCashUsd": 0,
                "netExpectedLocal": 100, "netExpectedUsd": 0, "methodBreakdown": [] },
              "storeGrandTotal": { "salesCount": 4, "grossSalesLocal": 1100, "grossSalesUsd": 22,
                "collectionsLocal": 200, "collectionsUsd": 4, "returnsCount": 1,
                "returnsLocal": 100, "returnsUsd": 2, "pettyCashLocal": 50, "pettyCashUsd": 1,
                "netExpectedLocal": 1150, "netExpectedUsd": 23, "methodBreakdown": [] }
            }
            """;

        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        var service = new DailyClosureClientService(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        var byDate = await service.GetCashierBreakdownByDateAsync(new DateTime(2026, 12, 15));
        Assert.Equal("/api/dailyclosure/by-date/cashier-breakdown", handler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Equal("?date=2026-12-15", handler.LastRequest.RequestUri.Query);
        Assert.Equal(1050m, Assert.Single(byDate!.Users).NetExpectedLocal);
        Assert.Equal("Sin atribuir", byDate.Unattributed!.CashierName);
        Assert.Equal(1150m, byDate.StoreGrandTotal!.NetExpectedLocal);

        var byId = await service.GetCashierBreakdownAsync(9);
        Assert.Equal("/api/dailyclosure/9/cashier-breakdown", handler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Equal(9, byId!.ClosureId);
    }

    [Fact]
    public async Task DailyClosureClient_CreateClosure_ParsesClosureIdFromShiftResult()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"closureId":9,"cashierName":"Cajero Uno"}""", Encoding.UTF8, "application/json")
        });
        var service = new DailyClosureClientService(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        var dto = await service.CreateClosureAsync(new CreateClosureRequest());

        Assert.Equal(9, dto.ClosureId);
        Assert.Equal(0, dto.Id);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(_responder(request));
        }
    }
}
