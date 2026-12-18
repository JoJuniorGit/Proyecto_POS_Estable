using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.TestHelpers;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Core.Services;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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

public class AuditFindingsClosureAndDrawerTests
{
    private const decimal Rate = 50m;

    private static ClaimsPrincipal CreatePrincipal(
        string userId,
        string role,
        string? cedula = null,
        string? name = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Role, role)
        };
        if (!string.IsNullOrWhiteSpace(cedula))
        {
            claims.Add(new Claim(ClaimTypes.SerialNumber, cedula));
        }
        if (!string.IsNullOrWhiteSpace(name))
        {
            claims.Add(new Claim(ClaimTypes.Name, name));
        }
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static void AttachHttpContext(
        ControllerBase controller,
        ClaimsPrincipal user,
        string path,
        string? idempotencyKey)
    {
        var httpContext = new DefaultHttpContext { User = user };
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = path;
        if (idempotencyKey is not null)
        {
            httpContext.Request.Headers["Idempotency-Key"] = idempotencyKey;
        }
        httpContext.Response.Body = new MemoryStream();
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }

    private static async Task SeedPaymentMethodAndUserAsync(
        SalesDbContext db,
        int userId = 5,
        string userName = "María Cajera",
        string userCedula = "V-55555555",
        bool isActive = true)
    {
        if (!await db.PaymentMethods.AnyAsync(p => p.Id == 1))
        {
            db.PaymentMethods.Add(new PaymentMethod
            {
                Id = 1,
                Name = "Efectivo Bs.S",
                IsCash = true,
                IsActive = true,
                IsDeleted = false,
                Currency = "Bs.S",
                DisplayOrder = 1
            });
        }

        if (!await db.Users.AnyAsync(u => u.Id == userId))
        {
            db.Users.Add(new User
            {
                Id = userId,
                Name = userName,
                Cedula = userCedula,
                Username = $"user{userId}",
                Role = UserRole.Cashier,
                IsActive = isActive
            });
        }

        await db.SaveChangesAsync();
    }

    private static InventoryDbContext CreateInventoryWithRate()
    {
        var inventoryDb = TestDatabaseFactory.CreateInventoryDbContext();
        inventoryDb.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = TimeZoneHelper.GetVenezuelaDate(),
            Rate = Rate,
            UpdatedAt = DateTime.UtcNow
        });
        inventoryDb.SaveChanges();
        return inventoryDb;
    }

    private static CashDrawerController CreateCashDrawerController(
        SalesDbContext salesDb,
        InventoryDbContext inventoryDb,
        ICashDrawerService drawerService,
        IIdempotencyService? idempotencyService,
        string userId = "1",
        string role = "Admin")
    {
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(u => u.UserId).Returns(userId);
        currentUser.Setup(u => u.UserRole).Returns(Enum.Parse<UserRole>(role));

        var coordinator = new CashAdvanceCoordinator(salesDb, Mock.Of<ISalesService>(), drawerService, settings.Object);
        var authenticatedUser = new Mock<IUserService>();
        authenticatedUser
            .Setup(service => service.GetUserAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Core.DTOs.UserDto
            {
                Id = int.Parse(userId),
                Role = Enum.Parse<UserRole>(role),
                IsActive = true
            });
        return new CashDrawerController(
            drawerService,
            settings.Object,
            new InventoryService(inventoryDb),
            authenticatedUser.Object,
            currentUser.Object,
            new TimeZoneProvider(settings.Object),
            coordinator,
            idempotencyService);
    }

    // ------------------------------------------------------------------
    // #1: Preserve Operator Notes in DailyClosure.Observation & CashierCedula
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateClosureFromCommandAsync_WithOperatorObservation_PersistsTrimmedNotesAndPrintsInReceipt()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        await SeedPaymentMethodAndUserAsync(db, userId: 5, userName: "María Cajera", userCedula: "V-55555555");
        var service = DailyClosureTestHelper.CreateService(db);

        var command = new CreateClosureCommand(
            ClosureDateUtc: DateTime.UtcNow,
            UserId: "5",
            Observation: "  Faltaron 5 Bs en el arqueo  ",
            Declarations: new List<DeclaredPaymentAmount> { new(1, 500m) });

        var result = await service.CreateClosureFromCommandAsync(command, CancellationToken.None);

        var saved = await db.DailyClosures.AsNoTracking().SingleAsync(dc => dc.Id == result.ClosureId);
        Assert.Equal("Faltaron 5 Bs en el arqueo", saved.Observation);
        Assert.NotEqual("V-55555555", saved.Observation);
        Assert.Equal("V-55555555", result.CashierCedula);

        var closureDto = await service.GetClosureAsync(result.ClosureId, CancellationToken.None);
        Assert.NotNull(closureDto);
        string auditReceipt = DailyClosureService.GenerateReceiptContent(closureDto!, isBlind: false);
        string blindReceipt = DailyClosureService.GenerateReceiptContent(closureDto!, isBlind: true);

        Assert.Contains("Notas: Faltaron 5 Bs en el arqueo", auditReceipt);
        Assert.Contains("Notas: Faltaron 5 Bs en el arqueo", blindReceipt);
        Assert.DoesNotContain("Notas: V-55555555", auditReceipt);
    }

    [Fact]
    public async Task CreateClosureFromCommandAsync_WithBlankObservation_PersistsNullAndOmitsNotasLine()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        await SeedPaymentMethodAndUserAsync(db, userId: 5, userName: "María Cajera", userCedula: "V-55555555");
        var service = DailyClosureTestHelper.CreateService(db);

        var command = new CreateClosureCommand(
            ClosureDateUtc: DateTime.UtcNow,
            UserId: "5",
            Observation: "   ",
            Declarations: new List<DeclaredPaymentAmount> { new(1, 500m) });

        var result = await service.CreateClosureFromCommandAsync(command, CancellationToken.None);

        var saved = await db.DailyClosures.AsNoTracking().SingleAsync(dc => dc.Id == result.ClosureId);
        Assert.Null(saved.Observation);

        var closureDto = await service.GetClosureAsync(result.ClosureId, CancellationToken.None);
        string receipt = DailyClosureService.GenerateReceiptContent(closureDto!, isBlind: false);
        Assert.DoesNotContain("Notas:", receipt);
    }

    [Fact]
    public async Task CreateClosureFromCommandAsync_WithObservationExceeding500Chars_ThrowsArgumentException()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        await SeedPaymentMethodAndUserAsync(db);
        var service = DailyClosureTestHelper.CreateService(db);

        var command = new CreateClosureCommand(
            ClosureDateUtc: DateTime.UtcNow,
            UserId: "5",
            Observation: new string('A', 501),
            Declarations: new List<DeclaredPaymentAmount> { new(1, 500m) });

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateClosureFromCommandAsync(command, CancellationToken.None));
    }

    [Fact]
    public async Task GetReportByIdAsync_WithUserInDbAndFreeTextObservation_ResolvesCedulaFromUsersAndEnforcesOwnership()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        await SeedPaymentMethodAndUserAsync(db, userId: 5, userName: "María Cajera", userCedula: "V-55555555", isActive: false);
        db.DailyClosures.Add(new DailyClosure
        {
            Id = 10,
            ClosureDate = DateTime.UtcNow,
            UserId = "5",
            Observation = "Faltaron 5 Bs en el arqueo",
            ExchangeRate = Rate,
            Details = new List<ClosureDetail>
            {
                new() { PaymentMethodId = 1, PaymentMethodName = "Efectivo Bs.S", ExpectedAmountBsS = 500m, ActualAmountBsS = 495m, DifferenceBsS = -5m }
            }
        });
        await db.SaveChangesAsync();

        var service = DailyClosureTestHelper.CreateService(db);

        // Propietario identificado por cédula real (aunque Observation tenga notas libres): 200 OK con cédula de Users.
        var ownerUser = new Mock<ICurrentUserService>();
        ownerUser.Setup(u => u.UserId).Returns("999"); // distinto Id para forzar chequeo por cédula
        var ownerController = new ShiftsController(service, ownerUser.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = CreatePrincipal("999", "Cashier", cedula: "V-55555555", name: "OtroNombre")
                }
            }
        };

        var ownerResult = await ownerController.GetReportByIdAsync(10, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(ownerResult);
        var report = Assert.IsType<ShiftReportDto>(ok.Value);
        Assert.Equal("María Cajera", report.CashierName);
        Assert.Equal("V-55555555", report.CashierCedula);

        // Cajero distinto cuya cédula coincide por casualidad con la nota libre Observation: rechazado 403.
        var impostorController = new ShiftsController(service, ownerUser.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = CreatePrincipal("999", "Cashier", cedula: "Faltaron 5 Bs en el arqueo", name: "OtroNombre")
                }
            }
        };

        var deniedResult = await impostorController.GetReportByIdAsync(10, CancellationToken.None);
        var forbidden = Assert.IsAssignableFrom<ObjectResult>(deniedResult);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task GetReportByIdAsync_WithMissingUser_FallsBackToLegacyObservationForCedulaAndOwnership()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        db.DailyClosures.Add(new DailyClosure
        {
            Id = 11,
            ClosureDate = DateTime.UtcNow,
            UserId = "777",
            Observation = "V-77777777",
            ExchangeRate = Rate,
            Details = new List<ClosureDetail>()
        });
        await db.SaveChangesAsync();

        var service = DailyClosureTestHelper.CreateService(db);
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(u => u.UserId).Returns("888");
        var controller = new ShiftsController(service, currentUser.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = CreatePrincipal("888", "Cashier", cedula: "V-77777777")
                }
            }
        };

        var result = await controller.GetReportByIdAsync(11, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var report = Assert.IsType<ShiftReportDto>(ok.Value);
        Assert.Equal("V-77777777", report.CashierCedula);
    }

    // ------------------------------------------------------------------
    // #2: Atomic Idempotent Shift Close on /api/shifts/close
    // ------------------------------------------------------------------

    [Fact]
    public async Task CloseShiftAsync_WithoutIdempotencyKey_Returns400AndDoesNotCallService()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        var mockClosure = new Mock<IDailyClosureService>();
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(u => u.UserId).Returns("1");

        var controller = new ShiftsController(mockClosure.Object, currentUser.Object, new IdempotencyService(db));
        AttachHttpContext(controller, CreatePrincipal("1", "Admin"), "/api/shifts/close", idempotencyKey: null);

        var result = await controller.CloseShiftAsync(
            new CloseShiftRequest { DeclaredAmounts = new List<DeclaredAmountDto> { new() { PaymentMethodId = 1, Amount = 100m } } },
            CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, badRequest.StatusCode);
        mockClosure.Verify(c => c.CreateClosureFromCommandAsync(It.IsAny<CreateClosureCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CloseShiftAsync_WithSameIdempotencyKey_ReplaysSerializedShiftReportDtoInsteadOfFailingDuplicate()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        await SeedPaymentMethodAndUserAsync(db, userId: 1, userName: "Admin Principal", userCedula: "V-11111111");
        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);

        var drawerService = new CashDrawerService(db);
        await drawerService.OpenSessionAsync(500m, Rate, CancellationToken.None);
        var closureService = new DailyClosureService(db, rateProvider.Object, drawerService);
        var idempotencyService = new IdempotencyService(db);

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(u => u.UserId).Returns("1");
        var controller = new ShiftsController(closureService, currentUser.Object, idempotencyService);

        var request = new CloseShiftRequest
        {
            DeclaredAmounts = new List<DeclaredAmountDto>
            {
                new() { PaymentMethodId = 1, Amount = 500m }
            }
        };

        AttachHttpContext(controller, CreatePrincipal("1", "Admin"), "/api/shifts/close", "SHIFT-ATOMIC-KEY-001");
        var first = await controller.CloseShiftAsync(request, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(first);
        var firstReport = Assert.IsType<ShiftReportDto>(ok.Value);
        Assert.Equal("MISS", controller.Response.Headers["X-Cache-Lookup"].ToString());
        Assert.Equal("Admin Principal", firstReport.CashierName);
        Assert.Equal("V-11111111", firstReport.CashierCedula);

        // Reintento con la misma clave tras el commit (misma sesión ya cerrada / rollover realizado):
        // debe hacer replay exacto del ShiftReportDto y nunca duplicar cierre ni fallar con 409/400.
        AttachHttpContext(controller, CreatePrincipal("1", "Admin"), "/api/shifts/close", "SHIFT-ATOMIC-KEY-001");
        var retry = await controller.CloseShiftAsync(request, CancellationToken.None);

        var content = Assert.IsType<ContentResult>(retry);
        Assert.Equal("HIT", controller.Response.Headers["X-Cache-Lookup"].ToString());
        var replayedReport = JsonSerializer.Deserialize<ShiftReportDto>(content.Content!);
        Assert.NotNull(replayedReport);
        Assert.Equal(firstReport.ShiftId, replayedReport!.ShiftId);
        Assert.Equal(firstReport.CashierName, replayedReport.CashierName);
        Assert.Equal(firstReport.CashierCedula, replayedReport.CashierCedula);
        Assert.Equal(firstReport.ExchangeRate, replayedReport.ExchangeRate);
        Assert.Equal(firstReport.Details.Count, replayedReport.Details.Count);

        Assert.Equal(1, await db.DailyClosures.CountAsync());
        Assert.Equal(1, await db.IdempotentRequests.CountAsync());
    }

    [Fact]
    public async Task CloseShiftAsync_WithReusedKeyAndDifferentPayload_Returns422()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        await SeedPaymentMethodAndUserAsync(db, userId: 1, userName: "Admin Principal", userCedula: "V-11111111");
        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);

        var drawerService = new CashDrawerService(db);
        await drawerService.OpenSessionAsync(500m, Rate, CancellationToken.None);
        var closureService = new DailyClosureService(db, rateProvider.Object, drawerService);
        var idempotencyService = new IdempotencyService(db);

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(u => u.UserId).Returns("1");
        var controller = new ShiftsController(closureService, currentUser.Object, idempotencyService);

        AttachHttpContext(controller, CreatePrincipal("1", "Admin"), "/api/shifts/close", "SHIFT-MISMATCH-001");
        var first = await controller.CloseShiftAsync(
            new CloseShiftRequest { DeclaredAmounts = new List<DeclaredAmountDto> { new() { PaymentMethodId = 1, Amount = 500m } } },
            CancellationToken.None);
        Assert.IsType<OkObjectResult>(first);

        AttachHttpContext(controller, CreatePrincipal("1", "Admin"), "/api/shifts/close", "SHIFT-MISMATCH-001");
        var mismatch = await controller.CloseShiftAsync(
            new CloseShiftRequest { DeclaredAmounts = new List<DeclaredAmountDto> { new() { PaymentMethodId = 1, Amount = 999m } } },
            CancellationToken.None);

        var objectResult = Assert.IsType<ObjectResult>(mismatch);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, objectResult.StatusCode);
        Assert.Equal(1, await db.DailyClosures.CountAsync());
    }

    // ------------------------------------------------------------------
    // #3: Transactional Idempotency on Drawer Open/Close + ExpectedSessionId
    // ------------------------------------------------------------------

    [Fact]
    public async Task CloseSessionAsync_LegacyControllerRoute_ReturnsRetired409AndLeavesSessionOpen()
    {
        using var salesDb = TestDatabaseFactory.CreateSalesDbContext();
        using var inventoryDb = CreateInventoryWithRate();
        var drawerService = new CashDrawerService(salesDb);
        var opened = await drawerService.OpenSessionAsync(500m, Rate);
        var controller = CreateCashDrawerController(salesDb, inventoryDb, drawerService, new IdempotencyService(salesDb));
        AttachHttpContext(controller, CreatePrincipal("1", "Admin"), "/api/cashdrawer/close", "CLOSE-MATCH-001");

        var result = await controller.CloseSessionAsync(
            new CloseSessionRequest
            {
                ActualClosingBalanceLocal = 500m,
                CurrentExchangeRate = Rate,
                ExpectedSessionId = opened.Id
            },
            CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(conflict.Value);
        Assert.Equal(CashDrawerController.LegacyCloseRetiredMessage, problem.Detail);
        Assert.Equal(CashDrawerController.LegacyCloseRetiredMessage, problem.Extensions["message"]);
        var stillOpen = await drawerService.GetActiveSessionHeaderAsync();
        Assert.NotNull(stillOpen);
        Assert.Equal(opened.Id, stillOpen!.Id);
        Assert.Equal(0, await salesDb.IdempotentRequests.CountAsync());
    }

    [Fact]
    public async Task CloseSessionAsync_LegacyRoute_MismatchedExpectedSessionReturnsRetired409WithoutClosingActiveSession()
    {
        using var salesDb = TestDatabaseFactory.CreateSalesDbContext();
        using var inventoryDb = CreateInventoryWithRate();
        var drawerService = new CashDrawerService(salesDb);
        var opened = await drawerService.OpenSessionAsync(500m, Rate);
        var controller = CreateCashDrawerController(salesDb, inventoryDb, drawerService, new IdempotencyService(salesDb));
        AttachHttpContext(controller, CreatePrincipal("1", "Admin"), "/api/cashdrawer/close", "CLOSE-MISMATCH-001");

        var result = await controller.CloseSessionAsync(
            new CloseSessionRequest
            {
                ActualClosingBalanceLocal = 500m,
                CurrentExchangeRate = Rate,
                ExpectedSessionId = opened.Id + 99
            },
            CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(conflict.Value);
        Assert.Equal(CashDrawerController.LegacyCloseRetiredMessage, problem.Detail);
        Assert.Equal(CashDrawerController.LegacyCloseRetiredMessage, problem.Extensions["message"]);

        var stillOpen = await drawerService.GetActiveSessionHeaderAsync();
        Assert.NotNull(stillOpen);
        Assert.Equal(opened.Id, stillOpen!.Id);
        Assert.Equal(0, await salesDb.IdempotentRequests.CountAsync());
    }

    [Fact]
    public async Task CloseSessionAsync_WithNullExpectedSessionId_PreservesBackwardsCompatibility()
    {
        using var salesDb = TestDatabaseFactory.CreateSalesDbContext();
        var drawerService = new CashDrawerService(salesDb);
        var opened = await drawerService.OpenSessionAsync(500m, Rate);

        var closed = await drawerService.CloseSessionAsync(500m, Rate, expectedSessionId: null);

        Assert.Equal(opened.Id, closed.Id);
        Assert.Equal(CashDrawerStatus.Closed, closed.Status);
    }

    [Fact]
    public async Task OpenSessionAsync_WithSameIdempotencyKey_ReplaysStoredDtoAndDoesNotMutateOrThrow()
    {
        using var salesDb = TestDatabaseFactory.CreateSalesDbContext();
        using var inventoryDb = CreateInventoryWithRate();
        var drawerService = new CashDrawerService(salesDb);
        var idempotencyService = new IdempotencyService(salesDb);
        var controller = CreateCashDrawerController(salesDb, inventoryDb, drawerService, idempotencyService);

        var request = new OpenSessionRequest
        {
            OpeningBalanceLocal = 800m,
            OpeningBalanceUsd = 20m,
            CurrentExchangeRate = Rate
        };

        AttachHttpContext(controller, CreatePrincipal("1", "Admin"), "/api/cashdrawer/open-session", "OPEN-REPLAY-001");
        var first = await controller.OpenSessionAsync(request, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(first.Result);
        var opened = Assert.IsType<CashDrawerSessionResponseDto>(ok.Value);
        Assert.Equal("MISS", controller.Response.Headers["X-Cache-Lookup"].ToString());

        // Replay vía controlador (pre-check)
        AttachHttpContext(controller, CreatePrincipal("1", "Admin"), "/api/cashdrawer/open-session", "OPEN-REPLAY-001");
        var replay = await controller.OpenSessionAsync(request, CancellationToken.None);
        var content = Assert.IsType<ContentResult>(replay.Result);
        Assert.Equal("HIT", controller.Response.Headers["X-Cache-Lookup"].ToString());
        var replayedDto = JsonSerializer.Deserialize<CashDrawerSessionResponseDto>(content.Content!);
        Assert.NotNull(replayedDto);
        Assert.Equal(opened.Id, replayedDto!.Id);

        // Replay directo vía servicio (simula carrera que superó el resolver con la sesión ya abierta)
        string bodyJson = "1|" + JsonSerializer.Serialize(request);
        byte[] hash = IdempotencyService.ComputePayloadHash("POST", "/api/cashdrawer/open-session", System.Text.Encoding.UTF8.GetBytes(bodyJson));
        var serviceReplay = await drawerService.OpenSessionAsync(
            800m,
            Rate,
            CancellationToken.None,
            openingBalanceUsd: 20m,
            idempotency: new CashDrawerSessionIdempotency(
                "OPEN-REPLAY-001",
                "/api/cashdrawer/open-session",
                hash,
                1,
                dto => JsonSerializer.Serialize(dto)));

        Assert.Equal(opened.Id, serviceReplay.Id);
        Assert.Equal(1, await salesDb.CashDrawerSessions.CountAsync());
        Assert.Equal(1, await salesDb.IdempotentRequests.CountAsync());
    }

    [Fact]
    public async Task CloseSessionAsync_WithSameIdempotencyKey_ControllerRetired409_AndServiceReplayStillWorks()
    {
        using var salesDb = TestDatabaseFactory.CreateSalesDbContext();
        using var inventoryDb = CreateInventoryWithRate();
        var drawerService = new CashDrawerService(salesDb);
        var opened = await drawerService.OpenSessionAsync(800m, Rate);
        var idempotencyService = new IdempotencyService(salesDb);
        var controller = CreateCashDrawerController(salesDb, inventoryDb, drawerService, idempotencyService);

        var request = new CloseSessionRequest
        {
            ActualClosingBalanceLocal = 800m,
            ActualClosingBalanceUsd = 15m,
            CurrentExchangeRate = Rate,
            ExpectedSessionId = opened.Id
        };

        // Controller route is retired: 409 without closing the session nor registering idempotency.
        AttachHttpContext(controller, CreatePrincipal("1", "Admin"), "/api/cashdrawer/close", "CLOSE-REPLAY-001");
        var retired = await controller.CloseSessionAsync(request, CancellationToken.None);
        var conflict = Assert.IsType<ConflictObjectResult>(retired.Result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(conflict.Value);
        Assert.Equal(CashDrawerController.LegacyCloseRetiredMessage, problem.Detail);
        Assert.NotNull(await drawerService.GetActiveSessionHeaderAsync());
        Assert.Equal(0, await salesDb.IdempotentRequests.CountAsync());

        // Internal service close + idempotent replay remain intact for Daily Closure rollover and
        // legacy service-level callers.
        string bodyJson = "1|" + JsonSerializer.Serialize(request);
        byte[] hash = IdempotencyService.ComputePayloadHash("POST", "/api/cashdrawer/close", System.Text.Encoding.UTF8.GetBytes(bodyJson));
        var closed = await drawerService.CloseSessionAsync(
            800m,
            Rate,
            actualClosingBalanceUsd: 15m,
            CancellationToken.None,
            expectedSessionId: opened.Id,
            idempotency: new CashDrawerSessionIdempotency(
                "CLOSE-REPLAY-001",
                "/api/cashdrawer/close",
                hash,
                1,
                dto => JsonSerializer.Serialize(dto)));
        Assert.Equal(CashDrawerStatus.Closed, closed.Status);

        var serviceReplay = await drawerService.CloseSessionAsync(
            800m,
            Rate,
            actualClosingBalanceUsd: 15m,
            CancellationToken.None,
            expectedSessionId: opened.Id,
            idempotency: new CashDrawerSessionIdempotency(
                "CLOSE-REPLAY-001",
                "/api/cashdrawer/close",
                hash,
                1,
                dto => JsonSerializer.Serialize(dto)));

        Assert.Equal(closed.Id, serviceReplay.Id);
        Assert.Equal(CashDrawerStatus.Closed, serviceReplay.Status);
        Assert.Equal(1, await salesDb.CashTransactions.CountAsync(t => t.Source == CashTransactionSource.Closing));
        Assert.Equal(1, await salesDb.IdempotentRequests.CountAsync());
    }
}
