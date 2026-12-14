using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class Lote21ReservationRemovalTests
{
    [Fact]
    public void ReservationTypes_AndReservedQuantityMembers_AreRetired()
    {
        Assert.Null(typeof(Product).GetProperty("ReservedQuantity"));
        Assert.Null(typeof(ProductDto).GetProperty("ReservedQuantity"));
        Assert.Null(typeof(ProductQuickInfoDto).GetProperty("ReservedQuantity"));
        Assert.Null(typeof(InventoryDbContext).GetProperty("StockReservations"));
    }

    [Fact]
    public void AvailableQuantity_EqualsStockQuantity()
    {
        var dto = new ProductDto { StockQuantity = 20m };
        var quick = new ProductQuickInfoDto { StockQuantity = 7m };

        Assert.Equal(20m, dto.AvailableQuantity);
        Assert.Equal(7m, quick.AvailableQuantity);
    }

    [Fact]
    public async Task LinkAndUnlinkVariants_OnlyGuardStockQuantity()
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new InventoryDbContext(options);
        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.CanMutateCatalog).Returns(true);
        user.Setup(u => u.UserId).Returns("admin-1");
        var service = new InventoryService(db, user.Object);

        var parent = new Product
        {
            Name = "Grupo Prueba",
            SKU = "GRP-L21",
            IsGroupHeader = true,
            IsStockShared = true,
            IsActive = true
        };
        var candidate = new Product
        {
            Name = "Candidato sin stock",
            SKU = "L21-ZERO",
            StockQuantity = 0m,
            IsActive = true
        };
        var stocked = new Product
        {
            Name = "Candidato con stock",
            SKU = "L21-STK",
            StockQuantity = 3m,
            IsActive = true
        };
        db.Products.AddRange(parent, candidate, stocked);
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.LinkVariantsBatchAsync(parent.Id, new List<int> { stocked.Id }));

        var linked = await service.LinkVariantsBatchAsync(parent.Id, new List<int> { candidate.Id });
        Assert.Single(linked);
        Assert.Equal(parent.Id, linked[0].ParentProductId);

        var unlinked = await service.UnlinkVariantAsync(parent.Id, candidate.Id);
        Assert.Null(unlinked.ParentProductId);
        Assert.Equal(0m, unlinked.StockQuantity);
    }
}
