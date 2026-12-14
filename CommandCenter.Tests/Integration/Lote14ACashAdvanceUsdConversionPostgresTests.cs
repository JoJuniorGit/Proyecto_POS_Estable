using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Events;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Lote 14A (S6): the USD→Bs.S conversion of a cash advance must round 2dp AwayFromZero before it
/// reaches the decimal(18,2) columns, and the database must round-trip the expected values.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class Lote14ACashAdvanceUsdConversionPostgresTests
{
    private const decimal Rate = 40.125m;

    private static Mock<IMonetaryProfileService> DualProfile()
    {
        var profile = new Mock<IMonetaryProfileService>();
        profile.Setup(service => service.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MonetaryProfileDto
        {
            Mode = MonetaryMode.Dual,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            SecondaryCurrencyCode = "VES",
            SecondaryCurrencySymbol = "Bs.S",
            IsConfigured = true
        });
        return profile;
    }

    private static Mock<ISystemSettingsService> Settings(decimal percentage = 5m)
    {
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync(percentage.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return settings;
    }

    private static CashAdvanceCoordinator CreateCoordinator(
        SalesDbContext context,
        IMonetaryProfileService profile,
        ISystemSettingsService settings)
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(service => service.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
        inventory.Setup(service => service.GetCashAdvanceProductAsync())
            .ReturnsAsync(new SaleProductInfoDto { Id = 1, Name = "Adelanto de Efectivo", IsCashAdvance = true });

        var drawer = new CashDrawerService(context, profile);
        var sales = new SalesService(
            context,
            inventory.Object,
            Mock.Of<IDomainEventDispatcher>(),
            drawer,
            settings,
            monetaryProfileService: profile);

        return new CashAdvanceCoordinator(context, sales, drawer, settings, profile);
    }

    [Fact]
    public async Task UsdDispensedToLocalReceiver_HalfCentCommission_PersistsTwoDecimalAwayFromZeroValues()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);

        int sessionId;
        var profile = DualProfile().Object;
        var settings = Settings();
        await using (var setup = database.CreateSalesDbContext())
        {
            sessionId = (await new CashDrawerService(setup, profile)
                .OpenSessionAsync(1000m, Rate, openingBalanceUsd: 100m)).Id;
        }

        int saleId;
        await using (var run = database.CreateSalesDbContext())
        {
            var coordinator = CreateCoordinator(run, profile, settings.Object);
            var result = await coordinator.ProcessAsync(
                sessionId,
                requestedAmountLocal: 100m,
                paymentMethodId: 4,
                paymentMethodName: "Pago Movil",
                isTransfer: true,
                exchangeRate: Rate,
                dispensedCashPaymentMethodId: 1,
                dispensedAmount: 100m,
                receivedPaymentMethodId: 4);

            // $100 -> 4012.50 Bs.S; 5% of $100 = $5 -> 200.625 => 200.63; total 4213.13.
            Assert.Equal(4012.50m, result.ExpenseTransaction.AmountLocal);
            Assert.Equal(200.63m, result.IncomeTransaction.AmountLocal);
            Assert.Equal(200.63m, result.CommissionAmountLocal);
            Assert.Equal(4213.13m, result.TotalChargedLocal);
            saleId = result.RelatedSaleId!.Value;
        }

        await using var verify = database.CreateSalesDbContext();
        var sale = await verify.Sales.AsNoTracking().SingleAsync(candidate => candidate.Id == saleId);
        Assert.Equal(200.63m, sale.CommissionAmountLocal);
        Assert.Equal(4213.13m, sale.TotalBsS);

        var scale = await verify.Database
            .SqlQueryRaw<int>(
                "SELECT numeric_scale AS \"Value\" FROM information_schema.columns " +
                "WHERE table_schema = 'public' AND table_name = 'Sales' AND column_name = 'CommissionAmountLocal'")
            .SingleAsync();
        Assert.Equal(2, scale);

        var persistedTransactions = await verify.CashTransactions.AsNoTracking()
            .Where(transaction => transaction.SessionId == sessionId && transaction.Source == CashTransactionSource.CashAdvance)
            .OrderBy(transaction => transaction.Id)
            .ToListAsync();
        Assert.Equal(2, persistedTransactions.Count);
        Assert.Equal(4012.50m, persistedTransactions[0].AmountLocal);
        Assert.Equal(200.63m, persistedTransactions[1].AmountLocal);
    }
}
