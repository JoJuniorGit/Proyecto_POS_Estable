using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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

namespace CommandCenter.Tests;

/// <summary>
/// Edición de pedidos con líneas de precio manual autorizado: la cantidad y el precio de esas
/// líneas quedan bloqueados; solo se permite eliminarlas. Re-agregar el mismo SKU a catálogo
/// crea una línea nueva y separada, jamás fusionada con la bloqueada.
/// </summary>
public class ManualPriceLineEditLockTests
{
    private const int TestActorId = 42;
    private const int ProductId = 700;
    private const int OtherProductId = 701;
    private const decimal Retail = 10m;
    private const decimal Wholesale = 8m;
    private const decimal ManualPrice = 7m;
    private const decimal ManualQuantity = 3m;

    private static SalesDbContext NewInMemoryDb() =>
        new(new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(x => x.Ignore(
                Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private static SaleProductInfoDto Product(int id, string name) => new()
    {
        Id = id,
        Name = name,
        IsActive = true,
        PriceUSD = Retail,
        PriceRetailUSD = Retail,
        PriceWholesaleUSD = Wholesale,
        MinWholesaleQuantity = 6m,
        HasWholesale = true
    };

    private static Mock<IInventoryService> Inventory()
    {
        var products = new List<SaleProductInfoDto>
        {
            Product(ProductId, "Harina Mayorista"),
            Product(OtherProductId, "Arroz")
        };

        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(40m);
        inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>()))
            .ReturnsAsync((IEnumerable<int> ids, CancellationToken _) => products.Where(p => ids.Contains(p.Id)).ToList());
        foreach (var product in products)
        {
            inventory.Setup(i => i.GetSaleProductByIdAsync(product.Id)).ReturnsAsync(product);
        }
        return inventory;
    }

    private static SalesService CreateService(SalesDbContext context, IInventoryService inventory)
    {
        var cashDrawer = new Mock<ICashDrawerService>();
        cashDrawer.Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        return new SalesService(
            context,
            inventory,
            new Mock<IDomainEventDispatcher>().Object,
            cashDrawer.Object,
            new Mock<ISystemSettingsService>().Object);
    }

    private static Sale BuildOnHoldSaleWithManualLine()
    {
        var sale = new Sale
        {
            Id = 1,
            Status = SaleStatus.OnHold,
            PriceListType = "Retail",
            AppliedRate = 40m,
            ClaimedByUserId = TestActorId,
            ClaimAction = SaleClaimAction.Editing,
            ClaimedByUserName = "Test Actor",
            ClaimedAtUtc = DateTime.UtcNow
        };
        sale.Items.Add(new SaleItem
        {
            Id = 10,
            ProductId = ProductId,
            ProductName = "Harina Mayorista",
            Quantity = ManualQuantity,
            UnitPrice = ManualPrice,
            UnitPriceBsS = 279.99m,
            Subtotal = ManualQuantity * ManualPrice,
            SubtotalBsS = ManualQuantity * 279.99m,
            IsCustomPrice = true
        });
        return sale;
    }

    private static UpdateSaleItemsRequestDto Request(params UpdateSaleItemDto[] items) => new()
    {
        Items = items.ToList()
    };

    [Fact]
    public async Task IncreasingManualQuantity_IsRejectedAndNothingPersists()
    {
        using var context = NewInMemoryDb();
        context.Sales.Add(BuildOnHoldSaleWithManualLine());
        await context.SaveChangesAsync();
        var service = CreateService(context, Inventory().Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateSaleItemsAsync(
            1,
            Request(new UpdateSaleItemDto { SaleItemId = 10, ProductId = ProductId, Quantity = 4m, UnitPrice = ManualPrice }),
            isPriceOverrideAuthorized: true,
            actingUserId: TestActorId));

        Assert.Contains("precio manual autorizado", ex.Message);

        var persisted = await context.Sales.Include(s => s.Items).SingleAsync(s => s.Id == 1);
        var item = Assert.Single(persisted.Items);
        Assert.Equal(ManualQuantity, item.Quantity);
        Assert.Equal(ManualPrice, item.UnitPrice);
        Assert.True(item.IsCustomPrice);
    }

    [Fact]
    public async Task DecreasingManualQuantity_IsRejectedEvenWithAnAuthorizedOverride()
    {
        using var context = NewInMemoryDb();
        context.Sales.Add(BuildOnHoldSaleWithManualLine());
        await context.SaveChangesAsync();
        var service = CreateService(context, Inventory().Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateSaleItemsAsync(
            1,
            Request(new UpdateSaleItemDto { SaleItemId = 10, ProductId = ProductId, Quantity = 2m, UnitPrice = ManualPrice }),
            isPriceOverrideAuthorized: true,
            actingUserId: TestActorId));

        Assert.Contains("cantidad", ex.Message);
    }

    [Fact]
    public async Task ChangingManualUnitPrice_IsRejected()
    {
        using var context = NewInMemoryDb();
        context.Sales.Add(BuildOnHoldSaleWithManualLine());
        await context.SaveChangesAsync();
        var service = CreateService(context, Inventory().Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateSaleItemsAsync(
            1,
            Request(new UpdateSaleItemDto { SaleItemId = 10, ProductId = ProductId, Quantity = ManualQuantity, UnitPrice = 6.5m }),
            isPriceOverrideAuthorized: true,
            actingUserId: TestActorId));

        Assert.Contains("precio", ex.Message);
    }

    [Fact]
    public async Task DeletingManualLine_IsAllowed()
    {
        using var context = NewInMemoryDb();
        context.Sales.Add(BuildOnHoldSaleWithManualLine());
        await context.SaveChangesAsync();
        var service = CreateService(context, Inventory().Object);

        // Solo viaja el otro producto: la línea manual no está en el request => eliminada.
        var result = await service.UpdateSaleItemsAsync(
            1,
            Request(new UpdateSaleItemDto { SaleItemId = 0, ProductId = OtherProductId, Quantity = 2m, UnitPrice = Retail }),
            actingUserId: TestActorId);

        var item = Assert.Single(result.Items);
        Assert.Equal(OtherProductId, item.ProductId);
        Assert.False(item.IsManualPrice);
        Assert.Equal(20m, result.TotalUSD);
    }

    [Fact]
    public async Task ReaddingSameSkuAtCatalogPrice_CreatesSeparateLineWithoutTouchingManualLine()
    {
        using var context = NewInMemoryDb();
        context.Sales.Add(BuildOnHoldSaleWithManualLine());
        await context.SaveChangesAsync();
        var service = CreateService(context, Inventory().Object);

        // Cashier: la línea manual viaja intacta y el mismo SKU vuelve a catálogo como línea 0.
        var result = await service.UpdateSaleItemsAsync(
            1,
            Request(
                new UpdateSaleItemDto { SaleItemId = 10, ProductId = ProductId, Quantity = ManualQuantity, UnitPrice = ManualPrice },
                new UpdateSaleItemDto { SaleItemId = 0, ProductId = ProductId, Quantity = 2m, UnitPrice = Retail }),
            actingUserId: TestActorId);

        Assert.Equal(2, result.Items.Count);
        var manual = Assert.Single(result.Items, i => i.IsManualPrice);
        Assert.Equal(ManualPrice, manual.UnitPrice);
        Assert.Equal(ManualQuantity, manual.Quantity);

        var catalog = Assert.Single(result.Items, i => !i.IsManualPrice);
        Assert.Equal(2m, catalog.Quantity);
        Assert.Equal(Retail, catalog.UnitPrice);
        Assert.Equal(ManualPrice * ManualQuantity + Retail * 2m, result.TotalUSD);
    }

    [Fact]
    public async Task LegacyRequestWithoutLineIdentity_WithAlteredManualQuantity_IsRejected()
    {
        using var context = NewInMemoryDb();
        context.Sales.Add(BuildOnHoldSaleWithManualLine());
        await context.SaveChangesAsync();
        var service = CreateService(context, Inventory().Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateSaleItemsAsync(
            1,
            Request(new UpdateSaleItemDto { ProductId = ProductId, Quantity = 5m, UnitPrice = ManualPrice }),
            actingUserId: TestActorId));

        Assert.Contains("precio manual autorizado", ex.Message);
    }

    [Fact]
    public async Task LegacyRequestWithoutLineIdentity_UnchangedManualLine_IsPreserved()
    {
        using var context = NewInMemoryDb();
        context.Sales.Add(BuildOnHoldSaleWithManualLine());
        await context.SaveChangesAsync();
        var service = CreateService(context, Inventory().Object);

        var result = await service.UpdateSaleItemsAsync(
            1,
            Request(new UpdateSaleItemDto { ProductId = ProductId, Quantity = ManualQuantity, UnitPrice = ManualPrice }),
            actingUserId: TestActorId);

        var item = Assert.Single(result.Items);
        Assert.True(item.IsManualPrice);
        Assert.Equal(ManualPrice, item.UnitPrice);
        Assert.Equal(ManualQuantity, item.Quantity);
    }

    [Fact]
    public async Task StaleLineIdentity_IsRejected()
    {
        using var context = NewInMemoryDb();
        context.Sales.Add(BuildOnHoldSaleWithManualLine());
        await context.SaveChangesAsync();
        var service = CreateService(context, Inventory().Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateSaleItemsAsync(
            1,
            Request(new UpdateSaleItemDto { SaleItemId = 999, ProductId = ProductId, Quantity = 1m, UnitPrice = Retail }),
            actingUserId: TestActorId));

        Assert.Contains("ya no existe", ex.Message);
    }
}
