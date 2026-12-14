using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 8.179-T2 (S3): tarjeta "Categorías" del diálogo de producto — árbol aplanado, preselección al
/// editar, envío de la lista completa (reemplazo) y refresco tras la gestión preservando selección.
/// </summary>
public class ProductDialogCategoriesTests
{
    [Fact]
    public async Task EditProduct_PreselectsAssignedCategories_AndFlattensTreeWithPathAndDepth()
    {
        var fixture = CreateFixture();
        var product = CreateProductWithCategories(2);

        var vm = CreateViewModel(fixture, product);
        await vm.CategoriesLoadTask;

        Assert.Equal(new[] { 1, 2, 3 }, vm.CategoryOptions.Select(o => o.Id));
        var milky = vm.CategoryOptions.Single(o => o.Id == 2);
        Assert.Equal(1, milky.Depth);
        Assert.Equal("Alimentos > Lácteos", milky.Path);
        Assert.True(milky.IsSelected);
        Assert.False(vm.CategoryOptions.Single(o => o.Id == 1).IsSelected);
        Assert.Equal(1, vm.SelectedCategoriesCount);
        Assert.Equal(new[] { 2 }, vm.ResultProduct.CategoryIds);
    }

    [Fact]
    public async Task EditProduct_UnselectAll_SavesEmptyCategoryListForReplacement()
    {
        var fixture = CreateFixture();
        var vm = CreateViewModel(fixture, CreateProductWithCategories(2));
        await vm.CategoriesLoadTask;

        bool closed = false;
        vm.RequestClose = _ => closed = true;

        vm.CategoryOptions.Single(o => o.Id == 2).IsSelected = false;
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.True(closed);
        Assert.NotNull(vm.ResultProduct.CategoryIds);
        Assert.Empty(vm.ResultProduct.CategoryIds!);

        var update = ProductClientMapping.ToUpdateProductDto(vm.ResultProduct, vm.ResultProductId);
        Assert.NotNull(update.CategoryIds);
        Assert.Empty(update.CategoryIds!);
    }

    [Fact]
    public async Task EditProduct_SelectAdditionalCategory_SavesCompleteReplacementList()
    {
        var fixture = CreateFixture();
        var vm = CreateViewModel(fixture, CreateProductWithCategories(2));
        await vm.CategoriesLoadTask;

        vm.CategoryOptions.Single(o => o.Id == 3).IsSelected = true;
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(new[] { 2, 3 }, vm.ResultProduct.CategoryIds);
        var update = ProductClientMapping.ToUpdateProductDto(vm.ResultProduct, vm.ResultProductId);
        Assert.Equal(new[] { 2, 3 }, update.CategoryIds);
    }

    [Fact]
    public async Task ManageCategories_WhenDialogReportsChanges_RefreshesTreePreservingSelectionById()
    {
        var fixture = CreateFixture();
        var vm = CreateViewModel(fixture, CreateProductWithCategories(2));
        await vm.CategoriesLoadTask;

        // La gestión renombra la categoría seleccionada y agrega una raíz nueva.
        fixture.Categories
            .Setup(s => s.GetCategoriesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<CategoryDto>
            {
                new(1, "Alimentos", null, 0, "Alimentos"),
                new(2, "Lácteos y Cremería", 1, 1, "Alimentos > Lácteos y Cremería"),
                new(3, "Bebidas", null, 0, "Bebidas"),
                new(4, "Limpieza", null, 0, "Limpieza"),
            });
        fixture.Dialog
            .Setup(d => d.ShowCategoryManagementDialog(It.IsAny<CategoryManagementDialogViewModel>()))
            .Returns(true);

        await vm.ManageCategoriesCommand.ExecuteAsync(null);

        var renamed = vm.CategoryOptions.Single(o => o.Id == 2);
        Assert.Equal("Lácteos y Cremería", renamed.Name);
        Assert.True(renamed.IsSelected);
        Assert.Equal(1, vm.SelectedCategoriesCount);
        Assert.Equal(new[] { 2 }, vm.ResultProduct.CategoryIds);
        Assert.Contains(vm.CategoryOptions, o => o.Id == 4);
        fixture.Categories.Verify(s => s.GetCategoriesAsync(It.IsAny<CancellationToken>()), Times.AtLeast(2));
    }

