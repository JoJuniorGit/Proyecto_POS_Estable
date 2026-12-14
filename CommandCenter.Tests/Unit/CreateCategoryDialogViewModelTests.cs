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
/// V0.15 (S2/S4): validación en vivo, preselección de padre y contrato de creación del modal
/// dedicado "Crear categoría". El duplicado normalizado por nivel es solo un pre-chequeo local;
/// el servidor sigue siendo la autoridad final.
/// </summary>
public class CreateCategoryDialogViewModelTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public void Name_EmptyOrWhitespace_IsRequiredAndBlocksSave(string name)
    {
        var vm = CreateViewModel(SampleTree());

        vm.Name = name;

        Assert.False(vm.IsNameValid);
        Assert.Equal("El nombre de la categoría es obligatorio.", vm.NameValidationMessage);
        Assert.False(vm.CanSave);
    }

    [Fact]
    public void Name_WithSixtyCharacters_IsValid_AndSixtyOneIsRejected()
    {
        var vm = CreateViewModel(SampleTree());
        vm.Name = new string('A', 60);

        Assert.True(vm.IsNameValid);
        Assert.Equal(string.Empty, vm.NameValidationMessage);
        Assert.True(vm.CanSave);

        vm.Name = new string('A', 61);

        Assert.False(vm.IsNameValid);
        Assert.Equal(
            "El nombre de la categoría no puede exceder los 60 caracteres.",
            vm.NameValidationMessage);
        Assert.False(vm.CanSave);
    }

    [Fact]
    public void Name_DuplicateNormalizedUnderSameParent_IsRejected_ButSameNameUnderOtherParentIsValid()
    {
        var tree = SampleTree();
        var vm = CreateViewModel(tree);

        // Trim + ToUpperInvariant: "  bebidas  " duplica la raíz "Bebidas".
        vm.Name = "  bebidas  ";

        Assert.False(vm.IsNameValid);
        Assert.Equal(
            "Ya existe una categoría con el nombre 'bebidas' en este nivel.",
            vm.NameValidationMessage);
        Assert.False(vm.CanSave);

        // El mismo nombre bajo "Alimentos" no colisiona con la raíz "Bebidas".
        vm.SelectedParent = vm.ParentOptions.Single(o => o.Id == 1);

        Assert.True(vm.IsNameValid);
        Assert.Equal(string.Empty, vm.NameValidationMessage);
        Assert.True(vm.CanSave);
    }

    [Fact]
    public void PreselectedParent_FromSubcategoryAction_MarksSubcategoryAndSelectsParent()
    {
        var parent = SampleTree().Single(c => c.Id == 1);

        var vm = CreateViewModel(SampleTree(), parent);

        Assert.True(vm.IsSubcategory);
        Assert.Equal(1, vm.SelectedParent?.Id);
        Assert.Contains(vm.ParentOptions, o => o.Id == 0);
        Assert.Equal(4, vm.ParentOptions.Count); // sentinel + 3 categorías
    }

    [Fact]
    public async Task Create_WithoutPreselectedParent_SendsNullParentAndReturnsCreatedCategory()
    {
        var created = new CategoryDto(9, "Limpieza", null, 0, "Limpieza");
        var service = new Mock<ICategoryService>();
        CreateCategoryRequestDto? captured = null;
        service
            .Setup(s => s.CreateAsync(It.IsAny<CreateCategoryRequestDto>(), It.IsAny<CancellationToken>()))
            .Callback<CreateCategoryRequestDto, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(created);
        var vm = new CreateCategoryDialogViewModel(service.Object, SampleTree());
        bool? closedWith = null;
        vm.RequestClose = result => closedWith = result;
        vm.Name = "  Limpieza  ";

        await vm.CreateCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal("Limpieza", captured!.Name);
        Assert.Null(captured.ParentCategoryId);
        Assert.Same(created, vm.CreatedCategory);
        Assert.True(closedWith);
        service.Verify(
            s => s.CreateAsync(It.IsAny<CreateCategoryRequestDto>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Create_FromSubcategoryAction_SendsSelectedParentId()
    {
        var parent = SampleTree().Single(c => c.Id == 1);
        var created = new CategoryDto(10, "Quesos", 1, 1, "Alimentos > Quesos");
        var service = new Mock<ICategoryService>();
        CreateCategoryRequestDto? captured = null;
        service
            .Setup(s => s.CreateAsync(It.IsAny<CreateCategoryRequestDto>(), It.IsAny<CancellationToken>()))
            .Callback<CreateCategoryRequestDto, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(created);
        var vm = new CreateCategoryDialogViewModel(service.Object, SampleTree(), parent);
        vm.Name = "Quesos";

        await vm.CreateCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(1, captured!.ParentCategoryId);
        Assert.Same(created, vm.CreatedCategory);
    }

    [Fact]
    public async Task Create_WhenApiRejects_KeepsModalOpenAndPreservesInput()
    {
        var service = new Mock<ICategoryService>();
        service
            .Setup(s => s.CreateAsync(It.IsAny<CreateCategoryRequestDto>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Ya existe una categoría con ese nombre en este nivel."));
        var parent = SampleTree().Single(c => c.Id == 3);
        var vm = new CreateCategoryDialogViewModel(service.Object, SampleTree(), parent);
        bool? closedWith = null;
        vm.RequestClose = result => closedWith = result;
        vm.Name = "Bebidas Frías";

        await vm.CreateCommand.ExecuteAsync(null);

        Assert.Equal(
            "Ya existe una categoría con ese nombre en este nivel.",
            vm.ErrorMessage);
        Assert.Null(vm.CreatedCategory);
        Assert.Null(closedWith);
        Assert.Equal("Bebidas Frías", vm.Name);
        Assert.Equal(3, vm.SelectedParent?.Id);
        Assert.False(vm.IsSaving);
    }

    [Fact]
    public void Cancel_RequestsCloseWithoutResult()
    {
        var vm = CreateViewModel(SampleTree());
        bool? closedWith = null;
        vm.RequestClose = result => closedWith = result;

        vm.CancelCommand.Execute(null);

        Assert.False(closedWith);
    }

    private static CreateCategoryDialogViewModel CreateViewModel(
        List<CategoryDto> tree,
        CategoryDto? preselectedParent = null) =>
        new(Mock.Of<ICategoryService>(), tree, preselectedParent);

    private static List<CategoryDto> SampleTree() => new()
    {
        new CategoryDto(1, "Alimentos", null, 0, "Alimentos"),
        new CategoryDto(2, "Lácteos", 1, 1, "Alimentos > Lácteos"),
        new CategoryDto(3, "Bebidas", null, 0, "Bebidas"),
    };
}
