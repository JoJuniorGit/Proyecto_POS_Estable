using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Events;
using Core.Interfaces;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 20: las consultas paginadas deben desempatar por Id para que Skip/Take no repita ni
/// omita filas cuando la clave principal de orden (fecha, nombre, monto) está empatada.
/// </summary>
public class Lote20StablePaginationTests
{
    [Fact]
    public async Task SalesHistory_WithTiedDates_PaginatesWithoutDuplicatesOrOmissions()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var tiedDate = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        foreach (int id in new[] { 901, 902, 903, 904 })
        {
            var sale = new SaleBuilder()
                .WithId(id)
                .WithStatus(SaleStatus.Completed)
                .WithItem(1, "Producto", 1m, 10m)
                .Build();
            sale.Date = tiedDate;
            sale.Items.Single().Id = id;
            context.Sales.Add(sale);
        }
        await context.SaveChangesAsync();

        var service = new SalesService(
            context,
            Mock.Of<IInventoryService>(),
            Mock.Of<IDomainEventDispatcher>(),
            Mock.Of<ICashDrawerService>(),
            Mock.Of<ISystemSettingsService>());

        var page1 = await service.GetSalesHistoryAsync(1, 2, null, null);
        var page2 = await service.GetSalesHistoryAsync(2, 2, null, null);

        Assert.Equal(4, page1.TotalCount);
        Assert.Equal(new[] { 904, 903 }, page1.Items.Select(i => i.Id).ToArray());
        Assert.Equal(new[] { 902, 901 }, page2.Items.Select(i => i.Id).ToArray());
        Assert.Equal(4, page1.Items.Concat(page2.Items).Select(i => i.Id).Distinct().Count());
    }

    [Fact]
    public async Task CashHistory_WithTiedTransactionTimes_PaginatesWithoutDuplicatesOrOmissions()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var drawer = new CashDrawerService(context);
        var session = await drawer.OpenSessionAsync(1000m, 50m);

        var tiedTime = DateTime.UtcNow.AddMinutes(5);
        for (int i = 1; i <= 4; i++)
        {
            context.CashTransactions.Add(new CashTransaction
            {
                SessionId = session.Id,
                TransactionTime = tiedTime,
                Type = CashTransactionType.Income,
                Source = CashTransactionSource.CashIn,
                AmountLocal = 10m,
                AmountUsd = 0.20m,
                ExchangeRate = 50m,
                IsPhysicalCash = true,
                Description = $"Lote20 ajuste {i}"
            });
        }
        await context.SaveChangesAsync();

        var expectedIds = await context.CashTransactions
            .AsNoTracking()
            .Where(t => t.Description != null && t.Description.StartsWith("Lote20"))
            .Select(t => t.Id)
            .ToListAsync();

        var page1 = await drawer.GetHistoryPagedAsync(1, 2);
        var page2 = await drawer.GetHistoryPagedAsync(2, 2);

        var pagedIds = page1.Items.Concat(page2.Items).Select(i => i.Id).ToList();
        Assert.Equal(4, pagedIds.Distinct().Count());
        Assert.All(expectedIds, id => Assert.Contains(id, pagedIds));
    }

    [Fact]
    public async Task InventoryCatalog_WithTiedNames_PaginatesWithoutDuplicatesOrOmissions()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        foreach (int id in new[] { 11, 12, 13, 14 })
        {
            context.Products.Add(new Product
            {
                Id = id,
                SKU = $"L20-{id}",
                Name = "Producto Empatado",
                PriceUSD = 10m,
                PriceRetailUSD = 10m,
                PriceBsS = 500m,
                StockQuantity = 1m,
                IsActive = true
            });
        }
        await context.SaveChangesAsync();

        var service = new InventoryService(context);

        var page1 = await service.GetProductsPagedAsync(null, 1, 2, sortBy: "name");
        var page2 = await service.GetProductsPagedAsync(null, 2, 2, sortBy: "name");

        Assert.Equal(new[] { 11, 12 }, page1.Items.Select(i => i.Id).ToArray());
        Assert.Equal(new[] { 13, 14 }, page2.Items.Select(i => i.Id).ToArray());
        Assert.Equal(4, page1.Items.Concat(page2.Items).Select(i => i.Id).Distinct().Count());
    }
}
