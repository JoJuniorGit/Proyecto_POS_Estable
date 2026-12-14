using System;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CommandCenter.Tests;

public class MockCurrentUserService : ICurrentUserService
{
    public UserRole? UserRole { get; set; }
    public string? UserId { get; set; }
    public bool CanMutateCatalog => UserRole == Core.Entities.UserRole.Admin;
    public bool CanMutateSettings => UserRole == Core.Entities.UserRole.Admin;
    public bool CanMutateExchangeRate => UserRole == Core.Entities.UserRole.Admin;
}

public class RbacPermissionTests
{
    private InventoryDbContext GetInMemoryInventoryDbContext()
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new InventoryDbContext(options);
    }

    [Fact]
    public async Task NullRole_ThrowsUnauthorizedAccessException_OnCreateProduct()
    {
        using var db = GetInMemoryInventoryDbContext();
        var nullService = new MockCurrentUserService { UserRole = null };
        var inventoryService = new InventoryService(db, nullService);

        var product = new CreateProductDto { Name = "Soda", SKU = "100000", CostPriceUSD = 1.00m, PriceRetailUSD = 1.50m };

        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => inventoryService.CreateProductFromDtoAsync(product));
        Assert.Contains("El usuario actual no tiene permisos para modificar el catálogo", ex.Message);
    }

    [Fact]
    public async Task CashierRole_ThrowsUnauthorizedAccessException_OnCreateProduct()
    {
        using var db = GetInMemoryInventoryDbContext();
        var cashierService = new MockCurrentUserService { UserRole = UserRole.Cashier };
        var inventoryService = new InventoryService(db, cashierService);

        var product = new CreateProductDto { Name = "Soda", SKU = "100001", CostPriceUSD = 1.00m, PriceRetailUSD = 1.50m };

        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => inventoryService.CreateProductFromDtoAsync(product));
        Assert.Contains("El usuario actual no tiene permisos para modificar el catálogo", ex.Message);
    }

    [Fact]
    public async Task AdminRole_AllowsCreateProduct()
    {
        using var db = GetInMemoryInventoryDbContext();
        var adminService = new MockCurrentUserService { UserRole = UserRole.Admin };
        var inventoryService = new InventoryService(db, adminService);

        var product = new CreateProductDto { Name = "Soda", SKU = "100002", CostPriceUSD = 1.00m, PriceRetailUSD = 1.50m };

        var created = await inventoryService.CreateProductFromDtoAsync(product);
        Assert.NotNull(created);
        Assert.Equal("100002", created.SKU);
    }

    [Fact]
    public async Task CashierRole_ThrowsUnauthorizedAccessException_OnDeleteProduct()
    {
        using var db = GetInMemoryInventoryDbContext();
        var adminService = new MockCurrentUserService { UserRole = UserRole.Admin };
        var inventoryService = new InventoryService(db, adminService);

        var product = new CreateProductDto { Name = "Juice", SKU = "100003", CostPriceUSD = 1.00m, PriceRetailUSD = 1.50m };
        var created = await inventoryService.CreateProductFromDtoAsync(product);

        var cashierService = new MockCurrentUserService { UserRole = UserRole.Cashier };
        var cashierInventoryService = new InventoryService(db, cashierService);

        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => cashierInventoryService.DeleteProductAsync(created.Id));
        Assert.Contains("El usuario actual no tiene permisos para modificar el catálogo", ex.Message);
    }

}
