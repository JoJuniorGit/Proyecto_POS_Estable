using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

/// <summary>
/// S3: VM del modal dedicado de edición de categoría. Conserva nombre y padre originales,
/// excluye del selector el propio subárbol (anti-ciclos), pre-valida duplicados normalizados
/// bajo el mismo padre y expone la eliminación con confirmación. El servidor sigue siendo la
/// autoridad final de duplicados, ciclos y borrado bloqueado por productos.
/// </summary>
public partial class EditCategoryDialogViewModel : ObservableObject, IDisposable
{
    private readonly ICategoryService _categoryService;
    private readonly IDialogService? _dialogService;
    private readonly CategoryDto _category;
    private readonly IReadOnlyList<CategoryDto> _categories;
    private readonly CategoryOption _noParentOption =
        new(0, "Sin categoría padre (Principal)", null, 0, "Sin categoría padre (Principal)");
    private readonly string _originalName;
    private readonly int? _originalParentId;

    public Action<bool>? RequestClose;

    public CategoryDto? SavedCategory { get; private set; }

    public bool WasDeleted { get; private set; }

    /// <summary>Opciones válidas de padre: sentinel principal + árbol sin la propia categoría ni sus descendientes.</summary>
    public ObservableCollection<CategoryOption> ParentOptions { get; } = new();

    /// <summary>Nombre original de la categoría; alimenta el subtítulo "Modificando «…»".</summary>
    public string OriginalName { get; }

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private CategoryOption? _selectedParent;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _isSaving;

    public int NameLength => Name?.Length ?? 0;

    public bool IsNameNearLimit => NameLength >= 50;

    public bool IsNameAtLimit => NameLength >= 60;

    /// <summary>Pre-chequeo local (mensaje vacío = válido); el duplicado real lo decide el servidor.</summary>
    public string NameValidationMessage => ValidateName();

    public bool IsNameValid => string.IsNullOrEmpty(NameValidationMessage);

    public bool HasChanges =>
        !string.Equals(TrimmedName, _originalName, StringComparison.Ordinal) ||
        SelectedParentId != _originalParentId;

    public bool CanSave => IsNameValid && HasChanges && !IsSaving;

    public string SaveButtonText => IsSaving ? "Guardando..." : "Guardar cambios";

    public string PreviewLocation => SelectedParent is { Id: > 0 } parent
        ? $"Ubicación: {parent.Path} › {TrimmedName}"
        : $"Ubicación: Categoría principal › {TrimmedName}";

    public string ChangesSummary => HasChanges
        ? "Cambios sin guardar listos para aplicar"
        : "Sin cambios pendientes";

    /// <summary>Los hijos se detectan en el snapshot del cliente; productos asignados solo los bloquea el servidor (409).</summary>
    public bool CanDeleteCategory => !_categories.Any(c => c.ParentCategoryId == _category.Id);

    public string DeleteBlockedReason => CanDeleteCategory
        ? "El borrado es permanente y se bloquea si la categoría tiene subcategorías o productos asignados."
        : "No se puede eliminar: tiene subcategorías.";

    private string TrimmedName => Name?.Trim() ?? string.Empty;

    private int? SelectedParentId => SelectedParent is { Id: > 0 } parent ? parent.Id : null;

