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
/// Edición de pedidos al mayor: el precio unitario del cliente nunca es autoridad. Bajar del
/// mínimo exigido revierte a Detal aunque el request envíe el precio Mayor (o un rol autorizado
/// de override), y volver al mínimo reaplica Mayor. El cobro recalcula con la misma regla.
/// </summary>
public class WholesaleEditRepricingTests
{
    private const int TestActorId = 42;
    private const int ProductId = 700;
    private const decimal Retail = 10m;
    private const decimal Wholesale = 8m;
    private const decimal MinWholesale = 6m;

    private static SalesDbContext NewInMemoryDb() =>
        new(new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(x => x.Ignore(
                Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private static SaleProductInfoDto WholesaleProduct() => new()
    {
        Id = ProductId,
        Name = "Harina Mayorista",
        IsActive = true,
        PriceUSD = Retail,
        PriceRetailUSD = Retail,
        PriceWholesaleUSD = Wholesale,
        MinWholesaleQuantity = MinWholesale,
        HasWholesale = true
    };

    private static Mock<IInventoryService> InventoryWith(SaleProductInfoDto product)
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(40m);
        inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>()))
            .ReturnsAsync(new List<SaleProductInfoDto> { product });
        inventory.Setup(i => i.GetSaleProductByIdAsync(product.Id)).ReturnsAsync(product);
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

    private static Sale BuildOnHoldWholesaleSale(decimal quantity, decimal persistedUnitPrice)
    {
        var sale = new Sale
        {
            Id = 1,
            Status = SaleStatus.OnHold,
            PriceListType = "Wholesale",
            AppliedRate = 40m,
            TotalUSD = Math.Round(quantity * persistedUnitPrice, 2),
            Subtotal = Math.Round(quantity * persistedUnitPrice, 4),
            ClaimedByUserId = TestActorId,
            ClaimAction = SaleClaimAction.Editing,
            ClaimedByUserName = "Test Actor",
            ClaimedAtUtc = DateTime.UtcNow
        };
        sale.Items.Add(new SaleItem
        {
            Id = 1,
            ProductId = ProductId,
            ProductName = "Harina Mayorista",
            Quantity = quantity,
            UnitPrice = persistedUnitPrice,
            Subtotal = Math.Round(quantity * persistedUnitPrice, 4),
            UnitPriceBsS = Math.Round(persistedUnitPrice * 40m * 100m) / 100m,
            SubtotalBsS = Math.Round(quantity * persistedUnitPrice * 40m, 2)
        });
        return sale;
    }

    private static UpdateSaleItemsRequestDto Request(decimal quantity, decimal unitPrice) => new()
    {
        Items = new List<UpdateSaleItemDto>
        {
            new() { ProductId = ProductId, Quantity = quantity, UnitPrice = unitPrice }
        }
    };

    [Fact]
    public async Task LoweringBelowMinimum_RevertsToRetail_EvenWhenRequestSendsWholesalePrice()
    {
        using var context = NewInMemoryDb();
        var inventory = InventoryWith(WholesaleProduct());
        context.Sales.Add(BuildOnHoldWholesaleSale(quantity: 6m, persistedUnitPrice: Wholesale));
        await context.SaveChangesAsync();
        var service = CreateService(context, inventory.Object);

        // Un Admin (override autorizado) envía el precio Mayor que ya tenía la línea.
        var result = await service.UpdateSaleItemsAsync(
            1,
            Request(quantity: 2m, unitPrice: Wholesale),
            isPriceOverrideAuthorized: true,
            actingUserId: TestActorId);

        var item = Assert.Single(result.Items);
        Assert.Equal(2m, item.Quantity);
        Assert.Equal(Retail, item.UnitPrice);
        Assert.False(item.IsWholesaleApplied);
        Assert.False(item.IsCustomPrice);
        Assert.Equal("Retail", item.PriceSource);
        Assert.Equal(20m, result.TotalUSD);
    }

    [Fact]
    public async Task RaisingBackToMinimum_ReappliesWholesalePrice()
    {
        using var context = NewInMemoryDb();
        var inventory = InventoryWith(WholesaleProduct());
        context.Sales.Add(BuildOnHoldWholesaleSale(quantity: 2m, persistedUnitPrice: Retail));
        await context.SaveChangesAsync();
        var service = CreateService(context, inventory.Object);

        var result = await service.UpdateSaleItemsAsync(
            1,
            Request(quantity: 6m, unitPrice: Retail),
            isPriceOverrideAuthorized: true,
            actingUserId: TestActorId);

        var item = Assert.Single(result.Items);
        Assert.Equal(Wholesale, item.UnitPrice);
        Assert.True(item.IsWholesaleApplied);
        Assert.False(item.IsCustomPrice);
        Assert.Equal("Wholesale", item.PriceSource);
        Assert.Equal(48m, result.TotalUSD);
    }

    [Fact]
    public async Task EditResponse_ExposesPerLineCatalogReferencesForLiveRecalculation()
    {
        using var context = NewInMemoryDb();
        var inventory = InventoryWith(WholesaleProduct());
        context.Sales.Add(BuildOnHoldWholesaleSale(quantity: 6m, persistedUnitPrice: Wholesale));
        await context.SaveChangesAsync();
        var service = CreateService(context, inventory.Object);

        var result = await service.UpdateSaleItemsAsync(1, Request(6m, Wholesale), actingUserId: TestActorId);

        var item = Assert.Single(result.Items);
        Assert.Equal(Retail, item.RetailUnitPrice);
        Assert.Equal(Wholesale, item.WholesaleUnitPrice);
        Assert.Equal(MinWholesale, item.MinWholesaleQuantity);
        Assert.True(item.HasWholesale);
    }

    [Fact]
    public async Task ManualPriceLine_KeepsApprovedPrice_WhenQuantityChanges()
    {
        using var context = NewInMemoryDb();
        var inventory = InventoryWith(WholesaleProduct());
        context.Sales.Add(BuildOnHoldWholesaleSale(quantity: 6m, persistedUnitPrice: 7m));
        await context.SaveChangesAsync();
        var service = CreateService(context, inventory.Object);

        var result = await service.UpdateSaleItemsAsync(
            1,
            Request(quantity: 3m, unitPrice: 7m),
            isPriceOverrideAuthorized: true,
            actingUserId: TestActorId);

        var item = Assert.Single(result.Items);
        Assert.Equal(7m, item.UnitPrice);
        Assert.True(item.IsCustomPrice);
        Assert.Equal("Manual", item.PriceSource);
        Assert.Equal(21m, result.TotalUSD);
    }

    [Fact]
    public async Task ManualPriceLine_WithoutAuthorization_DoesNotBypassThroughQuantityEdit()
    {
        using var context = NewInMemoryDb();
        var inventory = InventoryWith(WholesaleProduct());
        context.Sales.Add(BuildOnHoldWholesaleSale(quantity: 6m, persistedUnitPrice: 7m));
        await context.SaveChangesAsync();
        var service = CreateService(context, inventory.Object);

        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.UpdateSaleItemsAsync(
            1,
            Request(quantity: 2m, unitPrice: 7m),
            actingUserId: TestActorId));

        Assert.Contains("Modificación de precio no autorizada", ex.Message);
    }

