using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;
using CashDrawerSessionDto = Desktop.Client.Services.CashDrawerSessionDto;
using CashDrawerViewModel = Desktop.Client.ViewModels.CashDrawerViewModel;
using CashTransactionDto = Desktop.Client.Services.CashTransactionDto;
using IExchangeRateService = Desktop.Client.Services.IExchangeRateService;
using UserSession = Desktop.Client.Services.UserSession;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 21 (S6): lean cash-drawer reads. The header projection must expose only the session
/// identity/rate, the active-session payload must carry at most 30 recent physical rows plus
/// full-session totals, and the desktop view model must consume those totals.
/// </summary>
public class Lote21CashDrawerLeanReadsTests
{
    [Fact]
    public void ActiveSessionHeaderDto_ExposesOnlyHeaderColumns()
    {
        var properties = typeof(CashDrawerSessionHeaderDto)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[]
            {
                "CashLockedAtUtc",
                "CashLockedByName",
                "CashLockedByUserId",
                "Id",
                "IsCashOperationsLocked",
                "IsSalesLocked",
                "OpenedAt",
                "OpeningBalanceLocal",
                "OpeningBalanceUsd",
                "OpeningExchangeRate",
                "SalesLockedAtUtc",
                "SalesLockedByName",
                "SalesLockedByUserId",
                "Status"
            },
            properties);
    }

    [Fact]
    public async Task GetActiveSessionHeaderAsync_ReturnsOpenSessionHeader()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = new CashDrawerService(context);
        var session = await service.OpenSessionAsync(1000m, 36.5m);
        context.ChangeTracker.Clear();

        var header = await service.GetActiveSessionHeaderAsync();

        Assert.NotNull(header);
        Assert.Equal(session.Id, header!.Id);
        Assert.Equal(CashDrawerStatus.Open, header.Status);
        Assert.Equal(36.5m, header.OpeningExchangeRate);
        Assert.Equal(1000m, header.OpeningBalanceLocal);
        Assert.Equal(0m, header.OpeningBalanceUsd);
        Assert.NotEqual(default, header.OpenedAt);
        // The header is a projection: it must not materialize/track session or ledger entities.
        Assert.Empty(context.ChangeTracker.Entries());
    }

    [Fact]
    public async Task GetActiveSessionWithTransactionsAsync_ReturnsOnlyRecentRowsAndFullSessionTotals()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = new CashDrawerService(context);
        var session = await service.OpenSessionAsync(1000m, 50m);

        for (int index = 0; index < 35; index++)
        {
            await service.AddTransactionAsync(
                session.Id,
                CashTransactionType.Income,
                CashTransactionSource.SalePayment,
                amountLocal: 10m,
                amountUsd: 0.2m,
                exchangeRate: 50m,
                description: $"Venta {index}",
                isPhysicalCash: true);
        }

        await service.AddTransactionAsync(
            session.Id,
            CashTransactionType.Expense,
            CashTransactionSource.CashOut,
            amountLocal: 25m,
            amountUsd: 0.5m,
            exchangeRate: 50m,
            description: "Retiro",
            isPhysicalCash: true);

        var payload = await service.GetActiveSessionWithTransactionsAsync();

        Assert.NotNull(payload);
        Assert.Equal(30, payload!.Transactions.Count);
        Assert.Equal(350m, payload.TotalPhysicalIncomeLocal);
        Assert.Equal(25m, payload.TotalPhysicalExpenseLocal);

        var ordered = payload.Transactions.Select(t => t.TransactionTime).ToList();
        Assert.Equal(ordered.OrderByDescending(value => value), ordered);
    }

    [Fact]
    public async Task GetActiveSessionWithTransactionsAsync_ExcludesOpeningIncomeAndClosingExpenseFromTotals()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = new CashDrawerService(context);
        var session = await service.OpenSessionAsync(900m, 50m);
        await service.AddTransactionAsync(
            session.Id,
            CashTransactionType.Income,
            CashTransactionSource.CashIn,
            amountLocal: 40m,
            amountUsd: 0.8m,
            exchangeRate: 50m,
            description: "Ingreso manual");
        // 22A-S3: el cierre manual con actividad exige su Reporte Z.
        context.DailyClosures.Add(new DailyClosure
        {
            SessionId = session.Id,
            ClosureDate = DateTime.UtcNow,
            ExchangeRate = 50m
        });
        await context.SaveChangesAsync();
        await service.CloseSessionAsync(940m, 50m);

        var payload = await service.GetActiveSessionWithTransactionsAsync();

        Assert.Null(payload);
    }

    [Fact]
    public async Task Controller_Cashier_UsesHeaderWithoutLoadingLedgerOrBalances()
    {
        var openedAt = new DateTime(2026, 12, 9, 12, 30, 0, DateTimeKind.Utc);
        var drawer = new Mock<ICashDrawerService>();
        drawer.Setup(service => service.GetActiveSessionHeaderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionHeaderDto
            {
                Id = 7,
                OpenedAt = openedAt,
                Status = CashDrawerStatus.Open,
                OpeningBalanceLocal = 1000m,
                OpeningBalanceUsd = 20m,
                OpeningExchangeRate = 36.5m
            });

        var controller = CreateController(drawer.Object, UserRole.Cashier, "Cashier");

        var result = await controller.GetActiveSessionAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<CashDrawerSessionResponseDto>(ok.Value);
        Assert.Equal(7, payload.Id);
        Assert.Equal(36.5m, payload.OpeningExchangeRate);
        Assert.Equal(openedAt, payload.OpenedAt);
        // Model A (S1): non-Admin lean payload never exposes opening funds or the ledger.
        Assert.Equal(0m, payload.OpeningBalanceLocal);
        Assert.Equal(0m, payload.OpeningBalanceUsd);
        Assert.NotEqual(default, payload.OpenedAtLocal);
        Assert.Equal(
            TimeZoneInfo.ConvertTimeFromUtc(openedAt, Core.Helpers.TimeZoneHelper.GetVenezuelaTimeZone()),
            payload.OpenedAtLocal);
        Assert.Null(payload.ClosingBalanceLocal);
        Assert.Null(payload.ClosingBalanceUsd);
        Assert.Null(payload.CurrencySummaries);
        Assert.Null(payload.PhysicalMethodBalances);
        Assert.Null(payload.Transactions);
        Assert.Equal(0m, payload.TotalPhysicalIncomeLocal);
        drawer.Verify(service => service.GetActiveSessionWithTransactionsAsync(It.IsAny<CancellationToken>()), Times.Never);
        drawer.Verify(service => service.GetActiveSessionHeaderAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Controller_Admin_PreservesServerTotalsFromTheActivePayload()
    {
        var drawer = new Mock<ICashDrawerService>();
        drawer.Setup(service => service.GetActiveSessionWithTransactionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto
            {
                Id = 9,
                Status = CashDrawerStatus.Open,
                OpeningExchangeRate = 40m,
                TotalPhysicalIncomeLocal = 800m,
                TotalPhysicalExpenseLocal = 120m
            });

        var controller = CreateController(drawer.Object, UserRole.Admin, "Admin");

        var result = await controller.GetActiveSessionAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<CashDrawerSessionResponseDto>(ok.Value);
        Assert.Equal(800m, payload.TotalPhysicalIncomeLocal);
        Assert.Equal(120m, payload.TotalPhysicalExpenseLocal);
        drawer.Verify(service => service.GetActiveSessionHeaderAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CashDrawerViewModel_PrefersServerTotalsOverRecentRows()
    {
        var session = new CashDrawerSessionDto
        {
            Id = 3,
            Status = Desktop.Client.Services.CashDrawerStatus.Open,
            TotalPhysicalIncomeLocal = 900m,
            TotalPhysicalExpenseLocal = 150m,
            Transactions = new List<CashTransactionDto>
            {
                new() { AmountLocal = 10m, Type = Desktop.Client.Services.CashTransactionType.Income, Source = Desktop.Client.Services.CashTransactionSource.SalePayment }
            }
        };

        var viewModel = await CreateViewModelAsync(session);

        Assert.Equal(900m, viewModel.TotalIncomeBsS);
        Assert.Equal(150m, viewModel.TotalExpenseBsS);
    }

    [Fact]
    public async Task CashDrawerViewModel_FallsBackToRowsForLegacyPayloadsWithoutTotals()
    {
        var session = new CashDrawerSessionDto
        {
            Id = 3,
            Status = Desktop.Client.Services.CashDrawerStatus.Open,
            Transactions = new List<CashTransactionDto>
            {
                new() { AmountLocal = 500m, Type = Desktop.Client.Services.CashTransactionType.Income, Source = Desktop.Client.Services.CashTransactionSource.SalePayment, IsPhysicalCash = true },
                new() { AmountLocal = 100m, Type = Desktop.Client.Services.CashTransactionType.Expense, Source = Desktop.Client.Services.CashTransactionSource.CashOut, IsPhysicalCash = true }
            }
        };

        var viewModel = await CreateViewModelAsync(session);

        Assert.Equal(500m, viewModel.TotalIncomeBsS);
        Assert.Equal(100m, viewModel.TotalExpenseBsS);
    }

    private static async Task<CashDrawerViewModel> CreateViewModelAsync(CashDrawerSessionDto session)
    {
        var drawer = new Mock<Desktop.Client.Services.ICashDrawerService>();
        drawer.Setup(service => service.GetActiveSessionAsync()).ReturnsAsync(session);
        drawer.Setup(service => service.GetHistoryAsync(It.IsAny<int>()))
            .ReturnsAsync(new List<CashTransactionDto>());

        var exchangeRate = new Mock<IExchangeRateService>();
        exchangeRate.SetupGet(service => service.CurrentRate).Returns(36.5m);

        var userSession = new UserSession();
        userSession.SetUser(new Core.DTOs.UserDto { Id = 1, Name = "Cajero", Role = UserRole.Cashier });

        var viewModel = new CashDrawerViewModel(drawer.Object, exchangeRate.Object, userSession: userSession);
        await viewModel.LoadSessionAsync();
        return viewModel;
    }

    private static CashDrawerController CreateController(
        Sales.Module.Interfaces.ICashDrawerService cashDrawerService,
        UserRole role,
        string claimRole)
    {
        var salesDb = TestDatabaseFactory.CreateSalesDbContext();
        var inventoryDb = TestDatabaseFactory.CreateInventoryDbContext();
        var settings = Mock.Of<ISystemSettingsService>();
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(user => user.UserId).Returns("42");
        currentUser.SetupGet(user => user.UserRole).Returns(role);
        var coordinator = new CashAdvanceCoordinator(
            salesDb,
            Mock.Of<ISalesService>(),
            cashDrawerService,
            settings);

        var controller = ControllerFactory.CreateCashDrawerController(
            cashDrawerService,
            settings,
            salesDb,
            currentUser.Object,
            inventoryDb,
            coordinator);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, "42"),
                    new Claim(ClaimTypes.Role, claimRole)
                }, "mock"))
            }
        };
        return controller;
    }
}
