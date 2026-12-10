using System;
using System.Threading.Tasks;
using Core.DTOs;
using Inventory.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public partial class ProductVariantsTests
{
    [Fact]
    public async Task CreateVariant_UnderNonGroupParent_ThrowsArgumentException()
    {
        var db = CreateInMemoryInventoryDb(Guid.NewGuid().ToString());
        var service = new InventoryService(db, CreateAdminUserServiceMock().Object);

        var parent = await service.CreateProductFromDtoAsync(new CreateProductDto
        {
            SKU = "NONGRP-1",
            Name = "7Up 1,5L",
            PriceRetailUSD = 1.75m
        });

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.CreateProductFromDtoAsync(new CreateProductDto
        {
            SKU = "NONGRP-1-VAR",
            Name = "7Up 1,5L variante",
            ParentProductId = parent.Id
        }));

        Assert.Contains("no está configurado como producto padre / agrupador", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UpdateVariant_UnderNonGroupParent_ThrowsArgumentException()
    {
        var db = CreateInMemoryInventoryDb(Guid.NewGuid().ToString());
        var service = new InventoryService(db, CreateAdminUserServiceMock().Object);

        var parent = await service.CreateProductFromDtoAsync(new CreateProductDto
        {
            SKU = "NONGRP-2",
            Name = "7Up 1,5L",
            PriceRetailUSD = 1.75m
        });
        var child = await service.CreateProductFromDtoAsync(new CreateProductDto
        {
            SKU = "CHILD-2",
            Name = "Producto existente",
            PriceRetailUSD = 1.75m
        });

        var update = child.ToUpdateProductDto();
        update.ParentProductId = parent.Id;

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateProductFromDtoAsync(child.Id, update));

        Assert.Contains("no está configurado como producto padre / agrupador", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