    [Fact]
    public async Task CompletingSale_RecomputesStaleWholesaleLineToRetailAtCheckout()
    {
        using var context = NewInMemoryDb();
        var inventory = InventoryWith(WholesaleProduct());
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true });
        context.Customers.Add(new Customer { Id = 5, CedulaOrRif = "V-99999999", Name = "Maria Gomez" });

        // Línea persistida con la tarifa Mayor aunque la cantidad quedó bajo el mínimo (estado
        // heredado de una edición previa al fix): el cobro debe corregirla a Detal.
        var sale = BuildOnHoldWholesaleSale(quantity: 2m, persistedUnitPrice: Wholesale);
        sale.CustomerId = 5;
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var service = CreateService(context, inventory.Object);
        var payments = new List<PaymentInfo> { new(1, Retail * 2m, Retail * 2m * 40m, "REF-1") };

        await service.CompleteSaleAsync(1, 40m, payments, 0m, 1, actingUserId: TestActorId);

        var completed = await context.Sales.Include(s => s.Items).SingleAsync(s => s.Id == 1);
        Assert.Equal(SaleStatus.Completed, completed.Status);
        var item = Assert.Single(completed.Items);
        Assert.Equal(Retail, item.UnitPrice);
        Assert.False(item.IsWholesaleApplied);
        Assert.Equal(Retail * 2m, completed.TotalUSD);
    }

    [Fact]
    public async Task CompletingValidWholesaleSale_StillChargesWholesalePrice()
    {
        using var context = NewInMemoryDb();
        var inventory = InventoryWith(WholesaleProduct());
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true });
        context.Customers.Add(new Customer { Id = 5, CedulaOrRif = "V-99999999", Name = "Maria Gomez" });

        var sale = BuildOnHoldWholesaleSale(quantity: MinWholesale, persistedUnitPrice: Wholesale);
        sale.CustomerId = 5;
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var service = CreateService(context, inventory.Object);
        var payments = new List<PaymentInfo> { new(1, Wholesale * MinWholesale, Wholesale * MinWholesale * 40m, "REF-2") };

        await service.CompleteSaleAsync(1, 40m, payments, 0m, 1, actingUserId: TestActorId);

        var completed = await context.Sales.Include(s => s.Items).SingleAsync(s => s.Id == 1);
        var item = Assert.Single(completed.Items);
        Assert.Equal(Wholesale, item.UnitPrice);
        Assert.True(item.IsWholesaleApplied);
        Assert.Equal(Wholesale * MinWholesale, completed.TotalUSD);
    }
}
