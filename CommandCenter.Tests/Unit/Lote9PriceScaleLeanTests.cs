using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public sealed class Lote9PriceScaleLeanTests
{
    private static Mock<ICurrentUserService> CreateUser(bool canMutate = true, string userId = "lote9-admin")
    {
        var mock = new Mock<ICurrentUserService>();
        mock.Setup(u => u.CanMutateCatalog).Returns(canMutate);
        mock.Setup(u => u.UserId).Returns(userId);
        return mock;
    }

    private static async Task SeedRateAsync(InventoryDbContext context, decimal rate)
    {
        context.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = TimeZoneHelper.GetVenezuelaDate(),
            Rate = rate,
            UpdatedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task CreateAndUpdateProduct_ComputesPriceBsSAfterPriceCalculationAndPropagatesToVariants()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        await SeedRateAsync(context, 50m);
        var service = new InventoryService(context, CreateUser().Object);

        // Solo Cost + Margin (PriceRetailUSD = 0 en entrada) => 10 * 1.25 = 12.50 USD => 625.00 Bs.S.
        var created = await service.CreateProductFromDtoAsync(new CreateProductDto
        {
            Name = "Costo Mas Margen",
            SKU = "L9-COST-ONLY",
            CostPriceUSD = 10m,
            ProfitMarginRetail = 25m,
            PriceRetailUSD = 0m,
            PriceUSD = 0m,
            IsActive = true
        });

        Assert.Equal(12.50m, created.PriceRetailUSD);
        Assert.Equal(625m, created.PriceBsS);

        // Grupo con precios compartidos + variante heredada: update del grupo recalcula y propaga PriceBsS.
        var parent = await service.CreateProductFromDtoAsync(new CreateProductDto
        {
            Name = "Grupo Bebida",
            SKU = "GRP-L9-BEB",
            IsGroupHeader = true,
            IsStockShared = true,
            HasIndependentPricing = false,
            CostPriceUSD = 4m,
            ProfitMarginRetail = 50m,
            IsActive = true
        });
        var variant = await service.CreateProductFromDtoAsync(new CreateProductDto
        {
            Name = "Bebida Pack",
            SKU = "L9-VAR-BEB",
            ParentProductId = parent.Id,
            ConversionFactor = 6m,
            IsActive = true
        });
        Assert.Equal(300m, variant.PriceBsS); // 4 * 1.50 = 6 USD * 50 = 300 Bs.S

        await service.UpdateProductFromDtoAsync(parent.Id, new UpdateProductDto
        {
            Id = parent.Id,
            Name = "Grupo Bebida",
            SKU = "GRP-L9-BEB",
            IsGroupHeader = true,
            IsStockShared = true,
            HasIndependentPricing = false,
            CostPriceUSD = 5m,
            ProfitMarginRetail = 60m,
            PriceRetailUSD = 0m,
            PriceUSD = 0m,
            IsActive = true
        });

        var savedVariant = await context.Products.AsNoTracking().SingleAsync(p => p.Id == variant.Id);
        Assert.Equal(8.00m, savedVariant.PriceRetailUSD);
        Assert.Equal(400m, savedVariant.PriceBsS);
    }

    [Fact]
    public async Task CreateUpdateAndBulkPrices_RejectZeroRetailPriceAndZeroCostPrice()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        await SeedRateAsync(context, 50m);
        var service = new InventoryService(context, CreateUser().Object);

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateProductFromDtoAsync(new CreateProductDto
        {
            Name = "Activo Sin Precio",
            SKU = "L9-ZERO-NEW",
            CostPriceUSD = 0m,
            ProfitMarginRetail = 0m,
            PriceRetailUSD = 0m,
            PriceUSD = 0m,
            IsActive = true
        }));

        var valid = await service.CreateProductFromDtoAsync(new CreateProductDto
        {
            Name = "Producto Valido",
            SKU = "L9-VALID-1",
            CostPriceUSD = 5m,
            ProfitMarginRetail = 20m,
            IsActive = true
        });

        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateProductFromDtoAsync(valid.Id, new UpdateProductDto
        {
            Id = valid.Id,
            Name = "Producto Valido",
            SKU = "L9-VALID-1",
            CostPriceUSD = 0m,
            ProfitMarginRetail = 0m,
            PriceRetailUSD = 0m,
            PriceUSD = 0m,
            IsActive = true
        }));

        await Assert.ThrowsAsync<ArgumentException>(() => service.BulkUpdatePricesAsync(new BulkPriceUpdateRequestDto
        {
            ProductIds = new List<int> { valid.Id },
            Operations = new List<BulkPriceOperationDto>
            {
                new() { Field = BulkPriceField.RetailPrice, Mode = BulkPriceMode.SetFixed, Value = 0m }
            }
        }));

        await Assert.ThrowsAsync<ArgumentException>(() => service.BulkUpdatePricesAsync(new BulkPriceUpdateRequestDto
        {
            ProductIds = new List<int> { valid.Id },
            Operations = new List<BulkPriceOperationDto>
            {
                new() { Field = BulkPriceField.RetailPrice, Mode = BulkPriceMode.DecreasePercent, Value = 100m }
            }
        }));

        await Assert.ThrowsAsync<ArgumentException>(() => service.BulkUpdatePricesAsync(new BulkPriceUpdateRequestDto
        {
            ProductIds = new List<int> { valid.Id },
            Operations = new List<BulkPriceOperationDto>
            {
                new() { Field = BulkPriceField.CostPrice, Mode = BulkPriceMode.SetFixed, Value = 0m }
            }
        }));

        await Assert.ThrowsAsync<ArgumentException>(() => service.BulkUpdatePricesAsync(new BulkPriceUpdateRequestDto
        {
            ProductIds = new List<int> { valid.Id },
            Operations = new List<BulkPriceOperationDto>
            {
                new() { Field = BulkPriceField.CostPrice, Mode = BulkPriceMode.DecreasePercent, Value = 100m }
            }
        }));
    }

    [Fact]
    public async Task StockCountsController_ReviewAsync_BlocksCashierWithoutCatalogMutationPermission()
    {
        var controller = new StockCountsController(
            Mock.Of<IStockCountService>(),
            CreateUser(canMutate: false).Object);

        var result = await controller.ReviewAsync(1, CancellationToken.None);
        var forbidden = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task UpdateStockBatchAsync_TwoVariantsSameSharedParent_RecordsSequentialNewStockLevel()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        await using var connScope = connection;
        await using var ctxScope = context;

        var parent = new Product
        {
            SKU = "L9-PAR-SEQ",
            Name = "Padre Secuencial",
            IsGroupHeader = true,
            IsStockShared = true,
            StockQuantity = 100m,
            CostPriceUSD = 2m,
            PriceRetailUSD = 3m,
            PriceUSD = 3m,
            IsActive = true
        };
        var pack6 = new Product
        {
            SKU = "L9-VAR-6",
            Name = "A-Pack 6",
            ParentProduct = parent,
            ConversionFactor = 6m,
            PriceRetailUSD = 18m,
            PriceUSD = 18m,
            IsActive = true
        };
        var box12 = new Product
        {
            SKU = "L9-VAR-12",
            Name = "B-Caja 12",
            ParentProduct = parent,
            ConversionFactor = 12m,
            PriceRetailUSD = 36m,
            PriceUSD = 36m,
            IsActive = true
        };
        context.Products.AddRange(parent, pack6, box12);
        await context.SaveChangesAsync();

        var service = new InventoryService(context, CreateUser().Object);
        await service.UpdateStockBatchAsync(new[]
        {
            new StockDeductionRequest(pack6.Id, -1m, "Sale #901", SaleId: 901),
            new StockDeductionRequest(box12.Id, -1m, "Sale #901", SaleId: 901)
        });

        var movements = await context.StockMovements
            .AsNoTracking()
            .Where(m => m.ProductId == parent.Id)
            .OrderBy(m => m.Id)
            .ToListAsync();

        Assert.Equal(2, movements.Count);
        Assert.Equal(-6m, movements[0].QuantityChange);
        Assert.Equal(94m, movements[0].NewStockLevel);
        Assert.Equal(-12m, movements[1].QuantityChange);
        Assert.Equal(82m, movements[1].NewStockLevel);
    }

    [Fact]
    public async Task GetInventoryRotationProductsAsync_IncludesSharedStockParentAndExcludesSharedVariants()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        await using var connScope = connection;
        await using var ctxScope = context;

        var sharedParent = new Product
        {
            SKU = "L9-ROT-SH-PAR",
            Name = "Grupo Compartido",
            IsGroupHeader = true,
            IsStockShared = true,
            StockQuantity = 40m,
            CostPriceUSD = 3m,
            IsActive = true
        };
        var sharedVariant = new Product
        {
            SKU = "L9-ROT-SH-VAR",
            Name = "Variante Compartida",
            ParentProduct = sharedParent,
            ConversionFactor = 4m,
            StockQuantity = 0m,
            IsActive = true
        };
        var indivParent = new Product
        {
            SKU = "L9-ROT-IND-PAR",
            Name = "Grupo Individual",
            IsGroupHeader = true,
            IsStockShared = false,
            IsActive = true
        };
        var indivVariant = new Product
        {
            SKU = "L9-ROT-IND-VAR",
            Name = "Variante Individual",
            ParentProduct = indivParent,
            StockQuantity = 15m,
            CostPriceUSD = 2m,
            IsActive = true
        };
        context.Products.AddRange(sharedParent, sharedVariant, indivParent, indivVariant);
        await context.SaveChangesAsync();

        var service = new InventoryService(context);
        var rotation = await service.GetInventoryRotationProductsAsync(null, null);

        Assert.Contains(rotation, r => r.ProductId == sharedParent.Id && r.StockQuantity == 40m && r.CostPriceUsd == 3m);
        Assert.DoesNotContain(rotation, r => r.ProductId == sharedVariant.Id);
        Assert.DoesNotContain(rotation, r => r.ProductId == indivParent.Id);
        Assert.Contains(rotation, r => r.ProductId == indivVariant.Id && r.StockQuantity == 15m);
    }

    [Fact]
    public async Task StockKardexService_SummaryMatchesManualRowAggregationAcrossActiveAndArchive_AndExportBoundsWindow()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        await using var connScope = connection;
        await using var ctxScope = context;

        var product = new Product { SKU = "L9-KDX-1", Name = "Kardex Item", IsActive = true };
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var now = DateTime.UtcNow;
        context.StockMovements.AddRange(
            new StockMovement { ProductId = product.Id, QuantityChange = 10m, NewStockLevel = 10m, UnitCostUSD = 1.235m, Reason = "Entrada", MovementDate = now }, // +12.35
            new StockMovement { ProductId = product.Id, QuantityChange = -3m, NewStockLevel = 7m, UnitCostUSD = 2.005m, Reason = "Sale #1", SaleId = 1, MovementDate = now }, // -6.02
            new StockMovement { ProductId = product.Id, QuantityChange = 4m, NewStockLevel = 11m, UnitCostUSD = null, Reason = "Sin costo", MovementDate = now });
        context.StockMovements_Archive.Add(
            new StockMovementArchive { OriginalMovementId = 99, ProductId = product.Id, QuantityChange = 5m, NewStockLevel = 5m, UnitCostUSD = 2m, Reason = "Archivo", MovementDate = now.AddDays(-10) }); // +10.00
        await context.SaveChangesAsync();

        var settingsMock = new Mock<ISystemSettingsService>();
        var kardex = new StockKardexService(context, settingsMock.Object, CreateUser().Object);

        var summary = await kardex.GetSummaryAsync(new StockKardexFilterDto());
        Assert.Equal(4, summary.TotalMovements);
        Assert.Equal(16m, summary.NetVolume);
        Assert.Equal(1, summary.UnvaluedMovements);
        Assert.Equal(22.35m, summary.EntriesValueUsd);
        Assert.Equal(6.02m, summary.LossesValueUsd);
        Assert.Equal(16.33m, summary.NetValueUsd);

        await Assert.ThrowsAsync<ArgumentException>(() => kardex.ExportAsync(
            new StockKardexFilterDto
            {
                DateFromUtc = now.AddDays(-400),
                DateToUtc = now
            },
            "csv"));
    }

    [Fact]
    public async Task LinkVariantsBatchAsync_MirrorsLegacyCostAndProfitPercentage()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = new InventoryService(context, CreateUser().Object);

        var parent = new Product
        {
            SKU = "L9-GRP-LEG",
            Name = "Grupo Legacy",
            IsGroupHeader = true,
            IsStockShared = true,
            HasIndependentPricing = false,
            CostPriceUSD = 7.50m,
            Cost = 7.50m,
            ProfitMarginRetail = 33.33m,
            ProfitPercentage = 33.33m,
            PriceRetailUSD = 10m,
            PriceUSD = 10m,
            PriceBsS = 500m,
            IsActive = true
        };
        var candidate = new Product
        {
            SKU = "L9-CHILD-LEG",
            Name = "Variante Legacy",
            StockQuantity = 0m,
            CostPriceUSD = 1m,
            Cost = 1m,
            ProfitMarginRetail = 10m,
            ProfitPercentage = 10m,
            PriceRetailUSD = 2m,
            PriceUSD = 2m,
            IsActive = true
        };
        context.Products.AddRange(parent, candidate);
        await context.SaveChangesAsync();

        await service.LinkVariantsBatchAsync(parent.Id, new List<int> { candidate.Id });

        var linked = await context.Products.AsNoTracking().SingleAsync(p => p.Id == candidate.Id);
        Assert.Equal(7.50m, linked.CostPriceUSD);
        Assert.Equal(7.50m, linked.Cost);
        Assert.Equal(33.33m, linked.ProfitMarginRetail);
        Assert.Equal(33.33m, linked.ProfitPercentage);
        Assert.Equal(500m, linked.PriceBsS);
    }

    [Fact]
    public void UnifiedLeanHelpers_CsvSanitizerAndIso4217WorkConsistently()
    {
        Assert.Equal("'=SUM(A1)", CsvSanitizer.EscapeField("=SUM(A1)"));
        Assert.Equal("\"'+cmd;1\"", CsvSanitizer.EscapeField(" +cmd;1"));
        Assert.Equal("USD", Iso4217.NormalizeAndValidate(" usd ", "bad"));
        Assert.Equal("VES", Iso4217.NormalizeAndValidate("Bs.S", "bad"));
        Assert.Equal("EUR", Iso4217.NormalizeAndValidate("eur", "bad"));
        Assert.Throws<ArgumentException>(() => Iso4217.NormalizeAndValidate(" $ ", "bad iso"));
        Assert.Throws<ArgumentException>(() => Iso4217.NormalizeAndValidate("INVALID", "bad iso"));
    }
}