    [Theory]
    [InlineData(0, "0 seleccionadas")]
    [InlineData(1, "1 seleccionada")]
    [InlineData(2, "2 seleccionadas")]
    public async Task SelectedCategoriesLabel_UsesSingularOnlyForOneCategory(int selectedCount, string expected)
    {
        var fixture = CreateFixture();
        var vm = CreateViewModel(fixture, CreateProductWithCategories(Enumerable.Range(1, selectedCount).ToArray()));
        await vm.CategoriesLoadTask;

        Assert.Equal(expected, vm.SelectedCategoriesLabel);
    }

    [Fact]
    public async Task LoadCategories_WhenServerFails_KeepsUpdatePayloadUntouched()
    {
        // Sin árbol no se pisa la asignación del servidor: CategoryIds null = "no tocar".
        var fixture = CreateFixture();
        fixture.Categories
            .Setup(s => s.GetCategoriesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("Connection refused"));
        var vm = CreateViewModel(fixture, CreateProductWithCategories(2));
        await vm.CategoriesLoadTask;

        Assert.True(vm.HasCategoriesError);
        Assert.Null(vm.ResultProduct.CategoryIds);
    }

    private static ProductDto CreateProductWithCategories(params int[] categoryIds) => new()
    {
        Id = 7,
        Name = "Queso Blanco",
        SKU = "QUE-001",
        Categories = categoryIds.Select(id => new CategoryRefDto(id, $"Cat-{id}")).ToList(),
    };

    private static List<CategoryDto> SampleTree() => new()
    {
        new CategoryDto(1, "Alimentos", null, 0, "Alimentos"),
        new CategoryDto(2, "Lácteos", 1, 1, "Alimentos > Lácteos"),
        new CategoryDto(3, "Bebidas", null, 0, "Bebidas"),
    };

    private sealed record Fixture(
        Mock<IProductService> ProductService,
        Mock<IExchangeRateService> ExchangeRate,
        Mock<ICategoryService> Categories,
        Mock<IDialogService> Dialog);

    private static Fixture CreateFixture()
    {
        var productService = new Mock<IProductService>();
        productService.Setup(s => s.GetParentsAsync()).ReturnsAsync(new List<ProductDto>());
        productService.Setup(s => s.GetQuickInfoAsync(It.IsAny<string>())).ReturnsAsync((ProductQuickInfoDto?)null);

        var exchangeRate = new Mock<IExchangeRateService>();
        exchangeRate.Setup(e => e.CurrentRate).Returns(36.50m);

        var categories = new Mock<ICategoryService>();
        categories.Setup(s => s.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(SampleTree());

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCategoryManagementDialog(It.IsAny<CategoryManagementDialogViewModel>())).Returns(false);

        return new Fixture(productService, exchangeRate, categories, dialog);
    }

    private static ProductDialogViewModel CreateViewModel(Fixture fixture, ProductDto? product)
    {
        var vm = new ProductDialogViewModel(
            fixture.ProductService.Object,
            fixture.ExchangeRate.Object,
            product,
            userSession: null,
            dialogService: fixture.Dialog.Object)
        {
            // WpfDialogService adjunta el cliente antes de mostrar el diálogo; el setter inicia la carga.
            CategoryClient = fixture.Categories.Object,
        };
        return vm;
    }
}

/// <summary>
/// V0.15 (S1): explorador de categorías a ancho completo — carga del árbol, buscador, contador con
/// pluralización exacta, cableado de los modales Crear/Editar vía <see cref="IDialogService"/> y
/// refresco del árbol tras cada mutación (incluido el 409 de borrado bloqueado).
/// </summary>
public class CategoryManagementDialogViewModelTests
{
    [Fact]
    public async Task Load_BuildsTreeAndPluralizesCountAndStatus()
    {
        var vm = CreateViewModel(SampleTree());
        await vm.LoadTask;

        Assert.Equal(new[] { 1, 2, 3 }, vm.Categories.Select(c => c.Id));
        Assert.Equal(3, vm.TotalCategoryCount);
        Assert.Equal("3 categorías", vm.CategoryCountText);
        Assert.Equal("3 categorías en el catálogo.", vm.StatusMessage);
        Assert.False(vm.IsEmpty);
        Assert.False(vm.IsFilterEmpty);
    }

