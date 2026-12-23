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

public class SupplierInvoiceMatchingTests
{
    private const double DefaultThreshold = 0.30d;

    [Fact]
    public async Task StageAsync_BarcodeMatchWinsOverSupplierCodeAndFuzzyName()
    {
        var (service, context, similaritySearch) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var barcodeProduct = CreateProduct("Unrelated product", "BAR-001", 10m);
        var supplierCodeProduct = CreateProduct("Supplier code product", "SKU-002", 12m);
        var fuzzyProduct = CreateProduct("Similar product", "SKU-003", 14m);
        context.Products.AddRange(barcodeProduct, supplierCodeProduct, fuzzyProduct);
        await context.SaveChangesAsync();
        context.SupplierProductCodes.Add(new SupplierProductCode
        {
            SupplierId = supplier.Id,
            ProductId = supplierCodeProduct.Id,
            Code = "SUP-002"
        });
        await context.SaveChangesAsync();
        similaritySearch
            .Setup(search => search.FindCandidatesAsync(
                It.IsAny<string>(),
                It.IsAny<double>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new SupplierProductSimilarityCandidate(fuzzyProduct.Id, 0.99d) });

        var result = await StageLineAsync(
            service,
            supplier.Id,
            new StageLineDto("SUP-002", "BAR-001", "Similar product", 1m, 11m));

        Assert.Equal(barcodeProduct.Id, result.ResolvedProductId);
        Assert.Equal("Barcode", result.MatchMethod);
        similaritySearch.Verify(search => search.FindCandidatesAsync(
            It.IsAny<string>(),
            It.IsAny<double>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task StageAsync_SupplierCodeMatchesWhenBarcodeDoesNotMatch()
    {
        var (service, context, similaritySearch) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var supplierCodeProduct = CreateProduct("Code product", "SKU-010", 10m);
        var fuzzyProduct = CreateProduct("Fuzzy product", "SKU-011", 12m);
        context.Products.AddRange(supplierCodeProduct, fuzzyProduct);
        await context.SaveChangesAsync();
        context.SupplierProductCodes.Add(new SupplierProductCode
        {
            SupplierId = supplier.Id,
            ProductId = supplierCodeProduct.Id,
            Code = "SUP-010"
        });
        await context.SaveChangesAsync();
        similaritySearch
            .Setup(search => search.FindCandidatesAsync(
                It.IsAny<string>(),
                It.IsAny<double>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new SupplierProductSimilarityCandidate(fuzzyProduct.Id, 0.99d) });

        var result = await StageLineAsync(
            service,
            supplier.Id,
            new StageLineDto("SUP-010", "UNKNOWN-BARCODE", "Fuzzy product", 1m, 11m));

        Assert.Equal(supplierCodeProduct.Id, result.ResolvedProductId);
        Assert.Equal("SupplierCode", result.MatchMethod);
        similaritySearch.Verify(search => search.FindCandidatesAsync(
            It.IsAny<string>(),
            It.IsAny<double>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task StageAsync_FuzzyNameFallbackSelectsHighestSimilarity()
    {
        var (service, context, similaritySearch) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var lowerSimilarityProduct = CreateProduct("Lower match", "SKU-020", 10m);
        var higherSimilarityProduct = CreateProduct("Higher match", "SKU-021", 12m);
        context.Products.AddRange(lowerSimilarityProduct, higherSimilarityProduct);
        await context.SaveChangesAsync();
        similaritySearch
            .Setup(search => search.FindCandidatesAsync(
                "Organic milk",
                DefaultThreshold,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new SupplierProductSimilarityCandidate(lowerSimilarityProduct.Id, 0.55d),
                new SupplierProductSimilarityCandidate(higherSimilarityProduct.Id, 0.82d)
            });

        var result = await StageLineAsync(
            service,
            supplier.Id,
            new StageLineDto(null, null, "Organic milk", 1m, 13m));

        Assert.Equal(higherSimilarityProduct.Id, result.ResolvedProductId);
        Assert.Equal("Fuzzy", result.MatchMethod);
    }

    [Fact]
    public async Task StageAsync_SimilarityBelowThresholdRemainsUnmatched()
    {
        const double threshold = 0.75d;
        var (service, context, similaritySearch) = CreateService(threshold);
        var supplier = await AddSupplierAsync(context);
        var candidate = CreateProduct("Near match", "SKU-030", 10m);
        context.Products.Add(candidate);
        await context.SaveChangesAsync();
        similaritySearch
            .Setup(search => search.FindCandidatesAsync(
                "Near match",
                threshold,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new SupplierProductSimilarityCandidate(candidate.Id, 0.7499d) });

        var result = await StageLineAsync(
            service,
            supplier.Id,
            new StageLineDto(null, null, "Near match", 1m, 11m));

        Assert.Null(result.ResolvedProductId);
        Assert.Equal("New", result.Status);
        Assert.Equal("None", result.MatchMethod);
    }

    [Fact]
    public async Task StageAsync_SimilarityAtThresholdIsEligibleForMatch()
    {
        const double threshold = 0.75d;
        var (service, context, similaritySearch) = CreateService(threshold);
        var supplier = await AddSupplierAsync(context);
        var candidate = CreateProduct("Boundary match", "SKU-031", 10m);
        context.Products.Add(candidate);
        await context.SaveChangesAsync();
        similaritySearch
            .Setup(search => search.FindCandidatesAsync(
                "Boundary match",
                threshold,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new SupplierProductSimilarityCandidate(candidate.Id, threshold) });

        var result = await StageLineAsync(
            service,
            supplier.Id,
            new StageLineDto(null, null, "Boundary match", 1m, 11m));

        Assert.Equal(candidate.Id, result.ResolvedProductId);
        Assert.Equal("Fuzzy", result.MatchMethod);
    }

    [Fact]
    public async Task StageAsync_EqualSimilarityUsesLowestProductIdDeterministically()
    {
        var (service, context, similaritySearch) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var lowerIdProduct = CreateProduct("First inserted", "SKU-040", 10m);
        var higherIdProduct = CreateProduct("Second inserted", "SKU-041", 12m);
        context.Products.AddRange(lowerIdProduct, higherIdProduct);
        await context.SaveChangesAsync();
        Assert.True(lowerIdProduct.Id < higherIdProduct.Id);
        similaritySearch
            .Setup(search => search.FindCandidatesAsync(
                "Equal candidates",
                DefaultThreshold,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new SupplierProductSimilarityCandidate(higherIdProduct.Id, 0.80d),
                new SupplierProductSimilarityCandidate(lowerIdProduct.Id, 0.80d)
            });

        var firstResult = await StageLineAsync(
            service,
            supplier.Id,
            new StageLineDto(null, null, "Equal candidates", 1m, 13m));
        var secondResult = await StageLineAsync(
            service,
            supplier.Id,
            new StageLineDto(null, null, "Equal candidates", 1m, 13m),
            includeMapping: false);

        Assert.Equal(lowerIdProduct.Id, firstResult.ResolvedProductId);
        Assert.Equal(lowerIdProduct.Id, secondResult.ResolvedProductId);
    }

    [Fact]
    public async Task StageAsync_UnmatchedLineIsCreationCandidateAndDoesNotCreateProduct()
    {
        var (service, context, _) = CreateService();
        var supplier = await AddSupplierAsync(context);

        var result = await StageLineAsync(
            service,
            supplier.Id,
            new StageLineDto("UNKNOWN-CODE", null, "New catalog item", 1m, 7m));

        Assert.Null(result.ResolvedProductId);
        Assert.Equal("New", result.Status);
        Assert.Empty(await context.Products.ToListAsync());
    }

    [Fact]
    public async Task PreviewMatchesAsync_ReturnsMatchesByIndexWithoutPersistingInvoice()
    {
        var (service, context, _) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var product = CreateProduct("Preview product", "7590000000001", 7.5m);
        product.HasWholesale = true;
        context.Products.Add(product);
        await context.SaveChangesAsync();
        context.SupplierProductCodes.Add(new SupplierProductCode
        {
            SupplierId = supplier.Id,
            ProductId = product.Id,
            Code = "PREV-1"
        });
        context.SupplierProductFactors.Add(new SupplierProductFactor
        {
            SupplierId = supplier.Id,
            ProductId = product.Id,
            ConversionFactor = 12m
        });
        await context.SaveChangesAsync();

        var result = await service.PreviewMatchesAsync(new SupplierInvoiceMatchPreviewRequestDto(
            supplier.Id,
            new[]
            {
                new StageLineDto(null, "7590000000001", "Preview product", 2m, 8m),
                new StageLineDto("PREV-1", null, "Preview product", 1m, 8m),
                new StageLineDto(null, null, "No existe en catalogo", 1m, 8m)
            }));

        Assert.Equal(3, result.Count);
        Assert.Equal(0, result[0].LineIndex);
        Assert.Equal(product.Id, result[0].ProductId);
        Assert.Equal("Preview product", result[0].ProductName);
        Assert.Equal("7590000000001", result[0].ProductSku);
        Assert.Equal(7.5m, result[0].OldCostPriceUSD);
        Assert.Equal(5m, result[0].OldStockQuantity);
        Assert.Equal(20m, result[0].OldProfitMarginRetail);
        Assert.Equal(10m, result[0].OldProfitMarginWholesale);
        Assert.Equal(12m, result[0].ConversionFactor);
        Assert.Equal("Barcode", result[0].MatchMethod);
        Assert.Equal(1, result[1].LineIndex);
        Assert.Equal(product.Id, result[1].ProductId);
        Assert.Equal("SupplierCode", result[1].MatchMethod);
        Assert.Equal(2, result[2].LineIndex);
        Assert.Null(result[2].ProductId);
        Assert.Equal("None", result[2].MatchMethod);
        Assert.Empty(await context.SupplierInvoices.ToListAsync());
    }

    [Fact]
    public async Task PreviewMatchesAsync_WithNullSupplier_ReturnsProductMargins()
    {
        var (service, context, _) = CreateService();
        var product = CreateProduct("Producto con márgenes", "SKU-GLOBAL-MARGIN", 10m);
        product.HasWholesale = true;
        product.ProfitMarginRetail = 33m;
        product.ProfitMarginWholesale = 21m;
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var result = await service.PreviewMatchesAsync(new SupplierInvoiceMatchPreviewRequestDto(
            null,
            new[] { new StageLineDto(null, "SKU-GLOBAL-MARGIN", "Producto con márgenes", 1m, 10m) }));

        var line = Assert.Single(result);
        Assert.Equal(product.Id, line.ProductId);
        Assert.Equal(33m, line.OldProfitMarginRetail);
        Assert.Equal(21m, line.OldProfitMarginWholesale);
    }

    [Fact]
    public async Task StageAsync_UsesProductMarginsRegardlessOfSupplier()
    {
        var (service, context, _) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var product = CreateProduct("Producto con márgenes", "SKU-GLOBAL-MARGIN-STAGE", 10m);
        product.HasWholesale = true;
        product.ProfitMarginRetail = 33m;
        product.ProfitMarginWholesale = 21m;
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var result = await StageLineAsync(
            service,
            supplier.Id,
            new StageLineDto(null, "SKU-GLOBAL-MARGIN-STAGE", "Producto con márgenes", 1m, 10m));

        Assert.Equal(product.Id, result.ResolvedProductId);
        Assert.Equal(33m, result.MarginRetailOverride);
        Assert.Equal(21m, result.MarginWholesaleOverride);
        Assert.Equal(Core.Helpers.PricingCalculator.RoundPriceUp(10m * 1.33m), result.SuggestedRetailPriceUSD);
        Assert.Equal(Core.Helpers.PricingCalculator.RoundPriceUp(10m * 1.21m), result.SuggestedWholesalePriceUSD);
    }

    [Fact]
    public async Task PreviewMatchesAsync_ReturnsProductUnitsPerPackageAcrossSuppliers()
    {
        var (service, context, _) = CreateService();
        var product = CreateProduct("Producto global", "SKU-GLOBAL-CU", 10m);
        product.UnitsPerPackage = 9m;
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var result = await service.PreviewMatchesAsync(new SupplierInvoiceMatchPreviewRequestDto(
            null,
            new[] { new StageLineDto(null, "SKU-GLOBAL-CU", "Producto global", 1m, 10m) }));

        var line = Assert.Single(result);
        Assert.Equal(product.Id, line.ProductId);
        Assert.Equal(9m, line.ConversionFactor);
    }

    [Fact]
    public async Task StageAsync_ProductUnitsPerPackage_OverridesSupplierRememberedFactor()
    {
        var (service, context, _) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var product = CreateProduct("Producto global", "SKU-GLOBAL-STAGE", 10m);
        product.UnitsPerPackage = 9m;
        context.Products.Add(product);
        await context.SaveChangesAsync();
        context.SupplierProductFactors.Add(new SupplierProductFactor
        {
            SupplierId = supplier.Id,
            ProductId = product.Id,
            ConversionFactor = 12m
        });
        await context.SaveChangesAsync();

        var result = await StageLineAsync(
            service,
            supplier.Id,
            new StageLineDto(null, "SKU-GLOBAL-STAGE", "Producto global", 1m, 18m));

        Assert.Equal(product.Id, result.ResolvedProductId);
        Assert.Equal(9m, result.ConversionFactor);
        Assert.Equal(2m, result.UnitCostUSD);
    }

    [Fact]
    public async Task PreviewMatchesAsync_WithNullSupplier_StillMatchesByBarcode()
    {
        var (service, context, _) = CreateService();
        var product = CreateProduct("Barcode only", "7590000000002", 6m);
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var result = await service.PreviewMatchesAsync(new SupplierInvoiceMatchPreviewRequestDto(
            null,
            new[] { new StageLineDto(null, "7590000000002", "Barcode only", 1m, 6m) }));

        var line = Assert.Single(result);
        Assert.Equal(product.Id, line.ProductId);
        Assert.Equal("Barcode", line.MatchMethod);
    }

    [Fact]
    public async Task StageAsync_WithLinkedProductId_LinksExplicitProductAndSkipsAutoMatch()
    {
        var (service, context, _) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var autoMatchProduct = CreateProduct("Auto match", "BAR-OVERRIDE", 10m);
        var explicitProduct = CreateProduct("Explicit choice", "SKU-EXPLICIT", 12m);
        context.Products.AddRange(autoMatchProduct, explicitProduct);
        await context.SaveChangesAsync();

        var result = await StageLineAsync(
            service,
            supplier.Id,
            new StageLineDto(null, "BAR-OVERRIDE", "Otra cosa", 1m, 11m, LinkedProductId: explicitProduct.Id));

        Assert.Equal(explicitProduct.Id, result.ResolvedProductId);
        Assert.Equal("Manual", result.MatchMethod);
    }

    [Fact]
    public async Task StageAsync_ExplicitConversionFactor_OverridesRememberedFactor()
    {
        var (service, context, _) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var product = CreateProduct("Producto con factor", "SKU-FACTOR", 12m);
        context.Products.Add(product);
        await context.SaveChangesAsync();
        context.SupplierProductFactors.Add(new SupplierProductFactor
        {
            SupplierId = supplier.Id,
            ProductId = product.Id,
            ConversionFactor = 12m
        });
        await context.SaveChangesAsync();

        var result = await StageLineAsync(
            service,
            supplier.Id,
            new StageLineDto(null, "SKU-FACTOR", "Producto con factor", 1m, 12m, ConversionFactor: 6m, ExplicitConversionFactor: true));

        Assert.Equal(product.Id, result.ResolvedProductId);
        Assert.Equal(6m, result.ConversionFactor);
        Assert.Equal(2m, result.UnitCostUSD);
    }

    [Fact]
    public async Task StageAsync_WithCreateNewProduct_LeavesLineUnresolvedEvenIfCatalogMatches()
    {
        var (service, context, _) = CreateService();
        var supplier = await AddSupplierAsync(context);
        var product = CreateProduct("Producto nuevo", "BAR-NEW", 10m);
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var result = await StageLineAsync(
            service,
            supplier.Id,
            new StageLineDto(null, "BAR-NEW", "Producto nuevo", 1m, 11m, CreateNewProduct: true));

        Assert.Null(result.ResolvedProductId);
        Assert.Equal("New", result.Status);
        Assert.Equal("None", result.MatchMethod);
    }

    private static (SupplierInvoiceService Service, InventoryDbContext Context, Mock<ISupplierProductSimilaritySearch> SimilaritySearch)
        CreateService(double threshold = DefaultThreshold)
    {
        var context = TestDatabaseFactory.CreateInventoryDbContext();
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync(threshold.ToString(CultureInfo.InvariantCulture));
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
            context,
            similaritySearch);
    }

    private static async Task<Supplier> AddSupplierAsync(InventoryDbContext context)
    {
        var supplier = new Supplier
        {
            RifOrNit = "J-12345678-9",
            NormalizedRifOrNit = "J123456789",
            CommercialName = "Matching Test Supplier",
            NormalizedCommercialName = "MATCHING TEST SUPPLIER"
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
        ProfitMarginWholesale = 10m,
        ProfitPercentage = 20m,
        StockQuantity = 5m
    };

    private static Task<SupplierInvoiceLineDto> StageLineAsync(
        SupplierInvoiceService service,
        int supplierId,
        StageLineDto line,
        bool includeMapping = true)
    {
        var request = new StageSupplierInvoiceRequestDto(
            supplierId,
            null,
            null,
            includeMapping ? CreateMapping() : null,
            new[] { line },
            CurrencyCodes.Usd,
            1m);

        return StageAsync(service, request);
    }

    private static async Task<SupplierInvoiceLineDto> StageAsync(
        SupplierInvoiceService service,
        StageSupplierInvoiceRequestDto request)
    {
        var invoice = await service.StageAsync(request);
        return Assert.Single(invoice.Lines);
    }

    private static SupplierColumnMappingDto CreateMapping() => new(
        "Barcode",
        "SupplierCode",
        "Name",
        "Quantity",
        "UnitCost");
}
