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
/// V0.15 (S3/S4): cambios pendientes, anti-ciclos del selector de padre, contrato de guardado y
/// flujo de eliminación del modal dedicado "Editar categoría" (incluido el 409 por productos
/// asignados, que debe mantener el modal abierto).
/// </summary>
public class EditCategoryDialogViewModelTests
{
    [Fact]
    public void HasChanges_StartsFalse_AndTracksNameAndParentChanges()
    {
        var tree = SampleTree();
        var category = tree.Single(c => c.Id == 2);
        var vm = CreateViewModel(category, tree);

        Assert.False(vm.HasChanges);
        Assert.False(vm.CanSave);
        Assert.False(vm.SaveCommand.CanExecute(null));

        vm.Name = "Lácteos y Cremería";
        Assert.True(vm.HasChanges);
        Assert.True(vm.CanSave);
        Assert.True(vm.SaveCommand.CanExecute(null));

        vm.Name = "Lácteos";
        Assert.False(vm.HasChanges);
        Assert.Equal("Sin cambios pendientes", vm.ChangesSummary);

        vm.SelectedParent = vm.ParentOptions.Single(o => o.Id == 0);
        Assert.True(vm.HasChanges);
        Assert.Equal("Cambios sin guardar listos para aplicar", vm.ChangesSummary);

        vm.SelectedParent = vm.ParentOptions.Single(o => o.Id == 1);
        Assert.False(vm.HasChanges);
        Assert.False(vm.CanSave);
    }

    [Fact]
    public void ParentOptions_ExcludeSelfAndDescendants_AndAlwaysIncludeRootSentinel()
    {
        var tree = SampleTree();

        var editingRoot = CreateViewModel(tree.Single(c => c.Id == 1), tree);
        Assert.Equal(new[] { 0, 4, 5 }, editingRoot.ParentOptions.Select(o => o.Id).ToArray());
        Assert.Equal(0, editingRoot.ParentOptions[0].Id);
        Assert.Equal("Sin categoría padre (Principal)", editingRoot.ParentOptions[0].Name);

        var editingBranch = CreateViewModel(tree.Single(c => c.Id == 2), tree);
        Assert.Equal(new[] { 0, 1, 4, 5 }, editingBranch.ParentOptions.Select(o => o.Id).ToArray());
        Assert.DoesNotContain(editingBranch.ParentOptions, o => o.Id == 3); // descendiente
    }