    [Fact]
    public async Task Load_WithSingleCategory_UsesSingularCountAndStatus()
    {
        var vm = CreateViewModel(new List<CategoryDto>
        {
            new(5, "Bebidas", null, 0, "Bebidas"),
        });
        await vm.LoadTask;

        Assert.Equal("1 categoría", vm.CategoryCountText);
        Assert.Equal("1 categoría en el catálogo.", vm.StatusMessage);
        Assert.False(vm.IsEmpty);
    }

    [Fact]
    public async Task Load_WithoutCategories_FlagsEmptyState()
    {
        var vm = CreateViewModel(new List<CategoryDto>());
        await vm.LoadTask;

        Assert.True(vm.IsEmpty);
        Assert.False(vm.IsFilterEmpty);
        Assert.Equal("0 categorías", vm.CategoryCountText);
        Assert.Equal("No hay categorías registradas; cree la primera.", vm.StatusMessage);
    }

    [Fact]
    public async Task SearchText_FiltersByNameOrPath_KeepingTotalCountAndSelection()
    {
        var vm = CreateViewModel(SampleTree());
        await vm.LoadTask;

        vm.SelectedCategory = vm.Categories.Single(c => c.Id == 2);
        vm.SearchText = "láct";
        Assert.Equal(new[] { 2 }, vm.Categories.Select(c => c.Id));
        Assert.Equal(2, vm.SelectedCategory?.Id);
        Assert.Equal(3, vm.TotalCategoryCount);
        Assert.Equal("3 categorías", vm.CategoryCountText);
        Assert.False(vm.IsFilterEmpty);

        // La ruta del hijo también participa del filtro.
        vm.SearchText = "alimentos";
        Assert.Equal(new[] { 1, 2 }, vm.Categories.Select(c => c.Id));

        vm.SearchText = "no-existe";
        Assert.Empty(vm.Categories);
        Assert.True(vm.IsFilterEmpty);
        Assert.Null(vm.SelectedCategory);

        vm.SearchText = string.Empty;
        Assert.Equal(new[] { 1, 2, 3 }, vm.Categories.Select(c => c.Id));
        Assert.False(vm.IsFilterEmpty);
    }

    [Fact]
    public async Task NewCategory_WhenDialogCreates_ReloadsAndReportsExactStatus()
    {
        var categories = SampleTree();
        var created = new CategoryDto(9, "Limpieza", null, 0, "Limpieza");
        CreateCategoryDialogViewModel? captured = null;
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCreateCategoryDialog(It.IsAny<CreateCategoryDialogViewModel>()))
            .Callback<CreateCategoryDialogViewModel>(vm => captured = vm)
            .Returns(() =>
            {
                categories.Add(created);
                return created;
            });
        var vm = CreateViewModel(categories, dialog.Object);
        await vm.LoadTask;

