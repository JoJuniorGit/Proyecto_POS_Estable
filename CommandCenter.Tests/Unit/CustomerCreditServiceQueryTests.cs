using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Pruebas unitarias directas para <see cref="CustomerCreditService.GetCustomerCreditsAsync"/>
/// sobre <see cref="SalesDbContext"/> InMemory: agregación de KPIs, subconsulta de último movimiento,
/// filtros por búsqueda, estado y moneda, y paginación.
/// </summary>
public sealed class CustomerCreditServiceQueryTests
{
    private static CustomerCreditService CreateService(
        SalesDbContext context,
        int advanceExpirationDays = 30)
    {
        var inventory = new Mock<IInventoryService>();
        var drawer = new CashDrawerService(context);
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(SettingKeys.CustomerCredit.AdvanceExpirationDays))
            .ReturnsAsync(advanceExpirationDays.ToString());

        var profile = new Mock<IMonetaryProfileService>();
        profile.Setup(p => p.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MonetaryProfileDto
            {
                Mode = MonetaryMode.Dual,
                PrimaryCurrencyCode = "USD",
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = "VES",
                SecondaryCurrencySymbol = "Bs.S",
                IsConfigured = true
            });

        return new CustomerCreditService(
            context,
            drawer,
            inventory.Object,
            settings.Object,
            profile.Object);
    }

    private static async Task<(Customer Ana, Customer Carlos, Customer Elena, Customer Diana, DateTime AnaMovementUtc)> SeedCatalogAsync(
        SalesDbContext context)
    {
        var now = DateTime.UtcNow;

        var ana = new Customer
        {
            Id = 1,
            Name = "Ana Pérez",
            CedulaOrRif = "V-11111111",
            Phone = "0414-1111111",
            IsActive = true
        };
        var carlos = new Customer
        {
            Id = 2,
            Name = "Carlos Gómez",
            CedulaOrRif = "V-22222222",
            Phone = "0412-2222222",
            IsActive = true
        };
        var elena = new Customer
        {
            Id = 3,
            Name = "Elena Vencida",
            CedulaOrRif = "V-33333333",
            Phone = "0416-3333333",
            IsActive = true
        };
        var diana = new Customer
        {
            Id = 4,
            Name = "Diana Anulada",
            CedulaOrRif = "J-44444444",
            Phone = "0424-4444444",
            IsActive = true
        };
        context.Customers.AddRange(ana, carlos, elena, diana);

        var anaLotVes = new CustomerCreditLot
        {
            Id = 10,
            ReceiptNumber = "ANT-00010",
            CustomerId = ana.Id,
            Currency = "VES",
            OriginalAmount = 1000m,
            RemainingAmount = 600m,
            Status = CustomerCreditLotStatus.Active,
            CreatedAtUtc = now.AddDays(-5),
            ExpiresAtUtc = now.AddDays(3), // ExpiringSoon (<= 7 días)
            CreatedByUserId = 1
        };
        var anaLotUsd = new CustomerCreditLot
        {
            Id = 11,
            ReceiptNumber = "ANT-00011",
            CustomerId = ana.Id,
            Currency = "USD",
            OriginalAmount = 50m,
            RemainingAmount = 25.50m,
            Status = CustomerCreditLotStatus.Active,
            CreatedAtUtc = now.AddDays(-4),
            ExpiresAtUtc = now.AddDays(20),
            CreatedByUserId = 1
        };
        var carlosLotUsd = new CustomerCreditLot
        {
            Id = 12,
            ReceiptNumber = "ANT-00012",
            CustomerId = carlos.Id,
            Currency = "USD",
            OriginalAmount = 100m,
            RemainingAmount = 40m,
            Status = CustomerCreditLotStatus.Active,
            CreatedAtUtc = now.AddDays(-2),
            ExpiresAtUtc = null,
            CreatedByUserId = 1
        };
        var elenaExpiredLot = new CustomerCreditLot
        {
            Id = 13,
            ReceiptNumber = "ANT-00013",
            CustomerId = elena.Id,
            Currency = "VES",
            OriginalAmount = 500m,
            RemainingAmount = 500m,
            Status = CustomerCreditLotStatus.Active,
            CreatedAtUtc = now.AddDays(-15),
            ExpiresAtUtc = now.AddDays(-1), // Vencido por fecha aunque siga en Status=Active
            CreatedByUserId = 1
        };
        var dianaVoidedLot = new CustomerCreditLot
        {
            Id = 14,
            ReceiptNumber = "ANT-00014",
            CustomerId = diana.Id,
            Currency = "USD",
            OriginalAmount = 80m,
            RemainingAmount = 0m,
            Status = CustomerCreditLotStatus.Voided,
            CreatedAtUtc = now.AddDays(-3),
            VoidedAtUtc = now.AddDays(-1),
            CreatedByUserId = 1
        };
        context.CustomerCreditLots.AddRange(anaLotVes, anaLotUsd, carlosLotUsd, elenaExpiredLot, dianaVoidedLot);

        var anaMovementUtc = now.AddHours(-2);
        context.CustomerCreditMovements.Add(new CustomerCreditMovement
        {
            Id = 100,
            CustomerId = ana.Id,
            LotId = anaLotVes.Id,
            Currency = "VES",
            MovementType = CustomerCreditMovementType.PosConsumption,
            AmountSigned = -400m,
            BalanceBefore = 1000m,
            BalanceAfter = 600m,
            ExchangeRateApplied = 50m,
            UserId = 1,
            CreatedAtUtc = anaMovementUtc
        });

        await context.SaveChangesAsync();
        return (ana, carlos, elena, diana, anaMovementUtc);
    }

    [Fact]
    public async Task GetCustomerCreditsAsync_DefaultActiveFilter_AggregatesKpisBalancesAndLastMovement()
    {
        await using var context = TestDatabaseFactory.CreateSalesDbContext();
        var (ana, carlos, _, _, anaMovementUtc) = await SeedCatalogAsync(context);
        var service = CreateService(context);

        var result = await service.GetCustomerCreditsAsync(new CustomerCreditFilterDto());

        Assert.Equal(2, result.TotalCount);
        Assert.Equal(600m, result.Kpis.TotalLocalActive);
        Assert.Equal(65.50m, result.Kpis.TotalUsdActive);
        Assert.Equal(2, result.Kpis.CustomersWithBalanceCount);
        Assert.Equal(1, result.Kpis.ExpiringSoonCount);
        Assert.Equal(600m, result.Kpis.ExpiringSoonLocal);
        Assert.Equal(0m, result.Kpis.ExpiringSoonUsd);

        var anaItem = Assert.Single(result.Items, i => i.CustomerId == ana.Id);
        Assert.Equal(600m, anaItem.BalanceLocal);
        Assert.Equal(25.50m, anaItem.BalanceUsd);
        Assert.Equal(2, anaItem.ActiveLotCount);
        Assert.True(anaItem.HasExpiringSoon);
        Assert.Equal(anaMovementUtc, anaItem.LastMovementAtUtc);
        Assert.Equal("Por vencer", anaItem.StatusLabel);

        var carlosItem = Assert.Single(result.Items, i => i.CustomerId == carlos.Id);
        Assert.Equal(0m, carlosItem.BalanceLocal);
        Assert.Equal(40m, carlosItem.BalanceUsd);
        Assert.Equal(1, carlosItem.ActiveLotCount);
        Assert.False(carlosItem.HasExpiringSoon);
        Assert.Equal("Con saldo", carlosItem.StatusLabel);
    }

    [Theory]
    [InlineData("ana pérez", 1)]
    [InlineData("v-22222222", 2)]
    [InlineData("ant-00012", 2)]
    public async Task GetCustomerCreditsAsync_SearchFilter_MatchesNameCedulaOrReceiptCaseInsensitively(
        string term,
        int expectedCustomerId)
    {
        await using var context = TestDatabaseFactory.CreateSalesDbContext();
        await SeedCatalogAsync(context);
        var service = CreateService(context);

        var result = await service.GetCustomerCreditsAsync(new CustomerCreditFilterDto
        {
            Search = term,
            Status = "All"
        });

        var item = Assert.Single(result.Items);
        Assert.Equal(expectedCustomerId, item.CustomerId);
    }

    [Fact]
    public async Task GetCustomerCreditsAsync_StatusFilters_ReturnExpectedSubsets()
    {
        await using var context = TestDatabaseFactory.CreateSalesDbContext();
        var (ana, _, elena, diana, _) = await SeedCatalogAsync(context);
        var service = CreateService(context);

        var all = await service.GetCustomerCreditsAsync(new CustomerCreditFilterDto { Status = "ALL" });
        Assert.Equal(4, all.TotalCount);

        var expiringSoon = await service.GetCustomerCreditsAsync(new CustomerCreditFilterDto { Status = "EXPIRINGSOON" });
        var expiringItem = Assert.Single(expiringSoon.Items);
        Assert.Equal(ana.Id, expiringItem.CustomerId);

        var expired = await service.GetCustomerCreditsAsync(new CustomerCreditFilterDto { Status = "EXPIRED" });
        var expiredItem = Assert.Single(expired.Items);
        Assert.Equal(elena.Id, expiredItem.CustomerId);
        Assert.Equal("Vencido", expiredItem.StatusLabel);

        var voided = await service.GetCustomerCreditsAsync(new CustomerCreditFilterDto { Status = "VOIDED" });
        var voidedItem = Assert.Single(voided.Items);
        Assert.Equal(diana.Id, voidedItem.CustomerId);
        Assert.Equal("Anulado", voidedItem.StatusLabel);
    }

    [Theory]
    [InlineData("USD", new[] { 1, 2 })]
    [InlineData("VES", new[] { 1 })]
    [InlineData("Bs.S", new[] { 1 })]
    public async Task GetCustomerCreditsAsync_CurrencyFilter_FiltersByPocketAndAlias(
        string currency,
        int[] expectedCustomerIds)
    {
        await using var context = TestDatabaseFactory.CreateSalesDbContext();
        await SeedCatalogAsync(context);
        var service = CreateService(context);

        var result = await service.GetCustomerCreditsAsync(new CustomerCreditFilterDto
        {
            Currency = currency
        });

        Assert.Equal(expectedCustomerIds.OrderBy(id => id), result.Items.Select(i => i.CustomerId).OrderBy(id => id));
    }

    [Fact]
    public async Task GetCustomerCreditsAsync_Pagination_ReturnsRequestedPageAndTotalCount()
    {
        await using var context = TestDatabaseFactory.CreateSalesDbContext();
        var now = DateTime.UtcNow;

        for (int i = 1; i <= 5; i++)
        {
            context.Customers.Add(new Customer
            {
                Id = 100 + i,
                Name = $"Cliente {i}",
                CedulaOrRif = $"V-9000000{i}",
                IsActive = true
            });
            context.CustomerCreditLots.Add(new CustomerCreditLot
            {
                Id = 200 + i,
                ReceiptNumber = $"ANT-0020{i}",
                CustomerId = 100 + i,
                Currency = "USD",
                OriginalAmount = 10m * i,
                RemainingAmount = 10m * i,
                Status = CustomerCreditLotStatus.Active,
                CreatedAtUtc = now.AddMinutes(-i),
                CreatedByUserId = 1
            });
        }
        await context.SaveChangesAsync();

        var service = CreateService(context);

        var page2 = await service.GetCustomerCreditsAsync(new CustomerCreditFilterDto
        {
            Page = 2,
            PageSize = 2
        });

        Assert.Equal(5, page2.TotalCount);
        Assert.Equal(2, page2.Page);
        Assert.Equal(2, page2.PageSize);
        Assert.Equal(new[] { 103, 104 }, page2.Items.Select(x => x.CustomerId).ToArray());
    }
}
