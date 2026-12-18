using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Hubs;
using Backend.API.Middleware;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Exceptions;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Unified closure control center (S1-S8): shift-scoped Cash/Sales operational locks,
/// audited lock/unlock endpoints, authoritative guards across every cash and sales write path
/// (Admin included), Daily Closure rollover auto-unlock, SignalR fan-out and 423 mapping.
/// </summary>
public class ShiftOperationalLocksTests
{
    private const decimal Rate = 50m;

    // ------------------------------------------------------------------ helpers

    private static async Task<SalesDbContext> CreateContextWithLockedSessionAsync(
        bool cashLocked = false,
        bool salesLocked = false,
        int? cashLockedByUserId = null,
        int? salesLockedByUserId = null)
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        context.CashDrawerSessions.Add(new CashDrawerSession
        {
            Id = 1,
            OpenedAt = DateTime.UtcNow.AddHours(-1),
            Status = CashDrawerStatus.Open,
            OpeningBalanceLocal = 1000m,
            OpeningBalanceUsd = 10m,
            OpeningExchangeRate = Rate,
            IsCashOperationsLocked = cashLocked,
            CashLockedAtUtc = cashLocked ? DateTime.UtcNow.AddMinutes(-5) : null,
            CashLockedByUserId = cashLockedByUserId,
            IsSalesLocked = salesLocked,
            SalesLockedAtUtc = salesLocked ? DateTime.UtcNow.AddMinutes(-5) : null,
            SalesLockedByUserId = salesLockedByUserId
        });
        await context.SaveChangesAsync();
        return context;
    }

    private static ClaimsPrincipal Principal(int userId, string? role = null, string? name = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(ClaimTypes.Name, name ?? "Actor")
        };
        if (!string.IsNullOrWhiteSpace(role))
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static UserDto LiveUser(
        int id,
        UserRole role,
        string name,
        bool isActive = true,
        bool canCloseDailySales = false) => new()
    {
        Id = id,
        Cedula = $"V-{id:D8}",
        Name = name,
        Role = role,
        IsActive = isActive,
        CanCloseDailySales = canCloseDailySales
    };

    private static ShiftsController CreateShiftsController(
        SalesDbContext context,
        int actorUserId,
        string? claimRole,
        UserRole? enumRole,
        UserDto? liveUser,
        IShiftOperationalLockNotifier? notifier = null,
        string actorName = "Actor")
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(user => user.UserId).Returns(actorUserId.ToString());
        currentUser.SetupGet(user => user.UserRole).Returns(enumRole);

        var userService = new Mock<IUserService>();
        userService
            .Setup(service => service.GetUserAsync(actorUserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(liveUser);

        var controller = new ShiftsController(
            new Mock<IDailyClosureService>().Object,
            currentUser.Object,
            userService: userService.Object,
            shiftOperationalLockNotifier: notifier,
            shiftOperationalLockService: new ShiftOperationalLockService(context))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = Principal(actorUserId, claimRole, actorName)
                }
            }
        };
        return controller;
    }

    private static async Task<ShiftOperationalLockAudit> SingleAuditAsync(SalesDbContext context)
    {
        context.ChangeTracker.Clear();
        return await context.ShiftOperationalLockAudits.AsNoTracking().SingleAsync();
    }

    private static SalesService CreateSalesService(SalesDbContext context)
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(service => service.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Rate);

        var cashDrawer = new Mock<ICashDrawerService>();
        cashDrawer
            .Setup(service => service.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });
        cashDrawer
            .Setup(service => service.GetOrCreateActiveSessionAsync(It.IsAny<decimal>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });
        cashDrawer
            .Setup(service => service.LockOpenSessionForWriteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

        var service = new SalesService(
            context,
            inventory.Object,
            new Mock<IDomainEventDispatcher>().Object,
            cashDrawer.Object,
            settings.Object);
        return service;
    }

    private static SalesReturnService CreateSalesReturnService(SalesDbContext context)
        => new(
            context,
            new Mock<IInventoryService>().Object,
            new Mock<ICashDrawerService>().Object,
            new Mock<ICustomerCreditService>().Object,
            new Mock<ISystemSettingsService>().Object);

    private static CustomerCreditService CreateCustomerCreditService(SalesDbContext context)
        => new(
            context,
            new Mock<ICashDrawerService>().Object,
            new Mock<IInventoryService>().Object);

    private static async Task SeedEligibleCustomerAsync(SalesDbContext context, int customerId = 10)
    {
        if (await context.Customers.AsNoTracking().AnyAsync(customer => customer.Id == customerId))
        {
            return;
        }

        context.Customers.Add(new Customer
        {
            Id = customerId,
            CedulaOrRif = $"V-{customerId:D7}",
            Name = $"Cliente {customerId}",
            Phone = "0414-0000000",
            IsDefault = false,
            IsActive = true,
            IsCreditEnabled = true,
            CreditLimitUSD = 500m,
            PaymentTermDays = 30,
            CreditGraceDays = 5,
            CreditStatus = CreditStatus.Active
        });
        await context.SaveChangesAsync();
    }

    // ------------------------------------------------------------------ S1/S4 guard contract

    [Fact]
    public async Task Guard_NoOpenSession_AllowsSalesAndCash()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var guard = new ShiftOperationalLockGuard(context);

        await guard.EnsureSalesOperationsAllowedAsync();
        await guard.EnsureCashOperationsAllowedAsync();
        await guard.EnsureCashOperationsAllowedForPaymentMethodsAsync(new int?[] { 1, 2 });
    }

    [Fact]
    public async Task Guard_SalesLock_ThrowsStructuredSalesCode_NotInvalidOperation()
    {
        using var context = await CreateContextWithLockedSessionAsync(salesLocked: true);
        var guard = new ShiftOperationalLockGuard(context);

        var ex = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => guard.EnsureSalesOperationsAllowedAsync());

        Assert.Equal(ShiftOperationalLockedException.SalesOperationsLockedCode, ex.Code);
        Assert.Equal(ShiftOperationalLockedException.SalesOperationsLockedMessage, ex.Message);
        Assert.False(typeof(InvalidOperationException).IsAssignableFrom(ex.GetType()));
        await guard.EnsureCashOperationsAllowedAsync();
    }

    [Fact]
    public async Task Guard_CashLock_ThrowsStructuredCashCode_AndOnlyBlocksPhysicalCashMethods()
    {
        using var context = await CreateContextWithLockedSessionAsync(cashLocked: true);
        var guard = new ShiftOperationalLockGuard(context);

        var ex = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => guard.EnsureCashOperationsAllowedAsync());
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, ex.Code);
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedMessage, ex.Message);
        Assert.False(typeof(InvalidOperationException).IsAssignableFrom(ex.GetType()));

        await guard.EnsureSalesOperationsAllowedAsync();
        // Punto de Venta (3), Pago Móvil (4), pockets/zero ids are not physical cash.
        await guard.EnsureCashOperationsAllowedForPaymentMethodsAsync(new int?[] { 3, 4 });
        await guard.EnsureCashOperationsAllowedForPaymentMethodsAsync(new int?[] { 0, null });
        await guard.EnsureCashOperationsAllowedForPaymentMethodsAsync(Array.Empty<int?>());

        // Cash method 1 (Efectivo USD) and 2 (Efectivo Bs.S) are physical cash.
        var cashEx = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => guard.EnsureCashOperationsAllowedForPaymentMethodsAsync(new int?[] { 3, 1 }));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, cashEx.Code);

        var singleCashEx = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => guard.EnsureCashOperationsAllowedForPaymentMethodAsync(2));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, singleCashEx.Code);
    }

    // ------------------------------------------------------------------ S5 CashDrawerService

    [Fact]
    public async Task CashDrawer_UnderCashLock_BlocksManualTransactionsAndPhysicalChange_AllowsElectronicAndLifecycle()
    {
        using var context = await CreateContextWithLockedSessionAsync(cashLocked: true, salesLocked: true);
        var drawer = new CashDrawerService(context);

        var deposit = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => drawer.AddTransactionAsync(
                sessionId: 1,
                type: CashTransactionType.Income,
                source: CashTransactionSource.CashIn,
                amountLocal: 100m,
                amountUsd: 2m,
                exchangeRate: Rate,
                description: "Depósito manual",
                isPhysicalCash: true));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, deposit.Code);

        var withdrawal = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => drawer.AddTransactionWithReferenceAsync(
                sessionId: 1,
                type: CashTransactionType.Expense,
                source: CashTransactionSource.CashOut,
                amountLocal: 50m,
                amountUsd: 1m,
                exchangeRate: Rate,
                description: "Retiro manual",
                referenceNumber: null,
                isPhysicalCash: true));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, withdrawal.Code);

        var change = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => drawer.RecordSaleChangeAsync(
                sessionId: 1,
                changeUsd: 1m,
                changeBsS: 50m,
                exchangeRate: Rate,
                description: "Vuelto",
                saleId: 99,
                cashPaymentMethodId: 2));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, change.Code);

        Assert.Empty(await context.CashTransactions.ToListAsync());

        // Electronic (non-physical) movements and the internal Opening snapshot stay allowed.
        var electronic = await drawer.AddTransactionAsync(
            sessionId: 1,
            type: CashTransactionType.Income,
            source: CashTransactionSource.CreditPayment,
            amountLocal: 50m,
            amountUsd: 1m,
            exchangeRate: Rate,
            description: "Abono electrónico",
            isPhysicalCash: false,
            paymentMethodId: 3);
        Assert.Equal(50m, electronic.AmountLocal);

        var opening = await drawer.AddTransactionAsync(
            sessionId: 1,
            type: CashTransactionType.Income,
            source: CashTransactionSource.Opening,
            amountLocal: 1000m,
            amountUsd: 20m,
            exchangeRate: Rate,
            description: "Apertura interna",
            isPhysicalCash: true);
        Assert.Equal(CashTransactionSource.Opening, opening.Source);
    }

    [Fact]
    public async Task CashDrawer_InternalCloseUnderLocks_SucceedsAndClosedSessionRetainsFlags()
    {
        using var context = await CreateContextWithLockedSessionAsync(cashLocked: true, salesLocked: true);
        context.DailyClosures.Add(new DailyClosure
        {
            SessionId = 1,
            ClosureDate = DateTime.UtcNow,
            ExchangeRate = Rate,
            UserId = "1"
        });
        await context.SaveChangesAsync();

        var drawer = new CashDrawerService(context);
        var closed = await drawer.CloseSessionAsync(1000m, Rate);

        Assert.Equal(CashDrawerStatus.Closed, closed.Status);
        Assert.True(closed.IsCashOperationsLocked);
        Assert.True(closed.IsSalesLocked);
        context.ChangeTracker.Clear();
        var persisted = await context.CashDrawerSessions.AsNoTracking().SingleAsync(session => session.Id == 1);
        Assert.Equal(CashDrawerStatus.Closed, persisted.Status);
        Assert.True(persisted.IsCashOperationsLocked);
        Assert.True(persisted.IsSalesLocked);
    }

    [Fact]
    public async Task CashDrawer_ActiveSessionPayload_ExposesLockFlagsTimestampsAndLockedByNames()
    {
        using var context = await CreateContextWithLockedSessionAsync(
            cashLocked: true,
            salesLocked: true,
            cashLockedByUserId: 9,
            salesLockedByUserId: 10);
        context.Users.AddRange(
            new User { Id = 9, Cedula = "V-90000009", Username = "super9", Name = "Supervisora Caja", Role = UserRole.Manager, IsActive = true },
            new User { Id = 10, Cedula = "V-10000010", Username = "admin10", Name = "Administrador Turno", Role = UserRole.Admin, IsActive = true });
        await context.SaveChangesAsync();

        var drawer = new CashDrawerService(context);
        var header = await drawer.GetActiveSessionHeaderAsync();
        Assert.NotNull(header);
        Assert.True(header!.IsCashOperationsLocked);
        Assert.True(header.IsSalesLocked);
        Assert.NotNull(header.CashLockedAtUtc);
        Assert.NotNull(header.SalesLockedAtUtc);
        Assert.Equal(9, header.CashLockedByUserId);
        Assert.Equal("Supervisora Caja", header.CashLockedByName);
        Assert.Equal(10, header.SalesLockedByUserId);
        Assert.Equal("Administrador Turno", header.SalesLockedByName);

        var full = await drawer.GetActiveSessionWithTransactionsAsync();
        Assert.NotNull(full);
        Assert.True(full!.IsCashOperationsLocked);
        Assert.True(full.IsSalesLocked);
        Assert.Equal("Supervisora Caja", full.CashLockedByName);
        Assert.Equal("Administrador Turno", full.SalesLockedByName);
    }

    // ------------------------------------------------------------------ S5 CashAdvanceCoordinator

    [Fact]
    public async Task CashAdvanceCoordinator_UnderCashLock_IsBlockedBeforeAnyEffect()
    {
        using var context = await CreateContextWithLockedSessionAsync(cashLocked: true);
        var sales = new Mock<ISalesService>();
        var drawer = new Mock<ICashDrawerService>();
        var settings = new Mock<ISystemSettingsService>();
        var coordinator = new CashAdvanceCoordinator(context, sales.Object, drawer.Object, settings.Object);

        var ex = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => coordinator.ProcessAsync(
                sessionId: 1,
                requestedAmountLocal: 100m,
                paymentMethodId: 4,
                paymentMethodName: "Pago Móvil",
                isTransfer: true,
                exchangeRate: Rate));

        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, ex.Code);
        drawer.VerifyNoOtherCalls();
        sales.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SalesLock_DoesNotBlockCreateCustomerOrCashAdvance_ByDesign()
    {
        using var context = await CreateContextWithLockedSessionAsync(cashLocked: false, salesLocked: true);
        var salesService = CreateSalesService(context);

        var customer = await salesService.CreateCustomerAsync(new CreateCustomerDto
        {
            CedulaOrRif = "V-55667788",
            Name = "Cliente Bajo Bloqueo Ventas",
            Phone = "0414-0000000"
        });
        Assert.True(customer.Id > 0);

        var drawer = new Mock<ICashDrawerService>();
        drawer.Setup(d => d.GetCurrentBalanceLocalAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(5000m);
        drawer.Setup(d => d.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open, IsSalesLocked = true });
        drawer.Setup(d => d.AddTransactionAsync(
                It.IsAny<int>(),
                It.IsAny<CashTransactionType>(),
                It.IsAny<CashTransactionSource>(),
                It.IsAny<decimal>(),
                It.IsAny<decimal>(),
                It.IsAny<decimal>(),
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<CashTransactionIdempotency?>(),
                It.IsAny<string?>()))
            .ReturnsAsync(new CashTransactionResponseDto { Id = 1, SessionId = 1 });

        var advanceSales = new Mock<ISalesService>();
        advanceSales.Setup(s => s.CreateCashAdvanceSaleAsync(
                It.IsAny<decimal>(),
                It.IsAny<decimal>(),
                It.IsAny<int>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<decimal>(),
                It.IsAny<int?>(),
                It.IsAny<string?>(),
                It.IsAny<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<decimal?>(),
                It.IsAny<decimal?>(),
                It.IsAny<decimal?>(),
                It.IsAny<decimal?>(),
                It.IsAny<string?>(),
                It.IsAny<decimal?>()))
            .ReturnsAsync(new SaleDto { Id = 99, AppliedRate = Rate, InvoiceNumber = 99 });

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(Core.Constants.SettingKeys.CashAdvanceTransferCommissionPct))
            .ReturnsAsync("5");

        var coordinator = new CashAdvanceCoordinator(context, advanceSales.Object, drawer.Object, settings.Object);
        var result = await coordinator.ProcessAsync(
            sessionId: 1,
            requestedAmountLocal: 100m,
            paymentMethodId: 4,
            paymentMethodName: "Pago Móvil",
            isTransfer: true,
            exchangeRate: Rate);

        Assert.Equal(100m, result.RequestedAmountLocal);
    }

    // ------------------------------------------------------------------ S5 PettyCashService

    [Fact]
    public async Task PettyCash_UnderCashLock_BlocksRegisterAndCancel()
    {
        using var context = await CreateContextWithLockedSessionAsync(cashLocked: true);
        var service = new PettyCashService(
            context,
            new Mock<ICashDrawerService>().Object,
            new Mock<IInventoryService>().Object,
            new Mock<ISystemSettingsService>().Object);

        var register = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => service.RegisterAsync(
                new PettyCashExpenseRequest
                {
                    Amount = 10m,
                    Currency = PettyCashCurrency.BsS,
                    Category = PettyCashCategory.Varios,
                    Concept = "Materiales",
                    Beneficiary = "Proveedor"
                },
                actingUserId: 1,
                actingRole: UserRole.Admin));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, register.Code);

        var cancel = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => service.CancelAsync(
                expenseId: 1,
                reason: "Motivo válido de anulación",
                actingUserId: 1,
                actingRole: UserRole.Admin));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, cancel.Code);
    }

    // ------------------------------------------------------------------ S5/S6 SalesService guards

    [Fact]
    public async Task SalesLock_BlocksEverySalesWriteEntryPoint_IncludingAdminContext()
    {
        using var context = await CreateContextWithLockedSessionAsync(salesLocked: true);
        var service = CreateSalesService(context);

        async Task AssertSalesLocked(Func<Task> action)
        {
            var ex = await Assert.ThrowsAsync<ShiftOperationalLockedException>(action);
            Assert.Equal(ShiftOperationalLockedException.SalesOperationsLockedCode, ex.Code);
        }

        await AssertSalesLocked(() => service.StartSaleAsync(1));
        await AssertSalesLocked(() => service.AddItemAsync(1, 1, 1m, Rate));
        await AssertSalesLocked(() => service.RemoveItemAsync(1, 1, Rate));
        await AssertSalesLocked(() => service.UpdateItemQuantityAsync(1, 1, 2m, Rate));
        await AssertSalesLocked(() => service.UpdateExchangeRateAsync(1, Rate));
        await AssertSalesLocked(() => service.UpdatePriceListAsync(1, "Retail"));
        await AssertSalesLocked(() => service.CancelSaleAsync(1));
        await AssertSalesLocked(() => service.CompleteSaleAsync(1, Rate, Array.Empty<PaymentInfo>()));
        await AssertSalesLocked(() => service.CompleteCreditSaleAsync(1, new CreditSaleRequest { ExchangeRate = Rate }));
        await AssertSalesLocked(() => service.HoldSaleAsync(1, new HoldSaleRequestDto { CustomerId = 1, ExchangeRate = Rate }));
        await AssertSalesLocked(() => service.UpdateSaleItemsAsync(1, new UpdateSaleItemsRequestDto()));
        await AssertSalesLocked(() => service.AddPaymentToHoldSaleAsync(1, new AddPaymentRequestDto { PaymentMethodId = 3, AmountUSD = 5m }));
        await AssertSalesLocked(() => service.AddPaymentsBatchToHoldSaleAsync(1, new List<AddPaymentRequestDto> { new() { PaymentMethodId = 3, AmountUSD = 5m } }));
        await AssertSalesLocked(() => service.ConfirmPickupAsync(1));
        await AssertSalesLocked(() => service.DeliverPartialAsync(1, new List<(int, decimal)>(), null));
        await AssertSalesLocked(() => service.ClaimSaleAsync(1, SaleClaimAction.Editing, 1));
        await AssertSalesLocked(() => service.ReleaseSaleAsync(1, 1));
        await AssertSalesLocked(() => service.UpdateSaleCustomerAsync(1, 1));
        await AssertSalesLocked(() => service.CancelCreditSaleAsync(1, "Motivo válido"));
        await AssertSalesLocked(() => service.RecalculateOnHoldSalesAsync(Rate));
    }

    [Fact]
    public async Task CashLock_AllowsElectronicOnlyCheckout_AndBlocksCashPaymentAndChangeLegs()
    {
        using var context = await CreateContextWithLockedSessionAsync(cashLocked: true);
        var service = CreateSalesService(context);

        // Starting an empty sale has no payment leg: cash lock does not block it.
        var started = await service.StartSaleAsync(1);
        Assert.Equal(SaleStatus.Pending.ToString(), started.Status);

        // Electronic-only completion remains allowed under a cash lock.
        context.Sales.Add(new Sale
        {
            Id = 100,
            CustomerId = 1,
            Date = DateTime.UtcNow,
            Status = SaleStatus.Pending,
            Subtotal = 100m,
            SubtotalBsS = 5000m,
            TotalUSD = 100m,
            TotalBsS = 5000m,
            AppliedRate = Rate
        });
        await context.SaveChangesAsync();

        var electronicPayments = new List<PaymentInfo>
        {
            new(1, 0m, 0m, null),
            new(3, 50m, 2500m, null),
            new(4, 50m, 2500m, null)
        };
        int invoice = await service.CompleteSaleAsync(100, Rate, electronicPayments, cashierId: 1);
        Assert.True(invoice > 0);
        context.ChangeTracker.Clear();
        var completed = await context.Sales.AsNoTracking().SingleAsync(sale => sale.Id == 100);
        Assert.Equal(SaleStatus.Completed, completed.Status);

        // Cash payment leg is blocked before any write.
        context.Sales.Add(new Sale
        {
            Id = 101,
            CustomerId = 1,
            Date = DateTime.UtcNow,
            Status = SaleStatus.Pending,
            Subtotal = 100m,
            SubtotalBsS = 5000m,
            TotalUSD = 100m,
            TotalBsS = 5000m,
            AppliedRate = Rate
        });
        await context.SaveChangesAsync();

        var cashPayment = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => service.CompleteSaleAsync(
                101,
                Rate,
                new List<PaymentInfo> { new(1, 100m, 5000m, null) },
                cashierId: 1));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, cashPayment.Code);
        context.ChangeTracker.Clear();
        var pendingCash = await context.Sales.AsNoTracking().SingleAsync(sale => sale.Id == 101);
        Assert.Equal(SaleStatus.Pending, pendingCash.Status);

        // Cash change leg is blocked as well (even with an electronic tender otherwise allowed).
        var changeLeg = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => service.CompleteSaleAsync(
                101,
                Rate,
                new List<PaymentInfo> { new(3, 50m, 2500m, null), new(4, 50m, 2500m, null) },
                cashierId: 1,
                changeLegs: new List<CheckoutChangeLegRequest>
                {
                    new() { PaymentMethodId = 2, Amount = 10m }
                }));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, changeLeg.Code);

        // Held-order cash payment leg is blocked; electronic payment advances past the lock guard.
        var holdCash = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => service.AddPaymentToHoldSaleAsync(
                999,
                new AddPaymentRequestDto { PaymentMethodId = 1, AmountUSD = 5m, AmountBsS = 250m, ExchangeRate = Rate }));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, holdCash.Code);

        var holdElectronicException = await Record.ExceptionAsync(
            () => service.AddPaymentToHoldSaleAsync(
                999,
                new AddPaymentRequestDto { PaymentMethodId = 3, AmountUSD = 5m, AmountBsS = 250m, ExchangeRate = Rate }));
        Assert.False(holdElectronicException is ShiftOperationalLockedException);

        // HoldSale initial cash payment leg is blocked; electronic initial payment is not lock-blocked.
        var holdSaleCash = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => service.HoldSaleAsync(
                999,
                new HoldSaleRequestDto
                {
                    CustomerId = 1,
                    ExchangeRate = Rate,
                    InitialPayment = new AddPaymentRequestDto { PaymentMethodId = 1, AmountUSD = 2m, AmountBsS = 100m, ExchangeRate = Rate }
                }));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, holdSaleCash.Code);

        var holdSaleElectronicException = await Record.ExceptionAsync(
            () => service.HoldSaleAsync(
                999,
                new HoldSaleRequestDto
                {
                    CustomerId = 1,
                    ExchangeRate = Rate,
                    InitialPayment = new AddPaymentRequestDto { PaymentMethodId = 3, AmountUSD = 2m, AmountBsS = 100m, ExchangeRate = Rate }
                }));
        Assert.False(holdSaleElectronicException is ShiftOperationalLockedException);
    }

    [Fact]
    public async Task CashLock_CashChangeLegs_AreBlockedBeforeAnyWrite()
    {
        using var context = await CreateContextWithLockedSessionAsync(cashLocked: true);
        var service = CreateSalesService(context);

        var ex = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => service.CompleteSaleAsync(
                1,
                Rate,
                new List<PaymentInfo> { new(3, 50m, 2500m, null) },
                cashierId: 1,
                changeLegs: new List<CheckoutChangeLegRequest>
                {
                    new() { PaymentMethodId = 1, Amount = 5m }
                }));

        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, ex.Code);
    }

    [Fact]
    public async Task CashLock_BlocksCashCxCPayment_AllowsElectronicCollection()
    {
        using var context = await CreateContextWithLockedSessionAsync(cashLocked: true);
        var service = CreateSalesService(context);

        var cashPayment = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => service.RegisterCreditPaymentAsync(
                new CreditPaymentRequest
                {
                    CustomerId = 1,
                    AmountUSD = 10m,
                    PaymentMethodId = 1,
                    Payments = new List<CreditPaymentMethodLineRequest>
                    {
                        new() { PaymentMethodId = 1, AmountUSD = 10m }
                    }
                },
                actingUserId: 1));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, cashPayment.Code);

        var electronicPaymentException = await Record.ExceptionAsync(
            () => service.RegisterCreditPaymentAsync(
                new CreditPaymentRequest
                {
                    CustomerId = 1,
                    AmountUSD = 10m,
                    PaymentMethodId = 3,
                    Payments = new List<CreditPaymentMethodLineRequest>
                    {
                        new() { PaymentMethodId = 3, AmountUSD = 10m, ReferenceNumber = "PM-1" }
                    }
                },
                actingUserId: 1));
        Assert.False(electronicPaymentException is ShiftOperationalLockedException);
    }

    [Fact]
    public async Task CashLock_BlocksPhysicalVoidCxCPayment_AllowsElectronicReversal()
    {
        using var context = await CreateContextWithLockedSessionAsync(cashLocked: true);
        var service = CreateSalesService(context);

        // Physical cash reversal void is blocked; electronic-only reversal is not lock-blocked.
        context.CashTransactions.Add(new CashTransaction
        {
            Id = 50,
            SessionId = 1,
            TransactionTime = DateTime.UtcNow,
            Type = CashTransactionType.Income,
            Source = CashTransactionSource.CreditPayment,
            AmountUsd = 10m,
            AmountLocal = 500m,
            ExchangeRate = Rate,
            IsPhysicalCash = true
        });
        context.ReceivablePayments.Add(new ReceivablePayment
        {
            Id = 5,
            CustomerId = 1,
            AmountUSD = 10m,
            AmountBsS = 500m,
            PaymentRate = Rate,
            CashTransactionId = 50
        });
        context.ReceivablePayments.Add(new ReceivablePayment
        {
            Id = 6,
            CustomerId = 1,
            AmountUSD = 10m,
            AmountBsS = 500m,
            PaymentRate = Rate,
            CashTransactionId = null
        });
        await context.SaveChangesAsync();

        var physicalVoid = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => service.VoidCreditPaymentAsync(5, "Motivo válido de anulación", actingUserId: 1));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, physicalVoid.Code);

        var electronicVoidException = await Record.ExceptionAsync(
            () => service.VoidCreditPaymentAsync(6, "Motivo válido de anulación", actingUserId: 1));
        Assert.False(electronicVoidException is ShiftOperationalLockedException);
    }

    // ------------------------------------------------------------------ S5 CustomerCreditService

    [Fact]
    public async Task CashLock_BlocksCashCustomerAdvanceDepositAndElectronicDepositIsNotLockBlocked()
    {
        using var context = await CreateContextWithLockedSessionAsync(cashLocked: true);
        await SeedEligibleCustomerAsync(context);
        var service = CreateCustomerCreditService(context);

        var cashAdvance = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => service.RegisterAdvanceAsync(
                new RegisterCustomerAdvanceRequest
                {
                    CustomerId = 10,
                    PaymentMethodId = 1,
                    Amount = 10m
                },
                actorUserId: 1));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, cashAdvance.Code);

        var electronicAdvanceException = await Record.ExceptionAsync(
            () => service.RegisterAdvanceAsync(
                new RegisterCustomerAdvanceRequest
                {
                    CustomerId = 10,
                    PaymentMethodId = 3,
                    Amount = 10m,
                    PaymentReference = "PM-ADV-1"
                },
                actorUserId: 1));
        Assert.False(electronicAdvanceException is ShiftOperationalLockedException);
    }

    [Fact]
    public async Task CashLock_BlocksCashCustomerAdvanceVoidAndRefund()
    {
        using var context = await CreateContextWithLockedSessionAsync(cashLocked: true);
        await SeedEligibleCustomerAsync(context);
        var service = CreateCustomerCreditService(context);

        context.Users.Add(new User { Id = 1, Cedula = "V-00000001", Name = "Admin", Username = "admin", FullName = "Admin", Role = UserRole.Admin });
        context.CustomerCreditLots.Add(new CustomerCreditLot
        {
            Id = 20,
            ReceiptNumber = "ADV-0001",
            CustomerId = 10,
            Currency = "VES",
            PaymentMethodId = 1,
            ExchangeRateAtCreation = Rate,
            OriginalAmount = 10m,
            RemainingAmount = 10m,
            Status = CustomerCreditLotStatus.Active,
            CreatedByUserId = 1,
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = null
        });
        await context.SaveChangesAsync();

        var cashVoid = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => service.VoidAdvanceAsync(
                20,
                new VoidCustomerAdvanceRequest { Reason = "Motivo válido de anulación" },
                actorUserId: 1));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, cashVoid.Code);

        var refund = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => service.RefundAdvanceCashAsync(
                10,
                new RefundCustomerAdvanceRequest
                {
                    Currency = "USD",
                    Amount = 5m,
                    Reason = "Motivo válido de retiro"
                },
                actorUserId: 1,
                authorizedByAdminId: 1));
        Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, refund.Code);
    }

    // ------------------------------------------------------------------ S6/S5 SalesReturnService

    [Fact]
    public async Task SalesLock_BlocksReturnsBeforeAnyResolution()
    {
        using var context = await CreateContextWithLockedSessionAsync(salesLocked: true);
        var service = CreateSalesReturnService(context);

        var ex = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
            () => service.ExecuteReturnAsync(
                1,
                new CreateSalesReturnRequest
                {
                    ReasonCategory = SalesReturnReasonCategory.Other,
                    ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly
                },
                actorUserId: 1));

        Assert.Equal(ShiftOperationalLockedException.SalesOperationsLockedCode, ex.Code);
    }

    [Fact]
    public async Task CashLock_BlocksPhysicalCashRefundAndExchange_AllowsElectronicAndNonCashResolutions()
    {
        using var context = await CreateContextWithLockedSessionAsync(cashLocked: true);
        var service = CreateSalesReturnService(context);

        async Task AssertCashLocked(CreateSalesReturnRequest request)
        {
            var ex = await Assert.ThrowsAsync<ShiftOperationalLockedException>(
                () => service.ExecuteReturnAsync(1, request, actorUserId: 1));
            Assert.Equal(ShiftOperationalLockedException.CashOperationsLockedCode, ex.Code);
        }

        // Legacy null payout method resolves the physical cash route.
        await AssertCashLocked(new CreateSalesReturnRequest
        {
            ReasonCategory = SalesReturnReasonCategory.Other,
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            RefundPayoutMethodId = null,
            Notes = "Observación"
        });

        // Explicit physical cash payout method (id 1 = Efectivo USD).
        await AssertCashLocked(new CreateSalesReturnRequest
        {
            ReasonCategory = SalesReturnReasonCategory.Other,
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            RefundPayoutMethodId = 1,
            Notes = "Observación"
        });

        // Merchandise exchange with a physical cash payment leg.
        await AssertCashLocked(new CreateSalesReturnRequest
        {
            ReasonCategory = SalesReturnReasonCategory.Other,
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            Notes = "Observación",
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Payments = new List<ReturnExchangePaymentRequest>
                {
                    new() { PaymentMethodId = 1, Amount = 5m, AmountLocal = 250m }
                }
            }
        });

        // Explicit electronic payout method (id 3 = Punto de Venta) is allowed; the request then
        // reaches sale validation and fails with KeyNotFoundException, never the cash lock.
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.ExecuteReturnAsync(
                1,
                new CreateSalesReturnRequest
                {
                    ReasonCategory = SalesReturnReasonCategory.Other,
                    ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
                    RefundPayoutMethodId = 3,
                    RefundReferenceNumber = "PM-REF-1",
                    Notes = "Observación"
                },
                actorUserId: 1));

        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.ExecuteReturnAsync(
                1,
                new CreateSalesReturnRequest
                {
                    ReasonCategory = SalesReturnReasonCategory.Other,
                    ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
                    Notes = "Observación",
                    ExchangeOrder = new ReturnExchangeOrderRequest
                    {
                        Payments = new List<ReturnExchangePaymentRequest>
                        {
                            new() { PaymentMethodId = 3, Amount = 5m, AmountLocal = 250m, Reference = "PM-1" }
                        }
                    }
                },
                actorUserId: 1));

        // Store credit and debt reduction never touch physical cash.
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.ExecuteReturnAsync(
                1,
                new CreateSalesReturnRequest
                {
                    ReasonCategory = SalesReturnReasonCategory.Other,
                    ResolutionType = SalesReturnResolutionType.StoreCredit,
                    Notes = "Observación"
                },
                actorUserId: 1));
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.ExecuteReturnAsync(
                1,
                new CreateSalesReturnRequest
                {
                    ReasonCategory = SalesReturnReasonCategory.Other,
                    ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
                    Notes = "Observación"
                },
                actorUserId: 1));
    }

    // ------------------------------------------------------------------ S7 Daily Closure always succeeds

    [Fact]
    public async Task DailyClosure_WhileBothLocksActive_SucceedsAndRolloverOpensUnlocked_ClosedRetainsFlags()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        context.Users.Add(new User
        {
            Id = 1,
            Cedula = "V-10000001",
            Username = "admin1",
            Name = "Admin Cierre",
            FullName = "Admin Cierre",
            Role = UserRole.Admin,
            IsActive = true,
            CanCloseCashDrawer = true,
            CanCloseDailySales = true
        });
        var lockTime = DateTime.UtcNow.AddMinutes(-10);
        context.CashDrawerSessions.Add(new CashDrawerSession
        {
            Id = 1,
            OpenedAt = DateTime.UtcNow.AddHours(-1),
            Status = CashDrawerStatus.Open,
            OpeningBalanceLocal = 1000m,
            OpeningBalanceUsd = 10m,
            OpeningExchangeRate = Rate,
            IsCashOperationsLocked = true,
            CashLockedAtUtc = lockTime,
            CashLockedByUserId = 1,
            IsSalesLocked = true,
            SalesLockedAtUtc = lockTime,
            SalesLockedByUserId = 1
        });
        context.CashDrawerSessionMethodBalances.AddRange(
            new CashDrawerSessionMethodBalance
            {
                CashDrawerSessionId = 1,
                PaymentMethodId = 1,
                PaymentMethodName = "Efectivo USD",
                CurrencyCode = "USD",
                OpeningAmount = 10m
            },
            new CashDrawerSessionMethodBalance
            {
                CashDrawerSessionId = 1,
                PaymentMethodId = 2,
                PaymentMethodName = "Efectivo Bs.S",
                CurrencyCode = "Bs.S",
                OpeningAmount = 1000m
            });
        await context.SaveChangesAsync();

        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(provider => provider.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Rate);
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        var drawer = new CashDrawerService(context);
        var closureService = new DailyClosureService(context, rateProvider.Object, drawer, settings.Object);

        var result = await closureService.CreateClosureFromCommandAsync(
            new CreateClosureCommand(
                DateTime.UtcNow,
                "1",
                "Cierre con bloqueos activos",
                new List<DeclaredPaymentAmount> { new(1, 10m), new(2, 1000m) },
                ActualClosingBalanceUsd: 10m,
                ConfirmDiscrepancy: false,
                IsBlindCashier: false),
            CancellationToken.None);

        Assert.True(result.ClosureId > 0);
        context.ChangeTracker.Clear();
        var closed = await context.CashDrawerSessions.AsNoTracking().SingleAsync(session => session.Id == 1);
        Assert.Equal(CashDrawerStatus.Closed, closed.Status);
        Assert.True(closed.IsCashOperationsLocked);
        Assert.True(closed.IsSalesLocked);
        Assert.Equal(lockTime, closed.CashLockedAtUtc);

        var rollover = await context.CashDrawerSessions.AsNoTracking()
            .SingleAsync(session => session.Status == CashDrawerStatus.Open);
        Assert.NotEqual(1, rollover.Id);
        Assert.False(rollover.IsCashOperationsLocked);
        Assert.False(rollover.IsSalesLocked);
        Assert.Null(rollover.CashLockedAtUtc);
        Assert.Null(rollover.CashLockedByUserId);
        Assert.Null(rollover.SalesLockedAtUtc);
        Assert.Null(rollover.SalesLockedByUserId);
    }

    // ------------------------------------------------------------------ S8 legacy HTTP close retired

    [Fact]
    public async Task LegacyCashDrawerClose_ReturnsClean409RetiredMessageForAnyCallerWithoutClosing()
    {
        using var context = await CreateContextWithLockedSessionAsync();
        var drawer = new Mock<ICashDrawerService>();
        var controller = new CashDrawerController(
            drawer.Object,
            new Mock<ISystemSettingsService>().Object,
            new Mock<IInventoryService>().Object,
            new Mock<IUserService>().Object,
            new Mock<ICurrentUserService>().Object,
            new Mock<ITimeZoneProvider>().Object,
            new CashAdvanceCoordinator(
                context,
                new Mock<ISalesService>().Object,
                drawer.Object,
                new Mock<ISystemSettingsService>().Object))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = Principal(1, "Admin") }
            }
        };

        var result = await controller.CloseSessionAsync(
            new CloseSessionRequest { ActualClosingBalanceLocal = 1000m, CurrentExchangeRate = Rate },
            CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(conflict.Value);
        Assert.Equal(
            "El cierre de caja y dinero se realiza únicamente desde la sección de Cierre Diario.",
            problem.Detail);
        Assert.Equal(problem.Detail, problem.Extensions["message"]);
        drawer.VerifyNoOtherCalls();
        context.ChangeTracker.Clear();
        var session = await context.CashDrawerSessions.AsNoTracking().SingleAsync();
        Assert.Equal(CashDrawerStatus.Open, session.Status);
    }

    // ------------------------------------------------------------------ S2 lock endpoints + audit

    [Fact]
    public async Task GetCurrentLocks_NoActiveSession_Returns200EmptyShape()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var controller = CreateShiftsController(context, 7, "Cashier", UserRole.Cashier, LiveUser(7, UserRole.Cashier, "Cajera"));

        var result = await controller.GetCurrentOperationalLocksAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var dto = Assert.IsType<ShiftOperationalLocksDto>(ok.Value);
        Assert.Null(dto.SessionId);
        Assert.False(dto.IsCashOperationsLocked);
        Assert.False(dto.IsSalesLocked);
        Assert.Null(dto.CashLockedAtUtc);
        Assert.Null(dto.CashLockedByName);
        Assert.Null(dto.SalesLockedByName);
    }

    [Fact]
    public async Task GetCurrentLocks_ActiveLockedSession_ReturnsFlagsTimestampsAndNames()
    {
        using var context = await CreateContextWithLockedSessionAsync(
            cashLocked: true,
            salesLocked: true,
            cashLockedByUserId: 9,
            salesLockedByUserId: 10);
        context.Users.AddRange(
            new User { Id = 9, Cedula = "V-90000009", Username = "uper9", Name = "Supervisora Caja", Role = UserRole.Manager, IsActive = true },
            new User { Id = 10, Cedula = "V-10000010", Username = "admin10", Name = "Administrador Turno", Role = UserRole.Admin, IsActive = true });
        await context.SaveChangesAsync();
        var controller = CreateShiftsController(context, 7, "Cashier", UserRole.Cashier, LiveUser(7, UserRole.Cashier, "Cajera"));

        var result = await controller.GetCurrentOperationalLocksAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var dto = Assert.IsType<ShiftOperationalLocksDto>(ok.Value);
        Assert.Equal(1, dto.SessionId);
        Assert.True(dto.IsCashOperationsLocked);
        Assert.True(dto.IsSalesLocked);
        Assert.NotNull(dto.CashLockedAtUtc);
        Assert.NotNull(dto.SalesLockedAtUtc);
        Assert.Equal(9, dto.CashLockedByUserId);
        Assert.Equal("Supervisora Caja", dto.CashLockedByName);
        Assert.Equal(10, dto.SalesLockedByUserId);
        Assert.Equal("Administrador Turno", dto.SalesLockedByName);

        string json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        foreach (string field in new[]
                 {
                     "sessionId", "isCashOperationsLocked", "cashLockedAtUtc", "cashLockedByUserId",
                     "cashLockedByName", "isSalesLocked", "salesLockedAtUtc", "salesLockedByUserId",
                     "salesLockedByName"
                 })
        {
            Assert.Contains($"\"{field}\"", json, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task LockPermissions_CashierNeedsGrant_ManagerSupervisorAdminAllowed_DriverDenied()
    {
        // Cashier WITH CanCloseDailySales -> allowed.
        using (var context = await CreateContextWithLockedSessionAsync())
        {
            context.Users.Add(new User
            {
                Id = 7,
                Cedula = "V-70000007",
                Username = "cajera7",
                Name = "Cajera",
                Role = UserRole.Cashier,
                IsActive = true,
                CanCloseDailySales = true
            });
            await context.SaveChangesAsync();
            var notifier = new Mock<IShiftOperationalLockNotifier>();
            var controller = CreateShiftsController(
                context,
                7,
                "Cashier",
                UserRole.Cashier,
                LiveUser(7, UserRole.Cashier, "Cajera", canCloseDailySales: true),
                notifier.Object,
                actorName: "Cajera");

            var result = await controller.SetCurrentOperationalLockAsync(
                new SetShiftOperationalLockRequest { LockType = "sales", Locked = true, Reason = "  preventivo  " },
                CancellationToken.None);

            var ok = Assert.IsType<OkObjectResult>(result.Result);
            var dto = Assert.IsType<ShiftOperationalLocksDto>(ok.Value);
            Assert.True(dto.IsSalesLocked);
            Assert.NotNull(dto.SalesLockedAtUtc);
            Assert.Equal(7, dto.SalesLockedByUserId);
            Assert.Equal("Cajera", dto.SalesLockedByName);

            var audit = await SingleAuditAsync(context);
            Assert.Equal(7, audit.UserId);
            Assert.Equal("Cajera", audit.UserName);
            Assert.Equal(1, audit.SessionId);
            Assert.Equal("Sales", audit.LockType);
            Assert.Equal("SHIFT_SALES_LOCKED", audit.Action);
            Assert.Equal("preventivo", audit.Reason);
            Assert.NotEqual(default, audit.TimestampUtc);

            notifier.Verify(
                n => n.NotifyShiftOperationalLocksChangedAsync(1, false, true, It.IsAny<CancellationToken>()),
                Times.Once);
        }

        // Cashier WITHOUT CanCloseDailySales -> 403 and no mutation/audit.
        using (var context = await CreateContextWithLockedSessionAsync())
        {
            var controller = CreateShiftsController(
                context,
                7,
                "Cashier",
                UserRole.Cashier,
                LiveUser(7, UserRole.Cashier, "Cajera", canCloseDailySales: false));

            var result = await controller.SetCurrentOperationalLockAsync(
                new SetShiftOperationalLockRequest { LockType = "Cash", Locked = true },
                CancellationToken.None);

            var forbidden = Assert.IsType<ObjectResult>(result.Result);
            Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
            Assert.Empty(await context.ShiftOperationalLockAudits.ToListAsync());
            context.ChangeTracker.Clear();
            var session = await context.CashDrawerSessions.AsNoTracking().SingleAsync();
            Assert.False(session.IsCashOperationsLocked);
        }

        // Manager, Admin and Supervisor role claim -> allowed.
        foreach (var scenario in new[]
                 {
                     (Role: "Manager", EnumRole: (UserRole?)UserRole.Manager, Live: (UserDto?)LiveUser(20, UserRole.Manager, "Gerente")),
                     (Role: "Admin", EnumRole: (UserRole?)UserRole.Admin, Live: (UserDto?)LiveUser(21, UserRole.Admin, "Administrador")),
                     (Role: "Supervisor", EnumRole: (UserRole?)null, Live: (UserDto?)null)
                 })
        {
            using var context = await CreateContextWithLockedSessionAsync();
            var controller = CreateShiftsController(
                context,
                20,
                scenario.Role,
                scenario.EnumRole,
                scenario.Live,
                actorName: scenario.Role);

            var result = await controller.SetCurrentOperationalLockAsync(
                new SetShiftOperationalLockRequest { LockType = "Cash", Locked = true },
                CancellationToken.None);

            Assert.IsType<OkObjectResult>(result.Result);
            Assert.Single(await context.ShiftOperationalLockAudits.ToListAsync());
        }

        // Driver denied even with role claim.
        using (var context = await CreateContextWithLockedSessionAsync())
        {
            var controller = CreateShiftsController(
                context,
                22,
                "Driver",
                UserRole.Driver,
                LiveUser(22, UserRole.Driver, "Chofer"));

            var result = await controller.SetCurrentOperationalLockAsync(
                new SetShiftOperationalLockRequest { LockType = "Cash", Locked = true },
                CancellationToken.None);

            var forbidden = Assert.IsType<ObjectResult>(result.Result);
            Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
            Assert.Empty(await context.ShiftOperationalLockAudits.ToListAsync());
        }
    }

    [Fact]
    public async Task Unlock_IsAdminOnly_RequiresReason_AndPersistsImmutableAudit()
    {
        var lockedAt = DateTime.UtcNow.AddMinutes(-5);

        // Non-Admin (Manager live + role claim) -> 403 with exact message, no mutation.
        using (var context = await CreateContextWithLockedSessionAsync(cashLocked: true, cashLockedByUserId: 1))
        {
            var controller = CreateShiftsController(
                context,
                30,
                "Manager",
                UserRole.Manager,
                LiveUser(30, UserRole.Manager, "Gerente"));

            var result = await controller.SetCurrentOperationalLockAsync(
                new SetShiftOperationalLockRequest { LockType = "Cash", Locked = false, Reason = "Intento de gerente" },
                CancellationToken.None);

            var forbidden = Assert.IsType<ObjectResult>(result.Result);
            Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
            var problem = Assert.IsType<ProblemDetails>(forbidden.Value);
            Assert.Equal("Solo un Administrador puede desbloquear antes del cierre.", problem.Detail);
            Assert.Empty(await context.ShiftOperationalLockAudits.ToListAsync());
            context.ChangeTracker.Clear();
            var session = await context.CashDrawerSessions.AsNoTracking().SingleAsync();
            Assert.True(session.IsCashOperationsLocked);
        }

        // Admin with blank reason -> 400 exact message, no mutation and no audit row.
        using (var context = await CreateContextWithLockedSessionAsync(cashLocked: true, cashLockedByUserId: 1))
        {
            var controller = CreateShiftsController(
                context,
                1,
                "Admin",
                UserRole.Admin,
                LiveUser(1, UserRole.Admin, "Administrador"));

            var result = await controller.SetCurrentOperationalLockAsync(
                new SetShiftOperationalLockRequest { LockType = "Cash", Locked = false, Reason = "   " },
                CancellationToken.None);

            var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
            Assert.Equal(StatusCodes.Status400BadRequest, badRequest.StatusCode);
            var problem = Assert.IsType<ProblemDetails>(badRequest.Value);
            Assert.Equal("Debe indicar un motivo para desbloquear manualmente antes del cierre.", problem.Detail);
            Assert.Empty(await context.ShiftOperationalLockAudits.ToListAsync());
            context.ChangeTracker.Clear();
            var session = await context.CashDrawerSessions.AsNoTracking().SingleAsync();
            Assert.True(session.IsCashOperationsLocked);
            Assert.Equal(1, session.CashLockedByUserId);
        }

        // Admin with valid reason -> unlocked, audit row persisted with trimmed mandatory reason.
        using (var context = await CreateContextWithLockedSessionAsync(cashLocked: true, cashLockedByUserId: 1))
        {
            var notifier = new Mock<IShiftOperationalLockNotifier>();
            var controller = CreateShiftsController(
                context,
                1,
                "Admin",
                UserRole.Admin,
                LiveUser(1, UserRole.Admin, "Administrador"),
                notifier.Object,
                actorName: "Administrador");

            var result = await controller.SetCurrentOperationalLockAsync(
                new SetShiftOperationalLockRequest { LockType = "cash", Locked = false, Reason = "  Error operativo de turno  " },
                CancellationToken.None);

            var ok = Assert.IsType<OkObjectResult>(result.Result);
            var dto = Assert.IsType<ShiftOperationalLocksDto>(ok.Value);
            Assert.False(dto.IsCashOperationsLocked);
            Assert.Null(dto.CashLockedAtUtc);
            Assert.Null(dto.CashLockedByUserId);
            Assert.Null(dto.CashLockedByName);

            var audit = await SingleAuditAsync(context);
            Assert.Equal(1, audit.UserId);
            Assert.Equal("Administrador", audit.UserName);
            Assert.Equal(1, audit.SessionId);
            Assert.Equal("Cash", audit.LockType);
            Assert.Equal("SHIFT_CASH_UNLOCKED", audit.Action);
            Assert.Equal("Error operativo de turno", audit.Reason);
            Assert.NotEqual(default, audit.TimestampUtc);
            Assert.True(audit.TimestampUtc >= lockedAt);

            context.ChangeTracker.Clear();
            var session = await context.CashDrawerSessions.AsNoTracking().SingleAsync();
            Assert.False(session.IsCashOperationsLocked);
            Assert.Null(session.CashLockedAtUtc);
            Assert.Null(session.CashLockedByUserId);

            notifier.Verify(
                n => n.NotifyShiftOperationalLocksChangedAsync(1, false, false, It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Fact]
    public async Task OperationalLock_SameStateRequest_ReturnsCurrentDtoWithoutDuplicateAudit()
    {
        var fixedLockTime = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        context.CashDrawerSessions.Add(new CashDrawerSession
        {
            Id = 1,
            OpenedAt = DateTime.UtcNow.AddHours(-1),
            Status = CashDrawerStatus.Open,
            OpeningBalanceLocal = 1000m,
            OpeningBalanceUsd = 10m,
            OpeningExchangeRate = Rate,
            IsSalesLocked = true,
            SalesLockedAtUtc = fixedLockTime,
            SalesLockedByUserId = 1
        });
        await context.SaveChangesAsync();
        context.Users.Add(new User
        {
            Id = 1,
            Cedula = "V-10000001",
            Username = "admin1",
            Name = "Administrador",
            Role = UserRole.Admin,
            IsActive = true
        });
        await context.SaveChangesAsync();

        var notifier = new Mock<IShiftOperationalLockNotifier>();
        var controller = CreateShiftsController(
            context,
            1,
            "Admin",
            UserRole.Admin,
            LiveUser(1, UserRole.Admin, "Administrador"),
            notifier.Object);
        var result = await controller.SetCurrentOperationalLockAsync(
            new SetShiftOperationalLockRequest { LockType = "Sales", Locked = true, Reason = "Repetido" },
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var dto = Assert.IsType<ShiftOperationalLocksDto>(ok.Value);
        Assert.True(dto.IsSalesLocked);
        Assert.Equal(fixedLockTime, dto.SalesLockedAtUtc);
        Assert.Empty(await context.ShiftOperationalLockAudits.ToListAsync());
        notifier.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OperationalLock_InvalidTypeReturns400_AndNoActiveSessionReturns409()
    {
        using (var context = await CreateContextWithLockedSessionAsync())
        {
            var controller = CreateShiftsController(context, 1, "Admin", UserRole.Admin, LiveUser(1, UserRole.Admin, "Administrador"));
            var result = await controller.SetCurrentOperationalLockAsync(
                new SetShiftOperationalLockRequest { LockType = "Both", Locked = true },
                CancellationToken.None);
            var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
            Assert.Equal(StatusCodes.Status400BadRequest, badRequest.StatusCode);
            Assert.IsType<ProblemDetails>(badRequest.Value);
            Assert.Empty(await context.ShiftOperationalLockAudits.ToListAsync());
        }

        using (var context = TestDatabaseFactory.CreateSalesDbContext())
        {
            var controller = CreateShiftsController(context, 1, "Admin", UserRole.Admin, LiveUser(1, UserRole.Admin, "Administrador"));
            var result = await controller.SetCurrentOperationalLockAsync(
                new SetShiftOperationalLockRequest { LockType = "Cash", Locked = true },
                CancellationToken.None);
            var conflict = Assert.IsType<ConflictObjectResult>(result.Result);
            Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
            Assert.IsType<ProblemDetails>(conflict.Value);
            Assert.Empty(await context.ShiftOperationalLockAudits.ToListAsync());
        }
    }

    // ------------------------------------------------------------------ S3 lean active-session payload

    [Fact]
    public async Task ActiveSession_LeanNonAdminPayload_CopiesLockStateFromHeader()
    {
        var lockedAt = DateTime.UtcNow.AddMinutes(-3);
        var drawer = new Mock<ICashDrawerService>();
        drawer.Setup(service => service.GetActiveSessionHeaderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionHeaderDto
            {
                Id = 7,
                OpenedAt = lockedAt,
                Status = CashDrawerStatus.Open,
                OpeningBalanceLocal = 1000m,
                OpeningBalanceUsd = 20m,
                OpeningExchangeRate = Rate,
                IsCashOperationsLocked = true,
                CashLockedAtUtc = lockedAt,
                CashLockedByUserId = 9,
                CashLockedByName = "Supervisora Caja",
                IsSalesLocked = true,
                SalesLockedAtUtc = lockedAt,
                SalesLockedByUserId = 10,
                SalesLockedByName = "Administrador Turno"
            });

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(user => user.UserId).Returns("77");
        currentUser.SetupGet(user => user.UserRole).Returns(UserRole.Cashier);

        var salesDb = TestDatabaseFactory.CreateSalesDbContext();
        var controller = ControllerFactory.CreateCashDrawerController(
            drawer.Object,
            settings.Object,
            salesDb,
            currentUser.Object,
            TestDatabaseFactory.CreateInventoryDbContext(),
            new CashAdvanceCoordinator(salesDb, new Mock<ISalesService>().Object, drawer.Object, settings.Object));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = Principal(77, "Cashier") }
        };

        var result = await controller.GetActiveSessionAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<CashDrawerSessionResponseDto>(ok.Value);
        Assert.Equal(7, payload.Id);
        Assert.True(payload.IsCashOperationsLocked);
        Assert.True(payload.IsSalesLocked);
        Assert.Equal(lockedAt, payload.CashLockedAtUtc);
        Assert.Equal(lockedAt, payload.SalesLockedAtUtc);
        Assert.Equal(9, payload.CashLockedByUserId);
        Assert.Equal("Supervisora Caja", payload.CashLockedByName);
        Assert.Equal(10, payload.SalesLockedByUserId);
        Assert.Equal("Administrador Turno", payload.SalesLockedByName);
        Assert.Equal(0m, payload.OpeningBalanceLocal);
        drawer.Verify(service => service.GetActiveSessionWithTransactionsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // ------------------------------------------------------------------ S4/S9 middleware 423 + SignalR event

    [Fact]
    public async Task GlobalExceptionHandler_MapsShiftOperationalLockedExceptionTo423ProblemJson()
    {
        foreach (var (exception, expectedCode, expectedMessage) in new[]
                 {
                     (ShiftOperationalLockedException.CashLocked(),
                         ShiftOperationalLockedException.CashOperationsLockedCode,
                         ShiftOperationalLockedException.CashOperationsLockedMessage),
                     (ShiftOperationalLockedException.SalesLocked(),
                         ShiftOperationalLockedException.SalesOperationsLockedCode,
                         ShiftOperationalLockedException.SalesOperationsLockedMessage)
                 })
        {
            var middleware = new GlobalExceptionHandlerMiddleware(_ => throw exception);
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = "POST";
            httpContext.Request.Path = "/api/sales/1/complete";
            httpContext.Response.Body = new MemoryStream();

            await middleware.InvokeAsync(httpContext);

            Assert.Equal(423, httpContext.Response.StatusCode);
            Assert.Equal("application/problem+json", httpContext.Response.ContentType);
            httpContext.Response.Body.Position = 0;
            using var document = await JsonDocument.ParseAsync(httpContext.Response.Body);
            var root = document.RootElement;
            Assert.Equal("https://httpstatuses.com/423", root.GetProperty("type").GetString());
            Assert.Equal("Locked", root.GetProperty("title").GetString());
            Assert.Equal(423, root.GetProperty("status").GetInt32());
            Assert.Equal(expectedCode, root.GetProperty("code").GetString());
            Assert.Equal(expectedCode, root.GetProperty("error").GetString());
            Assert.Equal(expectedMessage, root.GetProperty("detail").GetString());
            Assert.Equal(expectedMessage, root.GetProperty("message").GetString());
            Assert.Equal("POST /api/sales/1/complete", root.GetProperty("instance").GetString());
        }
    }

    [Fact]
    public async Task SignalRNotifier_BroadcastsShiftOperationalLocksChangedWithThreeArguments()
    {
        var clientProxy = new Mock<IClientProxy>();
        var clients = new Mock<IHubClients>();
        clients.SetupGet(context => context.All).Returns(clientProxy.Object);
        var hubContext = new Mock<IHubContext<ExchangeRateHub>>();
        hubContext.SetupGet(context => context.Clients).Returns(clients.Object);
        var notifier = new SignalRStoreEventNotifier(hubContext.Object);

        await notifier.NotifyShiftOperationalLocksChangedAsync(7, isCashOperationsLocked: true, isSalesLocked: false);

        clientProxy.Verify(
            proxy => proxy.SendCoreAsync(
                "ShiftOperationalLocksChanged",
                It.Is<object?[]>(args =>
                    args.Length == 3
                    && (int)args[0]! == 7
                    && (bool)args[1]!
                    && !(bool)args[2]!),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