        await vm.NewCategoryCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.False(captured!.IsSubcategory);
        Assert.Equal(0, captured.SelectedParent?.Id);
        Assert.True(vm.HasChanges);
        Assert.Equal("Categoría «Limpieza» creada.", vm.StatusMessage);
        Assert.True(vm.StatusIsSuccess);
        Assert.Equal(4, vm.TotalCategoryCount);
        Assert.Equal(9, vm.SelectedCategory?.Id);
        Assert.Contains(vm.Categories, c => c.Id == 9);
    }

    [Fact]
    public async Task AddSubcategory_PassesParentPreselectedToCreateDialog()
    {
        var categories = SampleTree();
        CreateCategoryDialogViewModel? captured = null;
        var created = new CategoryDto(10, "Quesos", 1, 1, "Alimentos > Quesos");
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCreateCategoryDialog(It.IsAny<CreateCategoryDialogViewModel>()))
            .Callback<CreateCategoryDialogViewModel>(vm => captured = vm)
            .Returns(() =>
            {
                categories.Add(created);
                return created;
            });
        var vm = CreateViewModel(categories, dialog.Object);
        await vm.LoadTask;

        await vm.AddSubcategoryCommand.ExecuteAsync(vm.Categories.Single(c => c.Id == 1));

        Assert.NotNull(captured);
        Assert.True(captured!.IsSubcategory);
        Assert.Equal(1, captured.SelectedParent?.Id);
        Assert.Equal("Categoría «Quesos» creada.", vm.StatusMessage);
        Assert.Equal(10, vm.SelectedCategory?.Id);
    }

    [Fact]
    public async Task EditCategory_WhenDialogSaves_ReloadsAndReportsExactStatus()
    {
        var categories = SampleTree();
        var updated = new CategoryDto(2, "Lácteos y Cremería", 1, 1, "Alimentos > Lácteos y Cremería");
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowEditCategoryDialog(It.IsAny<EditCategoryDialogViewModel>()))
            .Returns(() =>
            {
                categories[1] = updated;
                return new CategoryEditResult(updated, false);
            });
        var vm = CreateViewModel(categories, dialog.Object);
        await vm.LoadTask;

        await vm.EditCategoryCommand.ExecuteAsync(vm.Categories.Single(c => c.Id == 2));

        Assert.True(vm.HasChanges);
        Assert.Equal("Cambios guardados en «Lácteos y Cremería».", vm.StatusMessage);
        Assert.True(vm.StatusIsSuccess);
        Assert.Equal(2, vm.SelectedCategory?.Id);
        Assert.Equal("Lácteos y Cremería", vm.Categories.Single(c => c.Id == 2).Name);
    }

    [Fact]
    public async Task EditCategory_WhenDialogDeletes_ReloadsAndReportsDeletedStatus()
    {
        var categories = SampleTree();
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowEditCategoryDialog(It.IsAny<EditCategoryDialogViewModel>()))
            .Returns(() =>
            {
                categories.RemoveAll(c => c.Id == 3);
                return new CategoryEditResult(null, true);
            });
        var vm = CreateViewModel(categories, dialog.Object);
        await vm.LoadTask;

        await vm.EditCategoryCommand.ExecuteAsync(vm.Categories.Single(c => c.Id == 3));

        Assert.True(vm.HasChanges);
        Assert.Equal("Categoría eliminada.", vm.StatusMessage);
        Assert.True(vm.StatusIsSuccess);
        Assert.DoesNotContain(vm.Categories, c => c.Id == 3);
        Assert.Null(vm.SelectedCategory);
    }

    [Fact]
    public async Task DeleteCategory_WhenConfirmedAndAccepted_ReloadsAndReportsChanges()
    {
        var categories = SampleTree();
        var service = new Mock<ICategoryService>();
        service.Setup(s => s.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => categories);
        service.Setup(s => s.DeleteAsync(3, It.IsAny<CancellationToken>()))
            .Callback(() => categories.RemoveAll(c => c.Id == 3))
            .Returns(Task.CompletedTask);
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        var vm = new CategoryManagementDialogViewModel(service.Object, dialog.Object);
        await vm.LoadTask;
        var target = vm.Categories.Single(c => c.Id == 3);
        vm.SelectedCategory = target;

        await vm.DeleteCategoryCommand.ExecuteAsync(target);

        Assert.True(vm.HasChanges);
        Assert.Equal(string.Empty, vm.ErrorMessage);
        Assert.Equal("Categoría eliminada.", vm.StatusMessage);
        Assert.True(vm.StatusIsSuccess);
        Assert.Null(vm.SelectedCategory);
        Assert.DoesNotContain(vm.Categories, c => c.Id == 3);
        service.Verify(s => s.DeleteAsync(3, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeleteCategory_WhenServerRejects_KeepsTreeAndShowsReadableError()
    {
        var service = new Mock<ICategoryService>();
        service.Setup(s => s.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(SampleTree());
        service.Setup(s => s.DeleteAsync(3, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("No se puede eliminar la categoría porque tiene productos asignados."));
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        var vm = new CategoryManagementDialogViewModel(service.Object, dialog.Object);
        await vm.LoadTask;

        await vm.DeleteCategoryCommand.ExecuteAsync(vm.Categories.Single(c => c.Id == 3));

        Assert.Contains("productos asignados", vm.ErrorMessage);
        Assert.False(vm.HasChanges);
        Assert.False(vm.StatusIsSuccess);
        Assert.Contains(vm.Categories, c => c.Id == 3);
    }

    [Fact]
    public async Task DeleteCategory_IsDisabledForCategoriesWithChildren()
    {
        var vm = CreateViewModel(SampleTree());
        await vm.LoadTask;

        var parent = vm.Categories.Single(c => c.Id == 1);
        Assert.False(parent.CanDelete);
        Assert.Contains("subcategorías", parent.DeleteToolTip);
        Assert.False(vm.DeleteCategoryCommand.CanExecute(parent));

        var leaf = vm.Categories.Single(c => c.Id == 3);
        Assert.True(leaf.CanDelete);
        Assert.True(vm.DeleteCategoryCommand.CanExecute(leaf));
    }

    [Fact]
    public async Task Close_ReturnsWhetherThereWereChanges()
    {
        var categories = SampleTree();
        var created = new CategoryDto(9, "Limpieza", null, 0, "Limpieza");
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCreateCategoryDialog(It.IsAny<CreateCategoryDialogViewModel>()))
            .Returns(() =>
            {
                categories.Add(created);
                return created;
            });
        var vm = CreateViewModel(categories, dialog.Object);
        await vm.LoadTask;
        bool? closedWith = null;
        vm.RequestClose = result => closedWith = result;

        vm.CloseCommand.Execute(null);
        Assert.False(closedWith);

        await vm.NewCategoryCommand.ExecuteAsync(null);
        vm.CloseCommand.Execute(null);
        Assert.True(closedWith);
    }

    private static CategoryManagementDialogViewModel CreateViewModel(
        List<CategoryDto> categories,
        IDialogService? dialogService = null)
    {
        var service = new Mock<ICategoryService>();
        service.Setup(s => s.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => categories);
        return new CategoryManagementDialogViewModel(service.Object, dialogService ?? new Mock<IDialogService>().Object);
    }

    private static List<CategoryDto> SampleTree() => new()
    {
        new CategoryDto(1, "Alimentos", null, 0, "Alimentos"),
        new CategoryDto(2, "Lácteos", 1, 1, "Alimentos > Lácteos"),
        new CategoryDto(3, "Bebidas", null, 0, "Bebidas"),
    };
}

/// <summary>
/// 8.179-T2 (S5-UI): la columna "Categoría" del importador mapea a la ruta jerárquica
/// (<see cref="Core.DTOs.ProductImportDto.CategoryPath"/>).
/// </summary>
public class ImportCategoryHeaderMappingTests
{
    [Theory]
    [InlineData("Categoría")]
    [InlineData("Categoria")]
    [InlineData("Categorías")]
    [InlineData("Categorias")]
    [InlineData("category")]
    [InlineData("CategoryPath")]
    public void MapHeaderToProperty_MapsCategoryHeadersToCategoryPath(string header)
    {
        Assert.Equal("CategoryPath", ImportProductsViewModel.MapHeaderToProperty(header));
    }

    [Theory]
    [InlineData("SKU", "SKU")]
    [InlineData("Nombre", "Name")]
    [InlineData("StockActual", "StockQuantity")]
    [InlineData("Grupo", "GroupNameOrKey")]
    public void MapHeaderToProperty_KeepsExistingMappingsIntact(string header, string expected)
    {
        Assert.Equal(expected, ImportProductsViewModel.MapHeaderToProperty(header));
    }

    [Fact]
    public void AvailableProperties_OffersCategoryPathForManualMapping()
    {
        var vm = new ImportProductsViewModel(
            Mock.Of<IProductImportService>(),
            Mock.Of<IExchangeRateService>(),
            new UserSession());

        Assert.Contains("CategoryPath", vm.AvailableProperties);
    }
}
