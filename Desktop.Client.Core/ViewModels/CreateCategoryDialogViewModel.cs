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
/// V0.15 (S2): estado y validación en vivo del modal dedicado "Crear categoría".
/// El duplicado normalizado por nivel es un pre-chequeo de UX; el servidor sigue siendo la
/// autoridad final (409 legible en <see cref="ErrorMessage"/> sin cerrar el diálogo).
/// </summary>
public partial class CreateCategoryDialogViewModel : ObservableObject, IDisposable
{
    private readonly ICategoryService _categoryService;
    private readonly IReadOnlyList<CategoryDto> _categories;
    private readonly CategoryOption _noParentOption =
        new(0, "Sin categoría padre (Principal)", null, 0, "Sin categoría padre (Principal)");

    public Action<bool>? RequestClose;

    /// <summary>Categoría devuelta por el servidor cuando la creación termina bien.</summary>
    public CategoryDto? CreatedCategory { get; private set; }

    /// <summary>true cuando el modal se abrió desde "+ Subcategoría" (pililla del encabezado).</summary>
    public bool IsSubcategory { get; }

    /// <summary>Sentinel "Sin categoría padre" + árbol aplanado con rutas legibles.</summary>
    public ObservableCollection<CategoryOption> ParentOptions { get; }

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private CategoryOption? _selectedParent;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _isSaving;

    /// <summary>Ruta resultante en vivo; sin nombre todavía muestra el marcador "Nueva categoría".</summary>
    public string PreviewLocation
    {
        get
        {
            var trimmed = TrimmedName();
            if (trimmed.Length == 0)
            {
                return "Nueva categoría";
            }

            return SelectedParent is { Id: > 0 } parent
                ? $"Ubicación: {parent.Path} › {trimmed}"
                : $"Ubicación: Categoría principal › {trimmed}";
        }
    }

    public int NameLength => Name?.Length ?? 0;

    /// <summary>Umbral ámbar del contador (>= 50 caracteres).</summary>
    public bool IsNameNearLimit => NameLength >= 50;

    /// <summary>Umbral rojo del contador (>= 60 caracteres).</summary>
    public bool IsNameAtLimit => NameLength >= 60;

    /// <summary>Mensaje de validación local; vacío cuando el nombre es aceptable.</summary>
    public string NameValidationMessage
    {
        get
        {
            var trimmed = TrimmedName();
            if (trimmed.Length == 0)
            {
                return "El nombre de la categoría es obligatorio.";
            }

            if (trimmed.Length > 60)
            {
                return "El nombre de la categoría no puede exceder los 60 caracteres.";
            }

            int? parentId = SelectedParent is { Id: > 0 } parent ? parent.Id : null;
            var normalized = trimmed.ToUpperInvariant();
            bool duplicated = _categories.Any(category =>
                category.ParentCategoryId == parentId &&
                category.Name.Trim().ToUpperInvariant() == normalized);

            return duplicated
                ? $"Ya existe una categoría con el nombre '{trimmed}' en este nivel."
                : string.Empty;
        }
    }

    public bool IsNameValid => NameValidationMessage.Length == 0;

    public bool CanSave => IsNameValid && !IsSaving;

    public string SaveButtonText => IsSaving ? "Creando..." : "Crear categoría";

    public CreateCategoryDialogViewModel(
        ICategoryService categoryService,
        IReadOnlyList<CategoryDto> categories,
        CategoryDto? preselectedParent = null)
    {
        ArgumentNullException.ThrowIfNull(categoryService);
        ArgumentNullException.ThrowIfNull(categories);

        _categoryService = categoryService;
        _categories = categories;
        IsSubcategory = preselectedParent is not null;

        ParentOptions = new ObservableCollection<CategoryOption>(
            new[] { _noParentOption }.Concat(CategoryOption.BuildFlat(categories)));

        SelectedParent = preselectedParent is not null
            ? ParentOptions.FirstOrDefault(option => option.Id == preselectedParent.Id) ?? _noParentOption
            : _noParentOption;
    }

    [RelayCommand]
    private async Task CreateAsync()
    {
        if (!CanSave)
        {
            return;
        }

        ErrorMessage = string.Empty;
        IsSaving = true;
        try
        {
            var created = await _categoryService.CreateAsync(new CreateCategoryRequestDto
            {
                Name = TrimmedName(),
                ParentCategoryId = SelectedParent is { Id: > 0 } parent ? parent.Id : null
            });

            CreatedCategory = created;
            RequestClose?.Invoke(true);
        }
        catch (Exception ex)
        {
            // 409 duplicado y errores de red llegan legibles vía ApiErrorParser: el modal sigue
            // abierto y conserva el nombre y el padre elegidos.
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(false);

    partial void OnNameChanged(string value)
    {
        OnPropertyChanged(nameof(PreviewLocation));
        OnPropertyChanged(nameof(NameLength));
        OnPropertyChanged(nameof(IsNameNearLimit));
        OnPropertyChanged(nameof(IsNameAtLimit));
        OnPropertyChanged(nameof(IsNameValid));
        OnPropertyChanged(nameof(NameValidationMessage));
        OnPropertyChanged(nameof(CanSave));
    }

    partial void OnSelectedParentChanged(CategoryOption? value)
    {
        OnPropertyChanged(nameof(PreviewLocation));
        OnPropertyChanged(nameof(NameLength));
        OnPropertyChanged(nameof(IsNameNearLimit));
        OnPropertyChanged(nameof(IsNameAtLimit));
        OnPropertyChanged(nameof(IsNameValid));
        OnPropertyChanged(nameof(NameValidationMessage));
        OnPropertyChanged(nameof(CanSave));
    }

    partial void OnIsSavingChanged(bool value)
    {
        OnPropertyChanged(nameof(SaveButtonText));
        OnPropertyChanged(nameof(CanSave));
    }

    private string TrimmedName() => (Name ?? string.Empty).Trim();

    public void Dispose() => RequestClose = null;
}