    [Fact]
    public async Task Save_SendsSingleTrimmedUpdateWithSelectedParent_AndClosesWithSavedCategory()
    {
        var tree = SampleTree();
        var category = tree.Single(c => c.Id == 2);
        var updated = new CategoryDto(2, "Lácteos y Cremería", null, 0, "Lácteos y Cremería");
        var service = new Mock<ICategoryService>();
        UpdateCategoryRequestDto? captured = null;
        service
            .Setup(s => s.UpdateAsync(2, It.IsAny<UpdateCategoryRequestDto>(), It.IsAny<CancellationToken>()))
            .Callback<int, UpdateCategoryRequestDto, CancellationToken>((_, request, _) => captured = request)
            .ReturnsAsync(updated);
        var vm = new EditCategoryDialogViewModel(
            service.Object,
            Mock.Of<IDialogService>(),
            category,
            tree);
        bool? closedWith = null;
        vm.RequestClose = result => closedWith = result;
        vm.Name = "  Lácteos y Cremería  ";
        vm.SelectedParent = vm.ParentOptions.Single(o => o.Id == 4);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal("Lácteos y Cremería", captured!.Name);
        Assert.Equal(4, captured.ParentCategoryId);
        Assert.Same(updated, vm.SavedCategory);
        Assert.True(closedWith);
        service.Verify(
            s => s.UpdateAsync(2, It.IsAny<UpdateCategoryRequestDto>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Delete_IsBlockedForCategoryWithChildren_WithoutServiceCall()
    {
        var tree = SampleTree();
        var category = tree.Single(c => c.Id == 1);
        var service = new Mock<ICategoryService>();
        var dialog = new Mock<IDialogService>();
        var vm = new EditCategoryDialogViewModel(service.Object, dialog.Object, category, tree);
        bool? closedWith = null;
        vm.RequestClose = result => closedWith = result;

        Assert.False(vm.CanDeleteCategory);
        Assert.Contains("subcategorías", vm.DeleteBlockedReason);
        Assert.False(vm.DeleteCommand.CanExecute(null));

        await vm.DeleteCommand.ExecuteAsync(null);

        Assert.False(vm.WasDeleted);
        Assert.Null(closedWith);
        service.Verify(s => s.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        dialog.Verify(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Delete_WhenConfirmationIsDeclined_DoesNotCallTheService()
    {
        var tree = SampleTree();
        var category = tree.Single(c => c.Id == 3);
        var service = new Mock<ICategoryService>();
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(false);
        var vm = new EditCategoryDialogViewModel(service.Object, dialog.Object, category, tree);
        bool? closedWith = null;
        vm.RequestClose = result => closedWith = result;

        await vm.DeleteCommand.ExecuteAsync(null);

        Assert.False(vm.WasDeleted);
        Assert.Null(closedWith);
        service.Verify(s => s.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Delete_WhenConfirmedAndAccepted_MarksDeletedAndCloses()
    {
        var tree = SampleTree();
        var category = tree.Single(c => c.Id == 3);
        var service = new Mock<ICategoryService>();
        service
            .Setup(s => s.DeleteAsync(3, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        var vm = new EditCategoryDialogViewModel(service.Object, dialog.Object, category, tree);
        bool? closedWith = null;
        vm.RequestClose = result => closedWith = result;

        await vm.DeleteCommand.ExecuteAsync(null);

        Assert.True(vm.WasDeleted);
        Assert.True(closedWith);
        Assert.Equal(string.Empty, vm.ErrorMessage);
        service.Verify(s => s.DeleteAsync(3, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Delete_WhenServerReturnsProductAssigned409_KeepsModalOpenAndShowsError()
    {
        var tree = SampleTree();
        var category = tree.Single(c => c.Id == 3);
        var service = new Mock<ICategoryService>();
        service
            .Setup(s => s.DeleteAsync(3, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(
                "No se puede eliminar la categoría porque tiene productos asignados."));
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        var vm = new EditCategoryDialogViewModel(service.Object, dialog.Object, category, tree);
        bool? closedWith = null;
        vm.RequestClose = result => closedWith = result;

        await vm.DeleteCommand.ExecuteAsync(null);

        Assert.False(vm.WasDeleted);
        Assert.Null(closedWith);
        Assert.Equal(
            "No se puede eliminar la categoría porque tiene productos asignados.",
            vm.ErrorMessage);
        Assert.False(vm.IsSaving);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void NameValidation_EmptyOrWhitespace_RequiresName(string name)
    {
        var tree = SampleTree();
        var vm = CreateViewModel(tree.Single(c => c.Id == 2), tree);

        vm.Name = name;

        Assert.False(vm.IsNameValid);
        Assert.Equal("El nombre de la categoría es obligatorio.", vm.NameValidationMessage);
        Assert.False(vm.CanSave);
    }

    [Fact]
    public void NameValidation_SixtyOneCharacters_ReportsMaximumLength()
    {
        var tree = SampleTree();
        var vm = CreateViewModel(tree.Single(c => c.Id == 2), tree);

        vm.Name = new string('A', 60);
        Assert.True(vm.IsNameValid);

        vm.Name = new string('A', 61);
        Assert.False(vm.IsNameValid);
        Assert.Equal(
            "El nombre de la categoría no puede exceder los 60 caracteres.",
            vm.NameValidationMessage);
    }

    private static EditCategoryDialogViewModel CreateViewModel(
        CategoryDto category,
        List<CategoryDto> tree) =>
        new(
            Mock.Of<ICategoryService>(),
            Mock.Of<IDialogService>(),
            category,
            tree);

    private static List<CategoryDto> SampleTree() => new()
    {
        new CategoryDto(1, "Alimentos", null, 0, "Alimentos"),
        new CategoryDto(2, "Lácteos", 1, 1, "Alimentos > Lácteos"),
        new CategoryDto(3, "Quesos", 2, 2, "Alimentos > Lácteos > Quesos"),
        new CategoryDto(4, "Bebidas", null, 0, "Bebidas"),
        new CategoryDto(5, "Limpieza", null, 0, "Limpieza"),
    };
}
