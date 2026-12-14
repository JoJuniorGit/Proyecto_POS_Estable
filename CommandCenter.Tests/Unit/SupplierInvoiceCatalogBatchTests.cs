using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Inventory.Module.Services.Ocr;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public sealed class SupplierInvoiceCatalogBatchTests
{
    [Fact]
    public async Task GetCatalogProductsByIdsAsync_DeduplicatesPreservesOrderOmitsMissingAndMatchesSingleGet()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        await using var connectionScope = connection;
        await using var contextScope = context;

        var catBeverages = new Category { Name = "Bebidas", NormalizedName = "BEBIDAS" };
        var catFood = new Category { Name = "Alimentos", NormalizedName = "ALIMENTOS" };
        context.Categories.AddRange(catBeverages, catFood);

        var parentGroup = new Product
        {
            Name = "Refresco Familiar",
            SKU = "GRP-REF",
            IsGroupHeader = true,
            IsStockShared = true,
            StockQuantity = 24m,
            CostPriceUSD = 1.25m,
            ProfitMarginRetail = 30m,
            ProfitMarginWholesale = 15m,
            PriceUSD = 1.63m,
            PriceRetailUSD = 1.63m,
            PriceWholesaleUSD = 1.44m,
            PriceBsS = 60.00m,
            RoundingRuleUsd = RoundingRuleType.UsdPsychological,
            RoundingRuleCashBs = RoundingRuleType.ExactMath
        };
        context.Products.Add(parentGroup);
        await context.SaveChangesAsync();

        var variantProduct = new Product
        {
            Name = "Refresco Cola 2L",
            SKU = "7591000001011",
            ParentProductId = parentGroup.Id,
            ConversionFactor = 1m,
            CostPriceUSD = 1.50m,
            Cost = 1.50m,
            ProfitMarginRetail = 30m,
            ProfitMarginWholesale = 15m,
            ProfitPercentage = 30m,
            PriceUSD = 1.95m,
            PriceRetailUSD = 1.95m,
            PriceWholesaleUSD = 1.73m,
            PriceBsS = 71.50m,
            HasWholesale = true,
            MinWholesaleQuantity = 6m,
            StockQuantity = 10m
        };
        var deletedProduct = new Product
        {
            Name = "Harina Descontinuada",
            SKU = "7591000002025",
            CostPriceUSD = 0.85m,
            ProfitMarginRetail = 25m,
            PriceUSD = 1.06m,
            PriceRetailUSD = 1.06m,
            PriceBsS = 38.90m,
            IsActive = false,
            IsDeleted = true
        };
        context.Products.AddRange(variantProduct, deletedProduct);
        await context.SaveChangesAsync();

        context.ProductCategories.AddRange(
            new ProductCategory { ProductId = variantProduct.Id, CategoryId = catBeverages.Id },
            new ProductCategory { ProductId = variantProduct.Id, CategoryId = catFood.Id });
        await context.SaveChangesAsync();

        var service = CreateBackendService(context);
        var inventoryService = new InventoryService(context);

        var batchResult = await service.GetCatalogProductsByIdsAsync(
            new[] { 0, -4, variantProduct.Id, parentGroup.Id, 99999, variantProduct.Id, deletedProduct.Id, parentGroup.Id });

        Assert.Equal(
            new[] { variantProduct.Id, parentGroup.Id, deletedProduct.Id },
            batchResult.Select(p => p.Id));

        foreach (var batchDto in batchResult)
        {
            var singleDto = await inventoryService.GetProductDtoByIdAsync(batchDto.Id);
            Assert.NotNull(singleDto);
            AssertProductDtoMatches(singleDto!, batchDto);
        }
    }

    [Fact]
    public async Task GetCatalogProductsByIdsAsync_WithEmptyOrNonPositiveIds_ReturnsEmpty()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        await using var connectionScope = connection;
        await using var contextScope = context;

        var service = CreateBackendService(context);

        Assert.Empty(await service.GetCatalogProductsByIdsAsync(Array.Empty<int>()));
        Assert.Empty(await service.GetCatalogProductsByIdsAsync(new[] { 0, -1, -50 }));
    }

    [Fact]
    public async Task GetCatalogProductsByIdsAsync_EnforcesMax200DistinctPositiveIds()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        await using var connectionScope = connection;
        await using var contextScope = context;

        var service = CreateBackendService(context);

        var twoHundredUniqueWithDuplicates = Enumerable.Range(1, 200)
            .Concat(new[] { 1, 2, 0, -1 })
            .ToArray();
        var okResult = await service.GetCatalogProductsByIdsAsync(twoHundredUniqueWithDuplicates);
        Assert.Empty(okResult);

        var twoHundredAndOneUnique = Enumerable.Range(1, 201).ToArray();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.GetCatalogProductsByIdsAsync(twoHundredAndOneUnique));
    }

    [Fact]
    public async Task GetCatalogProductsBatchAsync_WhenRequestOrProductIdsNull_ReturnsBadRequestProblemDetails()
    {
        var serviceMock = new Mock<ISupplierInvoiceService>(MockBehavior.Strict);
        var controller = CreateController(serviceMock.Object);

        var nullRequestResult = await controller.GetCatalogProductsBatchAsync(null);
        var nullIdsResult = await controller.GetCatalogProductsBatchAsync(new BatchCatalogProductsRequestDto(null!));

        var badNullRequest = Assert.IsType<BadRequestObjectResult>(nullRequestResult.Result);
        var badNullIds = Assert.IsType<BadRequestObjectResult>(nullIdsResult.Result);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ProblemDetails>(badNullRequest.Value).Status);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ProblemDetails>(badNullIds.Value).Status);
        serviceMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetCatalogProductsBatchAsync_WhenDistinctPositiveIdsExceed200_ReturnsBadRequestProblemDetails()
    {
        var serviceMock = new Mock<ISupplierInvoiceService>(MockBehavior.Strict);
        var controller = CreateController(serviceMock.Object);
        var tooManyIds = Enumerable.Range(1, 201).ToArray();

        var result = await controller.GetCatalogProductsBatchAsync(new BatchCatalogProductsRequestDto(tooManyIds));

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        var problem = Assert.IsType<ProblemDetails>(badRequest.Value);
        Assert.Equal(StatusCodes.Status400BadRequest, problem.Status);
        serviceMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetCatalogProductsBatchAsync_WhenServiceThrowsArgumentException_ReturnsBadRequestProblemDetails()
    {
        var serviceMock = new Mock<ISupplierInvoiceService>();
        serviceMock
            .Setup(s => s.GetCatalogProductsByIdsAsync(It.IsAny<IReadOnlyList<int>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("Invalid batch"));
        var controller = CreateController(serviceMock.Object);

        var result = await controller.GetCatalogProductsBatchAsync(new BatchCatalogProductsRequestDto(new[] { 1, 2 }));

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ProblemDetails>(badRequest.Value).Status);
    }

    [Fact]
    public async Task GetCatalogProductsBatchAsync_WithValidIds_ReturnsOkFromService()
    {
        var expected = new[]
        {
            new ProductDto { Id = 2, SKU = "SKU-2", Name = "Producto 2", CostPriceUSD = 4.50m },
            new ProductDto { Id = 1, SKU = "SKU-1", Name = "Producto 1", CostPriceUSD = 2.25m }
        };
        var inputIds = new[] { 2, 1, 99 };
        var serviceMock = new Mock<ISupplierInvoiceService>();
        serviceMock
            .Setup(s => s.GetCatalogProductsByIdsAsync(inputIds, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);
        var controller = CreateController(serviceMock.Object);

        var result = await controller.GetCatalogProductsBatchAsync(new BatchCatalogProductsRequestDto(inputIds));

        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsAssignableFrom<IReadOnlyList<ProductDto>>(okResult.Value);
        Assert.Equal(new[] { 2, 1 }, payload.Select(p => p.Id));
        serviceMock.Verify(
            s => s.GetCatalogProductsByIdsAsync(inputIds, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void SupplierInvoicesController_EnforcesAdminAndManagerAuthorization()
    {
        var authorize = typeof(SupplierInvoicesController).GetCustomAttribute<AuthorizeAttribute>();

        Assert.NotNull(authorize);
        Assert.Equal("Admin,Manager", authorize!.Roles);
    }

    private static SupplierInvoiceService CreateBackendService(InventoryDbContext context) =>
        new(
            context,
            Mock.Of<ISystemSettingsService>(),
            Mock.Of<ISupplierProductSimilaritySearch>(),
            Mock.Of<ICurrentUserService>(),
            Mock.Of<IProductManagementService>());

    private static SupplierInvoicesController CreateController(ISupplierInvoiceService service) =>
        new(
            service,
            Mock.Of<IOcrExtractionService>(),
            Mock.Of<ICurrentUserService>());

    private static void AssertProductDtoMatches(ProductDto expected, ProductDto actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.SKU, actual.SKU);
        Assert.Equal(expected.Description, actual.Description);
        Assert.Equal(expected.PriceUSD, actual.PriceUSD);
        Assert.Equal(expected.PriceRetailUSD, actual.PriceRetailUSD);
        Assert.Equal(expected.PriceWholesaleUSD, actual.PriceWholesaleUSD);
        Assert.Equal(expected.CostPriceUSD, actual.CostPriceUSD);
        Assert.Equal(expected.ProfitMarginRetail, actual.ProfitMarginRetail);
        Assert.Equal(expected.ProfitMarginWholesale, actual.ProfitMarginWholesale);
        Assert.Equal(expected.MinWholesaleQuantity, actual.MinWholesaleQuantity);
        Assert.Equal(expected.HasWholesale, actual.HasWholesale);
        Assert.Equal(expected.IsFractional, actual.IsFractional);
        Assert.Equal(expected.PriceBsS, actual.PriceBsS);
        Assert.Equal(expected.Cost, actual.Cost);
        Assert.Equal(expected.StockQuantity, actual.StockQuantity);
        Assert.Equal(expected.ProfitPercentage, actual.ProfitPercentage);
        Assert.Equal(expected.UnitOfMeasure, actual.UnitOfMeasure);
        Assert.Equal(expected.LowStockThreshold, actual.LowStockThreshold);
        Assert.Equal(expected.IsCashAdvance, actual.IsCashAdvance);
        Assert.Equal(expected.IsActive, actual.IsActive);
        Assert.Equal(expected.IsDeleted, actual.IsDeleted);
        Assert.Equal(expected.ParentProductId, actual.ParentProductId);
        Assert.Equal(expected.ParentIsStockShared, actual.ParentIsStockShared);
        Assert.Equal(expected.IsGroupHeader, actual.IsGroupHeader);
        Assert.Equal(expected.IsStockShared, actual.IsStockShared);
        Assert.Equal(expected.HasIndependentPricing, actual.HasIndependentPricing);
        Assert.Equal(expected.ConversionFactor, actual.ConversionFactor);
        Assert.Equal(expected.GroupKey, actual.GroupKey);
        Assert.Equal(expected.RoundingRuleUsd, actual.RoundingRuleUsd);
        Assert.Equal(expected.RoundingRuleCashBs, actual.RoundingRuleCashBs);
        Assert.Equal(expected.VariantCount, actual.VariantCount);
        Assert.Equal(expected.ConsolidatedStock, actual.ConsolidatedStock);
        Assert.Equal(expected.EffectivePriceBsS, actual.EffectivePriceBsS);
        Assert.Equal(expected.EffectiveWholesalePriceBsS, actual.EffectiveWholesalePriceBsS);
        Assert.Equal(expected.Categories, actual.Categories);
        Assert.Equal(
            expected.Variants?.Select(v => v.Id).ToArray() ?? Array.Empty<int>(),
            actual.Variants?.Select(v => v.Id).ToArray() ?? Array.Empty<int>());
    }
}
