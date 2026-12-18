using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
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
using Sales.Module;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Exceptions;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Blind cashier shift closure backend contract: server-enforced role guards, blind metadata,
/// per-currency tolerances, two-step recount, electronic auto-gross, separated refunds/outflows,
/// physical-existence rollover and complete Reporte Z.
/// </summary>
public class BlindDailyClosureFlowTests
{
    private const decimal Rate = 50m;
    private const int CashierId = 77;
    private const int UsdCashMethodId = 1;
    private const int BsCashMethodId = 2;
    private const int PosMethodId = 3;
    private const int PagoMovilMethodId = 4;

    private static DateTime EventTime => DateTime.UtcNow.AddMinutes(-1);

    private static (Mock<ISystemSettingsService> Settings, Mock<ITodayExchangeRateProvider> RateProvider) CreateDefaults()
    {
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(provider => provider.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Rate);
        return (settings, rateProvider);
    }

    private static async Task<SalesDbContext> CreateSeededContextAsync(
        decimal openingUsd = 10m,
        decimal openingBsS = 1000m,
        decimal openingRate = Rate)
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        context.Users.Add(new User
        {
            Id = CashierId,
            Cedula = "V-77777777",
            Username = "cashier77",
            Name = "Cajera Turno",
            FullName = "Cajera Turno",
            Role = UserRole.Cashier,
            IsActive = true,
            CanCloseCashDrawer = true,
            CanCloseDailySales = true
        });
        context.CashDrawerSessions.Add(new CashDrawerSession
        {
            Id = 1,
            OpenedAt = DateTime.UtcNow.AddHours(-1),
            Status = CashDrawerStatus.Open,
            OpeningBalanceLocal = openingBsS,
            OpeningBalanceUsd = openingUsd,
            OpeningExchangeRate = openingRate
        });
        context.CashDrawerSessionMethodBalances.AddRange(
            new CashDrawerSessionMethodBalance
            {
                CashDrawerSessionId = 1,
                PaymentMethodId = UsdCashMethodId,
                PaymentMethodName = "Efectivo USD",
                CurrencyCode = "USD",
                OpeningAmount = openingUsd
            },
            new CashDrawerSessionMethodBalance
            {
                CashDrawerSessionId = 1,
                PaymentMethodId = BsCashMethodId,
                PaymentMethodName = "Efectivo Bs.S",
                CurrencyCode = "Bs.S",
                OpeningAmount = openingBsS
            });
        await context.SaveChangesAsync();
        return context;
    }

    private static void AddSaleWithPayment(
        SalesDbContext context,
        int saleId,
        int paymentMethodId,
        decimal usdAmount,
        decimal localAmount,
        string currencyCode,
        DateTime eventTime,
        bool physicalCashLedger,
        decimal? saleTotalUsd = null,
        decimal? saleTotalLocal = null)
    {
        decimal totalUsd = saleTotalUsd ?? usdAmount;
        decimal totalLocal = saleTotalLocal ?? localAmount;
        context.Sales.Add(new Sale
        {
            Id = saleId,
            InvoiceNumber = 1000 + saleId,
            Status = SaleStatus.Completed,
            Date = eventTime,
            CashierId = CashierId,
            AppliedRate = Rate,
            Subtotal = totalUsd,
            SubtotalBsS = totalLocal,
            TotalUSD = totalUsd,
            TotalBsS = totalLocal
        });
        context.SalePayments.Add(new SalePayment
        {
            SaleId = saleId,
            PaymentMethodId = paymentMethodId,
            Amount = usdAmount,
            AmountBsS = localAmount,
            ExchangeRate = Rate,
            CurrencyCode = currencyCode,
            CreatedAt = eventTime
        });
        if (physicalCashLedger)
        {
            context.CashTransactions.Add(new CashTransaction
            {
                SessionId = 1,
                TransactionTime = eventTime,
                Type = CashTransactionType.Income,
                Source = CashTransactionSource.SalePayment,
                AmountUsd = usdAmount,
                AmountLocal = localAmount,
                ExchangeRate = Rate,
                CurrencyCode = currencyCode,
                IsPhysicalCash = true,
                PaymentMethodId = paymentMethodId,
                SaleId = saleId,
                Description = $"Venta POS - Factura N° {1000 + saleId}"
            });
        }
    }

    private static void AddElectronicChangeOutflow(
        SalesDbContext context,
        int saleId,
        int paymentMethodId,
        decimal localAmount,
        decimal usdAmount,
        DateTime eventTime,
        string referenceNumber)
    {
        context.CashTransactions.Add(new CashTransaction
        {
            SessionId = 1,
            TransactionTime = eventTime,
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.SalePayment,
            AmountLocal = localAmount,
            AmountUsd = usdAmount,
            ExchangeRate = Rate,
            CurrencyCode = "Bs.S",
            ReferenceNumber = referenceNumber,
            IsPhysicalCash = false,
            PaymentMethodId = paymentMethodId,
            SaleId = saleId,
            Description = $"Vuelto - Venta POS - Factura N° {1000 + saleId}"
        });
    }

    private static void AddElectronicRefund(
        SalesDbContext context,
        int saleId,
        int paymentMethodId,
        string methodName,
        decimal localAmount,
        decimal usdAmount,
        string referenceNumber,
        DateTime eventTime,
        string returnNumber = "DEV-00001")
    {
        context.SalesReturns.Add(new SalesReturn
        {
            ReturnNumber = returnNumber,
            OriginalOrderId = saleId,
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            RefundPayoutMethodId = paymentMethodId,
            RefundPayoutMethodName = methodName,
            RefundCurrencyCode = "Bs.S",
            RefundReferenceNumber = referenceNumber,
            RefundedLocal = localAmount,
            RefundedUsd = usdAmount,
            RefundIsPhysicalCash = false,
            CreatedByUserId = CashierId,
            AuthorizedByUserId = CashierId,
            CreatedAtUtc = eventTime,
            TotalReturnedBsS = localAmount,
            TotalReturnedUsd = usdAmount,
            OriginalExchangeRate = Rate
        });
    }

    private static DailyClosureService CreateClosureService(
        SalesDbContext context,
        ICashDrawerService drawer,
        ISystemSettingsService? settings = null,
        decimal rate = Rate)
    {
        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(provider => provider.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(rate);
        return new DailyClosureService(context, rateProvider.Object, drawer, settings);
    }

    private static Mock<IUserService> ActiveUserService(UserRole role, bool canCloseDailySales, bool canCloseCashDrawer)
    {
        var userService = new Mock<IUserService>();
        userService.Setup(service => service.GetUserAsync(CashierId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserDto
            {
                Id = CashierId,
                Cedula = "V-77777777",
                Name = "Cajera Turno",
                Role = role,
                IsActive = true,
                CanCloseDailySales = canCloseDailySales,
                CanCloseCashDrawer = canCloseCashDrawer
            });
        return userService;
    }

    private static ClaimsPrincipal Principal(string userId, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static Mock<ICurrentUserService> CurrentUser(string userId, UserRole? role = null)
    {
        var current = new Mock<ICurrentUserService>();
        current.SetupGet(service => service.UserId).Returns(userId);
        current.SetupGet(service => service.UserRole).Returns(role);
        return current;
    }

    private static DailyClosureController CreateDailyClosureController(
        IDailyClosureService closureService,
        string userId,
        string role,
        UserRole? enumRole = null,
        IUserService? userService = null)
    {
        var controller = new DailyClosureController(
            closureService,
            CurrentUser(userId, enumRole).Object,
            userService: userService)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = Principal(userId, role)
                }
            }
        };
        return controller;
    }

    private static void SetIdempotencyKey(DailyClosureController controller, string? key = null)
    {
        controller.ControllerContext.HttpContext.Request.Headers["Idempotency-Key"] =
            key ?? "BLIND-" + Guid.NewGuid().ToString("N");
    }

    private static CreateClosureRequest ClosureRequest(
        bool confirmDiscrepancy,
        string? notes,
        params (int MethodId, decimal Amount)[] details)
        => new()
        {
            ConfirmDiscrepancy = confirmDiscrepancy,
            Notes = notes,
            Details = details.Select(item => new CreateClosureDetailRequest
            {
                PaymentMethodId = item.MethodId,
                ActualAmountBsS = item.Amount
            }).ToList()
        };

    private static CashDrawerController CreateCashDrawerController(
        SalesDbContext context,
        Mock<ICashDrawerService> drawer,
        string userId,
        string role,
        UserRole enumRole,
        bool canCloseCashDrawer)
    {
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(service => service.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
        var userService = ActiveUserService(enumRole, canCloseDailySales: true, canCloseCashDrawer: canCloseCashDrawer);
        var currentUser = CurrentUser(userId, enumRole);
        var coordinator = new CashAdvanceCoordinator(
            context,
            new Mock<ISalesService>().Object,
            drawer.Object,
            settings.Object);
        var controller = new CashDrawerController(
            drawer.Object,
            settings.Object,
            inventory.Object,
            userService.Object,
            currentUser.Object,
            new TimeZoneProvider(settings.Object),
            coordinator)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = Principal(userId, role)
                }
            }
        };
        controller.ControllerContext.HttpContext.Request.Headers["Idempotency-Key"] =
            "DRAWER-" + Guid.NewGuid().ToString("N");
        return controller;
    }

    // ------------------------------------------------------------------ S1/S2 role guards

    [Fact]
    public async Task ExpectedTotalsAndPreview_CashierWithGrantReturns403_AdminManagerSupervisorReturnOk()
    {
        var service = new Mock<IDailyClosureService>();
        var date = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        service.Setup(s => s.GetExpectedTotalsByPaymentMethodAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ExpectedTotalDto>());
        service.Setup(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DailyClosurePreviewDto(
                date,
                Rate,
                new List<ExpectedTotalDto>(),
                Array.Empty<ElectronicRefundClosureDto>(),
                RefundsSummaryDto.Empty,
                Array.Empty<RefundByMethodDto>(),
                Array.Empty<RefundItemDto>(),
                Array.Empty<ElectronicChangeClosureDto>()));

        var cashierUserService = ActiveUserService(UserRole.Cashier, canCloseDailySales: true, canCloseCashDrawer: true);
        var cashierController = CreateDailyClosureController(
            service.Object,
            CashierId.ToString(),
            "Cashier",
            UserRole.Cashier,
            cashierUserService.Object);

        var deniedTotals = await cashierController.GetExpectedTotalsAsync(date, CancellationToken.None);
        var deniedPreview = await cashierController.GetPreviewAsync(date, CancellationToken.None);
        AssertForbidden(deniedTotals);
        AssertForbidden(deniedPreview);

        var roleCases = new (string Role, UserRole? EnumRole, IUserService? UserService)[]
        {
            ("Admin", UserRole.Admin, ActiveUserService(UserRole.Admin, false, false).Object),
            ("Manager", UserRole.Manager, ActiveUserService(UserRole.Manager, false, false).Object),
            ("Supervisor", null, null)
        };
        foreach (var roleCase in roleCases)
        {
            var controller = CreateDailyClosureController(
                service.Object,
                CashierId.ToString(),
                roleCase.Role,
                roleCase.EnumRole,
                roleCase.UserService);
            var totals = await controller.GetExpectedTotalsAsync(date, CancellationToken.None);
            var preview = await controller.GetPreviewAsync(date, CancellationToken.None);
            Assert.IsType<OkObjectResult>(totals.Result);
            Assert.IsType<OkObjectResult>(preview.Result);
        }

        service.Verify(
            s => s.GetExpectedTotalsByPaymentMethodAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
        service.Verify(
            s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));

        foreach (string methodName in new[]
                 {
                     nameof(DailyClosureController.GetExpectedTotalsAsync),
                     nameof(DailyClosureController.GetPreviewAsync)
                 })
        {
            var attribute = typeof(DailyClosureController).GetMethod(methodName)!
                .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
                .Cast<AuthorizeAttribute>()
                .Single();
            Assert.Equal("Admin,Manager,Supervisor", attribute.Roles);
        }
    }

    private static void AssertForbidden<T>(ActionResult<T> result)
    {
        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, objectResult.StatusCode);
    }

    // ------------------------------------------------------------------ S2 blind metadata

    [Fact]
    public async Task BlindPaymentMethods_OnlyOpeningOrActivity_NetZeroIncluded_UnusedExcluded_NoExpectedAmounts()
    {
        using var context = await CreateSeededContextAsync(openingUsd: 10m, openingBsS: 0m);
        var eventTime = EventTime;

        // Method 2: incoming 500 + physical cash advance expense 500 => net expected zero but real activity.
        AddSaleWithPayment(context, 301, BsCashMethodId, usdAmount: 10m, localAmount: 500m, "Bs.S", eventTime, physicalCashLedger: false);
        context.CashTransactions.Add(new CashTransaction
        {
            SessionId = 1,
            TransactionTime = eventTime,
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.CashAdvance,
            AmountUsd = 10m,
            AmountLocal = 500m,
            ExchangeRate = Rate,
            CurrencyCode = "Bs.S",
            IsPhysicalCash = true,
            PaymentMethodId = BsCashMethodId,
            Description = "Adelanto de efectivo"
        });
        // Method 3: electronic movement. Methods 4 and 5 stay unused active zero methods.
        AddSaleWithPayment(context, 302, PosMethodId, usdAmount: 4m, localAmount: 200m, "Bs.S", eventTime, physicalCashLedger: false);
        await context.SaveChangesAsync();

        var (settings, _) = CreateDefaults();
        var service = CreateClosureService(context, new CashDrawerService(context), settings.Object);

        var methods = await service.GetBlindPaymentMethodsAsync(DateTime.UtcNow);

        Assert.Equal(new[] { UsdCashMethodId, BsCashMethodId, PosMethodId }, methods.Select(method => method.Id));
        var usdCash = methods.Single(method => method.Id == UsdCashMethodId);
        Assert.Equal("USD", usdCash.Currency);
        Assert.True(usdCash.IsCash);
        Assert.True(usdCash.HasActivity);
        Assert.Equal(Rate, usdCash.ExchangeRate);
        Assert.Equal(0.05m, usdCash.UsdTolerance);
        Assert.Equal(5.00m, usdCash.BsSTolerance);
        var localCash = methods.Single(method => method.Id == BsCashMethodId);
        Assert.Equal("Bs.S", localCash.Currency);
        Assert.True(localCash.IsCash);
        Assert.True(localCash.HasActivity);
        var pos = methods.Single(method => method.Id == PosMethodId);
        Assert.False(pos.IsCash);
        Assert.True(pos.HasActivity);
        Assert.DoesNotContain(methods, method => method.Id == PagoMovilMethodId || method.Id == 5);

        Assert.DoesNotContain(
            typeof(ShiftPaymentMethodDto).GetProperties(),
            property => property.Name.Contains("Expected", StringComparison.OrdinalIgnoreCase));
        string json = JsonSerializer.Serialize(methods, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        Assert.DoesNotContain("expected", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"isCash\":true", json, StringComparison.Ordinal);
        Assert.Contains("\"hasActivity\":true", json, StringComparison.Ordinal);
        Assert.Contains("\"usdTolerance\":0.05", json, StringComparison.Ordinal);
        Assert.Contains("\"bsSTolerance\":5.00", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BlindPaymentMethods_CashierRequiresLiveActiveGrant_AdminAndManagerAllowedByRole()
    {
        var service = new Mock<IDailyClosureService>();
        service.Setup(s => s.GetBlindPaymentMethodsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ShiftPaymentMethodDto>());

        // Identified Cashier without active grant => forbidden before service.
        var deniedUserService = ActiveUserService(UserRole.Cashier, canCloseDailySales: false, canCloseCashDrawer: true);
        var denied = new ShiftsController(
            service.Object,
            CurrentUser(CashierId.ToString(), UserRole.Cashier).Object,
            userService: deniedUserService.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = Principal(CashierId.ToString(), "Cashier") }
            }
        };
        var deniedResult = await denied.GetCurrentPaymentMethodsAsync(CancellationToken.None);
        var deniedObject = Assert.IsType<ObjectResult>(deniedResult);
        Assert.Equal(StatusCodes.Status403Forbidden, deniedObject.StatusCode);
        service.Verify(
            s => s.GetBlindPaymentMethodsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Identified Cashier with active grant => OK.
        var allowedUserService = ActiveUserService(UserRole.Cashier, canCloseDailySales: true, canCloseCashDrawer: false);
        var allowed = new ShiftsController(
            service.Object,
            CurrentUser(CashierId.ToString(), UserRole.Cashier).Object,
            userService: allowedUserService.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = Principal(CashierId.ToString(), "Cashier") }
            }
        };
        Assert.IsType<OkObjectResult>(await allowed.GetCurrentPaymentMethodsAsync(CancellationToken.None));

        // Admin/Manager role allowed regardless of per-user flag.
        foreach (var role in new[] { UserRole.Admin, UserRole.Manager })
        {
            var userService = ActiveUserService(role, canCloseDailySales: false, canCloseCashDrawer: false);
            var controller = new ShiftsController(
                service.Object,
                CurrentUser(CashierId.ToString(), role).Object,
                userService: userService.Object)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = Principal(CashierId.ToString(), role.ToString()) }
                }
            };
            Assert.IsType<OkObjectResult>(await controller.GetCurrentPaymentMethodsAsync(CancellationToken.None));
        }
    }

    // ------------------------------------------------------------------ S4/S5/S6/S7 blind closure

    [Fact]
    public async Task BlindClose_WithinTolerance_CommitsAttemptOne_AutoGrossElectronicsAndSeparatedAudit()
    {
        using var context = await CreateSeededContextAsync(openingUsd: 10m, openingBsS: 1000m);
        var eventTime = EventTime;
        AddSaleWithPayment(context, 101, PosMethodId, usdAmount: 10m, localAmount: 500m, "Bs.S", eventTime, physicalCashLedger: false);
        AddSaleWithPayment(context, 102, UsdCashMethodId, usdAmount: 5m, localAmount: 250m, "USD", eventTime, physicalCashLedger: true);
        AddSaleWithPayment(context, 103, BsCashMethodId, usdAmount: 4m, localAmount: 200m, "Bs.S", eventTime, physicalCashLedger: true);
        AddSaleWithPayment(context, 104, PagoMovilMethodId, usdAmount: 6m, localAmount: 300m, "Bs.S", eventTime, physicalCashLedger: false);
        AddElectronicChangeOutflow(context, 101, PagoMovilMethodId, localAmount: 100m, usdAmount: 2m, eventTime, "PM-CHG-1");
        AddElectronicRefund(context, 101, PagoMovilMethodId, "Pago Móvil", localAmount: 150m, usdAmount: 3m, "REF-RET-1", eventTime, "DEV-REF-1");
        await context.SaveChangesAsync();

        var (settings, _) = CreateDefaults();
        var drawer = new CashDrawerService(context);
        var closureService = CreateClosureService(context, drawer, settings.Object);
        var controller = CreateDailyClosureController(
            closureService,
            CashierId.ToString(),
            "Cashier",
            UserRole.Cashier,
            ActiveUserService(UserRole.Cashier, canCloseDailySales: true, canCloseCashDrawer: true).Object);

        SetIdempotencyKey(controller);
        var request = ClosureRequest(
            confirmDiscrepancy: false,
            notes: null,
            (UsdCashMethodId, 15.03m),
            (BsCashMethodId, 1196.00m),
            (PosMethodId, 999m)); // bogus electronic declaration must be ignored

        var result = await controller.CreateClosureAsync(request, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var body = Assert.IsType<CloseShiftResult>(ok.Value);
        Assert.Null(body.Observation);
        Assert.Equal(15.03m, body.ActualClosingBalanceUsd);
        Assert.Equal(15.00m, body.ExpectedClosingBalanceUsd);
        Assert.Equal(0.03m, body.DifferenceUsd);

        var usdDetail = body.Details.Single(detail => detail.PaymentMethodId == UsdCashMethodId);
        Assert.Equal(15.03m, usdDetail.DeclaredAmount);
        Assert.Equal(15.00m, usdDetail.SystemAmount);
        Assert.Equal(0.03m, usdDetail.Difference);
        Assert.Equal(ClosureStatus.Balanced, usdDetail.Status);

        var bsDetail = body.Details.Single(detail => detail.PaymentMethodId == BsCashMethodId);
        Assert.Equal(1196.00m, bsDetail.DeclaredAmount);
        Assert.Equal(1200.00m, bsDetail.SystemAmount);
        Assert.Equal(-4.00m, bsDetail.Difference);
        Assert.Equal(ClosureStatus.Balanced, bsDetail.Status);

        var posDetail = body.Details.Single(detail => detail.PaymentMethodId == PosMethodId);
        Assert.Equal(500m, posDetail.DeclaredAmount);
        Assert.Equal(500m, posDetail.SystemAmount);
        Assert.Equal(0m, posDetail.Difference);
        Assert.Equal(ClosureStatus.Balanced, posDetail.Status);

        var pagoDetail = body.Details.Single(detail => detail.PaymentMethodId == PagoMovilMethodId);
        Assert.Equal(300m, pagoDetail.DeclaredAmount);
        Assert.Equal(300m, pagoDetail.SystemAmount);
        Assert.Equal(0m, pagoDetail.Difference);

        var outflow = Assert.Single(body.ElectronicChangeOutflows!);
        Assert.Equal("PM-CHG-1", outflow.ReferenceNumber);
        Assert.Equal("Pago Móvil", outflow.PaymentMethodName);
        Assert.Equal(100m, outflow.AmountLocal);
        Assert.Equal(2m, outflow.AmountUsd);

        Assert.NotNull(body.RefundsSummary);
        Assert.Equal(150m, body.RefundsSummary!.TotalRefundsBsS);
        Assert.Equal(150m, body.RefundsSummary.ElectronicRefundsBsS);
        Assert.Single(body.ElectronicRefunds!);
        Assert.Single(body.RefundItems!);

        // Persisted closure readback keeps separated audit fields and observation contract.
        var loaded = await closureService.GetClosureAsync(body.ClosureId);
        Assert.NotNull(loaded);
        Assert.Single(loaded!.ElectronicChangeOutflows!);
        Assert.Equal(150m, loaded.RefundsSummary!.TotalRefundsBsS);
        Assert.Equal(5, loaded.Details.Count);

        // Rollover opens the next session with the exact declared physical existences.
        var nextSession = await context.CashDrawerSessions.AsNoTracking()
            .SingleAsync(session => session.Status == CashDrawerStatus.Open);
        var nextBalances = await context.CashDrawerSessionMethodBalances.AsNoTracking()
            .Where(row => row.CashDrawerSessionId == nextSession.Id)
            .ToListAsync();
        Assert.Equal(15.03m, nextBalances.Single(row => row.PaymentMethodId == UsdCashMethodId).OpeningAmount);
        Assert.Equal(1196.00m, nextBalances.Single(row => row.PaymentMethodId == BsCashMethodId).OpeningAmount);

        var adjustments = await context.CashTransactions.AsNoTracking()
            .Where(transaction => transaction.SessionId == 1
                && transaction.Source == CashTransactionSource.ManualAdjustment)
            .ToListAsync();
        Assert.Equal(2, adjustments.Count);
        var usdAdjustment = adjustments.Single(transaction => transaction.PaymentMethodId == UsdCashMethodId);
        Assert.Equal(CashTransactionType.Income, usdAdjustment.Type);
        Assert.Equal(1.5m, usdAdjustment.AmountLocal);
        var bsAdjustment = adjustments.Single(transaction => transaction.PaymentMethodId == BsCashMethodId);
        Assert.Equal(CashTransactionType.Expense, bsAdjustment.Type);
        Assert.Equal(4m, bsAdjustment.AmountLocal);
    }

    [Fact]
    public async Task BlindClose_OutsideTolerance_Recount409WithoutExpectedData_BlankNote400_ThenConfirmedObservationCommits()
    {
        using var context = await CreateSeededContextAsync(openingUsd: 10m, openingBsS: 1000m);
        var eventTime = EventTime;
        AddSaleWithPayment(context, 101, PosMethodId, usdAmount: 10m, localAmount: 500m, "Bs.S", eventTime, physicalCashLedger: false);
        AddSaleWithPayment(context, 102, UsdCashMethodId, usdAmount: 5m, localAmount: 250m, "USD", eventTime, physicalCashLedger: true);
        AddSaleWithPayment(context, 103, BsCashMethodId, usdAmount: 4m, localAmount: 200m, "Bs.S", eventTime, physicalCashLedger: true);
        await context.SaveChangesAsync();

        var (settings, _) = CreateDefaults();
        var drawer = new CashDrawerService(context);
        var closureService = CreateClosureService(context, drawer, settings.Object);
        var controller = CreateDailyClosureController(
            closureService,
            CashierId.ToString(),
            "Cashier",
            UserRole.Cashier,
            ActiveUserService(UserRole.Cashier, canCloseDailySales: true, canCloseCashDrawer: true).Object);

        // Attempt 1 outside USD tolerance -> 409 neutral recount contract, no persistence/rollover.
        SetIdempotencyKey(controller);
        var outsideRequest = ClosureRequest(confirmDiscrepancy: false, notes: null, (UsdCashMethodId, 12m), (BsCashMethodId, 1198m));
        var first = await controller.CreateClosureAsync(outsideRequest, CancellationToken.None);
        var conflict = Assert.IsType<ConflictObjectResult>(first);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(conflict.Value);
        Assert.Equal("BLIND_RECOUNT_REQUIRED", problem.Extensions["code"]);
        Assert.True(Assert.IsType<bool>(problem.Extensions["requiresRecount"]));
        Assert.Equal(
            "Se detectó una diferencia en el conteo de efectivo. Verifica tus billetes y vuelve a confirmar.",
            problem.Extensions["message"]);
        string conflictJson = JsonSerializer.Serialize(problem, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        Assert.DoesNotContain("expected", conflictJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("totalExpected", conflictJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("totalActual", conflictJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("totalDifference", conflictJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("differenceUsd", conflictJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("declared", conflictJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("details", conflictJson, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await context.DailyClosures.AsNoTracking().ToListAsync());
        Assert.Equal(1, await context.CashDrawerSessions.AsNoTracking().CountAsync());

        // Attempt 2 with confirm but blank note -> 400 exact message, still no persistence.
        SetIdempotencyKey(controller);
        var blankNoteRequest = ClosureRequest(confirmDiscrepancy: true, notes: "   ", (UsdCashMethodId, 12m), (BsCashMethodId, 1198m));
        var second = await controller.CreateClosureAsync(blankNoteRequest, CancellationToken.None);
        var badRequest = Assert.IsType<BadRequestObjectResult>(second);
        Assert.Equal(StatusCodes.Status400BadRequest, badRequest.StatusCode);
        var validationProblem = Assert.IsType<ProblemDetails>(badRequest.Value);
        Assert.Equal(
            "Debe ingresar una observación explicando la diferencia antes de confirmar el cierre.",
            validationProblem.Extensions["message"]);
        Assert.Empty(await context.DailyClosures.AsNoTracking().ToListAsync());
        Assert.Equal(1, await context.CashDrawerSessions.AsNoTracking().CountAsync());

        // Attempt 2 valid note commits, persists trimmed observation, ManualAdjustment and physical rollover.
        SetIdempotencyKey(controller);
        var confirmedRequest = ClosureRequest(confirmDiscrepancy: true, notes: "  Faltó efectivo en gaveta USD  ", (UsdCashMethodId, 12m), (BsCashMethodId, 1198m));
        confirmedRequest.NextOpeningFundLocal = 500m;
        confirmedRequest.NextOpeningFundUsd = 50m;
        var confirmed = await controller.CreateClosureAsync(confirmedRequest, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(confirmed);
        var body = Assert.IsType<CloseShiftResult>(ok.Value);
        Assert.Equal("Faltó efectivo en gaveta USD", body.Observation);
        Assert.Equal(15.00m, body.ExpectedClosingBalanceUsd);
        Assert.Equal(12.00m, body.ActualClosingBalanceUsd);
        Assert.Equal(-3.00m, body.DifferenceUsd);

        var usdDetail = body.Details.Single(detail => detail.PaymentMethodId == UsdCashMethodId);
        Assert.Equal(12m, usdDetail.DeclaredAmount);
        Assert.Equal(15m, usdDetail.SystemAmount);
        Assert.Equal(-3m, usdDetail.Difference);
        Assert.Equal(ClosureStatus.Shortage, usdDetail.Status);
        var bsDetail = body.Details.Single(detail => detail.PaymentMethodId == BsCashMethodId);
        Assert.Equal(1198m, bsDetail.DeclaredAmount);
        Assert.Equal(1200m, bsDetail.SystemAmount);
        Assert.Equal(-2m, bsDetail.Difference);
        Assert.Equal(ClosureStatus.Balanced, bsDetail.Status);
        var posDetail = body.Details.Single(detail => detail.PaymentMethodId == PosMethodId);
        Assert.Equal(500m, posDetail.DeclaredAmount);
        Assert.Equal(500m, posDetail.SystemAmount);
        Assert.Equal(0m, posDetail.Difference);

        var savedClosure = await context.DailyClosures.AsNoTracking().SingleAsync();
        Assert.Equal("Faltó efectivo en gaveta USD", savedClosure.Observation);

        var nextSession = await context.CashDrawerSessions.AsNoTracking()
            .SingleAsync(session => session.Status == CashDrawerStatus.Open);
        var nextBalances = await context.CashDrawerSessionMethodBalances.AsNoTracking()
            .Where(row => row.CashDrawerSessionId == nextSession.Id)
            .ToListAsync();
        // Explicit next-fund overrides are ignored for blind cashier: counted existence wins.
        Assert.Equal(12m, nextBalances.Single(row => row.PaymentMethodId == UsdCashMethodId).OpeningAmount);
        Assert.Equal(1198m, nextBalances.Single(row => row.PaymentMethodId == BsCashMethodId).OpeningAmount);

        var adjustments = await context.CashTransactions.AsNoTracking()
            .Where(transaction => transaction.SessionId == 1
                && transaction.Source == CashTransactionSource.ManualAdjustment)
            .ToListAsync();
        var usdAdjustment = adjustments.Single(transaction => transaction.PaymentMethodId == UsdCashMethodId);
        Assert.Equal(CashTransactionType.Expense, usdAdjustment.Type);
        Assert.Equal(150m, usdAdjustment.AmountLocal);
        Assert.Equal(3m, usdAdjustment.AmountUsd);
        Assert.Contains("faltante", usdAdjustment.Description);
        var bsAdjustment = adjustments.Single(transaction => transaction.PaymentMethodId == BsCashMethodId);
        Assert.Equal(CashTransactionType.Expense, bsAdjustment.Type);
        Assert.Equal(2m, bsAdjustment.AmountLocal);

        // Full Reporte Z surfaces: closure readback, shift report and Admin breakdown observation.
        var closureDto = await closureService.GetClosureAsync(body.ClosureId);
        Assert.NotNull(closureDto);
        Assert.Equal("Faltó efectivo en gaveta USD", closureDto!.Observation);
        Assert.Single(closureDto.Details, detail => detail.PaymentMethodId == PosMethodId && detail.ExpectedAmountBsS == 500m);

        var shiftsController = new ShiftsController(
            closureService,
            CurrentUser("1", UserRole.Admin).Object,
            systemSettingsService: settings.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = Principal("1", "Admin") }
            }
        };
        var reportAction = await shiftsController.GetReportByIdAsync(body.ClosureId, CancellationToken.None);
        var reportOk = Assert.IsType<OkObjectResult>(reportAction);
        var report = Assert.IsType<ShiftReportDto>(reportOk.Value);
        Assert.Equal("Faltó efectivo en gaveta USD", report.Observation);
        Assert.NotEmpty(report.Details);
        Assert.Equal(ClosureStatus.Shortage, report.Details.Single(detail => detail.PaymentMethodId == UsdCashMethodId).Status);
        Assert.Equal(ClosureStatus.Balanced, report.Details.Single(detail => detail.PaymentMethodId == BsCashMethodId).Status);
        Assert.NotNull(report.RefundsSummary);

        var breakdown = await closureService.GetCashierBreakdownByClosureIdAsync(body.ClosureId);
        Assert.NotNull(breakdown);
        Assert.Equal("Faltó efectivo en gaveta USD", breakdown!.Observation);
    }

    [Fact]
    public async Task BlindClose_CorrectedTypoWithinToleranceOnSecondAttempt_CommitsWithoutNote()
    {
        using var context = await CreateSeededContextAsync(openingUsd: 10m, openingBsS: 1000m);
        var eventTime = EventTime;
        AddSaleWithPayment(context, 102, UsdCashMethodId, usdAmount: 5m, localAmount: 250m, "USD", eventTime, physicalCashLedger: true);
        AddSaleWithPayment(context, 103, BsCashMethodId, usdAmount: 4m, localAmount: 200m, "Bs.S", eventTime, physicalCashLedger: true);
        await context.SaveChangesAsync();

        var (settings, _) = CreateDefaults();
        var drawer = new CashDrawerService(context);
        var closureService = CreateClosureService(context, drawer, settings.Object);
        var controller = CreateDailyClosureController(
            closureService,
            CashierId.ToString(),
            "Cashier",
            UserRole.Cashier,
            ActiveUserService(UserRole.Cashier, canCloseDailySales: true, canCloseCashDrawer: true).Object);

        SetIdempotencyKey(controller);
        var wrong = await controller.CreateClosureAsync(
            ClosureRequest(confirmDiscrepancy: false, notes: null, (UsdCashMethodId, 12m), (BsCashMethodId, 1199m)),
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<ConflictObjectResult>(wrong).StatusCode);
        Assert.Empty(await context.DailyClosures.AsNoTracking().ToListAsync());

        SetIdempotencyKey(controller);
        var corrected = await controller.CreateClosureAsync(
            ClosureRequest(confirmDiscrepancy: true, notes: "   ", (UsdCashMethodId, 15.02m), (BsCashMethodId, 1199m)),
            CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(corrected);
        var body = Assert.IsType<CloseShiftResult>(ok.Value);
        Assert.Null(body.Observation);

        var savedClosure = await context.DailyClosures.AsNoTracking().SingleAsync();
        Assert.Null(savedClosure.Observation);
        var nextSession = await context.CashDrawerSessions.AsNoTracking()
            .SingleAsync(session => session.Status == CashDrawerStatus.Open);
        var nextBalances = await context.CashDrawerSessionMethodBalances.AsNoTracking()
            .Where(row => row.CashDrawerSessionId == nextSession.Id)
            .ToListAsync();
        Assert.Equal(15.02m, nextBalances.Single(row => row.PaymentMethodId == UsdCashMethodId).OpeningAmount);
        Assert.Equal(1199m, nextBalances.Single(row => row.PaymentMethodId == BsCashMethodId).OpeningAmount);
    }

    [Fact]
    public async Task BlindClose_UsdSaleWithMixedChange_ExpectedUsdFive_BsSUnchanged_PagoMovilGrossAndOutflowSeparated()
    {
        using var context = await CreateSeededContextAsync(openingUsd: 0m, openingBsS: 0m);
        var eventTime = EventTime;

        AddSaleWithPayment(
            context,
            saleId: 201,
            paymentMethodId: UsdCashMethodId,
            usdAmount: 10m,
            localAmount: 500m,
            currencyCode: "USD",
            eventTime: eventTime,
            physicalCashLedger: true,
            saleTotalUsd: 1m,
            saleTotalLocal: 50m);
        // $5 USD physical change.
        context.CashTransactions.Add(new CashTransaction
        {
            SessionId = 1,
            TransactionTime = eventTime,
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.SalePayment,
            AmountLocal = 250m,
            AmountUsd = 5m,
            ExchangeRate = Rate,
            CurrencyCode = "USD",
            IsPhysicalCash = true,
            PaymentMethodId = UsdCashMethodId,
            SaleId = 201,
            Description = "Vuelto — Venta POS — Factura N° 1201"
        });
        // Remaining mixed change through Pago Móvil (electronic, reference required).
        AddElectronicChangeOutflow(context, saleId: 201, PagoMovilMethodId, localAmount: 200m, usdAmount: 4m, eventTime, referenceNumber: "PM-CHG-9");
        AddSaleWithPayment(context, saleId: 202, PagoMovilMethodId, usdAmount: 20m, localAmount: 1000m, "Bs.S", eventTime, physicalCashLedger: false);
        await context.SaveChangesAsync();

        var (settings, _) = CreateDefaults();
        var closureService = CreateClosureService(context, new CashDrawerService(context), settings.Object);
        var controller = CreateDailyClosureController(
            closureService,
            CashierId.ToString(),
            "Cashier",
            UserRole.Cashier,
            ActiveUserService(UserRole.Cashier, canCloseDailySales: true, canCloseCashDrawer: true).Object);

        SetIdempotencyKey(controller);
        var result = await controller.CreateClosureAsync(
            ClosureRequest(confirmDiscrepancy: false, notes: null, (UsdCashMethodId, 5.00m)),
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var body = Assert.IsType<CloseShiftResult>(ok.Value);
        Assert.Equal(5.00m, body.ActualClosingBalanceUsd);
        Assert.Equal(5.00m, body.ExpectedClosingBalanceUsd);
        Assert.Equal(0m, body.DifferenceUsd);

        var usdDetail = body.Details.Single(detail => detail.PaymentMethodId == UsdCashMethodId);
        Assert.Equal("USD", usdDetail.Currency);
        Assert.Equal(5.00m, usdDetail.SystemAmount);
        Assert.Equal(5.00m, usdDetail.DeclaredAmount);
        Assert.Equal(0m, usdDetail.Difference);
        Assert.Equal(ClosureStatus.Balanced, usdDetail.Status);

        var bsCashDetail = body.Details.Single(detail => detail.PaymentMethodId == BsCashMethodId);
        Assert.Equal("Bs.S", bsCashDetail.Currency);
        Assert.Equal(0m, bsCashDetail.SystemAmount);
        Assert.Equal(0m, bsCashDetail.DeclaredAmount);
        Assert.Equal(0m, bsCashDetail.Difference);

        var pagoDetail = body.Details.Single(detail => detail.PaymentMethodId == PagoMovilMethodId);
        Assert.Equal(1000m, pagoDetail.SystemAmount);
        Assert.Equal(1000m, pagoDetail.DeclaredAmount);
        Assert.Equal(0m, pagoDetail.Difference);

        var outflow = Assert.Single(body.ElectronicChangeOutflows!);
        Assert.Equal("PM-CHG-9", outflow.ReferenceNumber);
        Assert.Equal("Pago Móvil", outflow.PaymentMethodName);
        Assert.Equal(200m, outflow.AmountLocal);
        Assert.Equal(4m, outflow.AmountUsd);
    }

    [Fact]
    public async Task BlindClose_CustomToleranceSettingsOverrideDefaults_IncludingExactBoundary()
    {
        using var context = await CreateSeededContextAsync(openingUsd: 10m, openingBsS: 1000m);
        var eventTime = EventTime;
        AddSaleWithPayment(context, 102, UsdCashMethodId, usdAmount: 5m, localAmount: 250m, "USD", eventTime, physicalCashLedger: true);
        AddSaleWithPayment(context, 103, BsCashMethodId, usdAmount: 4m, localAmount: 200m, "Bs.S", eventTime, physicalCashLedger: true);
        await context.SaveChangesAsync();

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        settings.Setup(service => service.GetSettingAsync(Core.Constants.SettingKeys.DailyClosureToleranceUsd)).ReturnsAsync("0.20");
        settings.Setup(service => service.GetSettingAsync(Core.Constants.SettingKeys.DailyClosureToleranceBsS)).ReturnsAsync("10.00");
        var drawer = new CashDrawerService(context);
        var closureService = CreateClosureService(context, drawer, settings.Object);

        var metadata = await closureService.GetBlindPaymentMethodsAsync(DateTime.UtcNow);
        var usdMetadata = metadata.Single(method => method.Id == UsdCashMethodId);
        Assert.Equal(0.20m, usdMetadata.UsdTolerance);
        Assert.Equal(10.00m, usdMetadata.BsSTolerance);

        var controller = CreateDailyClosureController(
            closureService,
            CashierId.ToString(),
            "Cashier",
            UserRole.Cashier,
            ActiveUserService(UserRole.Cashier, canCloseDailySales: true, canCloseCashDrawer: true).Object);
        SetIdempotencyKey(controller);
        // Exact boundary 0.20 USD and 8.00 Bs.S are within custom tolerances (outside defaults).
        var result = await controller.CreateClosureAsync(
            ClosureRequest(confirmDiscrepancy: false, notes: null, (UsdCashMethodId, 15.20m), (BsCashMethodId, 1208m)),
            CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        var body = Assert.IsType<CloseShiftResult>(ok.Value);
        Assert.Equal(ClosureStatus.Balanced, body.Details.Single(detail => detail.PaymentMethodId == UsdCashMethodId).Status);
        Assert.Equal(ClosureStatus.Balanced, body.Details.Single(detail => detail.PaymentMethodId == BsCashMethodId).Status);
        Assert.Null(body.Observation);
    }

    [Fact]
    public async Task BlindClose_CustomToleranceStrictlyGreater_RequiresRecount()
    {
        using var context = await CreateSeededContextAsync(openingUsd: 10m, openingBsS: 1000m);
        var eventTime = EventTime;
        AddSaleWithPayment(context, 102, UsdCashMethodId, usdAmount: 5m, localAmount: 250m, "USD", eventTime, physicalCashLedger: true);
        AddSaleWithPayment(context, 103, BsCashMethodId, usdAmount: 4m, localAmount: 200m, "Bs.S", eventTime, physicalCashLedger: true);
        await context.SaveChangesAsync();

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        settings.Setup(service => service.GetSettingAsync(Core.Constants.SettingKeys.DailyClosureToleranceUsd)).ReturnsAsync("0.20");
        settings.Setup(service => service.GetSettingAsync(Core.Constants.SettingKeys.DailyClosureToleranceBsS)).ReturnsAsync("10.00");
        var closureService = CreateClosureService(context, new CashDrawerService(context), settings.Object);
        var controller = CreateDailyClosureController(
            closureService,
            CashierId.ToString(),
            "Cashier",
            UserRole.Cashier,
            ActiveUserService(UserRole.Cashier, canCloseDailySales: true, canCloseCashDrawer: true).Object);
        SetIdempotencyKey(controller);

        var result = await controller.CreateClosureAsync(
            ClosureRequest(confirmDiscrepancy: false, notes: null, (UsdCashMethodId, 15.21m), (BsCashMethodId, 1200m)),
            CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Empty(await context.DailyClosures.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task BlindClose_UsdOpeningFloat100_RateRises939_92To940_78_ExactCountSucceedsWithoutRecountOrAdjustment()
    {
        const decimal openingRate = 939.92m;
        const decimal closingRate = 940.78m;
        using var context = await CreateSeededContextAsync(openingUsd: 100m, openingBsS: 0m, openingRate: openingRate);
        var (settings, _) = CreateDefaults();
        var drawer = new CashDrawerService(context);
        var closureService = CreateClosureService(context, drawer, settings.Object, rate: closingRate);
        var controller = CreateDailyClosureController(
            closureService,
            CashierId.ToString(),
            "Cashier",
            UserRole.Cashier,
            ActiveUserService(UserRole.Cashier, canCloseDailySales: true, canCloseCashDrawer: true).Object);

        SetIdempotencyKey(controller);
        var result = await controller.CreateClosureAsync(
            ClosureRequest(confirmDiscrepancy: false, notes: null, (UsdCashMethodId, 100m)),
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var body = Assert.IsType<CloseShiftResult>(ok.Value);
        Assert.Equal(100m, body.ExpectedClosingBalanceUsd);
        Assert.Equal(100m, body.ActualClosingBalanceUsd);
        Assert.Equal(0m, body.DifferenceUsd);

        var usdDetail = body.Details.Single(detail => detail.PaymentMethodId == UsdCashMethodId);
        Assert.Equal(100m, usdDetail.DeclaredAmount);
        Assert.Equal(100m, usdDetail.SystemAmount);
        Assert.Equal(0m, usdDetail.Difference);
        Assert.Equal(ClosureStatus.Balanced, usdDetail.Status);

        var saved = await context.DailyClosures.AsNoTracking()
            .Include(closure => closure.Details)
            .SingleAsync();
        Assert.Equal(closingRate, saved.ExchangeRate);
        var savedUsd = saved.Details.Single(detail => detail.PaymentMethodId == UsdCashMethodId);
        Assert.Equal(94078m, savedUsd.ExpectedAmountBsS);
        Assert.Equal(94078m, savedUsd.ActualAmountBsS);
        Assert.Equal(0m, savedUsd.DifferenceBsS);
        Assert.Equal(saved.TotalExpectedBsS, saved.TotalActualBsS);
        Assert.Equal(0m, saved.TotalDifferenceBsS);

        var adjustments = await context.CashTransactions.AsNoTracking()
            .Where(transaction => transaction.SessionId == 1
                && transaction.Source == CashTransactionSource.ManualAdjustment)
            .ToListAsync();
        Assert.Empty(adjustments);

        var nextSession = await context.CashDrawerSessions.AsNoTracking()
            .SingleAsync(session => session.Status == CashDrawerStatus.Open);
        var nextUsd = await context.CashDrawerSessionMethodBalances.AsNoTracking()
            .SingleAsync(row => row.CashDrawerSessionId == nextSession.Id
                && row.PaymentMethodId == UsdCashMethodId);
        Assert.Equal(100m, nextUsd.OpeningAmount);
    }

    [Fact]
    public async Task BlindClose_UsdOpeningFloat100_RateRises939_92To940_78_RealShortage99RecountsThenPersistsClosingRateVariance()
    {
        const decimal openingRate = 939.92m;
        const decimal closingRate = 940.78m;
        using var context = await CreateSeededContextAsync(openingUsd: 100m, openingBsS: 0m, openingRate: openingRate);
        var (settings, _) = CreateDefaults();
        var drawer = new CashDrawerService(context);
        var closureService = CreateClosureService(context, drawer, settings.Object, rate: closingRate);
        var controller = CreateDailyClosureController(
            closureService,
            CashierId.ToString(),
            "Cashier",
            UserRole.Cashier,
            ActiveUserService(UserRole.Cashier, canCloseDailySales: true, canCloseCashDrawer: true).Object);

        SetIdempotencyKey(controller);
        var first = await controller.CreateClosureAsync(
            ClosureRequest(confirmDiscrepancy: false, notes: null, (UsdCashMethodId, 99m)),
            CancellationToken.None);
        var conflict = Assert.IsType<ConflictObjectResult>(first);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(conflict.Value);
        Assert.Equal("BLIND_RECOUNT_REQUIRED", problem.Extensions["code"]);
        Assert.Empty(await context.DailyClosures.AsNoTracking().ToListAsync());

        SetIdempotencyKey(controller);
        var second = await controller.CreateClosureAsync(
            ClosureRequest(
                confirmDiscrepancy: true,
                notes: "Faltó efectivo en gaveta USD",
                (UsdCashMethodId, 99m)),
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(second);
        var body = Assert.IsType<CloseShiftResult>(ok.Value);
        Assert.Equal(100m, body.ExpectedClosingBalanceUsd);
        Assert.Equal(99m, body.ActualClosingBalanceUsd);
        Assert.Equal(-1m, body.DifferenceUsd);

        var usdDetail = body.Details.Single(detail => detail.PaymentMethodId == UsdCashMethodId);
        Assert.Equal(99m, usdDetail.DeclaredAmount);
        Assert.Equal(100m, usdDetail.SystemAmount);
        Assert.Equal(-1m, usdDetail.Difference);
        Assert.Equal(ClosureStatus.Shortage, usdDetail.Status);

        var saved = await context.DailyClosures.AsNoTracking()
            .Include(closure => closure.Details)
            .SingleAsync();
        Assert.Equal(closingRate, saved.ExchangeRate);
        var savedUsd = saved.Details.Single(detail => detail.PaymentMethodId == UsdCashMethodId);
        Assert.Equal(94078m, savedUsd.ExpectedAmountBsS);
        Assert.Equal(93137.22m, savedUsd.ActualAmountBsS);
        Assert.Equal(-940.78m, savedUsd.DifferenceBsS);
        Assert.Equal(-940.78m, saved.TotalDifferenceBsS);

        var usdAdjustment = await context.CashTransactions.AsNoTracking()
            .SingleAsync(transaction => transaction.SessionId == 1
                && transaction.Source == CashTransactionSource.ManualAdjustment
                && transaction.PaymentMethodId == UsdCashMethodId);
        Assert.Equal(CashTransactionType.Expense, usdAdjustment.Type);
        Assert.Equal(940.78m, usdAdjustment.AmountLocal);
        Assert.Equal(1m, usdAdjustment.AmountUsd);
    }

    [Fact]
    public async Task ToleranceSettings_InvalidOrNegativeFallBackToDefaults_AndNullSettingsUseDefaults()
    {
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        settings.Setup(service => service.GetSettingAsync(Core.Constants.SettingKeys.DailyClosureToleranceUsd)).ReturnsAsync("not-a-number");
        settings.Setup(service => service.GetSettingAsync(Core.Constants.SettingKeys.DailyClosureToleranceBsS)).ReturnsAsync("-5");

        var resolved = await ClosureTolerancePolicy.ResolveAsync(settings.Object);
        Assert.Equal(0.05m, resolved.UsdTolerance);
        Assert.Equal(5.00m, resolved.BsSTolerance);
        Assert.Equal(ClosureToleranceSettings.Default, await ClosureTolerancePolicy.ResolveAsync(null));
        Assert.Equal(0.05m, ClosureTolerancePolicy.ParseTolerance("0.05", 1m));
        Assert.Equal(5.00m, ClosureTolerancePolicy.ParseTolerance("-0.01", 5.00m));
    }

    // ------------------------------------------------------------------ S1 manual drawer close

    [Fact]
    public async Task ManualDrawerClose_CashierWithGrantIsForbidden_ManagerAndAdminSucceed()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var drawer = new Mock<ICashDrawerService>();
        drawer.Setup(service => service.CloseSessionAsync(
                It.IsAny<decimal>(),
                It.IsAny<decimal>(),
                It.IsAny<decimal?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<int?>(),
                It.IsAny<CashDrawerSessionIdempotency?>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 3, Status = CashDrawerStatus.Closed });

        var request = new Sales.Module.DTOs.CloseSessionRequest
        {
            ActualClosingBalanceLocal = 500m,
            CurrentExchangeRate = Rate
        };

        var cashier = CreateCashDrawerController(context, drawer, CashierId.ToString(), "Cashier", UserRole.Cashier, canCloseCashDrawer: true);
        var denied = await cashier.CloseSessionAsync(request, CancellationToken.None);
        var forbidden = Assert.IsType<ObjectResult>(denied.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
        drawer.Verify(
            service => service.CloseSessionAsync(
                It.IsAny<decimal>(),
                It.IsAny<decimal>(),
                It.IsAny<decimal?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<int?>(),
                It.IsAny<CashDrawerSessionIdempotency?>()),
            Times.Never);

        foreach (var (role, enumRole) in new[]
                 {
                     ("Manager", UserRole.Manager),
                     ("Admin", UserRole.Admin)
                 })
        {
            var controller = CreateCashDrawerController(
                context,
                drawer,
                CashierId.ToString(),
                role,
                enumRole,
                canCloseCashDrawer: false);
            var result = await controller.CloseSessionAsync(request, CancellationToken.None);
            Assert.IsType<OkObjectResult>(result.Result);
        }

        var attribute = typeof(CashDrawerController).GetMethod(nameof(CashDrawerController.CloseSessionAsync))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
            .Cast<AuthorizeAttribute>()
            .Single();
        Assert.Equal("Admin,Manager,Supervisor", attribute.Roles);
        Assert.DoesNotContain("Cashier", attribute.Roles!, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ Shifts close blind mapping

    [Fact]
    public async Task ShiftsClose_CashierBlindCommand_MapsConfirmNotesAndReportAuditFields()
    {
        var summary = new RefundsSummaryDto(
            TotalRefundsBsS: 0m,
            TotalRefundsUsd: 0m,
            PhysicalRefundsBsS: 0m,
            PhysicalRefundsUsd: 0m,
            ElectronicRefundsBsS: 0m,
            ElectronicRefundsUsd: 0m,
            ByMethod: Array.Empty<RefundByMethodDto>(),
            Items: Array.Empty<RefundItemDto>());
        var outflow = new ElectronicChangeClosureDto(
            10,
            1010,
            DateTime.UtcNow,
            "Pago Móvil",
            "Bs.S",
            "PM-1",
            1m,
            50m,
            "Cajera Turno");
        CreateClosureCommand? captured = null;
        var service = new Mock<IDailyClosureService>();
        service.Setup(s => s.CreateClosureFromCommandAsync(It.IsAny<CreateClosureCommand>(), It.IsAny<CancellationToken>()))
            .Callback<CreateClosureCommand, CancellationToken>((command, _) => captured = command)
            .ReturnsAsync(new CloseShiftResult(
                9,
                "Cajera Turno",
                "V-77777777",
                DateTime.UtcNow,
                Rate,
                new List<ShiftReportDetailResult>
                {
                    new(UsdCashMethodId, "Efectivo USD", "USD", 5m, 5m, 0m, ClosureStatus.Balanced)
                },
                Observation: "Nota de arqueo",
                ElectronicChangeOutflows: new[] { outflow },
                RefundsSummary: summary,
                RefundsByMethod: summary.ByMethod,
                RefundItems: summary.Items));

        var userService = ActiveUserService(UserRole.Cashier, canCloseDailySales: true, canCloseCashDrawer: false);
        var controller = new ShiftsController(
            service.Object,
            CurrentUser(CashierId.ToString(), UserRole.Cashier).Object,
            userService: userService.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = Principal(CashierId.ToString(), "Cashier")
                }
            }
        };
        controller.ControllerContext.HttpContext.Request.Headers["Idempotency-Key"] =
            "SHIFT-BLIND-" + Guid.NewGuid().ToString("N");

        var result = await controller.CloseShiftAsync(
            new CloseShiftRequest
            {
                DeclaredAmounts = new List<DeclaredAmountDto> { new() { PaymentMethodId = UsdCashMethodId, Amount = 5m } },
                ConfirmDiscrepancy = true,
                Notes = "  Nota de arqueo  "
            },
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var report = Assert.IsType<ShiftReportDto>(ok.Value);
        Assert.NotNull(captured);
        Assert.True(captured!.IsBlindCashier);
        Assert.True(captured.ConfirmDiscrepancy);
        Assert.Equal("  Nota de arqueo  ", captured.Observation);
        Assert.Equal("Nota de arqueo", report.Observation);
        Assert.Single(report.ElectronicChangeOutflows!);
        Assert.Equal("PM-1", report.ElectronicChangeOutflows![0].ReferenceNumber);
        Assert.Same(summary, report.RefundsSummary);
    }

    [Fact]
    public async Task ShiftsClose_BlindRecountRequired_ReturnsStructured409WithoutExpectedData()
    {
        var service = new Mock<IDailyClosureService>();
        service.Setup(s => s.CreateClosureFromCommandAsync(It.IsAny<CreateClosureCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BlindRecountRequiredException());
        var userService = ActiveUserService(UserRole.Cashier, canCloseDailySales: true, canCloseCashDrawer: false);
        var controller = new ShiftsController(
            service.Object,
            CurrentUser(CashierId.ToString(), UserRole.Cashier).Object,
            userService: userService.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = Principal(CashierId.ToString(), "Cashier")
                }
            }
        };
        controller.ControllerContext.HttpContext.Request.Headers["Idempotency-Key"] =
            "SHIFT-RECOUNT-" + Guid.NewGuid().ToString("N");

        var result = await controller.CloseShiftAsync(
            new CloseShiftRequest
            {
                DeclaredAmounts = new List<DeclaredAmountDto> { new() { PaymentMethodId = UsdCashMethodId, Amount = 1m } }
            },
            CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(conflict.Value);
        Assert.Equal("BLIND_RECOUNT_REQUIRED", problem.Extensions["code"]);
        Assert.True(Assert.IsType<bool>(problem.Extensions["requiresRecount"]));
        Assert.Equal(
            "Se detectó una diferencia en el conteo de efectivo. Verifica tus billetes y vuelve a confirmar.",
            problem.Extensions["message"]);
    }
}
