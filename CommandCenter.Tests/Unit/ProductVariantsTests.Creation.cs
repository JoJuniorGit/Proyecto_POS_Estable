using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public partial class ProductVariantsTests
{
    [Fact]
    public async Task AddVariantAsync_InsertsCreatedVariantCleanly_AndPreservesSiblingEdits()
    {
        var parent = CreateVariantCreationParent();
        var sibling = new ProductDto
        {
            Id = 901,
            Name = "Refresco 2L Fresa",
            SKU = "7590001",
            ParentProductId = parent.Id,
            CostPriceUSD = 0.61m,
            ProfitMarginRetail = 28m,
            PriceRetailUSD = 0.79m,
            StockQuantity = 24m,
        };
        var created = new ProductDto
        {
            Id = 902,
            Name = "Refresco 2L Durazno",
            SKU = "7590002",
            ParentProductId = parent.Id,
            CostPriceUSD = 0.61m,
            ProfitMarginRetail = 28m,
            PriceRetailUSD = 0.79m,
        };

        var productService = new Mock<IProductService>();
        productService.Setup(s => s.GetVariantsAsync(parent.Id))
            .ReturnsAsync(new List<ProductDto> { sibling });
        var exchangeRate = new Mock<IExchangeRateService>();
        exchangeRate.SetupGet(s => s.CurrentRate).Returns(36.50m);

        VariantCreationContext? capturedContext = null;
        var dialogService = new Mock<IDialogService>();
        dialogService
            .Setup(s => s.ShowVariantCreationDialogAsync(It.IsAny<VariantCreationContext>()))
            .Callback<VariantCreationContext>(context => capturedContext = context)
            .ReturnsAsync(created);

        var vm = new VariantManagementViewModel(
            productService.Object,
            exchangeRate.Object,
            dialogService.Object,
            parent);
        await vm.LoadVariantsAsync();

        var siblingRow = Assert.Single(vm.Variants);
        siblingRow.Name = "Refresco 2L Fresa Editada";
        Assert.True(siblingRow.IsModified);

        await vm.AddVariantAsync();

        Assert.NotNull(capturedContext);
        Assert.Equal(parent.Id, capturedContext!.ParentProductId);
        Assert.Equal(parent.Name, capturedContext.ParentName);
        Assert.Equal(parent.SKU, capturedContext.ParentSku);
        Assert.Equal(parent.Categories.Select(c => c.Id), capturedContext.CategoryIds);
        Assert.Equal("Bebidas, Refrescos", capturedContext.CategoryDisplay);
        Assert.True(capturedContext.InheritPrices);
        Assert.True(capturedContext.ShareStock);
        Assert.Equal(parent.IsFractional, capturedContext.IsFractional);
        Assert.Equal(parent.UnitOfMeasure, capturedContext.Unit);
        Assert.Equal(parent.CostPriceUSD, capturedContext.ParentCost);
        Assert.Equal(parent.PriceRetailUSD, capturedContext.ParentRetailPrice);
        Assert.Equal(parent.ProfitMarginRetail, capturedContext.ParentRetailMargin);
        Assert.Equal(parent.HasWholesale, capturedContext.ParentHasWholesale);
        Assert.Equal(parent.PriceWholesaleUSD, capturedContext.ParentWholesalePrice);
        Assert.Equal(parent.ProfitMarginWholesale, capturedContext.ParentWholesaleMargin);
        Assert.Equal(parent.MinWholesaleQuantity, capturedContext.ParentMinWholesaleQuantity);
        Assert.Equal(parent.LowStockThreshold, capturedContext.ParentLowStockThreshold);

        Assert.Equal(2, vm.Variants.Count);
        Assert.Same(siblingRow, vm.Variants[0]);
        Assert.Equal("Refresco 2L Fresa Editada", vm.Variants[0].Name);
        Assert.True(vm.Variants[0].IsModified);

        var createdRow = vm.Variants[1];
        Assert.Equal(created.Id, createdRow.Id);
        Assert.Equal(created.Name, createdRow.Name);
        Assert.Equal(created.SKU, createdRow.SKU);
        Assert.False(createdRow.IsModified);

        Assert.True(vm.HasPersistedChanges);
        Assert.Contains("2 variantes cargadas", vm.StatusMessage);
        Assert.Contains("creada y guardada", vm.StatusMessage);
        Assert.True(vm.StatusMessageIsSuccess);
    }

    [Fact]
    public async Task AddVariantAsync_Cancel_DoesNothing()
    {
        var parent = CreateVariantCreationParent();
        var sibling = new ProductDto
        {
            Id = 901,
            Name = "Refresco 2L Fresa",
            SKU = "7590001",
            ParentProductId = parent.Id,
            StockQuantity = 24m,
        };

        var productService = new Mock<IProductService>();
        productService.Setup(s => s.GetVariantsAsync(parent.Id))
            .ReturnsAsync(new List<ProductDto> { sibling });
        var exchangeRate = new Mock<IExchangeRateService>();
        exchangeRate.SetupGet(s => s.CurrentRate).Returns(36.50m);

        var dialogService = new Mock<IDialogService>();
        dialogService
            .Setup(s => s.ShowVariantCreationDialogAsync(It.IsAny<VariantCreationContext>()))
            .ReturnsAsync((ProductDto?)null);

        var vm = new VariantManagementViewModel(
            productService.Object,
            exchangeRate.Object,
            dialogService.Object,
            parent);
        await vm.LoadVariantsAsync();

        await vm.AddVariantAsync();

        Assert.Single(vm.Variants);
        Assert.False(vm.HasPersistedChanges);
        Assert.False(vm.StatusMessageIsSuccess);
        productService.Verify(s => s.CreateAsync(It.IsAny<CreateProductDto>()), Times.Never);
    }

    [Fact]
    public async Task NotifyCatalogRefreshIfNeeded_WithPersistedChanges_SendsSingleCatalogMessage()
    {
        var parent = CreateVariantCreationParent();
        var productService = new Mock<IProductService>();
        productService.Setup(s => s.GetVariantsAsync(parent.Id)).ReturnsAsync(new List<ProductDto>());
        var exchangeRate = new Mock<IExchangeRateService>();
        exchangeRate.SetupGet(s => s.CurrentRate).Returns(36.50m);

        var vm = new VariantManagementViewModel(
            productService.Object,
            exchangeRate.Object,
            Mock.Of<IDialogService>(),
            parent);
        await vm.LoadVariantsAsync();
        vm.HasPersistedChanges = true;

        var recipient = new object();
        var received = 0;
        WeakReferenceMessenger.Default.Register<CatalogUpdatedMessage>(recipient, (_, _) => received++);
        try
        {
            vm.NotifyCatalogRefreshIfNeeded();

            Assert.Equal(1, received);

            // Dispose must stay side-effect free: broadcasting from it would leak into other tests.
            vm.Dispose();
            Assert.Equal(1, received);
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<CatalogUpdatedMessage>(recipient);
        }
    }

    [Fact]
    public async Task NotifyCatalogRefreshIfNeeded_WithoutPersistedChanges_SendsNothing()
    {
        var parent = CreateVariantCreationParent();
        var productService = new Mock<IProductService>();
        productService.Setup(s => s.GetVariantsAsync(parent.Id)).ReturnsAsync(new List<ProductDto>());
        var exchangeRate = new Mock<IExchangeRateService>();
        exchangeRate.SetupGet(s => s.CurrentRate).Returns(36.50m);

        var vm = new VariantManagementViewModel(
            productService.Object,
            exchangeRate.Object,
            Mock.Of<IDialogService>(),
            parent);
        await vm.LoadVariantsAsync();
        vm.HasPersistedChanges = false;

        var recipient = new object();
        var received = 0;
        WeakReferenceMessenger.Default.Register<CatalogUpdatedMessage>(recipient, (_, _) => received++);
        try
        {
            vm.NotifyCatalogRefreshIfNeeded();

            Assert.Equal(0, received);
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<CatalogUpdatedMessage>(recipient);
            vm.Dispose();
        }
    }

    [Fact]
    public async Task AddVariantAsync_WithNoSiblings_UsesSingularCountMessage()
    {
        var parent = CreateVariantCreationParent();
        var created = new ProductDto
        {
            Id = 903,
            Name = "Refresco 2L Lima",
            SKU = "7590003",
            ParentProductId = parent.Id,
        };

        var productService = new Mock<IProductService>();
        productService.Setup(s => s.GetVariantsAsync(parent.Id)).ReturnsAsync(new List<ProductDto>());
        var exchangeRate = new Mock<IExchangeRateService>();
        exchangeRate.SetupGet(s => s.CurrentRate).Returns(36.50m);

        var dialogService = new Mock<IDialogService>();
        dialogService
            .Setup(s => s.ShowVariantCreationDialogAsync(It.IsAny<VariantCreationContext>()))
            .ReturnsAsync(created);

        var vm = new VariantManagementViewModel(
            productService.Object,
            exchangeRate.Object,
            dialogService.Object,
            parent);
        await vm.LoadVariantsAsync();

        await vm.AddVariantAsync();

        Assert.Single(vm.Variants);
        Assert.Contains("1 variante cargada", vm.StatusMessage);
        Assert.Contains("creada y guardada", vm.StatusMessage);
        Assert.DoesNotContain("1 variantes", vm.StatusMessage);
        Assert.True(vm.StatusMessageIsSuccess);
        Assert.True(vm.HasPersistedChanges);
    }

    [Fact]
    public async Task AddVariantAsync_MapsContextUsingParentPriceFallbacks()
    {
        var parent = new ProductDto
        {
            Id = 910,
            Name = "Refresco 2L Sabores",
            SKU = "7590000000910",
            IsGroupHeader = true,
            IsStockShared = false,
            HasIndependentPricing = true,
            CostPriceUSD = 0m,
            Cost = 8m,
            PriceRetailUSD = 0m,
            PriceUSD = 9m,
            ProfitMarginRetail = 0m,
            ProfitPercentage = 12m,
            HasWholesale = false,
            PriceWholesaleUSD = 0m,
            ProfitMarginWholesale = 0m,
            MinWholesaleQuantity = 0m,
            LowStockThreshold = 0m,
        };

        var productService = new Mock<IProductService>();
        productService.Setup(s => s.GetVariantsAsync(parent.Id)).ReturnsAsync(new List<ProductDto>());
        var exchangeRate = new Mock<IExchangeRateService>();
        exchangeRate.SetupGet(s => s.CurrentRate).Returns(36.50m);

        VariantCreationContext? capturedContext = null;
        var dialogService = new Mock<IDialogService>();
        dialogService
            .Setup(s => s.ShowVariantCreationDialogAsync(It.IsAny<VariantCreationContext>()))
            .Callback<VariantCreationContext>(context => capturedContext = context)
            .ReturnsAsync((ProductDto?)null);

        var vm = new VariantManagementViewModel(
            productService.Object,
            exchangeRate.Object,
            dialogService.Object,
            parent);
        await vm.LoadVariantsAsync();

        await vm.AddVariantAsync();

        Assert.NotNull(capturedContext);
        Assert.False(capturedContext!.InheritPrices);
        Assert.False(capturedContext.ShareStock);
        Assert.Equal(8m, capturedContext.ParentCost);
        Assert.Equal(9m, capturedContext.ParentRetailPrice);
        Assert.Equal(12m, capturedContext.ParentRetailMargin);
        Assert.Equal(6m, capturedContext.ParentMinWholesaleQuantity);
        Assert.Empty(capturedContext.CategoryIds);
        Assert.Equal("Sin categoría", capturedContext.CategoryDisplay);
        Assert.False(vm.HasPersistedChanges);
    }

    private static ProductDto CreateVariantCreationParent() => new()
    {
        Id = 900,
        Name = "Refresco 2L Sabores",
        SKU = "7590000000001",
        IsGroupHeader = true,
        IsStockShared = true,
        HasIndependentPricing = false,
        CostPriceUSD = 0.61m,
        PriceRetailUSD = 0.79m,
        ProfitMarginRetail = 28m,
        IsFractional = false,
        UnitOfMeasure = Core.Entities.UnitOfMeasureType.Und,
        HasWholesale = true,
        PriceWholesaleUSD = 0.70m,
        ProfitMarginWholesale = 15m,
        MinWholesaleQuantity = 6m,
        LowStockThreshold = 5m,
        Categories = new List<CategoryRefDto>
        {
            new(1, "Bebidas"),
            new(2, "Refrescos"),
        },
    };
}
