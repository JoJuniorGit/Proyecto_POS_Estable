using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;
using SalesService = Sales.Module.Services.SalesService;

namespace CommandCenter.Tests.Unit;

public class CashAdvanceFallbackCurrencyTests
{
    private static Mock<IMonetaryProfileService> DualUsdVesProfile()
    {
        var profile = new Mock<IMonetaryProfileService>();
        profile.Setup(p => p.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MonetaryProfileDto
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

    private static Mock<ISystemSettingsService> SettingsWithCommission(decimal commissionPct = 10m)
    {
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        settings.Setup(s => s.GetSettingAsync(Core.Constants.SettingKeys.CashAdvanceTransferCommissionPct))
            .ReturnsAsync(commissionPct.ToString(System.Globalization.CultureInfo.InvariantCulture));
        settings.Setup(s => s.GetSettingAsync(Core.Constants.SettingKeys.CashAdvanceCashCommissionPct))
            .ReturnsAsync(commissionPct.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return settings;
    }

    private static (CashAdvanceCoordinator Coordinator, CashDrawerSession LegacySession) CreateLegacySessionHarness(
        SalesDbContext context,
        decimal openingBalanceLocal,
        decimal openingBalanceUsd,
        decimal rate = 50m)
    {
        var profile = DualUsdVesProfile();
        var settings = SettingsWithCommission();

        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rate);
        inventory.Setup(i => i.GetCashAdvanceProductAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleProductInfoDto { Id = 1, Name = "Adelanto de Efectivo", IsCashAdvance = true });

        var drawer = new CashDrawerService(context, profile.Object);
        var sales = new SalesService(
            context,
            inventory.Object,
            Mock.Of<IDomainEventDispatcher>(),
            drawer,
            settings.Object,
            monetaryProfileService: profile.Object);

        // Sesión heredada sin filas CashDrawerSessionMethodBalances: fuerza la rama fallback.
        var session = new CashDrawerSession
        {
            OpenedAt = DateTime.UtcNow,
            Status = CashDrawerStatus.Open,
            OpeningBalanceLocal = openingBalanceLocal,
            OpeningBalanceUsd = openingBalanceUsd,
            OpeningExchangeRate = rate
        };
        context.CashDrawerSessions.Add(session);
        context.SaveChanges();

        var coordinator = new CashAdvanceCoordinator(context, sales, drawer, settings.Object, profile.Object);
        return (coordinator, session);
    }

    [Fact]
    public async Task ProcessMethodAwareAsync_WithoutMethodRows_UsdAdvanceRejectedWhenOnlyBsSBalanceAvailable()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var (coordinator, session) = CreateLegacySessionHarness(
            context,
            openingBalanceLocal: 50_000m,
            openingBalanceUsd: 0m);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.ProcessAsync(
                sessionId: session.Id,
                requestedAmountLocal: 100m,
                paymentMethodId: 4,
                paymentMethodName: "Pago Móvil",
                isTransfer: true,
                exchangeRate: 50m,
                dispensedCashPaymentMethodId: 1,
                dispensedAmount: 100m,
                receivedPaymentMethodId: 4));

        Assert.Contains("Saldo insuficiente en caja para completar", ex.Message);
        Assert.DoesNotContain("isponible", ex.Message);
        Assert.DoesNotContain("USD", ex.Message);
        Assert.DoesNotContain("$", ex.Message);
        Assert.Equal(0, await context.Sales.CountAsync());
        Assert.Equal(0, await context.CashTransactions.CountAsync());
    }

    [Fact]
    public async Task ProcessMethodAwareAsync_WithoutMethodRows_BsSAdvanceAcceptedWhenBsSBalanceSufficient()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var (coordinator, session) = CreateLegacySessionHarness(
            context,
            openingBalanceLocal: 50_000m,
            openingBalanceUsd: 0m);

        var result = await coordinator.ProcessAsync(
            sessionId: session.Id,
            requestedAmountLocal: 1000m,
            paymentMethodId: 4,
            paymentMethodName: "Pago Móvil",
            isTransfer: true,
            exchangeRate: 50m,
            dispensedCashPaymentMethodId: 2,
            dispensedAmount: 1000m,
            receivedPaymentMethodId: 4);

        Assert.Equal(2, result.DispensedCashPaymentMethodId);
        Assert.Equal("VES", result.DispensedCurrencyCode);
        Assert.Equal(1000m, result.DispensedAmount);
        Assert.NotNull(result.RelatedSaleId);
        Assert.Equal(1, await context.Sales.CountAsync());
    }

    [Fact]
    public async Task ProcessMethodAwareAsync_WithoutMethodRows_ChecksPhysicalBalanceInDispensedCurrencyNotLocalAggregate()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var profile = DualUsdVesProfile();
        var settings = SettingsWithCommission();

        var drawerMock = new Mock<ICashDrawerService>();
        drawerMock.Setup(d => d.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });
        drawerMock.Setup(d => d.GetPhysicalMethodBalancesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PhysicalMethodBalanceDto>());
        drawerMock.Setup(d => d.GetPhysicalBalanceAsync(1, PettyCashCurrency.Usd, It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);
        drawerMock.Setup(d => d.GetCurrentBalanceLocalAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(50_000m);

        var salesMock = new Mock<ISalesService>();
        salesMock.Setup(s => s.ResolveCheckoutRateAsync(0, It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, decimal rate, CancellationToken _) => rate);

        var coordinator = new CashAdvanceCoordinator(
            context,
            salesMock.Object,
            drawerMock.Object,
            settings.Object,
            profile.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.ProcessAsync(
                sessionId: 1,
                requestedAmountLocal: 50m,
                paymentMethodId: 4,
                paymentMethodName: "Pago Móvil",
                isTransfer: true,
                exchangeRate: 50m,
                dispensedCashPaymentMethodId: 1,
                dispensedAmount: 50m,
                receivedPaymentMethodId: 4));

        drawerMock.Verify(d => d.GetPhysicalBalanceAsync(1, PettyCashCurrency.Usd, It.IsAny<CancellationToken>()), Times.Once);
        drawerMock.Verify(d => d.GetCurrentBalanceLocalAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateCashAdvanceSaleAsync_WhenGetCashAdvanceProductThrowsKeyNotFound_ThrowsInvalidOperationAndPersistsNothing()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(50m);
        inventory.Setup(i => i.GetCashAdvanceProductAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KeyNotFoundException("Producto de adelanto no encontrado"));

        var settings = SettingsWithCommission();
        var salesService = new SalesService(
            context,
            inventory.Object,
            Mock.Of<IDomainEventDispatcher>(),
            Mock.Of<ICashDrawerService>(),
            settings.Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            salesService.CreateCashAdvanceSaleAsync(
                requestedAmountLocal: 500m,
                commissionAmountLocal: 50m,
                paymentMethodId: 4,
                paymentMethodName: "Pago Móvil",
                isTransfer: true,
                exchangeRate: 50m,
                cashierId: 1));

        Assert.Contains("No se pudo obtener el producto de adelanto de efectivo", ex.Message);
        Assert.IsType<KeyNotFoundException>(ex.InnerException);
        Assert.Equal(0, await context.Sales.CountAsync());
        Assert.Equal(0, await context.SaleItems.CountAsync());
        Assert.Equal(0, await context.SalePayments.CountAsync());
    }
}
