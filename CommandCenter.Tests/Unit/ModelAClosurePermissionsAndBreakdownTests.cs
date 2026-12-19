using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Core.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Model A (S1-S5): Admin-only cash visibility, independent per-user close permissions,
/// next-shift opening funds, and the Admin-only per-cashier breakdown tie-out.
/// </summary>
public class ModelAClosurePermissionsAndBreakdownTests
{
    private const int CashierId = 21;

    // ------------------------------------------------------------------ helpers

    private static void AttachPrincipal(ControllerBase controller, int userId, string role)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                    new Claim(ClaimTypes.Role, role)
                }, "mock"))
            }
        };
    }

    private static Mock<ICurrentUserService> CurrentUser(int userId, UserRole role)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(user => user.UserId).Returns(userId.ToString());
        currentUser.SetupGet(user => user.UserRole).Returns(role);
        return currentUser;
    }

    private static UserDto UserWithFlags(UserRole role, bool canCloseCashDrawer, bool canCloseDailySales, bool isActive = true)
        => new()
        {
            Id = CashierId,
            Cedula = "V-21000000",
            Name = "Operario",
            Role = role,
            IsActive = isActive,
            CanCloseCashDrawer = canCloseCashDrawer,
            CanCloseDailySales = canCloseDailySales
        };

    private static Mock<IUserService> UserServiceReturning(UserDto dto)
    {
        var userService = new Mock<IUserService>();
        userService
            .Setup(service => service.GetUserAsync(CashierId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(dto);
        return userService;
    }

    private static (CashDrawerController Controller, Mock<ICashDrawerService> Drawer) CreateCashDrawerController(
        Mock<ICashDrawerService> drawer,
        IUserService userService,
        UserRole role = UserRole.Cashier)
    {
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(60m);

        var controller = new CashDrawerController(
            drawer.Object,
            settings.Object,
            inventory.Object,
            userService,
            CurrentUser(CashierId, role).Object,
            new TimeZoneProvider(settings.Object),
            new CashAdvanceCoordinator(
                TestDatabaseFactory.CreateSalesDbContext(),
                new Mock<ISalesService>().Object,
                drawer.Object,
                settings.Object));
        AttachPrincipal(controller, CashierId, role.ToString());
        return (controller, drawer);
    }

    // Non-generic actions (CreateClosureAsync/CloseShiftAsync) return the result object itself.
    private static void AssertForbidden(ActionResult result)
    {
        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, objectResult.StatusCode);
    }

    // Generic actions expose the result through ActionResult<T>.Result.
    private static void AssertForbidden<T>(ActionResult<T> result)
    {
        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, objectResult.StatusCode);
    }

    // Unified closure control center (S8): legacy manual monetary close returns clean 409.
    private static void AssertLegacyCloseRetired<T>(ActionResult<T> result)
    {
        var conflict = Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(conflict.Value);
        Assert.Equal(CashDrawerController.LegacyCloseRetiredMessage, problem.Detail);
        Assert.Equal(CashDrawerController.LegacyCloseRetiredMessage, problem.Extensions["message"]);
    }

    private static void AssertAdminOnly(MethodInfo? method)
    {
        Assert.NotNull(method);
        var authorize = method!.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(authorize);
        Assert.Equal("Admin", authorize!.Roles);
    }

    // ------------------------------------------------------------------ S1 lean vs Admin

    [Fact]
    public async Task GetActiveSession_Manager_ReceivesLeanZeroedPayload()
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
        var (controller, _) = CreateCashDrawerController(drawer, Mock.Of<IUserService>(), UserRole.Manager);

        var result = await controller.GetActiveSessionAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<CashDrawerSessionResponseDto>(ok.Value);
        Assert.Equal(7, payload.Id);
        Assert.Equal(CashDrawerStatus.Open, payload.Status);
        Assert.Equal(openedAt, payload.OpenedAt);
        Assert.Equal(36.5m, payload.OpeningExchangeRate);
        Assert.Equal(0m, payload.OpeningBalanceLocal);
        Assert.Equal(0m, payload.OpeningBalanceUsd);
        Assert.Equal(0m, payload.TotalPhysicalIncomeLocal);
        Assert.Equal(0m, payload.TotalPhysicalExpenseLocal);
        Assert.Null(payload.ClosingBalanceLocal);
        Assert.Null(payload.ClosingBalanceUsd);
        Assert.Null(payload.CurrencySummaries);
        Assert.Null(payload.PhysicalMethodBalances);
        Assert.Null(payload.Transactions);
        drawer.Verify(service => service.GetActiveSessionWithTransactionsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetActiveSession_Admin_ReceivesFullPayload()
    {
        var drawer = new Mock<ICashDrawerService>();
        drawer.Setup(service => service.GetActiveSessionWithTransactionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto
            {
                Id = 9,
                Status = CashDrawerStatus.Open,
                OpeningBalanceLocal = 1000m,
                OpeningBalanceUsd = 20m,
                OpeningExchangeRate = 40m,
                TotalPhysicalIncomeLocal = 800m,
                TotalPhysicalExpenseLocal = 120m,
                Transactions = new List<CashTransactionResponseDto> { new() { Id = 1, AmountLocal = 800m } }
            });
        var (controller, _) = CreateCashDrawerController(drawer, Mock.Of<IUserService>(), UserRole.Admin);

        var result = await controller.GetActiveSessionAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<CashDrawerSessionResponseDto>(ok.Value);
        Assert.Equal(1000m, payload.OpeningBalanceLocal);
        Assert.Equal(20m, payload.OpeningBalanceUsd);
        Assert.Equal(800m, payload.TotalPhysicalIncomeLocal);
        Assert.Single(payload.Transactions);
        drawer.Verify(service => service.GetActiveSessionHeaderAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void SensitiveCashReads_AreAdminOnly()
    {
        AssertAdminOnly(typeof(CashDrawerController).GetMethod(nameof(CashDrawerController.GetHistoryAsync)));
        AssertAdminOnly(typeof(CashDrawerController).GetMethod(nameof(CashDrawerController.GetHistoryPagedAsync)));
        AssertAdminOnly(typeof(CashDrawerController).GetMethod(nameof(CashDrawerController.GetCurrentBalanceAsync)));
        AssertAdminOnly(typeof(CashDrawerController).GetMethod(nameof(CashDrawerController.GetPhysicalBalancesAsync)));
        AssertAdminOnly(typeof(CashDrawerController).GetMethod(nameof(CashDrawerController.GetPhysicalMethodBalancesAsync)));
        AssertAdminOnly(typeof(PettyCashController).GetMethod(nameof(PettyCashController.GetSessionExpensesAsync)));
    }

    // ------------------------------------------------------------------ S3 live permissions, independent toggles

    [Fact]
    public async Task CloseCashDrawer_CashierWithoutDrawerGrant_ReturnsRetired409AndNeverCloses()
    {
        var drawer = new Mock<ICashDrawerService>();
        var (controller, _) = CreateCashDrawerController(
            drawer,
            UserServiceReturning(UserWithFlags(UserRole.Cashier, canCloseCashDrawer: false, canCloseDailySales: true)).Object);

        var result = await controller.CloseSessionAsync(
            new CloseSessionRequest { ActualClosingBalanceLocal = 500m, CurrentExchangeRate = 60m },
            CancellationToken.None);

        AssertLegacyCloseRetired(result);
        drawer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CloseCashDrawer_CashierWithDrawerGrantOnly_ReturnsRetired409AndNeverCloses()
    {
        var drawer = new Mock<ICashDrawerService>();
        var (controller, _) = CreateCashDrawerController(
            drawer,
            UserServiceReturning(UserWithFlags(UserRole.Cashier, canCloseCashDrawer: true, canCloseDailySales: false)).Object);

        var result = await controller.CloseSessionAsync(
            new CloseSessionRequest { ActualClosingBalanceLocal = 500m, CurrentExchangeRate = 60m },
            CancellationToken.None);

        AssertLegacyCloseRetired(result);
        drawer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CloseCashDrawer_WithNextOpeningFund_IsRetiredAndNeverCallsService()
    {
        var drawer = new Mock<ICashDrawerService>();
        var (controller, _) = CreateCashDrawerController(
            drawer,
            UserServiceReturning(UserWithFlags(UserRole.Manager, canCloseCashDrawer: true, canCloseDailySales: false)).Object,
            UserRole.Manager);

        var result = await controller.CloseSessionAsync(
            new CloseSessionRequest
            {
                ActualClosingBalanceLocal = 500m,
                CurrentExchangeRate = 60m,
                NextOpeningFundLocal = 100m
            },
            CancellationToken.None);

        AssertLegacyCloseRetired(result);
        drawer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CloseCashDrawer_NegativeNextOpeningFund_IsRetired409()
    {
        var drawer = new Mock<ICashDrawerService>();
        var (controller, _) = CreateCashDrawerController(
            drawer,
            UserServiceReturning(UserWithFlags(UserRole.Admin, canCloseCashDrawer: true, canCloseDailySales: true)).Object,
            UserRole.Admin);

        var result = await controller.CloseSessionAsync(
            new CloseSessionRequest { ActualClosingBalanceLocal = 500m, CurrentExchangeRate = 60m, NextOpeningFundUsd = -1m },
            CancellationToken.None);

        AssertLegacyCloseRetired(result);
        drawer.VerifyNoOtherCalls();
    }

    private static (DailyClosureController Controller, Mock<IDailyClosureService> Service) CreateDailyClosureController(
        Mock<IDailyClosureService> service,
        IUserService userService,
        UserRole role = UserRole.Cashier)
    {
        var controller = new DailyClosureController(
            service.Object,
            CurrentUser(CashierId, role).Object,
            userService: userService);
        AttachPrincipal(controller, CashierId, role.ToString());
        controller.ControllerContext.HttpContext.Request.Headers["Idempotency-Key"] =
            "MODEL-A-" + Guid.NewGuid().ToString("N");
        return (controller, service);
    }

    private static CreateClosureRequest ValidClosureRequest()
        => new()
        {
            Details = new List<CreateClosureDetailRequest>
            {
                new() { PaymentMethodId = 1, ActualAmountBsS = 100m }
            }
        };

    [Fact]
    public async Task CloseSession_LegacyEndpointRetired_Returns409EvenForUnknownUserAndNeverCloses()
    {
        var drawer = new Mock<ICashDrawerService>();
        var users = new Mock<IUserService>();
        users.Setup(service => service.GetUserAsync(CashierId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((UserDto?)null);
        var (controller, _) = CreateCashDrawerController(drawer, users.Object, UserRole.Manager);

        var result = await controller.CloseSessionAsync(
            new CloseSessionRequest { ActualClosingBalanceLocal = 500m, CurrentExchangeRate = 60m },
            CancellationToken.None);

        AssertLegacyCloseRetired(result);
        drawer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetClosureByDate_UnknownUser_FailsClosed()
    {
        var service = new Mock<IDailyClosureService>();
        var users = new Mock<IUserService>();
        users.Setup(userService => userService.GetUserAsync(CashierId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((UserDto?)null);
        var (controller, _) = CreateDailyClosureController(service, users.Object, UserRole.Manager);

        var result = await controller.GetClosureByDateAsync("2026-12-10", CancellationToken.None);

        AssertForbidden(result);
        service.Verify(s => s.GetClosureByDateAsync(It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateDailyClosure_CashierWithoutDailyGrant_Returns403AndNeverCloses()
    {
        var service = new Mock<IDailyClosureService>();
        var (controller, _) = CreateDailyClosureController(
            service,
            UserServiceReturning(UserWithFlags(UserRole.Cashier, canCloseCashDrawer: true, canCloseDailySales: false)).Object);

        var result = await controller.CreateClosureAsync(ValidClosureRequest(), CancellationToken.None);

        AssertForbidden(result);
        service.Verify(s => s.CreateClosureFromCommandAsync(It.IsAny<CreateClosureCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateDailyClosure_WithDailyGrantOnly_SucceedsAndForwardsNextOpeningFund()
    {
        var service = new Mock<IDailyClosureService>();
        CreateClosureCommand? captured = null;
        service.Setup(s => s.CreateClosureFromCommandAsync(It.IsAny<CreateClosureCommand>(), It.IsAny<CancellationToken>()))
            .Callback<CreateClosureCommand, CancellationToken>((command, _) => captured = command)
            .ReturnsAsync(new CloseShiftResult(1, "Operario", "V-21000000", DateTime.UtcNow, 50m, new List<ShiftReportDetailResult>()));
        var (controller, _) = CreateDailyClosureController(
            service,
            UserServiceReturning(UserWithFlags(UserRole.Cashier, canCloseCashDrawer: false, canCloseDailySales: true)).Object);

        var request = ValidClosureRequest();
        request.NextOpeningFundLocal = 250m;
        request.NextOpeningFundUsd = 10m;
        var result = await controller.CreateClosureAsync(request, CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(captured);
        Assert.Equal(250m, captured!.NextOpeningFundLocal);
        Assert.Equal(10m, captured.NextOpeningFundUsd);
    }

    [Fact]
    public async Task CloseShift_CashierWithoutDailyGrant_Returns403AndNeverCloses()
    {
        var service = new Mock<IDailyClosureService>();
        var controller = new ShiftsController(
            service.Object,
            CurrentUser(CashierId, UserRole.Cashier).Object,
            userService: UserServiceReturning(UserWithFlags(UserRole.Cashier, canCloseCashDrawer: true, canCloseDailySales: false)).Object);
        AttachPrincipal(controller, CashierId, "Cashier");

        var result = await controller.CloseShiftAsync(
            new CloseShiftRequest
            {
                DeclaredAmounts = new List<DeclaredAmountDto> { new() { PaymentMethodId = 1, Amount = 100m } }
            },
            CancellationToken.None);

        AssertForbidden(result);
        service.Verify(s => s.CreateClosureFromCommandAsync(It.IsAny<CreateClosureCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExpectedTotals_CashierWithGrant_Returns403_AndAdminManagerReturnTotals()
    {
        var deniedService = new Mock<IDailyClosureService>();
        var (deniedController, _) = CreateDailyClosureController(
            deniedService,
            UserServiceReturning(UserWithFlags(UserRole.Cashier, canCloseCashDrawer: false, canCloseDailySales: true)).Object);
        var denied = await deniedController.GetExpectedTotalsAsync(new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc), CancellationToken.None);
        AssertForbidden(denied);
        deniedService.Verify(
            s => s.GetExpectedTotalsByPaymentMethodAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);

        foreach (var role in new[] { UserRole.Admin, UserRole.Manager })
        {
            var allowedService = new Mock<IDailyClosureService>();
            allowedService.Setup(s => s.GetExpectedTotalsByPaymentMethodAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<ExpectedTotalDto> { new() { PaymentMethodId = 1, PaymentMethodName = "Cash", ExpectedAmountBsS = 42m } });
            var (allowedController, _) = CreateDailyClosureController(
                allowedService,
                UserServiceReturning(UserWithFlags(role, canCloseCashDrawer: false, canCloseDailySales: false)).Object,
                role);
            var allowed = await allowedController.GetExpectedTotalsAsync(new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc), CancellationToken.None);
            var ok = Assert.IsType<OkObjectResult>(allowed.Result);
            Assert.NotNull(ok.Value);
        }
    }

    [Fact]
    public async Task ClosureByDate_CashierEvenWithDailyGrant_Returns403_AdminManagerAllowed()
    {
        var service = new Mock<IDailyClosureService>();
        var (controller, _) = CreateDailyClosureController(
            service,
            UserServiceReturning(UserWithFlags(UserRole.Cashier, canCloseCashDrawer: true, canCloseDailySales: true)).Object,
            UserRole.Cashier);

        var result = await controller.GetClosureByDateAsync("2026-12-10", CancellationToken.None);

        AssertForbidden(result);
        service.Verify(s => s.GetClosureByDateAsync(It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()), Times.Never);

        foreach (var role in new[] { UserRole.Admin, UserRole.Manager })
        {
            var allowedService = new Mock<IDailyClosureService>();
            allowedService.Setup(s => s.GetClosureByDateAsync(It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DailyClosureResponseDto(1, DateTime.UtcNow, null, 1m, 0m, 0m, 0m, null, new List<ClosureDetailResponseDto>()));
            var (allowedController, _) = CreateDailyClosureController(
                allowedService,
                UserServiceReturning(UserWithFlags(role, canCloseCashDrawer: false, canCloseDailySales: false)).Object,
                role);

            var allowed = await allowedController.GetClosureByDateAsync("2026-12-10", CancellationToken.None);

            Assert.IsType<OkObjectResult>(allowed.Result);
        }
    }

    [Fact]
    public void ClosureById_And_ByDate_AreRoleGated()
    {
        var byId = typeof(DailyClosureController).GetMethod(nameof(DailyClosureController.GetClosureAsync));
        var byDate = typeof(DailyClosureController).GetMethod(nameof(DailyClosureController.GetClosureByDateAsync));

        Assert.Equal("Admin,Manager", byId!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
        Assert.Equal(ClosureAuthorizationPolicy.ElevatedRoles, byDate!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
    }

    [Fact]
    public void UserDto_FromEntity_AdminAlwaysTrue_DriverAlwaysFalse()
    {
        var admin = UserDto.FromEntity(new User { Role = UserRole.Admin, CanCloseCashDrawer = false, CanCloseDailySales = false });
        Assert.True(admin.CanCloseCashDrawer);
        Assert.True(admin.CanCloseDailySales);

        var driver = UserDto.FromEntity(new User { Role = UserRole.Driver, CanCloseCashDrawer = true, CanCloseDailySales = true });
        Assert.False(driver.CanCloseCashDrawer);
        Assert.False(driver.CanCloseDailySales);

        var cashier = UserDto.FromEntity(new User { Role = UserRole.Cashier, CanCloseCashDrawer = true, CanCloseDailySales = false });
        Assert.True(cashier.CanCloseCashDrawer);
        Assert.False(cashier.CanCloseDailySales);
    }

    [Fact]
    public async Task CreateUser_WithSteeringFlags_NormalizesByRole()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = new UserService(context);

        var manager = await service.CreateUserAsync(new CreateUserDto
        {
            Cedula = "V-31000001",
            Name = "Gerente",
            Role = UserRole.Manager,
            CanCloseCashDrawer = true,
            CanCloseDailySales = false
        });
        Assert.True(manager.CanCloseCashDrawer);
        Assert.False(manager.CanCloseDailySales);

        var driver = await service.CreateUserAsync(new CreateUserDto
        {
            Cedula = "V-31000002",
            Name = "Conductor",
            Role = UserRole.Driver,
            CanCloseCashDrawer = true,
            CanCloseDailySales = true
        });
        Assert.False(driver.CanCloseCashDrawer);
        Assert.False(driver.CanCloseDailySales);
    }

    [Fact]
    public async Task UpdateUser_FlagChange_PersistsIndependentlyAndRotatesSecurityStamp()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = new UserService(context);
        var created = await service.CreateUserAsync(new CreateUserDto
        {
            Cedula = "V-31000003",
            Name = "Cajera",
            Role = UserRole.Cashier
        });
        var stampBefore = await context.Users.AsNoTracking().Where(u => u.Id == created.Id).Select(u => u.SecurityStamp).SingleAsync();

        var (updated, stampRotated) = await service.UpdateUserAsync(
            created.Id,
            new UpdateUserDto
            {
                Cedula = "V-31000003",
                Name = "Cajera",
                CanCloseCashDrawer = true
            },
            currentUserId: 1);

        Assert.True(updated.CanCloseCashDrawer);
        Assert.False(updated.CanCloseDailySales);
        Assert.True(stampRotated);
        var stampAfter = await context.Users.AsNoTracking().Where(u => u.Id == created.Id).Select(u => u.SecurityStamp).SingleAsync();
        Assert.NotEqual(stampBefore, stampAfter);
    }

    [Fact]
    public async Task CloseCashDrawer_AdminWithPersistedFalseFlags_ReceivesRetired409AndNeverCloses()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.Add(new User
        {
            Id = 99,
            Cedula = "V-99000000",
            Username = "V-99000000",
            Name = "Admin Conjunta",
            FullName = "Admin Conjunta",
            Role = UserRole.Admin,
            IsActive = true,
            CanCloseCashDrawer = false,
            CanCloseDailySales = false
        });
        await context.SaveChangesAsync();

        var drawer = new Mock<ICashDrawerService>();
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(60m);
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(user => user.UserId).Returns("99");
        currentUser.SetupGet(user => user.UserRole).Returns(UserRole.Admin);
        var controller = new CashDrawerController(
            drawer.Object,
            settings.Object,
            inventory.Object,
            new UserService(context),
            currentUser.Object,
            new TimeZoneProvider(settings.Object),
            new CashAdvanceCoordinator(
                TestDatabaseFactory.CreateSalesDbContext(),
                new Mock<ISalesService>().Object,
                drawer.Object,
                settings.Object));
        AttachPrincipal(controller, 99, "Admin");

        var result = await controller.CloseSessionAsync(
            new CloseSessionRequest { ActualClosingBalanceLocal = 500m, CurrentExchangeRate = 60m },
            CancellationToken.None);

        AssertLegacyCloseRetired(result);
        drawer.VerifyNoOtherCalls();
    }

    // ------------------------------------------------------------------ S2 next opening fund (service level)

    private static async Task<(Sales.Module.Data.SalesDbContext Context, CashDrawerService Service)> CreateDrawerWithMethodsAsync()
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        var cashMethod = await context.PaymentMethods.FirstOrDefaultAsync(method => method.Id == 1);
        if (cashMethod is null)
        {
            context.PaymentMethods.Add(new PaymentMethod
            {
                Id = 1,
                Name = "Efectivo BsS",
                IsCash = true,
                IsActive = true,
                DisplayOrder = 1,
                Currency = "Bs.S",
                IsDeleted = false
            });
        }
        else
        {
            cashMethod.Name = "Efectivo BsS";
            cashMethod.IsCash = true;
            cashMethod.Currency = "Bs.S";
            cashMethod.DisplayOrder = 1;
        }
        if (!await context.PaymentMethods.AnyAsync(method => method.Id == 91))
        {
            context.PaymentMethods.Add(new PaymentMethod
            {
                Id = 91,
                Name = "Efectivo USD",
                IsCash = true,
                IsActive = true,
                DisplayOrder = 2,
                Currency = "USD",
                IsDeleted = false
            });
        }

        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        return (context, new CashDrawerService(context));
    }

    [Fact]
    public async Task CloseSession_WithExplicitFund_OpensCleanNextSessionInSameOperation()
    {
        var (context, service) = await CreateDrawerWithMethodsAsync();
        using (context)
        {
            var opened = await service.OpenSessionAsync(1000m, 50m, openingBalanceUsd: 10m);

            var closed = await service.CloseSessionAsync(
                1000m, 50m, 10m, nextOpeningFundLocal: 200m, nextOpeningFundUsd: 7m);

            Assert.Equal(opened.Id, closed.Id);
            Assert.Equal(CashDrawerStatus.Closed, closed.Status);

            context.ChangeTracker.Clear();
            var next = await service.GetActiveSessionHeaderAsync();
            Assert.NotNull(next);
            Assert.NotEqual(opened.Id, next!.Id);
            Assert.Equal(200m, next.OpeningBalanceLocal);
            Assert.Equal(7m, next.OpeningBalanceUsd);

            var nextTransactions = await context.CashTransactions.AsNoTracking()
                .Where(transaction => transaction.SessionId == next.Id)
                .ToListAsync();
            Assert.All(nextTransactions, transaction =>
                Assert.Equal(CashTransactionSource.Opening, transaction.Source));
            Assert.Equal(0, await context.PettyCashExpenses.CountAsync(expense => expense.SessionId == next.Id));

            var usdRow = await context.CashDrawerSessionMethodBalances.AsNoTracking()
                .SingleAsync(row => row.CashDrawerSessionId == next.Id && row.PaymentMethodId == 91);
            Assert.Equal(7m, usdRow.OpeningAmount);
        }
    }

    [Fact]
    public async Task CloseSession_WithBothFundsNull_KeepsLegacyStayClosedBehavior()
    {
        var (context, service) = await CreateDrawerWithMethodsAsync();
        using (context)
        {
            var opened = await service.OpenSessionAsync(1000m, 50m);
            var closed = await service.CloseSessionAsync(1000m, 50m);
            Assert.Equal(CashDrawerStatus.Closed, closed.Status);
            Assert.Null(await service.GetActiveSessionHeaderAsync());
            Assert.Equal(1, await context.CashDrawerSessions.CountAsync(session => session.Id == opened.Id));
        }
    }

    [Fact]
    public async Task Rollover_WithExplicitFund_OverridesDeclaredCarryOver_AndLegacyKeepsCarryOver()
    {
        var (context, service) = await CreateDrawerWithMethodsAsync();
        using (context)
        {
            await service.OpenSessionAsync(1000m, 50m, openingBalanceUsd: 10m);
            await service.RolloverSessionAfterClosureAsync(
                50m,
                new Dictionary<int, decimal> { [1] = 900m },
                nextOpeningFundLocal: 300m,
                nextOpeningFundUsd: 3m);

            var withFund = await service.GetActiveSessionHeaderAsync();
            Assert.NotNull(withFund);
            Assert.Equal(300m, withFund!.OpeningBalanceLocal);
            Assert.Equal(3m, withFund.OpeningBalanceUsd);

            // Legacy 3-argument rollover (both funds null) never opens an explicit fund: the
            // next session carries the previous theoretical balances (300/3 here).
            await service.RolloverSessionAfterClosureAsync(
                50m,
                new Dictionary<int, decimal> { [1] = 300m });
            var legacy = await service.GetActiveSessionHeaderAsync();
            Assert.NotNull(legacy);
            Assert.Equal(300m, legacy!.OpeningBalanceLocal);
            Assert.Equal(3m, legacy.OpeningBalanceUsd);
        }
    }

    [Fact]
    public async Task Rollover_WithPartialExplicitFund_KeepsDeclaredCarryOverForUnspecifiedCurrency()
    {
        var (context, service) = await CreateDrawerWithMethodsAsync();
        using (context)
        {
            var opened = await service.OpenSessionAsync(1000m, 50m, openingBalanceUsd: 10m);
            context.DailyClosures.Add(new DailyClosure
            {
                Id = 901,
                ClosureDate = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc),
                ExchangeRate = 50m,
                SessionId = opened.Id,
                Details = new List<ClosureDetail>
                {
                    new()
                    {
                        PaymentMethodId = 1,
                        PaymentMethodName = "Efectivo BsS",
                        ExpectedAmountBsS = 1000m,
                        ActualAmountBsS = 900m,
                        DifferenceBsS = -100m
                    },
                    new()
                    {
                        PaymentMethodId = 91,
                        PaymentMethodName = "Efectivo USD",
                        ExpectedAmountBsS = 500m,
                        ActualAmountBsS = 200m,
                        DifferenceBsS = -300m
                    }
                }
            });
            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();

            // Only the local fund is overridden; the null USD side keeps the declared carry-over (4).
            await service.RolloverSessionAfterClosureAsync(
                50m,
                new Dictionary<int, decimal> { [1] = 900m, [91] = 4m },
                nextOpeningFundLocal: 300m,
                nextOpeningFundUsd: null);

            var withLocalFund = await service.GetActiveSessionHeaderAsync();
            Assert.NotNull(withLocalFund);
            Assert.Equal(300m, withLocalFund!.OpeningBalanceLocal);
            Assert.Equal(4m, withLocalFund.OpeningBalanceUsd);
            var rows = await context.CashDrawerSessionMethodBalances.AsNoTracking()
                .Where(row => row.CashDrawerSessionId == withLocalFund.Id)
                .ToListAsync();
            Assert.Equal(300m, rows.Single(row => row.PaymentMethodId == 1).OpeningAmount);
            Assert.Equal(4m, rows.Single(row => row.PaymentMethodId == 91).OpeningAmount);

            // Only the USD fund is overridden; the null local side keeps the carried local balance.
            await service.RolloverSessionAfterClosureAsync(
                50m,
                new Dictionary<int, decimal> { [1] = 300m, [91] = 4m },
                nextOpeningFundLocal: null,
                nextOpeningFundUsd: 3m);

            var withUsdFund = await service.GetActiveSessionHeaderAsync();
            Assert.NotNull(withUsdFund);
            Assert.Equal(300m, withUsdFund!.OpeningBalanceLocal);
            Assert.Equal(3m, withUsdFund.OpeningBalanceUsd);
        }
    }

    [Fact]
    public async Task DailyClosure_WithExplicitFund_ForwardsFundsToRolloverOverload()
    {
        var (context, _) = await CreateDrawerWithMethodsAsync();
        using (context)
        {
            var rateProvider = new Mock<ITodayExchangeRateProvider>();
            rateProvider.Setup(provider => provider.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(50m);
            decimal? capturedLocal = null;
            decimal? capturedUsd = null;
            var cashDrawer = new Mock<ICashDrawerService>();
            cashDrawer.Setup(service => service.RolloverSessionAfterClosureAsync(
                    It.IsAny<decimal>(),
                    It.IsAny<IReadOnlyDictionary<int, decimal>?>(),
                    It.IsAny<decimal?>(),
                    It.IsAny<decimal?>(),
                    It.IsAny<CancellationToken>()))
                .Callback<decimal, IReadOnlyDictionary<int, decimal>?, decimal?, decimal?, CancellationToken>(
                    (_, _, local, usd, _) => { capturedLocal = local; capturedUsd = usd; })
                .Returns(Task.CompletedTask);

            var service = new DailyClosureService(context, rateProvider.Object, cashDrawer.Object);
            var command = new CreateClosureCommand(
                ClosureDateUtc: DateTime.UtcNow,
                UserId: "Admin",
                Observation: null,
                Declarations: new List<DeclaredPaymentAmount> { new(1, 100m) },
                NextOpeningFundLocal: 123m,
                NextOpeningFundUsd: 4m);

            await service.CreateClosureFromCommandAsync(command, CancellationToken.None);

            Assert.Equal(123m, capturedLocal);
            Assert.Equal(4m, capturedUsd);
        }
    }

    // ------------------------------------------------------------------ S4 breakdown

    [Fact]
    public void CashierBreakdownEndpoints_AreAdminOnly()
    {
        AssertAdminOnly(typeof(DailyClosureController).GetMethod(nameof(DailyClosureController.GetCashierBreakdownByIdAsync)));
        AssertAdminOnly(typeof(DailyClosureController).GetMethod(nameof(DailyClosureController.GetCashierBreakdownByDateAsync)));
    }

    [Fact]
    public async Task CashierBreakdown_MultiCashier_TiesOutWithUnattributedAndPettyCash()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var closureDateUtc = new DateTime(2026, 12, 10, 22, 0, 0, DateTimeKind.Utc);
        var inWindow = new DateTime(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc);

        var cashBsMethod = await context.PaymentMethods.FirstOrDefaultAsync(method => method.Id == 1);
        if (cashBsMethod is null)
        {
            context.PaymentMethods.Add(new PaymentMethod
            {
                Id = 1,
                Name = "Efectivo BsS",
                IsCash = true,
                IsActive = true,
                DisplayOrder = 1,
                Currency = "Bs.S",
                IsDeleted = false
            });
        }
        else
        {
            cashBsMethod.Name = "Efectivo BsS";
            cashBsMethod.IsCash = true;
            cashBsMethod.Currency = "Bs.S";
            cashBsMethod.DisplayOrder = 1;
        }

        var cardMethod = await context.PaymentMethods.FirstOrDefaultAsync(method => method.Id == 2);
        if (cardMethod is null)
        {
            context.PaymentMethods.Add(new PaymentMethod
            {
                Id = 2,
                Name = "Tarjeta",
                IsCash = false,
                IsActive = true,
                DisplayOrder = 3,
                Currency = "Bs.S",
                IsDeleted = false
            });
        }
        else
        {
            cardMethod.Name = "Tarjeta";
            cardMethod.IsCash = false;
            cardMethod.Currency = "Bs.S";
            cardMethod.DisplayOrder = 3;
        }
        context.PaymentMethods.Add(new PaymentMethod
        {
            Id = 91,
            Name = "Efectivo USD",
            IsCash = true,
            IsActive = true,
            DisplayOrder = 2,
            Currency = "USD",
            IsDeleted = false
        });

        context.Users.AddRange(
            new User { Id = 21, Cedula = "V-21000000", Username = "ana", Name = "Ana Cajera", FullName = "Ana Cajera", Role = UserRole.Cashier, IsActive = true },
            new User { Id = 22, Cedula = "V-22000000", Username = "bruno", Name = "Bruno Cajero", FullName = "Bruno Cajero", Role = UserRole.Cashier, IsActive = true });
        context.Customers.Add(new Customer { Id = 501, Name = "Cliente", CedulaOrRif = "V-501", IsActive = true });
        context.CashDrawerSessions.Add(new CashDrawerSession
        {
            Id = 900,
            OpenedAt = inWindow.AddHours(-2),
            OpeningBalanceLocal = 0m,
            OpeningExchangeRate = 50m,
            Status = CashDrawerStatus.Closed,
            ClosedAt = closureDateUtc
        });
        context.Sales.AddRange(
            new Sale { Id = 701, CustomerId = 501, CashierId = 21, Status = SaleStatus.Completed, Date = inWindow },
            new Sale { Id = 702, CustomerId = 501, CashierId = 22, Status = SaleStatus.Completed, Date = inWindow },
            new Sale { Id = 703, CustomerId = 501, CashierId = null, Status = SaleStatus.Completed, Date = inWindow });
        await context.SaveChangesAsync();

        context.SalePayments.AddRange(
            new SalePayment { SaleId = 701, PaymentMethodId = 1, Amount = 10m, AmountBsS = 500m, CreatedAt = inWindow },
            new SalePayment { SaleId = 701, PaymentMethodId = 91, Amount = 4m, AmountBsS = 200m, CreatedAt = inWindow },
            new SalePayment { SaleId = 702, PaymentMethodId = 1, Amount = 6m, AmountBsS = 300m, CreatedAt = inWindow },
            // Legacy row below the timestamp floor falls back to the sale date.
            new SalePayment { SaleId = 702, PaymentMethodId = 1, Amount = 1m, AmountBsS = 50m, CreatedAt = new DateTime(1, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
            new SalePayment { SaleId = 703, PaymentMethodId = 1, Amount = 2m, AmountBsS = 100m, CreatedAt = inWindow });
        context.ReceivablePayments.Add(new ReceivablePayment
        {
            CustomerId = 501,
            PaymentMethodId = 2,
            AmountUSD = 8m,
            AmountBsS = 400m,
            ReceivedByUserId = 22,
            ReceivedAtUtc = inWindow
        });
        context.SalesReturns.Add(new SalesReturn
        {
            Id = 801,
            ReturnNumber = "DEV-000001",
            OriginalOrderId = 702,
            CreatedByUserId = 22,
            RefundedLocal = 70m,
            RefundedUsd = 1.4m,
            RefundCashTransactionId = 950,
            CreatedAtUtc = inWindow
        });
        context.PettyCashExpenses.Add(new PettyCashExpense
        {
            Id = 880,
            VoucherNumber = 880,
            SessionId = 900,
            Currency = PettyCashCurrency.BsS,
            AmountBsS = 50m,
            AmountUsd = 1m,
            CreatedByUserId = 21,
            Status = PettyCashStatus.Active,
            CreatedAtUtc = inWindow
        });
        context.CashTransactions.AddRange(
            new CashTransaction
            {
                Id = 950,
                SessionId = 900,
                TransactionTime = inWindow,
                Type = CashTransactionType.Expense,
                Source = CashTransactionSource.CreditRefund,
                AmountLocal = 70m,
                AmountUsd = 1.4m,
                IsPhysicalCash = true,
                PaymentMethodId = 1
            },
            new CashTransaction
            {
                Id = 951,
                SessionId = 900,
                TransactionTime = inWindow,
                Type = CashTransactionType.Income,
                Source = CashTransactionSource.ManualAdjustment,
                AmountLocal = 30m,
                AmountUsd = 0.6m,
                IsPhysicalCash = true,
                PaymentMethodId = 1
            },
            new CashTransaction
            {
                Id = 952,
                SessionId = 900,
                TransactionTime = inWindow,
                Type = CashTransactionType.Expense,
                Source = CashTransactionSource.PettyCashExpense,
                AmountLocal = 50m,
                AmountUsd = 1m,
                IsPhysicalCash = true,
                PaymentMethodId = 1,
                PettyCashExpenseId = 880
            });
        context.DailyClosures.Add(new DailyClosure
        {
            Id = 700,
            ClosureDate = closureDateUtc,
            ExchangeRate = 50m,
            SessionId = 900
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var service = new DailyClosureService(context, Mock.Of<ITodayExchangeRateProvider>(), Mock.Of<ICashDrawerService>());
        var breakdown = await service.GetCashierBreakdownByClosureIdAsync(700);

        Assert.NotNull(breakdown);
        Assert.Equal(700, breakdown!.ClosureId);
        Assert.Equal(closureDateUtc, breakdown.ClosureDate);

        var ana = breakdown.Users.Single(user => user.UserId == 21);
        Assert.Equal("Ana Cajera", ana.CashierName);
        Assert.Equal("V-21000000", ana.CashierCedula);
        Assert.Equal(1, ana.SalesCount);
        Assert.Equal(700m, ana.GrossSalesLocal);
        Assert.Equal(14m, ana.GrossSalesUsd);
        Assert.Equal(50m, ana.PettyCashLocal);
        Assert.Equal(1m, ana.PettyCashUsd);
        Assert.Equal(650m, ana.NetExpectedLocal);
        Assert.Equal(13m, ana.NetExpectedUsd);

        var bruno = breakdown.Users.Single(user => user.UserId == 22);
        Assert.Equal(1, bruno.SalesCount);
        Assert.Equal(350m, bruno.GrossSalesLocal);
        Assert.Equal(7m, bruno.GrossSalesUsd);
        Assert.Equal(400m, bruno.CollectionsLocal);
        Assert.Equal(8m, bruno.CollectionsUsd);
        Assert.Equal(1, bruno.ReturnsCount);
        Assert.Equal(70m, bruno.ReturnsLocal);
        Assert.Equal(1.4m, bruno.ReturnsUsd);
        Assert.Equal(680m, bruno.NetExpectedLocal);
        Assert.Equal(13.6m, bruno.NetExpectedUsd);

        Assert.Null(breakdown.Unattributed.UserId);
        Assert.Equal("Sin atribuir", breakdown.Unattributed.CashierName);
        Assert.Null(breakdown.Unattributed.CashierCedula);
        Assert.Equal(100m, breakdown.Unattributed.GrossSalesLocal);
        Assert.Equal(130m, breakdown.Unattributed.NetExpectedLocal);
        Assert.Equal(2.6m, breakdown.Unattributed.NetExpectedUsd);

        var grand = breakdown.StoreGrandTotal;
        Assert.Equal(3, grand.SalesCount);
        Assert.Equal(1150m, grand.GrossSalesLocal);
        Assert.Equal(400m, grand.CollectionsLocal);
        Assert.Equal(70m, grand.ReturnsLocal);
        Assert.Equal(50m, grand.PettyCashLocal);
        Assert.Equal(1460m, grand.NetExpectedLocal);
        Assert.Equal(29.2m, grand.NetExpectedUsd);

        // Invariant: sum(users) + unattributed == storeGrandTotal for every aggregate.
        Assert.Equal(
            breakdown.Users.Sum(user => user.NetExpectedLocal) + breakdown.Unattributed.NetExpectedLocal,
            grand.NetExpectedLocal);
        Assert.Equal(
            breakdown.Users.Sum(user => user.NetExpectedUsd) + breakdown.Unattributed.NetExpectedUsd,
            grand.NetExpectedUsd);
        Assert.Equal(
            breakdown.Users.Sum(user => user.GrossSalesLocal) + breakdown.Unattributed.GrossSalesLocal,
            grand.GrossSalesLocal);
        Assert.Equal(
            breakdown.Users.Sum(user => user.CollectionsUsd) + breakdown.Unattributed.CollectionsUsd,
            grand.CollectionsUsd);
        Assert.Equal(
            breakdown.Users.Sum(user => user.PettyCashLocal) + breakdown.Unattributed.PettyCashLocal,
            grand.PettyCashLocal);
        Assert.Equal(
            breakdown.Users.Sum(user => user.ReturnsCount) + breakdown.Unattributed.ReturnsCount,
            grand.ReturnsCount);

        // Per-method tie-out: local cash = gross payments 950 + manual 30 - petty 50 - refund 70.
        var cashMethod = grand.MethodBreakdown.Single(method => method.PaymentMethod == "Efectivo BsS");
        Assert.Equal("Bs.S", cashMethod.CurrencyCode);
        Assert.Equal(860m, cashMethod.ExpectedAmount);
        var usdMethod = grand.MethodBreakdown.Single(method => method.PaymentMethod == "Efectivo USD");
        Assert.Equal("USD", usdMethod.CurrencyCode);
        Assert.Equal(4m, usdMethod.ExpectedAmount);

        var byDate = await service.GetCashierBreakdownByDateAsync(new DateOnly(2026, 12, 10));
        Assert.NotNull(byDate);
        Assert.Equal(700, byDate!.ClosureId);
    }
}
