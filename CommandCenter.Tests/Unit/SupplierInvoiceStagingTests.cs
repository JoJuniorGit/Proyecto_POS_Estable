using System.Globalization;
using CommandCenter.Tests.Builders;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class SupplierInvoiceStagingTests
{
    [Fact]
    public async Task StageAsync_ResolvesSupplierByFiscalIdentity()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);

        var invoice = await service.StageAsync(CreateRequest(
            null,
            "j 12345678-9",
            null,
            CreateMapping(),
            new StageLineDto(null, null, "Unmatched product", 1m, 5m)));

        Assert.Equal(supplier.Id, invoice.SupplierId);
        Assert.Equal(1, await context.SupplierInvoices.CountAsync());
    }

    [Fact]
    public async Task StageAsync_UnmatchedSupplierDoesNotPersistDraft()
    {
        var (service, context) = CreateService();

        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.StageAsync(CreateRequest(
            null,
            "J-99999999-9",
            "Unknown Supplier",
            CreateMapping(),
            new StageLineDto(null, null, "Readable row", 1m, 5m))));

        Assert.Empty(await context.SupplierInvoices.ToListAsync());
        Assert.Empty(await context.SupplierColumnMappings.ToListAsync());
    }

    [Fact]
    public async Task StageAsync_SavesColumnMappingOnFirstImport()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var mapping = CreateMapping();

        await service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            mapping,
            new StageLineDto(null, null, "First product", 2m, 8m)));

        var savedMapping = await context.SupplierColumnMappings.SingleAsync();
        Assert.Equal(supplier.Id, savedMapping.SupplierId);
        Assert.Equal(mapping.NameColumnName, savedMapping.NameColumnName);
        Assert.Equal(mapping.QuantityColumnName, savedMapping.QuantityColumnName);
        Assert.Equal(mapping.UnitCostColumnName, savedMapping.UnitCostColumnName);
        Assert.Equal(mapping.BarcodeColumnName, savedMapping.BarcodeColumnName);
        Assert.Equal(mapping.SupplierCodeColumnName, savedMapping.SupplierCodeColumnName);
    }

    [Fact]
    public async Task StageAsync_ReusesSavedColumnMappingWhenLaterImportOmitsMapping()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var savedMapping = CreateMapping();
        await service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            savedMapping,
            new StageLineDto(null, null, "First product", 1m, 5m)));

        var secondInvoice = await service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            null,
            new StageLineDto(null, null, "Second product", 1m, 6m)));

        Assert.Equal(supplier.Id, secondInvoice.SupplierId);
        Assert.Equal(2, await context.SupplierInvoices.CountAsync());
        var mappingAfterReuse = await context.SupplierColumnMappings.SingleAsync();
        Assert.Equal(savedMapping.NameColumnName, mappingAfterReuse.NameColumnName);
        Assert.Equal(savedMapping.QuantityColumnName, mappingAfterReuse.QuantityColumnName);
        Assert.Equal(savedMapping.UnitCostColumnName, mappingAfterReuse.UnitCostColumnName);
    }

    [Fact]
    public async Task StageAsync_OcrSourcedFirstImportWithoutMappingPersistsDraft()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);

        var invoice = await service.StageAsync(CreateOcrRequest(
            supplier.Id,
            null,
            new StageLineDto(null, null, "Scanned product", 2m, 5m, 91.5m, 88m, 40.25m)));

        Assert.Equal(supplier.Id, invoice.SupplierId);
        Assert.Equal(1, await context.SupplierInvoices.CountAsync());
        Assert.Empty(await context.SupplierColumnMappings.ToListAsync());
    }

    [Fact]
    public async Task StageAsync_OcrSourcedPersistsFieldConfidences()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);

        var invoice = await service.StageAsync(CreateOcrRequest(
            supplier.Id,
            null,
            new StageLineDto(null, null, "Scanned product", 2m, 5m, 91.5m, 88m, 40.25m)));

        var line = Assert.Single(invoice.Lines);
        Assert.Equal(91.5m, line.OcrNameConfidence);
        Assert.Equal(88m, line.OcrQuantityConfidence);
        Assert.Equal(40.25m, line.OcrUnitCostConfidence);

        var persisted = await context.SupplierInvoiceLines.SingleAsync();
        Assert.Equal(91.5m, persisted.OcrNameConfidence);
        Assert.Equal(88m, persisted.OcrQuantityConfidence);
        Assert.Equal(40.25m, persisted.OcrUnitCostConfidence);
    }

    [Fact]
    public async Task StageAsync_OcrSourcedClampsFieldConfidencesToZeroHundred()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);

        var invoice = await service.StageAsync(CreateOcrRequest(
            supplier.Id,
            null,
            new StageLineDto(null, null, "Scanned product", 2m, 5m, 150m, -12.5m, null)));

        var line = Assert.Single(invoice.Lines);
        Assert.Equal(100m, line.OcrNameConfidence);
        Assert.Equal(0m, line.OcrQuantityConfidence);
        Assert.Null(line.OcrUnitCostConfidence);

        var persisted = await context.SupplierInvoiceLines.SingleAsync();
        Assert.Equal(100m, persisted.OcrNameConfidence);
        Assert.Equal(0m, persisted.OcrQuantityConfidence);
        Assert.Null(persisted.OcrUnitCostConfidence);
    }

    [Fact]
    public async Task StageAsync_TabularStagingKeepsConfidencesNull()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);

        var invoice = await service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            CreateMapping(),
            new StageLineDto(null, null, "Tabular product", 1m, 5m, 91.5m, 88m, 40.25m)));

        var line = Assert.Single(invoice.Lines);
        Assert.Null(line.OcrNameConfidence);
        Assert.Null(line.OcrQuantityConfidence);
        Assert.Null(line.OcrUnitCostConfidence);

        var persisted = await context.SupplierInvoiceLines.SingleAsync();
        Assert.Null(persisted.OcrNameConfidence);
        Assert.Null(persisted.OcrQuantityConfidence);
        Assert.Null(persisted.OcrUnitCostConfidence);
    }

    [Fact]
    public async Task StageAsync_TabularFirstImportWithoutMappingStillThrows()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            null,
            new StageLineDto(null, null, "Tabular product", 1m, 5m))));

        Assert.StartsWith(
            "A confirmed column mapping is required for a supplier's first import.",
            exception.Message);
        Assert.Empty(await context.SupplierInvoices.ToListAsync());
    }

    [Fact]
    public async Task StageAsync_OcrSourcedWithMappingStillUpsertsMapping()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var mapping = CreateMapping();

        await service.StageAsync(CreateOcrRequest(
            supplier.Id,
            mapping,
            new StageLineDto(null, null, "Scanned product", 1m, 5m, 70m, 70m, 70m)));

        var savedMapping = await context.SupplierColumnMappings.SingleAsync();
        Assert.Equal(supplier.Id, savedMapping.SupplierId);
        Assert.Equal(mapping.NameColumnName, savedMapping.NameColumnName);
        Assert.Equal(mapping.QuantityColumnName, savedMapping.QuantityColumnName);
        Assert.Equal(mapping.UnitCostColumnName, savedMapping.UnitCostColumnName);
    }

    [Fact]
    public async Task StageAsync_RejectsEmptyOrUnparseableRowsWithoutPersistingDraft()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var mapping = CreateMapping();

        await Assert.ThrowsAsync<ArgumentException>(() => service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            mapping,
            Array.Empty<StageLineDto>())));
        await Assert.ThrowsAsync<ArgumentException>(() => service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            mapping,
            new StageLineDto(null, "  ", "   ", 1m, 5m))));

        Assert.Empty(await context.SupplierInvoices.ToListAsync());
    }

    [Fact]
    public async Task StageAsync_ClassifiesCostDifferencesAsUpdateAndUnmatchedAsNew()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var zeroCostProduct = CreateProduct("Zero cost product", "SKU-NEW", 0m);
        var updateProduct = CreateProduct("Updated product", "SKU-UPDATE", 10m);
        var unchangedProduct = CreateProduct("Unchanged product", "SKU-SAME", 12m);
        context.Products.AddRange(zeroCostProduct, updateProduct, unchangedProduct);
        await context.SaveChangesAsync();

        var invoice = await service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            CreateMapping(),
            new StageLineDto(null, "SKU-NEW", "Zero cost product", 1m, 5m),
            new StageLineDto(null, "SKU-UPDATE", "Updated product", 1m, 11m),
            new StageLineDto(null, "SKU-SAME", "Unchanged product", 1m, 12m),
            new StageLineDto("UNKNOWN-CODE", null, "Unmatched product", 1m, 8m)));

        Assert.Collection(
            invoice.Lines,
            line =>
            {
                Assert.Equal("Update", line.Status);
                Assert.Equal(zeroCostProduct.Id, line.ResolvedProductId);
                Assert.True(line.IsApproved);
            },
            line => Assert.Equal("Update", line.Status),
            line => Assert.Equal("Unchanged", line.Status),
            line =>
            {
                Assert.Equal("New", line.Status);
                Assert.Null(line.ResolvedProductId);
                Assert.True(line.IsApproved);
            });
    }

    [Fact]
    public async Task StageAsync_DoesNotApplyCostMarginOrStockBeforeConfirm()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var product = CreateProduct("Existing product", "SKU-EXISTING", 10m);
        product.PriceUSD = 15m;
        product.PriceRetailUSD = 15m;
        product.PriceWholesaleUSD = 13m;
        product.ProfitMarginRetail = 50m;
        product.ProfitMarginWholesale = 30m;
        product.StockQuantity = 9m;
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var invoice = await service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            CreateMapping(),
            new StageLineDto(null, "SKU-EXISTING", "Existing product", 4m, 12m)));

        Assert.Equal("Update", Assert.Single(invoice.Lines).Status);
        var unchangedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal(10m, unchangedProduct.CostPriceUSD);
        Assert.Equal(15m, unchangedProduct.PriceUSD);
        Assert.Equal(15m, unchangedProduct.PriceRetailUSD);
        Assert.Equal(13m, unchangedProduct.PriceWholesaleUSD);
        Assert.Equal(50m, unchangedProduct.ProfitMarginRetail);
        Assert.Equal(30m, unchangedProduct.ProfitMarginWholesale);
        Assert.Equal(9m, unchangedProduct.StockQuantity);
    }

    [Fact]
    public async Task StageAsync_BsSInvoiceNormalizesUnitCostAndKeepsDocumentCost()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var product = CreateProduct("Dollar product", "SKU-BSS", 12m);
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var invoice = await service.StageAsync(CreateBsSRequest(
            supplier.Id,
            36.50m,
            new StageLineDto(null, "SKU-BSS", "Dollar product", 1m, 365.00m)));

        var line = Assert.Single(invoice.Lines);
        Assert.Equal("Bs.S", invoice.Currency);
        Assert.Equal(36.50m, invoice.AppliedRate);
        Assert.Equal(365.00m, line.UnitCostDocument);
        Assert.Equal(10.00m, line.UnitCostUSD);
        Assert.Equal("Update", line.Status);
        Assert.Equal(12m, line.OldCostPriceUSD);
    }

    [Fact]
    public async Task StageAsync_BsSAppliedRateIsCeilingRoundedBeforeNormalization()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);

        var invoice = await service.StageAsync(CreateBsSRequest(
            supplier.Id,
            36.501m,
            new StageLineDto(null, null, "Unmatched product", 1m, 1000.00m)));

        var line = Assert.Single(invoice.Lines);
        Assert.Equal(36.51m, invoice.AppliedRate);
        Assert.Equal(27.3898m, line.UnitCostUSD);
    }

    [Fact]
    public async Task StageAsync_UsdForcesAppliedRateToOne()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);

        var invoice = await service.StageAsync(new StageSupplierInvoiceRequestDto(
            supplier.Id,
            null,
            null,
            CreateMapping(),
            new[] { new StageLineDto(null, null, "Unmatched product", 1m, 10m) },
            CurrencyCodes.Usd,
            99m));

        var line = Assert.Single(invoice.Lines);
        Assert.Equal("USD", invoice.Currency);
        Assert.Equal(1m, invoice.AppliedRate);
        Assert.Equal(10m, line.UnitCostUSD);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task StageAsync_BsSWithoutPositiveRateIsRejectedWithoutDraft(decimal appliedRate)
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.StageAsync(
            CreateBsSRequest(
                supplier.Id,
                appliedRate,
                new StageLineDto(null, null, "Readable row", 1m, 5m))));

        Assert.Equal(
            "An applied exchange rate greater than zero is required for supplier invoices in Bs.S.",
            exception.Message);
        Assert.Empty(await context.SupplierInvoices.ToListAsync());
    }

    [Fact]
    public async Task StageAsync_UnsupportedCurrencyIsRejectedWithoutDraft()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.StageAsync(
            new StageSupplierInvoiceRequestDto(
                supplier.Id,
                null,
                null,
                CreateMapping(),
                new[] { new StageLineDto(null, null, "Readable row", 1m, 5m) },
                "EUR",
                36.50m)));

        Assert.Equal("The supplier invoice currency must be USD or Bs.S.", exception.Message);
        Assert.Empty(await context.SupplierInvoices.ToListAsync());
    }

    [Fact]
    public async Task StageAsync_ClassificationComparesNormalizedCostAgainstProductCost()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var unchangedProduct = CreateProduct("Same cost product", "SKU-BSS-SAME", 10m);
        var updateProduct = CreateProduct("Different cost product", "SKU-BSS-UPDATE", 12m);
        context.Products.AddRange(unchangedProduct, updateProduct);
        await context.SaveChangesAsync();

        var invoice = await service.StageAsync(CreateBsSRequest(
            supplier.Id,
            36.50m,
            new StageLineDto(null, "SKU-BSS-SAME", "Same cost product", 1m, 365.00m),
            new StageLineDto(null, "SKU-BSS-UPDATE", "Different cost product", 1m, 365.00m)));

        Assert.Collection(
            invoice.Lines,
            line =>
            {
                Assert.Equal(10.00m, line.UnitCostUSD);
                Assert.Equal("Unchanged", line.Status);
            },
            line =>
            {
                Assert.Equal(10.00m, line.UnitCostUSD);
                Assert.Equal("Update", line.Status);
            });
    }

    [Fact]
    public async Task StageAsync_EquivalentUsdCostsAtDifferentRatesClassifyTheSame()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var product = CreateProduct("Stable cost product", "SKU-BSS-STABLE", 10m);
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var firstInvoice = await service.StageAsync(CreateBsSRequest(
            supplier.Id,
            36.50m,
            new StageLineDto(null, "SKU-BSS-STABLE", "Stable cost product", 1m, 365.00m)));
        var firstLine = Assert.Single(firstInvoice.Lines);
        Assert.Equal(10.00m, firstLine.UnitCostUSD);
        Assert.Equal("Unchanged", firstLine.Status);

        var secondInvoice = await service.StageAsync(CreateBsSRequest(
            supplier.Id,
            73.00m,
            new StageLineDto(null, "SKU-BSS-STABLE", "Stable cost product", 1m, 730.00m)));
        var secondLine = Assert.Single(secondInvoice.Lines);
        Assert.Equal(10.00m, secondLine.UnitCostUSD);
        Assert.Equal("Unchanged", secondLine.Status);
    }

    [Fact]
    public async Task StageAsync_SuggestedPricesUseNormalizedCost()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var product = CreateProduct("Margin product", "SKU-BSS-MARGIN", 12m);
        product.ProfitMarginRetail = 50m;
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var invoice = await service.StageAsync(CreateBsSRequest(
            supplier.Id,
            36.50m,
            new StageLineDto(null, "SKU-BSS-MARGIN", "Margin product", 1m, 365.00m)));

        var line = Assert.Single(invoice.Lines);
        Assert.Equal(10.00m, line.UnitCostUSD);
        Assert.Equal(15.00m, line.SuggestedRetailPriceUSD);
        Assert.Equal(15.00m, line.SuggestedWholesalePriceUSD);
    }

    [Fact]
    public async Task StageAsync_PrefillsRememberedConversionFactorBySupplierAndProduct()
    {
        // 8.166: el factor recordado por proveedor+producto se prefija en las líneas nuevas que
        // resuelven al mismo producto (y no en las que resuelven a otro).
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var rememberedProduct = CreateProduct("Mayonesa Mavesa", "SKU-FACTOR-1", 4m);
        var otherProduct = CreateProduct("Café", "SKU-FACTOR-2", 5m);
        context.Products.AddRange(rememberedProduct, otherProduct);
        await context.SaveChangesAsync();
        context.SupplierProductFactors.Add(new SupplierProductFactor
        {
            SupplierId = supplier.Id,
            ProductId = rememberedProduct.Id,
            ConversionFactor = 12m
        });
        await context.SaveChangesAsync();

        var invoice = await service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            CreateMapping(),
            new StageLineDto(null, "SKU-FACTOR-1", "Mayonesa Mavesa", 5m, 4m),
            new StageLineDto(null, "SKU-FACTOR-2", "Café", 2m, 5m)));

        var lines = invoice.Lines.OrderBy(line => line.Id).ToArray();
        Assert.Equal(12m, lines[0].ConversionFactor);
        Assert.Equal(1m, lines[1].ConversionFactor);
    }

    [Fact]
    public async Task StageAsync_RememberedFactorDividesTheLineUnitCost()
    {
        // Lote 7: con factor recordado 12 el borrador debe mostrar 4 / 12 = 0.3333, no 4.
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var product = CreateProduct("Mayonesa Mavesa", "SKU-FACTOR-COST", 4m);
        context.Products.Add(product);
        await context.SaveChangesAsync();
        context.SupplierProductFactors.Add(new SupplierProductFactor
        {
            SupplierId = supplier.Id,
            ProductId = product.Id,
            ConversionFactor = 12m
        });
        await context.SaveChangesAsync();

        var invoice = await service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            CreateMapping(),
            new StageLineDto(null, "SKU-FACTOR-COST", "Mayonesa Mavesa", 5m, 4m)));

        var line = Assert.Single(invoice.Lines);
        Assert.Equal(12m, line.ConversionFactor);
        Assert.Equal(0.3333m, line.UnitCostUSD);
    }

    [Fact]
    public async Task CreateSupplierAsync_WithoutRif_RejectsDuplicateNormalizedCommercialName()
    {
        var (service, _) = CreateService();
        await service.CreateSupplierAsync(new CreateSupplierRequestDto(null, "Distribuidora El Sol"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateSupplierAsync(new CreateSupplierRequestDto("   ", "  distribuidora   el   sol  ")));

        Assert.Equal("A supplier with this commercial name already exists.", exception.Message);
    }

    [Fact]
    public async Task StageAsync_RejectsColumnMappingNameExceedingMaxLength()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var oversizedColumn = new string('C', 129);
        var mapping = new SupplierColumnMappingDto(null, null, oversizedColumn, "Quantity", "UnitCost");

        await Assert.ThrowsAsync<ArgumentException>(() => service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            mapping,
            new StageLineDto(null, "SKU-1", "Valid Product", 1m, 10m))));
    }

    [Fact]
    public async Task StageAsync_RejectsNumericValuesExceedingUpperBound()
    {
        var (service, context) = CreateService();
        var supplier = await AddSupplierAsync(context);

        await Assert.ThrowsAsync<ArgumentException>(() => service.StageAsync(CreateBsSRequest(
            supplier.Id,
            1_000_000_001m,
            new StageLineDto(null, "SKU-1", "Valid Product", 1m, 10m))));

        await Assert.ThrowsAsync<ArgumentException>(() => service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            CreateMapping(),
            new StageLineDto(null, "SKU-1", "Valid Product", 1_000_000_001m, 10m))));

        await Assert.ThrowsAsync<ArgumentException>(() => service.StageAsync(CreateRequest(
            supplier.Id,
            null,
            null,
            CreateMapping(),
            new StageLineDto(null, "SKU-1", "Valid Product", 1m, 1_000_000_001m))));
    }

    private static (SupplierInvoiceService Service, InventoryDbContext Context) CreateService()
    {
        var context = TestDatabaseFactory.CreateInventoryDbContext();
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync(0.30d.ToString(CultureInfo.InvariantCulture));
        var similaritySearch = new Mock<ISupplierProductSimilaritySearch>();
        similaritySearch.Setup(search => search.FindCandidatesAsync(
                It.IsAny<string>(),
                It.IsAny<double>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SupplierProductSimilarityCandidate>());

        return (
            new SupplierInvoiceService(
                context,
                settings.Object,
                similaritySearch.Object,
                Mock.Of<ICurrentUserService>(),
                Mock.Of<IProductManagementService>()),
            context);
    }

    private static async Task<Supplier> AddSupplierAsync(InventoryDbContext context)
    {
        var supplier = new Supplier
        {
            RifOrNit = "J-12345678-9",
            NormalizedRifOrNit = "J123456789",
            CommercialName = "Staging Test Supplier",
            NormalizedCommercialName = "STAGING TEST SUPPLIER"
        };
        context.Suppliers.Add(supplier);
        await context.SaveChangesAsync();
        return supplier;
    }

    private static Product CreateProduct(string name, string sku, decimal cost) => new()
    {
        Name = name,
        SKU = sku,
        CostPriceUSD = cost,
        ProfitMarginRetail = 20m,
        ProfitMarginWholesale = 12m,
        ProfitPercentage = 20m,
        StockQuantity = 3m
    };

    private static StageSupplierInvoiceRequestDto CreateRequest(
        int? supplierId,
        string? supplierRifOrNit,
        string? supplierCommercialName,
        SupplierColumnMappingDto? mapping,
        params StageLineDto[] lines) => new(
        supplierId,
        supplierRifOrNit,
        supplierCommercialName,
        mapping,
        lines,
        CurrencyCodes.Usd,
        1m);

    private static StageSupplierInvoiceRequestDto CreateOcrRequest(
        int supplierId,
        SupplierColumnMappingDto? mapping,
        params StageLineDto[] lines) => new(
        supplierId,
        null,
        null,
        mapping,
        lines,
        CurrencyCodes.Usd,
        1m,
        true);

    private static StageSupplierInvoiceRequestDto CreateBsSRequest(
        int supplierId,
        decimal appliedRate,
        params StageLineDto[] lines) => new(
        supplierId,
        null,
        null,
        CreateMapping(),
        lines,
        CurrencyCodes.BsS,
        appliedRate);

    private static SupplierColumnMappingDto CreateMapping() => new(
        "Barcode",
        "SupplierCode",
        "Name",
        "Quantity",
        "UnitCost");
}
