using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.TestHelpers;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Pruebas dedicadas para:
/// - #4: cierres retroactivos no cierran ni rotan la sesión viva de hoy;
/// - #5: snapshot CashierName/CashierCedula en DailyClosure y renderizado en PDF/TXT/ShiftReportDto;
/// - #9-API: GET /api/dailyclosure/by-date.
/// </summary>
public class DailyClosureBackdatedAndIdentitySnapshotTests
{
    private const decimal Rate = 50m;

    private static async Task SeedPaymentMethodAndUserAsync(
        SalesDbContext db,
        int userId = 5,
        string userName = "María Cajera",
        string userCedula = "V-55555555")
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
                Username = $"cashier{userId}",
                Role = UserRole.Cashier,
                IsActive = true
            });
        }

        await db.SaveChangesAsync();
    }

    private static ClaimsPrincipal CreatePrincipal(string userId, string role, string? cedula = null)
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

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static DateTime VenezuelaLocalToUtc(DateOnly localDate, int hour, int minute = 0)
    {
        var tz = TimeZoneHelper.GetVenezuelaTimeZone();
        var localDt = localDate.ToDateTime(new TimeOnly(hour, minute, 0));
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localDt, DateTimeKind.Unspecified), tz);
    }

    // ------------------------------------------------------------------
    // #4: Backdated closure while today's live session is open
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateClosureFromCommandAsync_WhenBackdatedWithTodaysLiveSessionOpen_SavesNullSessionIdLeavesLiveSessionOpenAndSkipsRollover()
    {
        var (db, conn) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using (conn)
        using (db)
        {
            await SeedPaymentMethodAndUserAsync(db);

            var todayLocal = new DateOnly(2026, 12, 14);
            var yesterdayLocal = todayLocal.AddDays(-1);
            DateTime todaySessionOpenedUtc = VenezuelaLocalToUtc(todayLocal, hour: 8);
            DateTime backdatedClosureUtc = VenezuelaLocalToUtc(yesterdayLocal, hour: 18);

            var liveSession = new CashDrawerSession
            {
                Id = 101,
                OpenedAt = todaySessionOpenedUtc,
                Status = CashDrawerStatus.Open,
                OpeningBalanceLocal = 1000m,
                OpeningBalanceUsd = 20m,
                OpeningExchangeRate = Rate
            };
            db.CashDrawerSessions.Add(liveSession);

            db.Sales.Add(new Sale
            {
                Id = 301,
                Status = SaleStatus.Completed,
                Date = VenezuelaLocalToUtc(yesterdayLocal, hour: 15),
                TotalUSD = 10m,
                TotalBsS = 500m,
                AppliedRate = Rate
            });
            db.SalePayments.Add(new SalePayment
            {
                SaleId = 301,
                PaymentMethodId = 1,
                AmountBsS = 500m,
                Amount = 10m,
                CreatedAt = VenezuelaLocalToUtc(yesterdayLocal, hour: 15)
            });
            await db.SaveChangesAsync();

            var rateProvider = new Mock<ITodayExchangeRateProvider>();
            rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(Rate);

            var cashDrawer = new Mock<ICashDrawerService>();
            var service = new DailyClosureService(db, rateProvider.Object, cashDrawer.Object);

            var result = await service.CreateClosureFromCommandAsync(
                new CreateClosureCommand(
                    ClosureDateUtc: backdatedClosureUtc,
                    UserId: "5",
                    Observation: "Cierre olvidado ayer",
                    Declarations: new List<DeclaredPaymentAmount> { new(1, 500m) },
                    ActualClosingBalanceUsd: 10m),
                CancellationToken.None);

            var savedClosure = await db.DailyClosures.AsNoTracking().SingleAsync(dc => dc.Id == result.ClosureId);
            Assert.Null(savedClosure.SessionId);
            Assert.Null(savedClosure.ExpectedClosingBalanceUsd);
            Assert.Equal(10m, savedClosure.ActualClosingBalanceUsd);
            Assert.Null(savedClosure.DifferenceUsd);
            Assert.Equal(500m, savedClosure.TotalExpectedBsS);

            var persistedLiveSession = await db.CashDrawerSessions.AsNoTracking().SingleAsync(s => s.Id == 101);
            Assert.Equal(CashDrawerStatus.Open, persistedLiveSession.Status);
            Assert.Null(persistedLiveSession.ClosedAt);

            cashDrawer.Verify(
                c => c.LockOpenSessionForWriteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()),
                Times.Never);
            cashDrawer.Verify(
                c => c.RolloverSessionAfterClosureAsync(
                    It.IsAny<decimal>(),
                    It.IsAny<IReadOnlyDictionary<int, decimal>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);

            // Duplicate exact backdated ClosureDate is still rejected.
            var duplicateEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.CreateClosureFromCommandAsync(
                    new CreateClosureCommand(
                        ClosureDateUtc: backdatedClosureUtc,
                        UserId: "5",
                        Observation: "Duplicado",
                        Declarations: new List<DeclaredPaymentAmount> { new(1, 500m) }),
                    CancellationToken.None));
            Assert.Equal(DailyClosureService.DuplicateClosureDateMessage, duplicateEx.Message);
        }
    }

    [Fact]
    public async Task CreateClosureFromCommandAsync_NormalClosureWithLiveSessionOpen_AnchorsSessionAndRunsRollover()
    {
        var (db, conn) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using (conn)
        using (db)
        {
            await SeedPaymentMethodAndUserAsync(db);

            var todayLocal = new DateOnly(2026, 12, 14);
            DateTime sessionOpenedUtc = VenezuelaLocalToUtc(todayLocal, hour: 8);
            DateTime closureUtc = VenezuelaLocalToUtc(todayLocal, hour: 18);

            db.CashDrawerSessions.Add(new CashDrawerSession
            {
                Id = 201,
                OpenedAt = sessionOpenedUtc,
                Status = CashDrawerStatus.Open,
                OpeningBalanceLocal = 0m,
                OpeningBalanceUsd = 0m,
                OpeningExchangeRate = Rate
            });
            await db.SaveChangesAsync();

            var rateProvider = new Mock<ITodayExchangeRateProvider>();
            rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(Rate);
            var drawer = new CashDrawerService(db);
            var service = new DailyClosureService(db, rateProvider.Object, drawer);

            var result = await service.CreateClosureFromCommandAsync(
                new CreateClosureCommand(
                    ClosureDateUtc: closureUtc,
                    UserId: "5",
                    Observation: null,
                    Declarations: new List<DeclaredPaymentAmount> { new(1, 200m) }),
                CancellationToken.None);

            var savedClosure = await db.DailyClosures.AsNoTracking().SingleAsync(dc => dc.Id == result.ClosureId);
            Assert.Equal(201, savedClosure.SessionId);

            var oldSession = await db.CashDrawerSessions.AsNoTracking().SingleAsync(s => s.Id == 201);
            Assert.Equal(CashDrawerStatus.Closed, oldSession.Status);
            Assert.Equal(1, await db.CashDrawerSessions.AsNoTracking().CountAsync(s => s.Status == CashDrawerStatus.Open));
        }
    }

    // ------------------------------------------------------------------
    // #5: CashierName / CashierCedula snapshot across PDF, TXT, and Z report
    // ------------------------------------------------------------------

    [Fact]
    public async Task CloseShift_WithEmptyObservation_RendersRealIdentityInPdfTxtAndReportDto_AndIsImmutableOnUserEdit()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        await SeedPaymentMethodAndUserAsync(db, userId: 5, userName: "María Cajera", userCedula: "V-55555555");

        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
        var drawer = new CashDrawerService(db);
        await drawer.OpenSessionAsync(500m, Rate, CancellationToken.None);
        var closureService = new DailyClosureService(db, rateProvider.Object, drawer);

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(u => u.UserId).Returns("5");
        var shiftsController = new ShiftsController(closureService, currentUser.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = CreatePrincipal("5", "Cashier", cedula: "V-55555555") }
            }
        };
        shiftsController.ControllerContext.HttpContext.Request.Headers["Idempotency-Key"] = "SHIFT-SNAP-001";

        var closeResult = await shiftsController.CloseShiftAsync(
            new CloseShiftRequest
            {
                DeclaredAmounts = new List<DeclaredAmountDto> { new() { PaymentMethodId = 1, Amount = 500m } }
            },
            CancellationToken.None);

        var okClose = Assert.IsType<OkObjectResult>(closeResult);
        var closeReport = Assert.IsType<ShiftReportDto>(okClose.Value);
        Assert.Equal("María Cajera", closeReport.CashierName);
        Assert.Equal("V-55555555", closeReport.CashierCedula);

        var savedEntity = await db.DailyClosures.AsNoTracking().SingleAsync(dc => dc.Id == closeReport.ShiftId);
        Assert.Equal("María Cajera", savedEntity.CashierName);
        Assert.Equal("V-55555555", savedEntity.CashierCedula);
        Assert.Null(savedEntity.Observation);

        var loadedDto = await closureService.GetClosureAsync(closeReport.ShiftId, CancellationToken.None);
        Assert.NotNull(loadedDto);
        Assert.Equal("María Cajera", loadedDto!.CashierName);
        Assert.Equal("V-55555555", loadedDto.CashierCedula);

        string txtReceipt = DailyClosureService.GenerateReceiptContent(loadedDto, isBlind: false);
        Assert.Contains("Administrador: María Cajera", txtReceipt, StringComparison.Ordinal);
        Assert.Contains("Cédula:        V-55555555", txtReceipt, StringComparison.Ordinal);
        Assert.DoesNotContain("Notas:", txtReceipt, StringComparison.Ordinal);

        string pdfRaw = Encoding.ASCII.GetString(ClosurePdfGenerator.GeneratePdf(loadedDto, isBlind: false));
        Assert.Contains(@"Cajero: Mar\355a Cajera", pdfRaw, StringComparison.Ordinal);
        Assert.Contains("C\\351dula: V-55555555", pdfRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("Cajero: 5", pdfRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("Notas:", pdfRaw, StringComparison.Ordinal);

        // Mutate Users.Cedula and Users.Name afterwards -> historical closure and Z report remain unchanged.
        var userRow = await db.Users.SingleAsync(u => u.Id == 5);
        userRow.Name = "Nombre Editado";
        userRow.Cedula = "V-99999999";
        await db.SaveChangesAsync();

        var historicalReportRes = await shiftsController.GetReportByIdAsync(closeReport.ShiftId, CancellationToken.None);
        var historicalReport = Assert.IsType<ShiftReportDto>(Assert.IsType<OkObjectResult>(historicalReportRes).Value);
        Assert.Equal("María Cajera", historicalReport.CashierName);
        Assert.Equal("V-55555555", historicalReport.CashierCedula);
    }

    [Fact]
    public async Task ClosureWithFreeTextObservation_RendersObservationStrictlyUnderNotasInPdfAndTxt_AndNeverAsCedula()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        await SeedPaymentMethodAndUserAsync(db, userId: 5, userName: "Carlos Vendedor", userCedula: "V-12345678");
        var service = DailyClosureTestHelper.CreateService(db);

        var result = await service.CreateClosureFromCommandAsync(
            new CreateClosureCommand(
                ClosureDateUtc: DateTime.UtcNow,
                UserId: "5",
                Observation: "Conteo revisado",
                Declarations: new List<DeclaredPaymentAmount> { new(1, 300m) }),
            CancellationToken.None);

        var loaded = await service.GetClosureAsync(result.ClosureId, CancellationToken.None);
        Assert.NotNull(loaded);

        string txt = DailyClosureService.GenerateReceiptContent(loaded!, isBlind: false);
        Assert.Contains("Administrador: Carlos Vendedor", txt, StringComparison.Ordinal);
        Assert.Contains("Cédula:        V-12345678", txt, StringComparison.Ordinal);
        Assert.Contains("Notas: Conteo revisado", txt, StringComparison.Ordinal);

        string pdfRaw = Encoding.ASCII.GetString(ClosurePdfGenerator.GeneratePdf(loaded!, isBlind: false));
        Assert.Contains("Cajero: Carlos Vendedor", pdfRaw, StringComparison.Ordinal);
        Assert.Contains("C\\351dula: V-12345678", pdfRaw, StringComparison.Ordinal);
        Assert.Contains("Notas: Conteo revisado", pdfRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("C\\351dula: Conteo revisado", pdfRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("Cajero: 5", pdfRaw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateClosureFromCommandAsync_OversizedUserIdentity_TruncatesSnapshotToColumnMaxLengths()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        string longName = new('N', 200);
        string longCedula = new('9', 35);
        await SeedPaymentMethodAndUserAsync(db, userId: 8, userName: longName, userCedula: longCedula);
        var service = DailyClosureTestHelper.CreateService(db);

        var result = await service.CreateClosureFromCommandAsync(
            new CreateClosureCommand(
                ClosureDateUtc: DateTime.UtcNow,
                UserId: "8",
                Observation: null,
                Declarations: new List<DeclaredPaymentAmount> { new(1, 100m) }),
            CancellationToken.None);

        var saved = await db.DailyClosures.AsNoTracking().SingleAsync(dc => dc.Id == result.ClosureId);
        Assert.Equal(150, saved.CashierName!.Length);
        Assert.Equal(20, saved.CashierCedula!.Length);
    }

    // ------------------------------------------------------------------
    // #9-API: GET /api/dailyclosure/by-date
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetClosureByDateAsync_Returns200WhenFound_404WhenMissing_400OnInvalidDate_403ForDriver()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        await SeedPaymentMethodAndUserAsync(db, userId: 5, userName: "María Cajera", userCedula: "V-55555555");
        var service = DailyClosureTestHelper.CreateService(db);

        var targetDate = new DateOnly(2026, 12, 10);
        // 22:30 VET = 02:30 UTC of Dec 11, still belongs to local date 2026-12-10.
        DateTime lateLocalClosureUtc = VenezuelaLocalToUtc(targetDate, hour: 22, minute: 30);

        var created = await service.CreateClosureFromCommandAsync(
            new CreateClosureCommand(
                ClosureDateUtc: lateLocalClosureUtc,
                UserId: "5",
                Observation: "Cierre nocturno",
                Declarations: new List<DeclaredPaymentAmount> { new(1, 750m) },
                ActualClosingBalanceUsd: 15m),
            CancellationToken.None);

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(u => u.UserId).Returns("5");
        var controller = new DailyClosureController(service, currentUser.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = CreatePrincipal("5", "Manager") }
            }
        };

        var foundResult = await controller.GetClosureByDateAsync("2026-12-10", CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(foundResult.Result);
        var dto = Assert.IsType<DailyClosureResponseDto>(ok.Value);
        Assert.Equal(created.ClosureId, dto.Id);
        Assert.Equal("María Cajera", dto.CashierName);
        Assert.Equal("V-55555555", dto.CashierCedula);
        Assert.Equal("Cierre nocturno", dto.Observation);
        Assert.NotNull(dto.PettyCashSummary);
        Assert.Equal(15m, dto.ActualClosingBalanceUsd);

        var missingResult = await controller.GetClosureByDateAsync("2026-12-11", CancellationToken.None);
        var notFound = Assert.IsAssignableFrom<ObjectResult>(missingResult.Result);
        Assert.Equal(StatusCodes.Status404NotFound, notFound.StatusCode);

        var badDateResult = await controller.GetClosureByDateAsync("10-12-2026", CancellationToken.None);
        var badRequest = Assert.IsAssignableFrom<ObjectResult>(badDateResult.Result);
        Assert.Equal(StatusCodes.Status400BadRequest, badRequest.StatusCode);

        var driverController = new DailyClosureController(service, currentUser.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = CreatePrincipal("9", "Driver") }
            }
        };
        var driverResult = await driverController.GetClosureByDateAsync("2026-12-10", CancellationToken.None);
        var forbidden = Assert.IsAssignableFrom<ObjectResult>(driverResult.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
    }
}
