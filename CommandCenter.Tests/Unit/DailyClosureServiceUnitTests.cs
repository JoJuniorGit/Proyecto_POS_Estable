using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class DailyClosureServiceUnitTests
{
    private (DailyClosureService service, SalesDbContext context) CreateService()
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = DailyClosureTestHelper.CreateService(context);
        return (service, context);
    }

    [Fact]
    public async Task GetExpectedTotals_ReturnsActivePaymentMethods_EvenWithNoSales()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var totals = await service.GetExpectedTotalsByPaymentMethodAsync(DateTime.UtcNow);

        Assert.NotEmpty(totals);
        Assert.All(totals, t => Assert.Equal(0m, t.ExpectedAmountBsS));
    }

    [Fact]
    public async Task CreateClosureFromCommand_CalculatesTotalDifferencesCorrectly()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var now = DateTime.UtcNow;
        context.Sales.AddRange(
            new Sale { Id = 501, Status = SaleStatus.Completed, Date = now },
            new Sale { Id = 502, Status = SaleStatus.Completed, Date = now });
        context.SalePayments.AddRange(
            new SalePayment { SaleId = 501, PaymentMethodId = 1, AmountBsS = 1000m },
            new SalePayment { SaleId = 502, PaymentMethodId = 3, AmountBsS = 2000m });
        await context.SaveChangesAsync();

        var command = new CreateClosureCommand(
            now,
            "Admin1",
            "Cierre Normal",
            new List<DeclaredPaymentAmount>
            {
                new(1, 21m),
                new(3, 1980m)
            });

        var result = await service.CreateClosureFromCommandAsync(command, CancellationToken.None);

        var saved = await context.DailyClosures.AsNoTracking().FirstAsync(dc => dc.Id == result.ClosureId);
        Assert.True(saved.Id > 0);
        Assert.Equal(3000m, saved.TotalExpectedBsS);
        Assert.Equal(3030m, saved.TotalActualBsS);
        Assert.Equal(30m, saved.TotalDifferenceBsS);
    }

    [Fact]
    public async Task CreateClosureFromCommand_WithNegativeDeclaredAmount_ThrowsArgumentException()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var command = new CreateClosureCommand(
            DateTime.UtcNow,
            "Admin",
            null,
            new List<DeclaredPaymentAmount> { new(1, -50m) });

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.CreateClosureFromCommandAsync(command, CancellationToken.None));
        Assert.Contains("no puede ser negativo", ex.Message);
    }

    [Fact]
    public void GenerateReceiptContent_BlindMode_HidesDifferencesAndExpectedAmounts()
    {
        var closure = new DailyClosure
        {
            ClosureDate = DateTime.UtcNow,
            UserId = "Cajero Turno Manana",
            TotalActualBsS = 1500m,
            TotalExpectedBsS = 1600m,
            TotalDifferenceBsS = -100m,
            Details = new List<ClosureDetail>
            {
                new ClosureDetail { PaymentMethodId = 1, PaymentMethodName = "Efectivo USD", ActualAmountBsS = 1500m, ExpectedAmountBsS = 1600m, DifferenceBsS = -100m }
            }
        };

        string receipt = DailyClosureService.GenerateReceiptContent(ShiftReportMapper.MapClosure(closure), isBlind: true);

        Assert.Contains("COMPROBANTE DE ARQUEO A CIEGAS", receipt);
        Assert.Contains("Cajero Turno Manana", receipt);
        Assert.Contains("MONTO DECLARADO", receipt);
        Assert.DoesNotContain("MONTO SISTEMA", receipt);
        Assert.DoesNotContain("DIFERENCIA", receipt);
        Assert.DoesNotContain("ESTADO DE CAJA", receipt);
    }

    [Fact]
    public void GenerateReceiptContent_AdminAuditMode_ShowsFullBreakdownAndDrawerStatus()
    {
        var closure = new DailyClosure
        {
            ClosureDate = DateTime.UtcNow,
            UserId = "Administrador General",
            TotalActualBsS = 2000m,
            TotalExpectedBsS = 2000m,
            TotalDifferenceBsS = 0m,
            Details = new List<ClosureDetail>
            {
                new ClosureDetail { PaymentMethodId = 1, PaymentMethodName = "Efectivo USD", ActualAmountBsS = 1000m, ExpectedAmountBsS = 1000m, DifferenceBsS = 0m },
                new ClosureDetail { PaymentMethodId = 3, PaymentMethodName = "Punto de Venta", ActualAmountBsS = 1000m, ExpectedAmountBsS = 1000m, DifferenceBsS = 0m }
            }
        };

        string receipt = DailyClosureService.GenerateReceiptContent(ShiftReportMapper.MapClosure(closure), isBlind: false);

        Assert.Contains("COMPROBANTE DE CIERRE Y AUDITORÍA DE CAJA", receipt);
        Assert.Contains("Administrador General", receipt);
        Assert.Contains("MONTO SISTEMA (Bs.S)", receipt);
        Assert.Contains("DIFERENCIA (Bs.S)", receipt);
        Assert.Contains("ESTADO DE CAJA:   Cuadrado", receipt);
    }

    [Fact]
    public async Task GetExpectedTotalsByPaymentMethodAsync_LateEveningVenezuelaTime_IncludesEveningSales()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        // Fecha de prueba: 2026-09-04 a las 21:00 VET (UTC-4), lo cual equivale a 2026-09-05 01:00 UTC
        var tz = Core.Helpers.TimeZoneHelper.GetVenezuelaTimeZone();
        var venEveningTime = new DateTime(2026, 9, 4, 21, 0, 0, DateTimeKind.Unspecified);
        var utcEveningTime = TimeZoneInfo.ConvertTimeToUtc(venEveningTime, tz); // 2026-09-05 01:00:00 UTC

        // Venta completada a las 21:00 hora de Venezuela
        var sale = new Sale { Id = 888, Status = SaleStatus.Completed, Date = utcEveningTime };
        context.Sales.Add(sale);
        context.SalePayments.Add(new SalePayment { SaleId = 888, PaymentMethodId = 1, AmountBsS = 1200m, CreatedAt = utcEveningTime });
        await context.SaveChangesAsync();

        // Consulta de esperados a las 22:30 hora de Venezuela (02:30 UTC del día siguiente)
        var utcQueryTime = utcEveningTime.AddMinutes(90);
        var totals = await service.GetExpectedTotalsByPaymentMethodAsync(utcQueryTime);

        var efectivoUsdTotal = totals.First(t => t.PaymentMethodId == 1);
        Assert.Equal(1200m, efectivoUsdTotal.ExpectedAmountBsS);
    }

    [Fact]
    public async Task CreateClosureFromCommandAtomicAsync_PersistsIdempotencyRecord()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var command = new CreateClosureCommand(
            DateTime.UtcNow,
            "Cajero1",
            null,
            new List<DeclaredPaymentAmount> { new(1, 10m) });
        var payloadHash = new byte[] { 1, 2, 3, 4 };

        var result = await service.CreateClosureFromCommandAtomicAsync(
            command,
            "closure-atomic-1",
            payloadHash,
            "/api/dailyclosure",
            _ => "masked-response",
            CancellationToken.None);

        var record = await context.IdempotentRequests
            .AsNoTracking()
            .SingleAsync(r => r.Key == "closure-atomic-1");

        Assert.Equal("/api/dailyclosure", record.RequestPath);
        Assert.Equal("masked-response", record.ResponseBody);
        Assert.Equal(200, record.StatusCode);
        Assert.True(result.ClosureId > 0);
    }

    [Fact]
    public async Task CreateClosureFromCommand_MissingActiveElectronicMethod_ThrowsWithoutPersisting()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        // Venta con Pago Móvil (id 4)
        var sale = new Sale { Id = 999, Status = SaleStatus.Completed, Date = DateTime.UtcNow };
        context.Sales.Add(sale);
        context.SalePayments.Add(new SalePayment { SaleId = 999, PaymentMethodId = 4, AmountBsS = 750m });
        await context.SaveChangesAsync();

        // El cliente declara solo el método 1 y omite los demás métodos activos (incluyendo Pago Móvil)
        var command = new CreateClosureCommand(
            DateTime.UtcNow,
            "Cajero1",
            null,
            new List<DeclaredPaymentAmount> { new(1, 10m) });

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.CreateClosureFromCommandAsync(command, CancellationToken.None));

        Assert.Contains("Pago Móvil", ex.Message);
        Assert.Empty(await context.DailyClosures.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task GetExpectedTotalsByPaymentMethodAsync_PhysicalChangeExpense_NetsOnlyCashMethod()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var now = DateTime.UtcNow;
        context.Sales.Add(new Sale { Id = 700, Status = SaleStatus.Completed, Date = now });
        context.SalePayments.Add(new SalePayment { SaleId = 700, PaymentMethodId = 1, AmountBsS = 1000m });
        context.Sales.Add(new Sale { Id = 701, Status = SaleStatus.Completed, Date = now });
        context.SalePayments.Add(new SalePayment { SaleId = 701, PaymentMethodId = 3, AmountBsS = 500m });
        context.CashTransactions.Add(new CashTransaction
        {
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.SalePayment,
            IsPhysicalCash = true,
            AmountLocal = 150m,
            PaymentMethodId = 1,
            SaleId = 700,
            TransactionTime = now
        });
        context.CashTransactions.Add(new CashTransaction
        {
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.CashAdvance,
            IsPhysicalCash = true,
            AmountLocal = 700m,
            PaymentMethodId = 1,
            TransactionTime = now
        });
        context.CashTransactions.Add(new CashTransaction
        {
            Type = CashTransactionType.Income,
            Source = CashTransactionSource.SalePayment,
            IsPhysicalCash = true,
            AmountLocal = 400m,
            PaymentMethodId = 1,
            TransactionTime = now
        });
        context.CashTransactions.Add(new CashTransaction
        {
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.SalePayment,
            IsPhysicalCash = true,
            AmountLocal = 60m,
            PaymentMethodId = 1,
            TransactionTime = now.AddDays(-3)
        });
        await context.SaveChangesAsync();

        var totals = await service.GetExpectedTotalsByPaymentMethodAsync(now);

        // 1000 del cobro − 150 de vuelto − 700 del adelanto de efectivo (egreso físico);
        // el ingreso de la venta ya está representado por SalePayments y no se duplica.
        Assert.Equal(150m, totals.First(t => t.PaymentMethodId == 1).ExpectedAmountBsS);
        Assert.Equal(500m, totals.First(t => t.PaymentMethodId == 3).ExpectedAmountBsS);
        Assert.Equal(0m, totals.First(t => t.PaymentMethodId == 2).ExpectedAmountBsS);
    }

    [Fact]
    public async Task GetExpectedTotalsByPaymentMethodAsync_ChangeWithoutPaymentMethod_IsAttributedToFirstCashMethod()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var now = DateTime.UtcNow;
        context.Sales.Add(new Sale { Id = 710, Status = SaleStatus.Completed, Date = now });
        context.SalePayments.Add(new SalePayment { SaleId = 710, PaymentMethodId = 1, AmountBsS = 1000m });
        context.CashTransactions.Add(new CashTransaction
        {
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.SalePayment,
            IsPhysicalCash = true,
            AmountLocal = 200m,
            PaymentMethodId = null,
            SaleId = 710,
            TransactionTime = now
        });
        await context.SaveChangesAsync();

        var totals = await service.GetExpectedTotalsByPaymentMethodAsync(now);

        Assert.Equal(800m, totals.First(t => t.PaymentMethodId == 1).ExpectedAmountBsS);
        Assert.Equal(0m, totals.First(t => t.PaymentMethodId == 2).ExpectedAmountBsS);
    }

    [Fact]
    public async Task GetExpectedTotalsByPaymentMethodAsync_CreditRefundExpense_NetsOnlyPhysicalCashInWindow()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var now = DateTime.UtcNow;
        context.Sales.Add(new Sale { Id = 730, Status = SaleStatus.Completed, Date = now });
        context.SalePayments.Add(new SalePayment { SaleId = 730, PaymentMethodId = 1, AmountBsS = 1000m });
        // Reembolso físico sin método: se atribuye al primer método de efectivo, como el vuelto.
        context.CashTransactions.Add(new CashTransaction
        {
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.CreditRefund,
            IsPhysicalCash = true,
            AmountLocal = 200m,
            PaymentMethodId = null,
            SaleId = 730,
            TransactionTime = now
        });
        // Fuera de la ventana del cierre: no se resta.
        context.CashTransactions.Add(new CashTransaction
        {
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.CreditRefund,
            IsPhysicalCash = true,
            AmountLocal = 300m,
            PaymentMethodId = 1,
            SaleId = 730,
            TransactionTime = now.AddDays(-3)
        });
        // Reembolso no físico (ajuste de libros): no toca lo esperado de la gaveta.
        context.CashTransactions.Add(new CashTransaction
        {
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.CreditRefund,
            IsPhysicalCash = false,
            AmountLocal = 400m,
            PaymentMethodId = 1,
            SaleId = 730,
            TransactionTime = now
        });
        await context.SaveChangesAsync();

        var totals = await service.GetExpectedTotalsByPaymentMethodAsync(now);

        // 1000 Bs.S del pago inicial − 200 Bs.S del reembolso físico de la ventana.
        Assert.Equal(800m, totals.First(t => t.PaymentMethodId == 1).ExpectedAmountBsS);
        Assert.Equal(0m, totals.First(t => t.PaymentMethodId == 2).ExpectedAmountBsS);
    }

    [Fact]
    public async Task CreateClosureFromCommand_UnknownPaymentMethodId_ThrowsArgumentException()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var command = new CreateClosureCommand(
            DateTime.UtcNow,
            "Admin",
            null,
            new List<DeclaredPaymentAmount> { new(999, 0m) });

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.CreateClosureFromCommandAsync(command, CancellationToken.None));
        Assert.Contains("no reconocidos", ex.Message);
    }

    [Fact]
    public async Task CreateClosureFromCommand_PersistedPaymentMethodName_ComesFromAuthoritativeCatalog()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var command = new CreateClosureCommand(
            DateTime.UtcNow,
            "Admin",
            null,
            new List<DeclaredPaymentAmount> { new(1, 0m) });

        var result = await service.CreateClosureFromCommandAsync(command, CancellationToken.None);

        var persisted = await context.ClosureDetails
            .AsNoTracking()
            .FirstAsync(d => d.DailyClosureId == result.ClosureId && d.PaymentMethodId == 1);
        Assert.Equal("Efectivo USD", persisted.PaymentMethodName);
    }

    [Fact]
    public async Task CreateClosureFromCommand_DetailsPaddedWithUnknownMethodId_AreRejectedWithoutPersisting()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var command = new CreateClosureCommand(
            DateTime.UtcNow,
            "Admin",
            null,
            new List<DeclaredPaymentAmount>
            {
                new(1, 0m),
                new(2, 0m),
                new(3, 0m),
                new(4, 0m),
                new(999, 0m)
            });

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.CreateClosureFromCommandAsync(command, CancellationToken.None));
        Assert.Empty(await context.DailyClosures.ToListAsync());
    }

    [Fact]
    public async Task CreateClosureFromCommand_IncompleteDetails_AddsEveryExpectedMethod()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var command = new CreateClosureCommand(
            DateTime.UtcNow,
            "Admin",
            null,
            new List<DeclaredPaymentAmount> { new(1, 2m) });

        var result = await service.CreateClosureFromCommandAsync(command, CancellationToken.None);
        var expectedIds = (await service.GetExpectedTotalsByPaymentMethodAsync(command.ClosureDateUtc))
            .Select(t => t.PaymentMethodId)
            .ToList();

        var persistedIds = await context.ClosureDetails
            .AsNoTracking()
            .Where(d => d.DailyClosureId == result.ClosureId)
            .Select(d => d.PaymentMethodId)
            .ToListAsync();

        // El cierre agrega todos los métodos esperados, aunque el cajero declare solo uno.
        Assert.Equal(expectedIds.OrderBy(id => id), persistedIds.OrderBy(id => id));
    }

    [Fact]
    public async Task CreateClosureFromCommand_WithCutoff_AssignsBusinessDayAndMovesLaterSalesToNextDay()
    {
        var (service, context) = CreateService();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var cutoff = DateTime.UtcNow.AddMinutes(-10);
        var openedBusinessDay = Core.Helpers.TimeZoneHelper.GetVenezuelaDate(cutoff);

        context.CashDrawerSessions.Add(new CashDrawerSession
        {
            Id = 1,
            OpenedAt = cutoff.AddMinutes(-2),
            Status = CashDrawerStatus.Open,
            OpeningBalanceLocal = 0m,
            OpeningExchangeRate = 50m
        });

        context.Sales.AddRange(
            new Sale
            {
                Id = 601,
                Status = SaleStatus.Completed,
                Date = cutoff.AddMinutes(-1),
                BusinessDay = openedBusinessDay
            },
            new Sale
            {
                Id = 602,
                Status = SaleStatus.Completed,
                Date = cutoff.AddMinutes(1),
                BusinessDay = openedBusinessDay
            });
        await context.SaveChangesAsync();

        var command = new CreateClosureCommand(
            cutoff,
            "Admin",
            null,
            new List<DeclaredPaymentAmount> { new(1, 0m) },
            ApplyCutoff: true);

        var result = await service.CreateClosureFromCommandAsync(command, CancellationToken.None);

        var saved = await context.DailyClosures.AsNoTracking().FirstAsync(dc => dc.Id == result.ClosureId);
        var before = await context.Sales.AsNoTracking().FirstAsync(s => s.Id == 601);
        var after = await context.Sales.AsNoTracking().FirstAsync(s => s.Id == 602);

        Assert.True(saved.UsedCutoff);
        Assert.Equal(openedBusinessDay, saved.BusinessDay);
        Assert.Equal(openedBusinessDay, before.BusinessDay);
        Assert.Equal(openedBusinessDay.AddDays(1), after.BusinessDay);
        Assert.Equal(openedBusinessDay, result.BusinessDay);
        Assert.True(result.UsedCutoff);
    }
}
