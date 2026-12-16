using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class MainViewModelSessionResetTests
{
    [Fact]
    public async Task AdminLogout_ThenCashierLogin_ResetsLoadedViewModels_AndRefreshesRoleDerivedState()
    {
        var session = new UserSession();
        session.SetUser(
            new UserDto { Id = 1, Name = "Admin", Cedula = "V-00000000", Role = UserRole.Admin, IsActive = true },
            "admin-jwt");

        var salesService = new Mock<ISalesService>();
        salesService
            .Setup(s => s.GetSalesHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((new List<SaleHistoryDto>
            {
                new()
                {
                    Id = 1,
                    InvoiceNumber = 1001,
                    CashierName = "Admin",
                    Date = DateTime.Now,
                    FinalPaidAmountBsS = 100m,
                    TotalBsS = 100m
                }
            }, 1));

        var historyVm = new SalesHistoryViewModel(salesService.Object, action => action(), userSession: session);
        WeakReferenceMessenger.Default.UnregisterAll(historyVm);

        var cashDrawerService = new Mock<ICashDrawerService>();
        cashDrawerService.Setup(s => s.GetActiveSessionAsync()).ReturnsAsync(new CashDrawerSessionDto
        {
            Id = 7,
            Transactions = new List<CashTransactionDto>
            {
                new()
                {
                    Id = 1,
                    Description = "Venta",
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.SalePayment,
                    IsPhysicalCash = true,
                    AmountLocal = 50m,
                    TransactionTimeLocal = DateTime.Now
                }
            },
            TotalPhysicalIncomeLocal = 50m,
            TotalPhysicalExpenseLocal = 0m,
            PhysicalMethodBalances = new List<PhysicalMethodBalanceClientDto>()
        });
        cashDrawerService.Setup(s => s.GetHistoryAsync(It.IsAny<int>()))
            .ReturnsAsync(new List<CashTransactionDto>
            {
                new()
                {
                    Id = 2,
                    Description = "Venta histórica",
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.SalePayment,
                    IsPhysicalCash = true,
                    AmountLocal = 25m,
                    TransactionTimeLocal = DateTime.Now
                }
            });
        cashDrawerService.Setup(s => s.GetCurrentBalanceLocalAsync(It.IsAny<int>()))
            .ReturnsAsync(50m);

        var exchangeRateService = new Mock<IExchangeRateService>();
        exchangeRateService.SetupGet(r => r.CurrentRate).Returns(60m);

        var cashDrawerVm = new CashDrawerViewModel(
            cashDrawerService.Object,
            exchangeRateService.Object,
            userSession: session);
        WeakReferenceMessenger.Default.UnregisterAll(cashDrawerVm);

        using var mainVm = new MainViewModel(
            session,
            null,
            null,
            null,
            historyVm,
            null,
            null,
            null,
            null,
            cashDrawerVm,
            null,
            null,
            null);

        await historyVm.EnsureLoadedAsync();
        await cashDrawerVm.LoadSessionAsync();

        historyVm.CurrentPage = 2;
        historyVm.CashierFilterText = "Admin";
        historyVm.HideTestTransactions = true;
        historyVm.DraftCashierFilterText = "admin";
        historyVm.DraftHideTestTransactions = true;
        historyVm.OpenFilterFlyoutCommand.Execute(null);
        cashDrawerVm.SearchText = "Venta";
        cashDrawerVm.OpeningBalanceLocalText = "15";

        Assert.Single(historyVm.Sales);
        Assert.True(HasLoaded(historyVm));
        Assert.NotNull(cashDrawerVm.ActiveSession);
        Assert.NotEmpty(cashDrawerVm.RecentIncomes);
        Assert.NotEmpty(cashDrawerVm.OrderedTransactions);
        Assert.Equal(50m, cashDrawerVm.CurrentBalanceBsS);
        Assert.True(cashDrawerVm.IsAdmin);
        Assert.True(cashDrawerVm.CanViewTheoreticalBalance);
        Assert.True(cashDrawerVm.CanViewCashMovements);

        mainVm.LogoutCommand.Execute(null);

        Assert.False(session.IsLoggedIn);
        Assert.False(HasLoaded(historyVm));
        Assert.Empty(historyVm.Sales);
        Assert.Null(historyVm.SelectedSale);
        Assert.Equal(string.Empty, historyVm.SearchText);
        Assert.Equal(string.Empty, historyVm.CashierFilterText);
        Assert.False(historyVm.HideTestTransactions);
        Assert.Equal(string.Empty, historyVm.DraftCashierFilterText);
        Assert.False(historyVm.DraftHideTestTransactions);
        Assert.False(historyVm.IsFilterFlyoutOpen);
        Assert.Equal(1, historyVm.CurrentPage);
        Assert.Equal(0, historyVm.TotalItems);

        Assert.Null(cashDrawerVm.ActiveSession);
        Assert.Empty(cashDrawerVm.RecentIncomes);
        Assert.Empty(cashDrawerVm.OrderedTransactions);
        Assert.Empty(cashDrawerVm.PhysicalMethodBalances);
        Assert.Empty(cashDrawerVm.CurrencySummaries);
        Assert.Empty(cashDrawerVm.PettyCashExpenses);
        Assert.Equal(string.Empty, cashDrawerVm.SearchText);
        Assert.Equal(0m, cashDrawerVm.CurrentBalanceBsS);
        Assert.Equal("0", cashDrawerVm.OpeningBalanceLocalText);
        Assert.False(cashDrawerVm.IsAdmin);
        Assert.False(cashDrawerVm.CanViewTheoreticalBalance);
        Assert.False(cashDrawerVm.CanViewCashMovements);

        session.SetUser(
            new UserDto { Id = 2, Name = "Cajero", Cedula = "V-2", Role = UserRole.Cashier, IsActive = true },
            "cashier-jwt");

        Assert.False(cashDrawerVm.IsAdmin);
        Assert.False(cashDrawerVm.CanViewTheoreticalBalance);
        Assert.False(cashDrawerVm.CanViewCashMovements);
        Assert.Null(cashDrawerVm.ActiveSession);
        Assert.Empty(cashDrawerVm.RecentIncomes);
        Assert.False(HasLoaded(historyVm));
        Assert.Empty(historyVm.Sales);

        await historyVm.EnsureLoadedAsync();

        salesService.Verify(
            s => s.GetSalesHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        Assert.Single(historyVm.Sales);
    }

    private static bool HasLoaded(SalesHistoryViewModel viewModel)
        => (bool)(typeof(SalesHistoryViewModel)
            .GetField("_hasLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(viewModel) ?? true);
}
