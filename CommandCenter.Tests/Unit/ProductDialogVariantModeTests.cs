using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Frente 1: el editor de producto en modo "creación de variante" hereda del padre (precios,
/// stock, unidad y categorías), persiste de inmediato con <see cref="IProductService.CreateAsync"/>
/// y mantiene el diálogo abierto con un error inline cuando la creación falla. El modo normal
/// (crear/editar) conserva su contrato: solo publica <c>ResultProduct</c>.
/// </summary>
public class ProductDialogVariantModeTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task VariantMode_AppliesParentPoliciesAndPrefillsInheritedValues(bool inheritPrices, bool shareStock)
    {
        var productService = CreateProductService();
        var context = CreateContext(inheritPrices, shareStock);
        var vm = CreateViewModel(productService, context);
        await vm.LoadMetadataAsync();

        Assert.True(vm.IsVariantMode);
        Assert.Equal("Nueva variante", vm.DialogTitle);
        Assert.Equal(!inheritPrices, vm.CanEditPricing);
        Assert.Equal(!inheritPrices && context.ParentHasWholesale, vm.CanEditWholesale);
        Assert.Equal(!inheritPrices, vm.ShowPricingInputs);
        Assert.Equal(inheritPrices, vm.ShowVariantInheritedPriceCard);
        if (inheritPrices)
        {
            Assert.Equal(438m, vm.VariantInheritedRetailBsS);
            Assert.Equal(401.50m, vm.VariantInheritedWholesaleBsS);
        }
        Assert.Equal(!shareStock, vm.ShowStockInputs);
        Assert.Equal(shareStock, vm.ShowVariantSharedStockNotice);
        Assert.False(vm.CanEditFractional);
        Assert.False(vm.CanEditCategories);
        Assert.False(vm.ShowParentConfigurationControls);
        Assert.False(vm.ShowManageVariantsButton);

        Assert.Equal(context.ParentCost, vm.CostPriceUSD);
        Assert.Equal(context.ParentRetailMargin, vm.ProfitMarginRetail);
        Assert.Equal(context.ParentRetailPrice, vm.PriceRetailUSD);
        Assert.Equal(context.ParentHasWholesale, vm.HasWholesale);
        Assert.Equal(context.ParentWholesaleMargin, vm.ProfitMarginWholesale);
        Assert.Equal(context.ParentWholesalePrice, vm.PriceWholesaleUSD);
        Assert.Equal(context.ParentMinWholesaleQuantity, vm.MinWholesaleQuantity);
        Assert.Equal(context.IsFractional, vm.IsFractional);
        Assert.Equal(context.Unit, vm.UnitOfMeasureType);
        Assert.Equal(context.ParentLowStockThreshold, vm.LowStockThreshold);
        Assert.Equal(0m, vm.StockQuantity);
        Assert.Equal(context.CategoryIds, vm.ResultProduct.CategoryIds);
        Assert.Equal($"Variante de: {context.ParentName} · SKU {context.ParentSku}", vm.VariantContextDisplay);
    }

    [Fact]
    public async Task VariantMode_SaveAsync_CreatesVariantImmediatelyAndClosesWithSuccess()
    {
        var productService = CreateProductService();
        var context = CreateContext(inheritPrices: false, shareStock: false);
        var created = new ProductDto { Id = 99, Name = "Harina Integral", SKU = "HAR-INT" };
        CreateProductDto? captured = null;
        productService
            .Setup(s => s.CreateAsync(It.IsAny<CreateProductDto>()))
            .Callback<CreateProductDto>(dto => captured = dto)
            .ReturnsAsync(created);

        using var vm = CreateViewModel(productService, context);
        await vm.LoadMetadataAsync();
        vm.Name = "Harina Integral";
        vm.Sku = "HAR-INT";

        bool? closedWith = null;
        vm.RequestClose = result => closedWith = result;

        await vm.SaveCommand.ExecuteAsync(null);

        productService.Verify(s => s.CreateAsync(It.IsAny<CreateProductDto>()), Times.Once);
        Assert.Same(created, vm.CreatedVariant);
        Assert.True(closedWith);
        Assert.False(vm.IsCreatingVariant);
        Assert.False(vm.HasVariantCreationError);

        Assert.NotNull(captured);
        Assert.Equal(context.ParentProductId, captured!.ParentProductId);
        Assert.False(captured.IsGroupHeader);
        Assert.False(captured.IsStockShared);
        Assert.False(captured.HasIndependentPricing);
        Assert.Equal(context.CategoryIds, captured.CategoryIds);
        Assert.Equal(context.IsFractional, captured.IsFractional);
        Assert.Equal(context.Unit, captured.UnitOfMeasure);
        Assert.Equal(0m, captured.StockQuantity);
        Assert.Equal(context.ParentLowStockThreshold, captured.LowStockThreshold);
    }

    [Fact]
    public async Task VariantMode_WhileCreateIsPending_ShowsProgressAndDisablesSave()
    {
        var productService = CreateProductService();
        var context = CreateContext(inheritPrices: false, shareStock: false);
        var created = new ProductDto { Id = 99, Name = "Harina Integral", SKU = "HAR-INT" };
        var pending = new TaskCompletionSource<ProductDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        productService
            .Setup(s => s.CreateAsync(It.IsAny<CreateProductDto>()))
            .Returns(pending.Task);

        using var vm = CreateViewModel(productService, context);
        await vm.LoadMetadataAsync();
        vm.Name = "Harina Integral";
        vm.Sku = "HAR-INT";

        bool? closedWith = null;
        vm.RequestClose = result => closedWith = result;

        var execution = vm.SaveCommand.ExecuteAsync(null);
        var spins = 0;
        while (!vm.IsCreatingVariant && spins++ < 100)
        {
            await Task.Delay(10);
        }

        Assert.True(vm.IsCreatingVariant);
        Assert.Equal("Creando...", vm.SaveButtonText);
        Assert.False(vm.CanSave);
        Assert.Null(vm.CreatedVariant);
        Assert.Null(closedWith);

        pending.SetResult(created);
        await execution;

        Assert.Same(created, vm.CreatedVariant);
        Assert.True(closedWith);
        Assert.False(vm.IsCreatingVariant);
        Assert.Equal("Crear variante", vm.SaveButtonText);
        Assert.True(vm.CanSave);
    }

    [Fact]
    public async Task VariantMode_WhenSharedStock_CreatesVariantWithZeroThresholdAndStock()
    {
        var productService = CreateProductService();
        var context = CreateContext(inheritPrices: true, shareStock: true);
        CreateProductDto? captured = null;
        productService
            .Setup(s => s.CreateAsync(It.IsAny<CreateProductDto>()))
            .Callback<CreateProductDto>(dto => captured = dto)
            .ReturnsAsync(new ProductDto { Id = 100 });

        using var vm = CreateViewModel(productService, context);
        await vm.LoadMetadataAsync();
        vm.Name = "Harina Integral";
        vm.Sku = "HAR-INT";

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(0m, captured!.StockQuantity);
        Assert.Equal(0m, captured.LowStockThreshold);
    }

    [Fact]
    public async Task VariantMode_WhenCreateFails_KeepsDialogOpenAndShowsInlineError()
    {
        var productService = CreateProductService();
        var context = CreateContext(inheritPrices: true, shareStock: false);
        productService
            .Setup(s => s.CreateAsync(It.IsAny<CreateProductDto>()))
            .ThrowsAsync(new Exception("El SKU ya existe en el catálogo."));

        using var vm = CreateViewModel(productService, context);
        await vm.LoadMetadataAsync();
        vm.Name = "Harina Integral";
        vm.Sku = "HAR-INT";

        bool closed = false;
        vm.RequestClose = _ => closed = true;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.False(closed);
        Assert.True(vm.HasVariantCreationError);
        Assert.Equal("El SKU ya existe en el catálogo.", vm.VariantCreationError);
        Assert.Equal("Harina Integral", vm.Name);
        Assert.Equal("HAR-INT", vm.Sku);
        Assert.False(vm.IsCreatingVariant);
        Assert.Null(vm.CreatedVariant);
    }

    [Fact]
    public async Task NormalCreateMode_SaveAsync_StillOnlyPublishesResultProduct()
    {
        var productService = CreateProductService();
        using var vm = CreateViewModel(productService, variantContext: null);
        await vm.LoadMetadataAsync();
        vm.Name = "Producto Normal";
        vm.Sku = "NORMAL-1";

        bool? closedWith = null;
        vm.RequestClose = result => closedWith = result;

        await vm.SaveCommand.ExecuteAsync(null);

        productService.Verify(s => s.CreateAsync(It.IsAny<CreateProductDto>()), Times.Never);
        Assert.False(vm.IsVariantMode);
        Assert.Equal("Guardar", vm.SaveButtonText);
        Assert.True(closedWith);
        Assert.Null(vm.CreatedVariant);
    }

    private static VariantCreationContext CreateContext(bool inheritPrices, bool shareStock) => new()
    {
        ParentProductId = 42,
        ParentName = "Harina P.A.N.",
        ParentSku = "HAR-001",
        CategoryIds = new[] { 2, 3 },
        CategoryDisplay = "Alimentos > Harina, Bebidas",
        IsFractional = true,
        Unit = UnitOfMeasureType.Kg,
        InheritPrices = inheritPrices,
        ShareStock = shareStock,
        ParentCost = 10m,
        ParentRetailPrice = 12m,
        ParentWholesalePrice = 11m,
        ParentRetailMargin = 20m,
        ParentWholesaleMargin = 10m,
        ParentHasWholesale = true,
        ParentMinWholesaleQuantity = 7m,
        ParentLowStockThreshold = 4m,
    };

    private static Mock<IProductService> CreateProductService()
    {
        var productService = new Mock<IProductService>();
        productService.Setup(s => s.GetParentsAsync()).ReturnsAsync(new List<ProductDto>());
        productService.Setup(s => s.GetQuickInfoAsync(It.IsAny<string>())).ReturnsAsync((ProductQuickInfoDto?)null);
        return productService;
    }

    private static ProductDialogViewModel CreateViewModel(
        Mock<IProductService> productService,
        VariantCreationContext? variantContext,
        decimal rate = 36.50m)
    {
        var exchangeRate = new Mock<IExchangeRateService>();
        exchangeRate.Setup(e => e.CurrentRate).Returns(rate);
        return new ProductDialogViewModel(
            productService.Object,
            exchangeRate.Object,
            product: null,
            userSession: null,
            dialogService: null,
            dispatcherInvoker: null,
            settingsService: null,
            variantContext: variantContext);
    }
}
