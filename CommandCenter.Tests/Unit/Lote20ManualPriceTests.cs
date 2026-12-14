using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Events;
using Core.Helpers;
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
/// Lote 20: un precio manual con ambas patas informadas debe representar el mismo precio a la
/// tasa anclada. La regla se comparte entre el alta normal (AddItem) y el reemplazo de línea.
/// </summary>
public class Lote20ManualPriceTests
{
    private const int ProductId = 810;
    private const decimal RejectRate = 10m;
    private const decimal ValidRate = 700m;

    private static async Task<(SalesService Service, SalesDbContext Context)> CreateServiceAsync(decimal officialRate)
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(officialRate);
        var product = new ProductBuilder()
            .WithId(ProductId)
            .WithName("Harina PAN")
            .WithManualRetailPrice(10m)
            .BuildSaleProductInfo();
        inventory.Setup(i => i.GetSaleProductByIdAsync(ProductId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(product);

        var service = new SalesService(
            context,
            inventory.Object,
            Mock.Of<IDomainEventDispatcher>(),
            Mock.Of<ICashDrawerService>(),
            Mock.Of<ISystemSettingsService>());

        return (service, context);
    }

    [Fact]
    public async Task AddItemAsync_ManualUsdAndLocalPairContradictingRate_IsRejected()
    {
        var (service, context) = await CreateServiceAsync(RejectRate);
        var sale = await service.StartSaleAsync();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.AddItemAsync(
            sale.Id,
            ProductId,
            1m,
            RejectRate,
            customUnitPriceUsd: 1.00m,
            customUnitPriceLocal: 100_000m,
            isPriceOverrideAuthorized: true));

        Assert.Equal("customUnitPriceLocal", ex.ParamName);
        Assert.Contains("no coincide con el precio en USD a la tasa de cambio vigente", ex.Message);
        Assert.Empty(await context.SaleItems.Where(i => i.SaleId == sale.Id).ToListAsync());
    }

    [Fact]
    public async Task AddItemAsync_ReplaceWithContradictingManualPair_IsRejectedWithoutMutatingLine()
    {
        var (service, context) = await CreateServiceAsync(RejectRate);
        var sale = new SaleBuilder()
            .WithId(820)
            .WithAppliedRate(RejectRate)
            .WithItem(ProductId, "Harina PAN", 1m, 10m)
            .Build();
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        int itemId = sale.Items.Single().Id;

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.AddItemAsync(
            820,
            ProductId,
            1m,
            RejectRate,
            1.00m,
            100_000m,
            isPriceOverrideAuthorized: true,
            replaceSaleItemId: itemId));

        Assert.Equal("customUnitPriceLocal", ex.ParamName);
        Assert.Contains("no coincide con el precio en USD a la tasa de cambio vigente", ex.Message);

        var persisted = await context.SaleItems.AsNoTracking().SingleAsync(i => i.Id == itemId);
        Assert.Equal(10m, persisted.UnitPrice);
        Assert.False(persisted.IsCustomPrice);
    }

    [Fact]
    public async Task AddItemAsync_ValidManualLocalPriceAtRate700_IsAccepted()
    {
        var (service, context) = await CreateServiceAsync(ValidRate);
        var sale = await service.StartSaleAsync();

        var updated = await service.AddItemAsync(
            sale.Id,
            ProductId,
            1m,
            ValidRate,
            customUnitPriceUsd: 0.71m,
            customUnitPriceLocal: 500m,
            isPriceOverrideAuthorized: true);

        var item = Assert.Single(updated.Items);
        Assert.Equal(0.71m, item.UnitPrice);
        Assert.Equal(500m, item.UnitPriceBsS);
        Assert.True(item.IsCustomPrice);
        Assert.Equal(0.71m, updated.TotalUSD);
        Assert.Equal(500m, updated.TotalBsS);
    }

    public static TheoryData<decimal, decimal, decimal, bool> ToleranceCases => new()
    {
        { 10m, 1.00m, 11.00m, false },
        { 10m, 1.00m, 10.10m, true },
        { 0.92456m, 1.00m, 1.50m, false },
        { 0.92456m, 1.00m, 0.92m, true },
        { 700m, 0.71m, 500.00m, true },
        { 700m, 1.00m, 750.00m, false }
    };

    [Theory]
    [MemberData(nameof(ToleranceCases))]
    public void IsConsistent_WhenRateAndPricesVary_AppliesRoundedOnePercentTolerance(
        decimal appliedRate,
        decimal customUnitPriceUsd,
        decimal customUnitPriceLocal,
        bool expected)
    {
        Assert.Equal(
            expected,
            ManualPriceConsistency.IsConsistent(customUnitPriceUsd, customUnitPriceLocal, appliedRate));
    }
}
