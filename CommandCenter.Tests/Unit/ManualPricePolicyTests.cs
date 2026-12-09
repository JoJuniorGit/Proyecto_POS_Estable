using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Hubs;
using Backend.API.Services;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Core.Services;
using Core.Events;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class ManualPricePolicyTests
{
    private static Mock<ISystemSettingsService> CreateSettingsStore(string? initialValue = null)
    {
        var store = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (initialValue is not null)
        {
            store[SettingKeys.ManualPriceOverrideAllowedRoles] = initialValue;
        }

        var mock = new Mock<ISystemSettingsService>();
        mock.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync((string key) => store.TryGetValue(key, out var val) ? val : null);
        mock.Setup(s => s.SetSettingAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string key, string val) =>
            {
                store[key] = val;
                return Task.CompletedTask;
            });
        return mock;
    }

    private static (SalesDbContext Db, SqliteConnection Conn) CreateSqliteSalesDb()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseSqlite(conn)
            .Options;
        var db = new SalesDbContext(options);
        db.Database.EnsureCreated();
        return (db, conn);
    }

    private static SalesDbContext CreateInMemorySalesDb(string dbName)
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new SalesDbContext(options);
    }

    private static SalesController CreateSalesController(
        ISalesService salesService,
        UserRole role,
        int userId,
        IManualPricePolicy policy)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(c => c.UserId).Returns(userId.ToString());
        currentUser.Setup(c => c.UserRole).Returns(role);
        currentUser.Setup(c => c.CanMutateSettings).Returns(role == UserRole.Admin);

        var controller = new SalesController(
            salesService,
            currentUser.Object,
            manualPricePolicy: policy);

        var identity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Role, role.ToString())
        }, "TestAuth");

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };
        return controller;
    }

    [Fact]
    public async Task DefaultPolicy_AllowsAdminAndManager_BlocksCashierDirect()
    {
        var settings = CreateSettingsStore(null);
        var policy = new ManualPricePolicy(settings.Object);

        Assert.True(await policy.IsRoleAllowedDirectOverrideAsync(UserRole.Admin));
        Assert.True(await policy.IsRoleAllowedDirectOverrideAsync(UserRole.Manager));
        Assert.False(await policy.IsRoleAllowedDirectOverrideAsync(UserRole.Cashier));
        Assert.False(await policy.IsRoleAllowedDirectOverrideAsync(UserRole.Driver));

        Assert.True(await policy.IsRoleAllowedToApproveAsync(UserRole.Admin));
        Assert.True(await policy.IsRoleAllowedToApproveAsync(UserRole.Manager));
        Assert.False(await policy.IsRoleAllowedToApproveAsync(UserRole.Cashier));
    }

    [Fact]
    public async Task Validation_RejectsRemovingAdmin_AndRejectsDriverOrUnknownRole()
    {
        var settings = CreateSettingsStore();
        var policy = new ManualPricePolicy(settings.Object);

        await Assert.ThrowsAsync<ArgumentException>(() => policy.SetAllowedRolesAsync(new[] { "Manager" }));
        await Assert.ThrowsAsync<ArgumentException>(() => policy.SetAllowedRolesAsync(new[] { "Admin", "Driver" }));
        await Assert.ThrowsAsync<ArgumentException>(() => policy.SetAllowedRolesAsync(new[] { "Admin", "SuperBoss" }));

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(c => c.CanMutateSettings).Returns(true);
        currentUser.Setup(c => c.UserRole).Returns(UserRole.Admin);

        var controller = new SettingsController(
            settings.Object,
            currentUser.Object,
            Mock.Of<IExchangeRateHistoryService>(),
            manualPricePolicy: policy);

        var noAdminRes = await controller.SetManualPriceOverrideRolesAsync(
            new UpdateManualPriceOverridePolicyRequest { AllowedRoles = new List<string> { "Manager" } });
        Assert.IsType<BadRequestObjectResult>(noAdminRes.Result);

        var driverRes = await controller.SetManualPriceOverrideRolesAsync(
            new UpdateManualPriceOverridePolicyRequest { AllowedRoles = new List<string> { "Admin", "Driver" } });
        Assert.IsType<BadRequestObjectResult>(driverRes.Result);
    }

    [Fact]
    public async Task WhenManagerRevoked_ManagerGets403_CanCreateRequest_CannotApproveManualPrice_ButCanApproveCreditOverLimit()
    {
        var settings = CreateSettingsStore("Admin");
        var policy = new ManualPricePolicy(settings.Object);

        // 1. SalesController returns 403 ManualPriceOverride for Manager
        var salesSvcMock = new Mock<ISalesService>();
        salesSvcMock.Setup(s => s.ValidateAddItemQuantityAsync(10, 1m, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var controller = CreateSalesController(salesSvcMock.Object, UserRole.Manager, userId: 2, policy);

        var actionResult = await controller.AddItemAsync(1, new AddItemRequest
        {
            ProductId = 10,
            Quantity = 1m,
            ExchangeRate = 50m,
            CustomUnitPriceUsd = 5m,
            CustomUnitPriceLocal = 250m
        });

        var forbidden = Assert.IsType<ObjectResult>(actionResult.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(forbidden.Value);
        Assert.Equal("ManualPriceOverride", problem.Extensions["authorizationAction"]?.ToString());

        // 2. AuthorizationService: Manager can create ManualPriceOverride request; cannot approve Cashier's ManualPriceOverride; Admin can approve; Manager still approves CreditOverLimit
        var (db, conn) = CreateSqliteSalesDb();
        await using var _conn = conn;
        await using var _db = db;
        db.Users.AddRange(
            new User { Id = 101, Cedula = "adm101", Username = "adm101", Name = "Admin", FullName = "Admin", Role = UserRole.Admin, IsActive = true },
            new User { Id = 102, Cedula = "mgr102", Username = "mgr102", Name = "Manager", FullName = "Manager", Role = UserRole.Manager, IsActive = true },
            new User { Id = 103, Cedula = "csh103", Username = "csh103", Name = "Cashier", FullName = "Cashier", Role = UserRole.Cashier, IsActive = true });
        db.Sales.Add(new Sale { Id = 100, CashierId = 103, Status = SaleStatus.Pending, AppliedRate = 50m });
        await db.SaveChangesAsync();

        var authService = new AuthorizationService(db, settingsService: settings.Object);

        var mgrCreate = await authService.CreateAsync(new CreateAuthorizationRequestDto
        {
            ActionType = AuthorizationActionType.ManualPriceOverride,
            SaleId = 100,
            RequestedByUserId = 102,
            RequestedByName = "Manager",
            RequesterRole = UserRole.Manager,
            Terminal = "T1",
            ContextJson = "{\"productId\":10}",
            ContextHash = "hash-mgr"
        });
        Assert.Equal(CreateAuthorizationOutcome.Created, mgrCreate.Outcome);

        var cashierCreate = await authService.CreateAsync(new CreateAuthorizationRequestDto
        {
            ActionType = AuthorizationActionType.ManualPriceOverride,
            SaleId = 100,
            RequestedByUserId = 103,
            RequestedByName = "Cashier",
            RequesterRole = UserRole.Cashier,
            Terminal = "T1",
            ContextJson = "{\"productId\":10}",
            ContextHash = "hash-csh"
        });
        Assert.Equal(CreateAuthorizationOutcome.Created, cashierCreate.Outcome);

        var mgrApproveAttempt = await authService.ResolveAsync(
            cashierCreate.Request!.Id, resolverUserId: 102, resolverName: "Manager", approved: true, reason: null);
        Assert.NotEqual(ResolveAuthorizationOutcome.Resolved, mgrApproveAttempt.Outcome);

        var adminApprove = await authService.ResolveAsync(
            cashierCreate.Request.Id, resolverUserId: 101, resolverName: "Admin", approved: true, reason: null);
        Assert.Equal(ResolveAuthorizationOutcome.Resolved, adminApprove.Outcome);

        // Manager still approves CreditOverLimit
        var creditReq = await authService.CreateAsync(new CreateAuthorizationRequestDto
        {
            ActionType = AuthorizationActionType.CreditOverLimit,
            SaleId = 100,
            RequestedByUserId = 103,
            RequestedByName = "Cashier",
            RequesterRole = UserRole.Cashier,
            Terminal = "T1",
            ContextJson = "{\"saleId\":100}",
            ContextHash = "hash-credit"
        });
        Assert.Equal(CreateAuthorizationOutcome.Created, creditReq.Outcome);

        var mgrApproveCredit = await authService.ResolveAsync(
            creditReq.Request!.Id, resolverUserId: 102, resolverName: "Manager", approved: true, reason: null);
        Assert.Equal(ResolveAuthorizationOutcome.Resolved, mgrApproveCredit.Outcome);
    }

    [Fact]
    public async Task WhenCashierEnabled_CashierOverridesDirectly_AndGetsElevationNotRequiredOnRequest()
    {
        var settings = CreateSettingsStore("Admin,Manager,Cashier");
        var policy = new ManualPricePolicy(settings.Object);

        var salesSvcMock = new Mock<ISalesService>();
        salesSvcMock.Setup(s => s.GetSaleAuthMetadataAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(("Pending", (int?)3));
        salesSvcMock.Setup(s => s.ValidateAddItemQuantityAsync(10, 1m, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        salesSvcMock.Setup(s => s.AddItemAsync(
                1, 10, 1m, 50m, 5m, 250m, true, It.IsAny<int?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string?>(), It.IsAny<byte[]?>(), It.IsAny<string?>(),
                It.IsAny<Func<CancellationToken, Task<ConsumeAuthorizationResult>>?>()))
            .ReturnsAsync(new SaleDto { Id = 1 });

        var controller = CreateSalesController(salesSvcMock.Object, UserRole.Cashier, userId: 3, policy);
        controller.HttpContext.Request.Headers["Idempotency-Key"] = "manual-price-cashier-1";
        var result = await controller.AddItemAsync(1, new AddItemRequest
        {
            ProductId = 10,
            Quantity = 1m,
            ExchangeRate = 50m,
            CustomUnitPriceUsd = 5m,
            CustomUnitPriceLocal = 250m
        });

        Assert.IsType<OkObjectResult>(result.Result);

        using var db = CreateInMemorySalesDb(nameof(WhenCashierEnabled_CashierOverridesDirectly_AndGetsElevationNotRequiredOnRequest));
        var authService = new AuthorizationService(db, settingsService: settings.Object);
        var createRes = await authService.CreateAsync(new CreateAuthorizationRequestDto
        {
            ActionType = AuthorizationActionType.ManualPriceOverride,
            SaleId = 1,
            RequestedByUserId = 3,
            RequestedByName = "Cashier",
            RequesterRole = UserRole.Cashier,
            Terminal = "T1",
            ContextJson = "{}",
            ContextHash = "h1"
        });
        Assert.Equal(CreateAuthorizationOutcome.ElevationNotRequired, createRes.Outcome);
    }

    [Fact]
    public async Task SignalRNotifier_RoutesManualPriceOverrideToAdminGroup_WhenManagerRevoked()
    {
        var settings = CreateSettingsStore("Admin");
        var policy = new ManualPricePolicy(settings.Object);

        var hubContext = new Mock<IHubContext<AuthorizationHub>>();
        var clients = new Mock<IHubClients>();
        var adminProxy = new Mock<IClientProxy>();
        var elevatedProxy = new Mock<IClientProxy>();
        clients.Setup(c => c.Group(AuthorizationHub.AdminGroup)).Returns(adminProxy.Object);
        clients.Setup(c => c.Group(AuthorizationHub.ElevatedGroup)).Returns(elevatedProxy.Object);
        hubContext.Setup(h => h.Clients).Returns(clients.Object);

        var notifier = new SignalRAuthorizationNotifier(hubContext.Object, policy);
        var dto = new AuthorizationRequestDto
        {
            Id = 1,
            ActionType = AuthorizationActionType.ManualPriceOverride,
            SaleId = 10,
            RequestedByUserId = 3,
            RequestedByName = "Cashier",
            Terminal = "T1",
            ContextJson = "{}",
            Status = AuthorizationStatus.Pending,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddSeconds(60),
            RemainingLifetimeSeconds = 60
        };

        await notifier.NotifyRequestCreatedAsync(dto);

        adminProxy.Verify(p => p.SendCoreAsync(
            SignalRAuthorizationNotifier.RequestedEvent, It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);
        elevatedProxy.Verify(p => p.SendCoreAsync(
            SignalRAuthorizationNotifier.RequestedEvent, It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddItemAsync_WithOnlyCustomUnitPriceUsd_DerivesUnitPriceBsSFromAppliedRate()
    {
        using var db = CreateInMemorySalesDb(nameof(AddItemAsync_WithOnlyCustomUnitPriceUsd_DerivesUnitPriceBsSFromAppliedRate));
        db.Sales.Add(new Sale { Id = 55, Status = SaleStatus.Pending, AppliedRate = 50m });
        await db.SaveChangesAsync();

        var invMock = new Mock<IInventoryService>();
        invMock.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(50m);
        invMock.Setup(i => i.GetSaleProductByIdAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleProductInfoDto
            {
                Id = 10,
                Name = "Café",
                PriceUSD = 4m,
                PriceBsS = 200m,
                CostPriceUSD = 2m,
                IsActive = true
            });

        var settingsMock = new Mock<ISystemSettingsService>();
        settingsMock.Setup(s => s.GetSettingAsync("ExchangeRate")).ReturnsAsync("50");

        var salesService = new SalesService(
            db,
            invMock.Object,
            Mock.Of<IDomainEventDispatcher>(),
            Mock.Of<ICashDrawerService>(),
            settingsMock.Object);

        var saleDto = await salesService.AddItemAsync(
            saleId: 55,
            productId: 10,
            quantity: 1m,
            exchangeRate: 50m,
            customUnitPriceUsd: 3.33m,
            customUnitPriceLocal: null,
            isPriceOverrideAuthorized: true);

        var item = Assert.Single(saleDto.Items);
        Assert.True(item.IsCustomPrice);
        Assert.Equal(3.33m, item.UnitPrice);
        Assert.Equal(PricingCalculator.ToBsSCeiling(3.33m, 50m), item.UnitPriceBsS);
        Assert.True(item.UnitPriceBsS > 0m);
    }
}
