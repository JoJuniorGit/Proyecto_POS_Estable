using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Interfaces;
using Core.Events;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

// 8.26-E4: converge cobertura de dominio en Sales.Module cubriendo los metodos de
// SalesService que quedaban a 0.000 (pickups, cambio de titular, conteos, CRUD de
// cliente, paginacion), la sesion de caja con rollover y el auto-orden de DisplayOrder.
public class CoverageConvergenceTests
{
    private static SalesService CreateSalesService(SalesDbContext context)
    {
        var mockInventory = new Mock<IInventoryService>();
        var mockMediator = new Mock<IDomainEventDispatcher>();
        var mockCashDrawer = new Mock<ICashDrawerService>();
        var mockSettings = new Mock<ISystemSettingsService>();
        return new SalesService(context, mockInventory.Object, mockMediator.Object, mockCashDrawer.Object, mockSettings.Object);
    }

    private static Sale PendingPickupSale(int id, int invoice, string customerName, decimal total, DateTime? date = null, int? cashierId = null, string cedula = "V-12345678")
    {
        return new Sale
        {
            Id = id,
            InvoiceNumber = invoice,
            CustomerName = customerName,
            CustomerCedula = cedula,
            TotalUSD = total,
            TotalBsS = total * 40m,
            AppliedRate = 40m,
            Status = SaleStatus.Completed,
            DeliveryStatus = SaleDeliveryStatus.PendingPickup,
            Date = date ?? DateTime.UtcNow,
            CashierId = cashierId,
            Items = new List<SaleItem>()
        };
    }

    [Fact]
    public async Task GetPendingPickupsAsync_ReturnsOnlyCompletedPendingPickupSales()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.AddRange(
            PendingPickupSale(1, 1001, "Ana", 50m, DateTime.UtcNow.AddMinutes(-3)),
            PendingPickupSale(2, 1002, "Luis", 80m, DateTime.UtcNow.AddMinutes(-1)),
            new Sale { Id = 3, InvoiceNumber = 1003, CustomerName = "Carla", Status = SaleStatus.Completed, DeliveryStatus = SaleDeliveryStatus.Delivered, Date = DateTime.UtcNow },
            new Sale { Id = 4, InvoiceNumber = 1004, CustomerName = "Dani", Status = SaleStatus.OnHold, DeliveryStatus = SaleDeliveryStatus.PendingPickup, Date = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var result = (await service.GetPendingPickupsAsync()).ToList();

        Assert.Equal(2, result.Count);
        Assert.Contains(result, p => p.SaleId == 1);
        Assert.Contains(result, p => p.SaleId == 2);
        Assert.Equal(1002, result[0].InvoiceNumber);
        Assert.Equal("Ana", result[1].CustomerName);
    }

    [Fact]
    public async Task GetPendingPickupsAsync_ScopesByCashier()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.AddRange(
            PendingPickupSale(1, 101, "Ana", 10m, cashierId: 1),
            PendingPickupSale(2, 102, "Luis", 20m, cashierId: 2));
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var result = await service.GetPendingPickupsAsync(cashierId: 1);

        Assert.Single(result);
        Assert.Equal(1, result.Single().SaleId);
    }

    [Fact]
    public async Task GetPendingPickupsAsync_AppliesOffsetAndLimitInDescendingDateOrder()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.AddRange(
            PendingPickupSale(1, 101, "Ana", 10m, DateTime.UtcNow.AddHours(-3)),
            PendingPickupSale(2, 102, "Luis", 20m, DateTime.UtcNow.AddHours(-2)),
            PendingPickupSale(3, 103, "Carla", 30m, DateTime.UtcNow.AddHours(-1)));
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var result = (await service.GetPendingPickupsAsync(limit: 1, offset: 1)).ToList();

