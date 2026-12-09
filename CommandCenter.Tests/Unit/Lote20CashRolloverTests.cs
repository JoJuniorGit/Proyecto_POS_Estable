using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 20: el rollover usa el arqueo declarado (contado) del cierre persistido. La sesión
/// siguiente abre con el efectivo real y el faltante/sobrante queda asentado en la sesión
/// cerrada, sin contaminar el esperado del cierre siguiente.
/// </summary>
public class Lote20CashRolloverTests
{
    [Fact]
    public async Task Rollover_WithDeclaredShortage_OpensCountedCashAndSettlesDifferenceOnClosedSession()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var drawer = new CashDrawerService(context);
        var opened = await drawer.OpenSessionAsync(1000m, 50m);

        var closure = new DailyClosure
        {
            ClosureDate = DateTime.UtcNow,
            UserId = "Admin",
            ExchangeRate = 50m,
            SessionId = opened.Id,
            Details = new List<ClosureDetail>
            {
                new()
                {
                    PaymentMethodId = 1,
                    PaymentMethodName = "Efectivo USD",
                    ExpectedAmountBsS = 0m,
                    ActualAmountBsS = 0m,
                    DifferenceBsS = 0m
                },
                new()
                {
                    PaymentMethodId = 2,
                    PaymentMethodName = "Efectivo Bs.S",
                    ExpectedAmountBsS = 1000m,
                    ActualAmountBsS = 900m,
                    DifferenceBsS = -100m
                }
            }
        };
        context.DailyClosures.Add(closure);
        await context.SaveChangesAsync();

        await drawer.RolloverSessionAfterClosureAsync(50m);
        context.ChangeTracker.Clear();

        var closedSession = await context.CashDrawerSessions
            .AsNoTracking()
            .SingleAsync(s => s.Status == CashDrawerStatus.Closed);
        var openedSession = await context.CashDrawerSessions
            .AsNoTracking()
            .SingleAsync(s => s.Status == CashDrawerStatus.Open);

        Assert.Equal(900m, closedSession.ClosingBalanceLocal);
        Assert.Equal(900m, openedSession.OpeningBalanceLocal);
        Assert.Equal(900m, await drawer.GetPhysicalBalanceAsync(openedSession.Id, PettyCashCurrency.BsS));

        var settlement = await context.CashTransactions
            .AsNoTracking()
            .SingleAsync(t => t.SessionId == closedSession.Id
                && t.Source == CashTransactionSource.ManualAdjustment);
        Assert.Equal(CashTransactionType.Expense, settlement.Type);
        Assert.Equal(100m, settlement.AmountLocal);
        Assert.Equal(2m, settlement.AmountUsd);
        Assert.Equal(2, settlement.PaymentMethodId);
        Assert.Contains("faltante", settlement.Description);

        var newSessionSettlements = await context.CashTransactions
            .AsNoTracking()
            .Where(t => t.SessionId == openedSession.Id
                && t.Source == CashTransactionSource.ManualAdjustment)
            .ToListAsync();
        Assert.Empty(newSessionSettlements);

        var closureService = new DailyClosureService(
            context,
            Mock.Of<ITodayExchangeRateProvider>(),
            drawer);
        var expected = await closureService.GetExpectedTotalsByPaymentMethodAsync(DateTime.UtcNow);

        Assert.Equal(0m, expected.Single(t => t.PaymentMethodId == 2).ExpectedAmountBsS);
        Assert.Equal(0m, expected.Single(t => t.PaymentMethodId == 1).ExpectedAmountBsS);
    }

    [Fact]
    public async Task Rollover_WithDeclaredNativeUsdAtManualRate_OpensExactUsdWithoutGhostShortage()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var profile = new Mock<IMonetaryProfileService>();
        profile.Setup(p => p.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MonetaryProfileDto
            {
                Mode = MonetaryMode.Dual,
                PrimaryCurrencyCode = "USD",
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = "EUR",
                SecondaryCurrencySymbol = "€",
                IsConfigured = true
            });

        var drawer = new CashDrawerService(context, profile.Object);
        var opened = await drawer.OpenSessionAsync(
            openingBalanceLocal: 0m,
            currentExchangeRate: 0.9246m,
            openingBalanceUsd: 1000m);

        var closure = new DailyClosure
        {
            ClosureDate = DateTime.UtcNow,
            UserId = "Admin",
            ExchangeRate = 0.9246m,
            SessionId = opened.Id,
            Details = new List<ClosureDetail>
            {
                new()
                {
                    PaymentMethodId = 1,
                    PaymentMethodName = "Efectivo USD",
                    ExpectedAmountBsS = 924.56m,
                    ActualAmountBsS = 924.56m,
                    DifferenceBsS = 0m
                }
            }
        };
        context.DailyClosures.Add(closure);
        await context.SaveChangesAsync();

        await drawer.RolloverSessionAfterClosureAsync(
            0.9246m,
            new Dictionary<int, decimal> { [1] = 1000m });
        context.ChangeTracker.Clear();

        var closedSession = await context.CashDrawerSessions
            .AsNoTracking()
            .SingleAsync(s => s.Status == CashDrawerStatus.Closed);
        var openedSession = await context.CashDrawerSessions
            .AsNoTracking()
            .SingleAsync(s => s.Status == CashDrawerStatus.Open);

        Assert.Equal(1000m, await drawer.GetPhysicalBalanceAsync(openedSession.Id, PettyCashCurrency.Usd));

        var rolloverAdjustments = await context.CashTransactions
            .AsNoTracking()
            .Where(t => t.SessionId == closedSession.Id
                && t.Source == CashTransactionSource.ManualAdjustment)
            .ToListAsync();
        Assert.Empty(rolloverAdjustments);
    }
}
