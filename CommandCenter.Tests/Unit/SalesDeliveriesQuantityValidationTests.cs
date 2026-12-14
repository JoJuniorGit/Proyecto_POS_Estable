using System;
using System.Linq;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Events;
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
/// Wave 2 Finding #19: verifies that custody partial deliveries reject quantities with
/// more than 3 decimal places without mutating state, while accepting up to 3 decimal places.
/// </summary>
public sealed class SalesDeliveriesQuantityValidationTests
{
    private static SalesDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new SalesDbContext(options);
    }

    private static SalesService CreateSalesService(SalesDbContext context)
        => new(
            context,
            Mock.Of<IInventoryService>(),
            Mock.Of<IDomainEventDispatcher>(),
            Mock.Of<ICashDrawerService>(),
            Mock.Of<ISystemSettingsService>());

    [Fact]
    public async Task DeliverPartialAsync_WithMoreThan3Decimals_ThrowsArgumentException_AndDoesNotMutate()
    {
        using var context = CreateContext();
        var sale = new SaleBuilder()
            .WithId(100)
            .WithInvoiceNumber(1100)
            .WithCustomer(1, "Marta Ruiz", "V-12345678")
            .WithAppliedRate(40m)
            .WithStatus(SaleStatus.Completed)
            .WithDeliveryStatus(SaleDeliveryStatus.PendingPickup)
            .WithItem(7, "Queso", 5m, 2m)
            .WithItemDeliveredQuantity(1, 0m)
            .Build();
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        int saleItemId = sale.Items.Single().Id;

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.DeliverPartialAsync(
                sale.Id,
                new[] { (SaleItemId: saleItemId, Quantity: 1.2345m) },
                notes: null,
                actingUserId: 5));

        Assert.Contains("3 decimales", ex.Message);

        context.ChangeTracker.Clear();
        var persistedItem = await context.SaleItems.AsNoTracking().SingleAsync(i => i.Id == saleItemId);
        Assert.Equal(0m, persistedItem.DeliveredQuantity);
        Assert.Empty(await context.SaleDeliveries.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task DeliverPartialAsync_WhenSecondLineHasMoreThan3Decimals_ThrowsBeforeMutatingAnyLine()
    {
        using var context = CreateContext();
        var sale = new SaleBuilder()
            .WithId(101)
            .WithInvoiceNumber(1101)
            .WithCustomer(1, "Marta Ruiz", "V-12345678")
            .WithAppliedRate(40m)
            .WithStatus(SaleStatus.Completed)
            .WithDeliveryStatus(SaleDeliveryStatus.PendingPickup)
            .WithItem(7, "Queso", 5m, 2m)
            .WithItem(8, "Jamon", 5m, 3m)
            .WithItemDeliveredQuantity(1, 0m)
            .WithItemDeliveredQuantity(2, 0m)
            .Build();
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var items = sale.Items.OrderBy(i => i.Id).ToList();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.DeliverPartialAsync(
                sale.Id,
                new[]
                {
                    (SaleItemId: items[0].Id, Quantity: 1.234m),
                    (SaleItemId: items[1].Id, Quantity: 0.5555m)
                },
                notes: null,
                actingUserId: 5));

        Assert.Contains("3 decimales", ex.Message);

        context.ChangeTracker.Clear();
        var persistedItems = await context.SaleItems.AsNoTracking().OrderBy(i => i.Id).ToListAsync();
        Assert.All(persistedItems, item => Assert.Equal(0m, item.DeliveredQuantity));
        Assert.Empty(await context.SaleDeliveries.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task DeliverPartialAsync_WithUpTo3Decimals_Succeeds()
    {
        using var context = CreateContext();
        var sale = new SaleBuilder()
            .WithId(102)
            .WithInvoiceNumber(1102)
            .WithCustomer(1, "Marta Ruiz", "V-12345678")
            .WithAppliedRate(40m)
            .WithStatus(SaleStatus.Completed)
            .WithDeliveryStatus(SaleDeliveryStatus.PendingPickup)
            .WithItem(7, "Queso", 5m, 2m)
            .WithItemDeliveredQuantity(1, 0m)
            .Build();
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        int saleItemId = sale.Items.Single().Id;

        var receipt = await service.DeliverPartialAsync(
            sale.Id,
            new[] { (SaleItemId: saleItemId, Quantity: 1.234m) },
            notes: null,
            actingUserId: 5);

        var receiptItem = Assert.Single(receipt.Items);
        Assert.Equal(1.234m, receiptItem.QuantityDelivered);
        Assert.Equal(nameof(SaleDeliveryStatus.PartiallyDelivered), receipt.DeliveryStatus);

        context.ChangeTracker.Clear();
        var persistedItem = await context.SaleItems.AsNoTracking().SingleAsync(i => i.Id == saleItemId);
        Assert.Equal(1.234m, persistedItem.DeliveredQuantity);
    }
}