    public EditCategoryDialogViewModel(
        ICategoryService categoryService,
        IDialogService? dialogService,
        CategoryDto category,
        IReadOnlyList<CategoryDto> categories)
    {
        ArgumentNullException.ThrowIfNull(categoryService);
        ArgumentNullException.ThrowIfNull(category);
        ArgumentNullException.ThrowIfNull(categories);

        _categoryService = categoryService;
        _dialogService = dialogService;
        _category = category;
        _categories = categories;
        _originalName = category.Name.Trim();
        _originalParentId = category.ParentCategoryId;
        OriginalName = category.Name;
        _name = category.Name;

        var excluded = CollectSubtreeIds(category.Id);
        ParentOptions.Add(_noParentOption);
        foreach (var option in CategoryOption.BuildFlat(categories.Where(c => !excluded.Contains(c.Id))))
        {
            ParentOptions.Add(option);
        }

        _selectedParent = ParentOptions.FirstOrDefault(o => o.Id == category.ParentCategoryId) ?? _noParentOption;
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (!CanSave)
        {
            return;
        }

        IsSaving = true;
        ErrorMessage = string.Empty;
        try
        {
            var updated = await _categoryService.UpdateAsync(_category.Id, new UpdateCategoryRequestDto
            {
                Name = TrimmedName,
                ParentCategoryId = SelectedParentId
            });
            SavedCategory = updated;
            RequestClose?.Invoke(true);
        }
        catch (Exception ex)
        {
            // 409 duplicado/ciclo y 400 legibles: el modal queda abierto con el texto intacto.
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanDeleteCategory))]
    private async Task DeleteAsync()
    {
        if (!CanDeleteCategory)
        {
            return;
        }

        if (_dialogService is not null &&
            !_dialogService.ShowConfirm(
                "Eliminar categoría",
                $"¿Eliminar la categoría '{_category.Path}'?\n\nEl borrado es permanente y se bloquea si la categoría tiene subcategorías o productos asignados."))
        {
            return;
        }

        IsSaving = true;
        ErrorMessage = string.Empty;
        try
        {
            await _categoryService.DeleteAsync(_category.Id);
            WasDeleted = true;
            RequestClose?.Invoke(true);
        }
        catch (Exception ex)
        {
            // 409 por productos asignados (409 legible): se muestra inline sin cerrar el modal.
            ErrorMessage = ex.Message;
            WasDeleted = false;
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(false);

    public void Dispose() => RequestClose = null;

    partial void OnNameChanged(string value)
    {
        OnPropertyChanged(nameof(NameLength));
        OnPropertyChanged(nameof(IsNameNearLimit));
        OnPropertyChanged(nameof(IsNameAtLimit));
        OnPropertyChanged(nameof(NameValidationMessage));
        OnPropertyChanged(nameof(IsNameValid));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(PreviewLocation));
        OnPropertyChanged(nameof(ChangesSummary));
        SaveCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedParentChanged(CategoryOption? value)
    {
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(PreviewLocation));
        OnPropertyChanged(nameof(ChangesSummary));
        OnPropertyChanged(nameof(NameValidationMessage));
        OnPropertyChanged(nameof(IsNameValid));
        SaveCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsSavingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(SaveButtonText));
        SaveCommand.NotifyCanExecuteChanged();
    }

    private string ValidateName()
    {
        var trimmed = TrimmedName;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return "El nombre de la categoría es obligatorio.";
        }

        if (trimmed.Length > 60)
        {
            return "El nombre de la categoría no puede exceder los 60 caracteres.";
        }

        var parentId = SelectedParentId;
        var normalized = trimmed.ToUpperInvariant();
        var duplicate = _categories.Any(c =>
            c.Id != _category.Id &&
            c.ParentCategoryId == parentId &&
            string.Equals(c.Name.Trim().ToUpperInvariant(), normalized, StringComparison.Ordinal));
        return duplicate
            ? $"Ya existe una categoría con el nombre '{trimmed}' en este nivel."
            : string.Empty;
    }

    /// <summary>Ids de la categoría y todos sus descendientes: nunca pueden ser su propio padre.</summary>
    private HashSet<int> CollectSubtreeIds(int rootId)
    {
        var result = new HashSet<int> { rootId };
        var queue = new Queue<int>();
        queue.Enqueue(rootId);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var child in _categories.Where(c => c.ParentCategoryId == current))
            {
                if (result.Add(child.Id))
                {
                    queue.Enqueue(child.Id);
                }
            }
        }

        return result;
    }
}
