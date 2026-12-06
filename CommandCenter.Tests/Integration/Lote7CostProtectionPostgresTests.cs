using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs.Profitability;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Lote 7 contra PostgreSQL 18 real: WAC de 4 decimales, bloqueo de costo 0, conversión de
/// variantes con stock compartido, costo documental a 4 decimales y costo base en devoluciones.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class Lote7CostProtectionPostgresTests
{
    [Fact]
    public async Task ConfirmAsync_WacAndZeroCostGuard_PersistOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        await using (var seed = database.CreateInventoryDbContext())
        {
            var wacProduct = NewProduct("PG7-WAC", cost: 10m, stock: 100m);
            var zeroProduct = NewProduct("PG7-ZERO", cost: 4m, stock: 6m);
            seed.Products.AddRange(wacProduct, zeroProduct);
            await seed.SaveChangesAsync();
            seed.SupplierInvoices.Add(NewInvoice(
                NewLine(wacProduct, quantity: 10m, unitCost: 20m),
                NewLine(zeroProduct, quantity: 1m, unitCost: 0m)));
            await seed.SaveChangesAsync();
        }

        int invoiceId;
        await using (var apply = database.CreateInventoryDbContext())
        {
            var invoice = await apply.SupplierInvoices.Include(candidate => candidate.Lines)
                .SingleAsync();
            invoiceId = invoice.Id;
            var wacLine = invoice.Lines.Single(line => line.UnitCostUSD == 20m);
            var zeroLine = invoice.Lines.Single(line => line.UnitCostUSD == 0m);
            var service = CreateService(apply);

            await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
                invoice.Id,
                new ConfirmSupplierInvoiceRequestDto(new[]
                {
                    new ConfirmLineDto(zeroLine.Id, true, null, null)
                })));
            Assert.Equal(SupplierInvoiceStatus.Draft,
                (await apply.SupplierInvoices.AsNoTracking().SingleAsync(candidate => candidate.Id == invoiceId)).Status);

            await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(wacLine.Id, true, null, null)
            }));
        }

        await using var verify = database.CreateInventoryDbContext();
        var savedWac = await verify.Products.SingleAsync(product => product.SKU == "PG7-WAC");
        var savedZero = await verify.Products.SingleAsync(product => product.SKU == "PG7-ZERO");
        Assert.Equal(10.9091m, savedWac.CostPriceUSD);
        Assert.Equal(10.9091m, savedWac.Cost);
        Assert.Equal(110m, savedWac.StockQuantity);
        Assert.Equal(4m, savedZero.CostPriceUSD);
        Assert.Equal(6m, savedZero.StockQuantity);
        Assert.Equal(1, await verify.StockMovements.CountAsync());
        Assert.Equal(SupplierInvoiceStatus.Applied,
            (await verify.SupplierInvoices.SingleAsync(candidate => candidate.Id == invoiceId)).Status);
    }

    [Fact]
    public async Task ConfirmAsync_SharedVariantConversion_PersistsParentStockAndBaseCostOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        int parentId;
        int variantId;
        await using (var seed = database.CreateInventoryDbContext())
        {
            var parent = NewProduct("PG7-PARENT", cost: 2m, stock: 10m);
            parent.IsGroupHeader = true;
            parent.IsStockShared = true;
            var variant = NewProduct("PG7-VARIANT", cost: 12m, stock: 0m);
            variant.ParentProduct = parent;
            variant.ConversionFactor = 6m;
            seed.Products.AddRange(parent, variant);
            await seed.SaveChangesAsync();
            parentId = parent.Id;
            variantId = variant.Id;
            seed.SupplierInvoices.Add(NewInvoice(NewLine(variant, quantity: 5m, unitCost: 12m)));
            await seed.SaveChangesAsync();
        }

        await using (var apply = database.CreateInventoryDbContext())
        {
            var invoice = await apply.SupplierInvoices.Include(candidate => candidate.Lines).SingleAsync();
            var line = invoice.Lines.Single();
            await CreateService(apply).ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(line.Id, true, null, null)
            }));
        }

        await using var verify = database.CreateInventoryDbContext();
        var savedParent = await verify.Products.SingleAsync(product => product.Id == parentId);
        var savedVariant = await verify.Products.SingleAsync(product => product.Id == variantId);
        var movement = await verify.StockMovements.SingleAsync();
        Assert.Equal(40m, savedParent.StockQuantity);
        Assert.Equal(2m, savedParent.CostPriceUSD);
        Assert.Equal(2m, savedParent.Cost);
        Assert.Equal(2m, savedVariant.CostPriceUSD);
        Assert.Equal(2m, savedVariant.Cost);
        Assert.Equal(savedParent.PriceRetailUSD, savedVariant.PriceRetailUSD);
        Assert.Equal(30m, movement.QuantityChange);
        Assert.Equal(2m, movement.UnitCostUSD);
    }

    [Fact]
    public async Task StageAsync_RememberedFactorAndCheapDocumentCost_PersistOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        int supplierId;
        await using (var seed = database.CreateInventoryDbContext())
        {
            var supplier = NewSupplier();
            var product = NewProduct("PG7-STAGE", cost: 4m, stock: 0m);
            seed.Suppliers.Add(supplier);
            seed.Products.Add(product);
            await seed.SaveChangesAsync();
            supplierId = supplier.Id;
            seed.SupplierProductFactors.Add(new SupplierProductFactor
            {
                SupplierId = supplier.Id,
                ProductId = product.Id,
                ConversionFactor = 12m
            });
            await seed.SaveChangesAsync();
        }

        await using (var stage = database.CreateInventoryDbContext())
        {
            var service = CreateService(stage);
            await service.StageAsync(new StageSupplierInvoiceRequestDto(
                supplierId,
                null,
                null,
                NewMapping(),
                new[] { new StageLineDto(null, "PG7-STAGE", "PG7 Stage", 5m, 4m) },
                CurrencyCodes.Usd,
                1m));
            await service.StageAsync(new StageSupplierInvoiceRequestDto(
                supplierId,
                null,
                null,
                NewMapping(),
                new[] { new StageLineDto(null, null, "Dulce BsS", 1m, 2.20m) },
                CurrencyCodes.BsS,
                500m));
        }

        await using (var stageDual = database.CreateInventoryDbContext())
        {
            var profile = new Mock<IMonetaryProfileService>();
            profile.Setup(service => service.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
                new MonetaryProfileDto
                {
                    Mode = MonetaryMode.Dual,
                    PrimaryCurrencyCode = "EUR",
                    PrimaryCurrencySymbol = "€",
                    SecondaryCurrencyCode = "USD",
                    SecondaryCurrencySymbol = "$",
                    IsConfigured = true
                });
            var service = CreateService(stageDual, profile.Object);
            await service.StageAsync(new StageSupplierInvoiceRequestDto(
                supplierId,
                null,
                null,
                NewMapping(),
                new[] { new StageLineDto(null, null, "Dual EURUSD", 1m, 100m) },
                CurrencyCodes.Usd,
                1.08m));
        }

        await using var verify = database.CreateInventoryDbContext();
        var lines = await verify.SupplierInvoiceLines.AsNoTracking().ToListAsync();
        Assert.Contains(lines, line => line.ConversionFactor == 12m && line.UnitCostUSD == 0.3333m);
        Assert.Contains(lines, line => line.UnitCostUSD == 0.0044m);
        Assert.Contains(lines, line => line.UnitCostUSD == 92.5926m);
    }

    [Fact]
    public async Task ApplyReturnStockMovementsAsync_SharedVariant_UsesParentBaseCostOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        int parentId;
        int variantId;
        await using (var seed = database.CreateInventoryDbContext())
        {
            var parent = NewProduct("PG7-RET-PARENT", cost: 2m, stock: 10m);
            parent.IsGroupHeader = true;
            parent.IsStockShared = true;
            var variant = NewProduct("PG7-RET-VARIANT", cost: 12m, stock: 0m);
            variant.ParentProduct = parent;
            variant.ConversionFactor = 6m;
            seed.Products.AddRange(parent, variant);
            await seed.SaveChangesAsync();
            parentId = parent.Id;
            variantId = variant.Id;
        }

        await using (var apply = database.CreateInventoryDbContext())
        {
            await new InventoryService(apply).ApplyReturnStockMovementsAsync(new[]
            {
                new ReturnStockMovementItemRequest(
                    OriginalOrderItemId: 1,
                    ProductId: variantId,
                    GoodConditionQty: 1m,
                    DamagedMermaQty: 0m,
                    CustodyReleasedQty: 0m,
                    SaleId: 1,
                    SalesReturnId: 1,
                    ReturnNumber: "RET-PG7-1",
                    InvoiceNumber: null,
                    HistoricalUnitCostUsd: null)
            });
        }

        await using var verify = database.CreateInventoryDbContext();
        var movement = await verify.StockMovements.SingleAsync();
        Assert.Equal(parentId, movement.ProductId);
        Assert.Equal(6m, movement.QuantityChange);
        Assert.Equal(2m, movement.UnitCostUSD);
    }

    [Fact]
    public async Task Profitability_ZeroCostSnapshot_IsUnknownOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync();
        await using (var seed = database.CreateSalesDbContext())
        {
            var sale = new Sale
            {
                InvoiceNumber = 1,
                Date = new DateTime(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc),
                Status = SaleStatus.Completed,
                SaleType = SaleType.Merchandise,
                TotalUSD = 100m,
                TotalBsS = 5000m,
                Subtotal = 100m,
                SubtotalBsS = 5000m,
                AppliedRate = 50m
            };
            sale.Items.Add(new SaleItem
            {
                ProductId = 10,
                ProductName = "Zero cost PG7",
                Quantity = 1m,
                UnitPrice = 100m,
                UnitPriceBsS = 5000m,
                Subtotal = 100m,
                SubtotalBsS = 5000m,
                UnitCostUSD = 0m,
                UnitCostLocal = 0m
            });
            seed.Sales.Add(sale);
            await seed.SaveChangesAsync();
        }

        await using var context = database.CreateSalesDbContext();
        var profile = new Mock<IMonetaryProfileService>();
        profile.Setup(service => service.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            new MonetaryProfileDto
            {
                Mode = MonetaryMode.Dual,
                PrimaryCurrencyCode = "USD",
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = "VES",
                SecondaryCurrencySymbol = "Bs.S",
                IsConfigured = true
            });
        var service = new ProfitabilityService(context, new FixedTimeZoneProvider(), profile.Object);
        var summary = await service.GetSummaryAsync(new ProfitabilityFilterDto
        {
            Preset = ProfitabilityPeriodPreset.Custom,
            FromDate = new DateOnly(2026, 11, 2),
            ToDate = new DateOnly(2026, 11, 2)
        });

        Assert.Equal(1, summary.Coverage.UnknownCostLinesCount);
        Assert.Equal(0m, summary.Coverage.CostCoveragePercent);
        Assert.Equal(0m, summary.Accrued.Cogs);
        Assert.Equal(0m, summary.Accrued.GrossProfit);
        Assert.NotEqual(100m, summary.Accrued.GrossMarginPercent);
    }

    private static SupplierInvoiceService CreateService(
        InventoryDbContext context,
        IMonetaryProfileService? monetaryProfileService = null)
    {
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync("0.30");
        return new SupplierInvoiceService(
            context,
            settings.Object,
            new PostgresSupplierProductSimilaritySearch(context),
            Mock.Of<ICurrentUserService>(),
            Mock.Of<IProductManagementService>(),
            monetaryProfileService: monetaryProfileService);
    }

    private static Product NewProduct(string sku, decimal cost, decimal stock) => new()
    {
        Name = sku,
        SKU = sku,
        CostPriceUSD = cost,
        Cost = cost,
        StockQuantity = stock,
        ProfitMarginRetail = 20m,
        ProfitMarginWholesale = 20m,
        ProfitPercentage = 20m,
        PriceUSD = 20m,
        PriceRetailUSD = 20m,
        PriceWholesaleUSD = 18m,
        IsActive = true
    };

    private static Supplier NewSupplier() => new()
    {
        RifOrNit = "J-" + Guid.NewGuid().ToString("N")[..8],
        NormalizedRifOrNit = "J" + Guid.NewGuid().ToString("N")[..8],
        CommercialName = "PG7 Supplier " + Guid.NewGuid().ToString("N")[..6],
        NormalizedCommercialName = "PG7 SUPPLIER " + Guid.NewGuid().ToString("N")[..6]
    };

    private static SupplierInvoice NewInvoice(params SupplierInvoiceLine[] lines) => new()
    {
        Supplier = NewSupplier(),
        Status = SupplierInvoiceStatus.Draft,
        Currency = CurrencyCodes.Usd,
        AppliedRate = 1m,
        Lines = new List<SupplierInvoiceLine>(lines)
    };

    private static SupplierInvoiceLine NewLine(Product product, decimal quantity, decimal unitCost) => new()
    {
        Quantity = quantity,
        UnitCostDocument = unitCost,
        UnitCostUSD = unitCost,
        Status = SupplierInvoiceLineStatus.Update,
        ResolvedProduct = product,
        MatchMethod = MatchMethod.Barcode
    };

    private static SupplierColumnMappingDto NewMapping() => new(
        "Barcode",
        "SupplierCode",
        "Name",
        "Quantity",
        "UnitCost");

    private sealed class FixedTimeZoneProvider : ITimeZoneProvider
    {
        public Task<TimeZoneInfo> GetTimeZoneInfoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(TimeZoneHelper.GetVenezuelaTimeZone());

        public Task<string> GetTimeZoneIdAsync(CancellationToken cancellationToken = default)
            => Task.FromResult("America/Caracas");

        public void Invalidate()
        {
        }
    }
}