        Assert.Single(result);
        Assert.Equal(2, result[0].SaleId);
    }

    [Fact]
    public async Task CountPendingPickupsAsync_CountsOnlyCompletedPendingPickupSales()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.AddRange(
            PendingPickupSale(1, 101, "Ana", 10m),
            PendingPickupSale(2, 102, "Luis", 20m),
            new Sale { Id = 3, InvoiceNumber = 103, CustomerName = "Carla", Status = SaleStatus.Completed, DeliveryStatus = SaleDeliveryStatus.Delivered, Date = DateTime.UtcNow },
            new Sale { Id = 4, InvoiceNumber = 104, CustomerName = "Dani", Status = SaleStatus.OnHold, DeliveryStatus = SaleDeliveryStatus.PendingPickup, Date = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        Assert.Equal(2, await service.CountPendingPickupsAsync());
    }

    [Fact]
    public async Task CountPendingPickupsAsync_FiltersByCashier()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.AddRange(
            PendingPickupSale(1, 101, "Ana", 10m, cashierId: 1),
            PendingPickupSale(2, 102, "Luis", 20m, cashierId: 2));
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        Assert.Equal(1, await service.CountPendingPickupsAsync(cashierId: 2));
    }

    [Fact]
    public async Task UpdateSaleCustomerAsync_UpdatesPendingSaleCustomer()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.Add(new Sale { Id = 1, Status = SaleStatus.Pending, Date = DateTime.UtcNow });
        context.Customers.Add(new Customer { Id = 7, CedulaOrRif = "V-87654321", Name = "Maria Perez" });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var result = await service.UpdateSaleCustomerAsync(1, 7);

        Assert.Equal(7, result.CustomerId);
        Assert.Equal("Maria Perez", result.CustomerName);

        var saved = await context.Sales.FindAsync(1);
        Assert.Equal(7, saved!.CustomerId);
        Assert.Equal("Maria Perez", saved.CustomerName);
        Assert.Equal("V-87654321", saved.CustomerCedula);
    }

    [Fact]
    public async Task UpdateSaleCustomerAsync_CompletedSale_Throws()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.Add(new Sale { Id = 1, Status = SaleStatus.Completed, Date = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateSaleCustomerAsync(1, 7));

        Assert.Contains("venta finalizada", ex.Message);
    }

    [Fact]
    public async Task UpdateSaleCustomerAsync_OnHoldWithPayments_Throws()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo", DisplayOrder = 1 });
        var sale = new Sale
        {
            Id = 1,
            Status = SaleStatus.OnHold,
            Date = DateTime.UtcNow,
            Payments = new List<SalePayment> { new SalePayment { Id = 1, PaymentMethodId = 1, AmountBsS = 100m } }
        };
        sale.ClaimedByUserId = 42;
        sale.ClaimAction = SaleClaimAction.Editing;
        sale.ClaimedByUserName = "Test Actor";
        sale.ClaimedAtUtc = DateTime.UtcNow;
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateSaleCustomerAsync(1, 7, actingUserId: 42));

        Assert.Contains("cambio de titular", ex.Message);
    }

    [Fact]
    public async Task UpdateSaleCustomerAsync_MissingCustomer_Throws()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.Add(new Sale { Id = 1, Status = SaleStatus.Pending, Date = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.UpdateSaleCustomerAsync(1, 999));
    }

    [Fact]
    public async Task CountPendingSalesAsync_CountsOnlyOnHoldSales()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.AddRange(
            new Sale { Id = 1, Status = SaleStatus.OnHold, Date = DateTime.UtcNow },
            new Sale { Id = 2, Status = SaleStatus.OnHold, Date = DateTime.UtcNow },
            new Sale { Id = 3, Status = SaleStatus.Pending, Date = DateTime.UtcNow },
            new Sale { Id = 4, Status = SaleStatus.Completed, Date = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        Assert.Equal(2, await service.CountPendingSalesAsync());
    }

    [Fact]
    public async Task CountPendingSalesAsync_FiltersByCashier()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.AddRange(
            new Sale { Id = 1, Status = SaleStatus.OnHold, CashierId = 1, Date = DateTime.UtcNow },
            new Sale { Id = 2, Status = SaleStatus.OnHold, CashierId = 4, Date = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        Assert.Equal(1, await service.CountPendingSalesAsync(cashierId: 1));
    }

    [Fact]
    public async Task DeleteCustomerAsync_DeletesCustomerWithoutSales()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Customers.Add(new Customer { Id = 3, CedulaOrRif = "V-55555555", Name = "Cliente Libre" });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        await service.DeleteCustomerAsync(3);

        Assert.Equal(0, await context.Customers.CountAsync(c => c.Id == 3));
    }

    [Fact]
    public async Task DeleteCustomerAsync_ConsumidorFinal_Throws()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Customers.Add(new Customer { Id = 1, CedulaOrRif = "V-00000000", Name = "Consumidor Final", IsDefault = true });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteCustomerAsync(1));

        Assert.Contains("Consumidor Final", ex.Message);
    }

    [Fact]
    public async Task DeleteCustomerAsync_WithSales_Throws()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Customers.Add(new Customer { Id = 4, CedulaOrRif = "V-55555555", Name = "Cliente Con Ventas" });
        context.Sales.Add(new Sale { Id = 1, CustomerId = 4, Status = SaleStatus.Pending, Date = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteCustomerAsync(4));

        Assert.Contains("tiene ventas", ex.Message);
    }

    [Fact]
    public async Task DeleteCustomerAsync_MissingCustomer_Throws()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();

        var service = CreateSalesService(context);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.DeleteCustomerAsync(999));
    }

    [Fact]
    public async Task GetCustomersAsync_FiltersByNameQuery()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Customers.AddRange(
            new Customer { Id = 1, CedulaOrRif = "V-10000001", Name = "Anabelle Ruiz" },
            new Customer { Id = 2, CedulaOrRif = "V-10000002", Name = "Luis Anaya" },
            new Customer { Id = 3, CedulaOrRif = "V-10000003", Name = "Pedro Gomez" });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var (items, total) = await service.GetCustomersAsync(query: "ana");

        Assert.Equal(2, total);
        Assert.Equal(2, items.Count());
        Assert.Equal("Anabelle Ruiz", items.First().Name);
    }

    [Fact]
    public async Task GetCustomersAsync_FiltersByCedulaQuery()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Customers.AddRange(
            new Customer { Id = 1, CedulaOrRif = "V-10000001", Name = "Anabelle Ruiz" },
            new Customer { Id = 2, CedulaOrRif = "J-20000002", Name = "Luis Anaya" });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var (items, total) = await service.GetCustomersAsync(query: "j-2000");

        Assert.Equal(1, total);
        Assert.Equal("Luis Anaya", items.Single().Name);
    }

    [Fact]
    public async Task GetCustomersAsync_FiltersByPhoneQuery()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Customers.AddRange(
            new Customer { Id = 1, CedulaOrRif = "V-10000001", Name = "Cliente Uno", Phone = "0414332255" },
            new Customer { Id = 2, CedulaOrRif = "V-10000002", Name = "Cliente Dos", Phone = "0414123456" });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var (items, total) = await service.GetCustomersAsync(query: "0414332255");

        Assert.Equal(1, total);
        Assert.Equal("Cliente Uno", items.Single().Name);
    }

    [Fact]
    public async Task GetCustomersAsync_FiltersByActiveStatus()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Customers.AddRange(
            new Customer { Id = 1, CedulaOrRif = "V-10000001", Name = "Activo Uno", IsActive = true },
            new Customer { Id = 2, CedulaOrRif = "V-10000002", Name = "Inactivo Dos", IsActive = false },
            new Customer { Id = 3, CedulaOrRif = "V-10000003", Name = "Activo Tres", IsActive = true });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var (activeItems, activeTotal) = await service.GetCustomersAsync(isActive: true);
        var (inactiveItems, inactiveTotal) = await service.GetCustomersAsync(isActive: false);

        Assert.Equal(2, activeTotal);
        Assert.Equal(new[] { "Activo Tres", "Activo Uno" }, activeItems.Select(c => c.Name).ToArray());
        Assert.Equal(1, inactiveTotal);
        Assert.Equal("Inactivo Dos", inactiveItems.Single().Name);
    }

    [Fact]
    public async Task GetCustomersAsync_PaginatesOrderedByName()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Customers.AddRange(
            new Customer { Id = 1, CedulaOrRif = "V-10000001", Name = "Delta" },
            new Customer { Id = 2, CedulaOrRif = "V-10000002", Name = "Alpha" },
            new Customer { Id = 3, CedulaOrRif = "V-10000003", Name = "Charlie" },
            new Customer { Id = 4, CedulaOrRif = "V-10000004", Name = "Bravo" },
            new Customer { Id = 5, CedulaOrRif = "V-10000005", Name = "Echo" });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var (items, total) = await service.GetCustomersAsync(page: 2, pageSize: 2);

        Assert.Equal(5, total);
        var names = items.Select(c => c.Name).ToList();
        Assert.Equal(new[] { "Charlie", "Delta" }, names);
    }

    [Fact]
    public async Task GetOrCreateActiveSessionAsync_ReturnsExistingActiveSession()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.CashDrawerSessions.Add(new CashDrawerSession
        {
            Id = 10,
            Status = CashDrawerStatus.Open,
            OpenedAt = DateTime.UtcNow.AddHours(-2),
            OpeningBalanceLocal = 0m,
            OpeningExchangeRate = 40m
        });
        await context.SaveChangesAsync();

        var service = new CashDrawerService(context);
        var session = await service.GetOrCreateActiveSessionAsync(50m);

        Assert.Equal(10, session.Id);
        Assert.Equal(CashDrawerStatus.Open, session.Status);
    }

    [Fact]
    public async Task GetOrCreateActiveSessionAsync_CarriesOverBalanceFromLastClosedSession()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.CashDrawerSessions.Add(new CashDrawerSession
        {
            Id = 1,
            Status = CashDrawerStatus.Closed,
            OpenedAt = DateTime.UtcNow.AddDays(-1),
            ClosedAt = DateTime.UtcNow.AddHours(-1),
            OpeningBalanceLocal = 0m,
            ClosingBalanceLocal = 123.45m,
            OpeningExchangeRate = 40m,
            ClosingExchangeRate = 40m
        });
        await context.SaveChangesAsync();

        var service = new CashDrawerService(context);
        var session = await service.GetOrCreateActiveSessionAsync(41m);

        Assert.Equal(CashDrawerStatus.Open, session.Status);
        Assert.Equal(123.45m, session.OpeningBalanceLocal);
        Assert.Equal(41m, session.OpeningExchangeRate);
    }

    [Fact]
    public async Task OpenSessionAsync_NegativeOpeningBalance_Throws()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = new CashDrawerService(context);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.OpenSessionAsync(-1m, 40m));

        Assert.Contains("no puede ser negativo", ex.Message);
    }

    [Fact]
    public async Task OpenSessionAsync_ZeroExchangeRate_Throws()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = new CashDrawerService(context);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.OpenSessionAsync(100m, 0m));

        Assert.Contains("mayor a cero", ex.Message);
    }

    [Fact]
    public async Task CreateAsync_WithDefaultDisplayOrder_AssignsNextOrder()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", DisplayOrder = 5, IsActive = true, IsCash = true });
        await context.SaveChangesAsync();

        var service = new PaymentMethodService(context);
        var created = await service.CreateAsync(new PaymentMethod { Name = "Pago Mixto", IsCash = false, IsActive = true, DisplayOrder = 0 });

        Assert.Equal(6, created.DisplayOrder);
        Assert.True(created.Id > 0);
    }

    // ── S1: Pedidos Guardados search runs on the whole dataset ─────────────

    [Fact]
    public async Task GetPendingSalesAsync_SearchFiltersByNameCedulaAndSaleId()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.AddRange(
            new Sale { Id = 1, Status = SaleStatus.OnHold, CustomerName = "Ana Torres", CustomerCedula = "V-11111111", Date = DateTime.UtcNow.AddMinutes(-4) },
            new Sale { Id = 2, Status = SaleStatus.OnHold, CustomerName = "Luis Perez", CustomerCedula = "V-22222222", Date = DateTime.UtcNow.AddMinutes(-3) },
            new Sale { Id = 3, Status = SaleStatus.OnHold, CustomerName = "Carla Ruiz", CustomerCedula = "J-33333333", Date = DateTime.UtcNow.AddMinutes(-2) },
            // Matches the name but is not OnHold: must stay out of the operational list and its count.
            new Sale { Id = 4, Status = SaleStatus.Completed, CustomerName = "Ana Torres", CustomerCedula = "V-11111111", Date = DateTime.UtcNow.AddMinutes(-1) });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);

        var byName = (await service.GetPendingSalesAsync(search: "torres")).ToList();
        Assert.Equal(new[] { 1 }, byName.Select(s => s.Id).ToArray());
        Assert.Equal(1, await service.CountPendingSalesAsync(search: "torres"));

        var byCedula = (await service.GetPendingSalesAsync(search: "j-3333")).ToList();
        Assert.Equal(new[] { 3 }, byCedula.Select(s => s.Id).ToArray());
        Assert.Equal(1, await service.CountPendingSalesAsync(search: "j-3333"));

        var byId = (await service.GetPendingSalesAsync(search: "3")).ToList();
        Assert.Equal(new[] { 3 }, byId.Select(s => s.Id).ToArray());
        Assert.Equal(1, await service.CountPendingSalesAsync(search: "3"));
    }

    [Fact]
    public async Task GetPendingSalesAsync_SearchMatchesCustomerNavigationWhenSnapshotIsMissing()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Customers.Add(new Customer { Id = 9, Name = "Navegacion Cliente", CedulaOrRif = "J-99999999" });
        context.Sales.Add(new Sale { Id = 5, Status = SaleStatus.OnHold, CustomerId = 9, Date = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);

        var byName = (await service.GetPendingSalesAsync(search: "navegacion")).ToList();
        Assert.Equal(5, Assert.Single(byName).Id);
        Assert.Equal(1, await service.CountPendingSalesAsync(search: "J-9999"));
    }

    [Fact]
    public async Task GetPendingSalesAsync_SearchKeepsPagingAndDateOrder()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.AddRange(
            new Sale { Id = 1, Status = SaleStatus.OnHold, CustomerName = "Ana Torres", Date = DateTime.UtcNow.AddMinutes(-3) },
            new Sale { Id = 2, Status = SaleStatus.OnHold, CustomerName = "Ana Torres", Date = DateTime.UtcNow.AddMinutes(-1) },
            new Sale { Id = 3, Status = SaleStatus.OnHold, CustomerName = "Ana Torres", Date = DateTime.UtcNow.AddMinutes(-2) },
            new Sale { Id = 4, Status = SaleStatus.OnHold, CustomerName = "Luis Perez", Date = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);
        var page = (await service.GetPendingSalesAsync(limit: 1, offset: 1, search: "ana")).ToList();

        Assert.Equal(3, Assert.Single(page).Id);
    }

    // ── S2: Retiros Pendientes search/status/sort run on the whole dataset ─

    [Fact]
    public async Task GetPendingPickupsAsync_SearchFiltersByInvoiceCustomerAndCedula()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.AddRange(
            PendingPickupSale(1, 5001, "Ana Torres", 10m, DateTime.UtcNow.AddMinutes(-3), cedula: "V-11111111"),
            PendingPickupSale(2, 5002, "Luis Perez", 20m, DateTime.UtcNow.AddMinutes(-2), cedula: "V-22222222"),
            PendingPickupSale(3, 5003, "Carla Ruiz", 30m, DateTime.UtcNow.AddMinutes(-1), cedula: "J-33333333"),
            // Same customer but delivered: never part of the custody list nor its counts.
            new Sale { Id = 4, InvoiceNumber = 5004, CustomerName = "Ana Torres", CustomerCedula = "V-11111111", Status = SaleStatus.Completed, DeliveryStatus = SaleDeliveryStatus.Delivered, Date = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);

        Assert.Equal(new[] { 1 }, (await service.GetPendingPickupsAsync(search: "torres")).Select(p => p.SaleId).ToArray());
        Assert.Equal(new[] { 2 }, (await service.GetPendingPickupsAsync(search: "5002")).Select(p => p.SaleId).ToArray());
        Assert.Equal(new[] { 3 }, (await service.GetPendingPickupsAsync(search: "j-3333")).Select(p => p.SaleId).ToArray());
        Assert.Equal(1, await service.CountPendingPickupsAsync(search: "torres"));
    }

    [Fact]
    public async Task GetPendingPickupsAsync_AppliesStatusFilterBeforePaging()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var notPickedUpOld = PendingPickupSale(1, 6001, "Ana", 10m, DateTime.UtcNow.AddMinutes(-3));
        var notPickedUpNew = PendingPickupSale(2, 6002, "Luis", 20m, DateTime.UtcNow.AddMinutes(-2));
        var partial = PendingPickupSale(3, 6003, "Carla", 30m, DateTime.UtcNow.AddMinutes(-1));
        partial.DeliveryStatus = SaleDeliveryStatus.PartiallyDelivered;
        context.Sales.AddRange(notPickedUpOld, notPickedUpNew, partial);
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);

        // The newest row overall is partial; a single-row NotPickedUp page proves the status
        // filter runs before Skip/Take instead of filtering the page in memory.
        var notPickedUp = (await service.GetPendingPickupsAsync(limit: 1, status: "NotPickedUp")).ToList();
        Assert.Equal("PendingPickup", Assert.Single(notPickedUp).DeliveryStatus);
        Assert.Equal(2, await service.CountPendingPickupsAsync(status: "NotPickedUp"));

        var partialOnly = (await service.GetPendingPickupsAsync(status: "Partial")).ToList();
        Assert.Equal(3, Assert.Single(partialOnly).SaleId);

        var all = (await service.GetPendingPickupsAsync(status: "All")).ToList();
        Assert.Equal(3, all.Count);
    }

    [Fact]
    public async Task GetPendingPickupsAsync_AppliesSortBeforePaging()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var oldest = PendingPickupSale(1, 7001, "Ana", 10m, DateTime.UtcNow.AddHours(-3));
        var middle = PendingPickupSale(2, 7002, "Luis", 20m, DateTime.UtcNow.AddHours(-2));
        var newest = PendingPickupSale(3, 7003, "Carla", 30m, DateTime.UtcNow.AddHours(-1));
        oldest.Items.Add(new SaleItem { Id = 1, SaleId = 1, ProductId = 1, ProductName = "P1", Quantity = 9m });
        middle.Items.Add(new SaleItem { Id = 2, SaleId = 2, ProductId = 2, ProductName = "P2", Quantity = 4m });
        newest.Items.Add(new SaleItem { Id = 3, SaleId = 3, ProductId = 3, ProductName = "P3", Quantity = 2m, DeliveredQuantity = 2m });
        context.Sales.AddRange(oldest, middle, newest);
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);

        Assert.Equal(3, Assert.Single(await service.GetPendingPickupsAsync(limit: 1)).SaleId);
        Assert.Equal(1, Assert.Single(await service.GetPendingPickupsAsync(limit: 1, sort: "OldestFirst")).SaleId);

        var mostPending = (await service.GetPendingPickupsAsync(sort: "MostPendingUnits")).Select(p => p.SaleId).ToArray();
        Assert.Equal(new[] { 1, 2, 3 }, mostPending);
    }

    [Fact]
    public async Task GetPendingPickupStatusCountsAsync_IgnoresStatusFilterAndSplitsByDeliveryStatus()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var agePending = PendingPickupSale(1, 8001, "Ana Torres", 10m);
        var anaPartial = PendingPickupSale(2, 8002, "Ana Torres", 20m);
        anaPartial.DeliveryStatus = SaleDeliveryStatus.PartiallyDelivered;
        var luisPending = PendingPickupSale(3, 8003, "Luis Perez", 30m);
        context.Sales.AddRange(agePending, anaPartial, luisPending);
        await context.SaveChangesAsync();

        var service = CreateSalesService(context);

        Assert.Equal((3, 2, 1), await service.GetPendingPickupStatusCountsAsync());
        // Search-only: the chip split must not honor the status filter used by the page query.
        Assert.Equal((1, 1, 0), await service.GetPendingPickupStatusCountsAsync(search: "luis"));
        Assert.Equal((2, 1, 1), await service.GetPendingPickupStatusCountsAsync(search: "ana"));
    }
}