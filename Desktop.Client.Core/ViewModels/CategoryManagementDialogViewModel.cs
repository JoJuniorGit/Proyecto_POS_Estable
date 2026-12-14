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
/// 8.179-T2 (S3): fila aplanada del árbol de categorías (Id, profundidad y ruta legible)
/// reutilizada por la tarjeta "Categorías" del producto y por el explorador de gestión.
/// <see cref="IsSelected"/> es la marca de multi-selección del producto; <see cref="SelectionChanged"/>
/// notifica al contenedor para recalcular la lista completa de ids (semántica de reemplazo).
/// V0.15 (S1): <see cref="CanDelete"/> y <see cref="DeleteToolTip"/> alimentan las acciones del explorador.
/// </summary>
public partial class CategoryOption : ObservableObject
{
    /// <summary>Sentinel "Todas" del filtro de inventario (Id 0 = sin filtro).</summary>
    public static CategoryOption AllFilter { get; } = new(0, "Todas", null, 0, "Todas");

    public int Id { get; }
    public string Name { get; }
    public int? ParentCategoryId { get; }
    public int Depth { get; }
    public string Path { get; }

    /// <summary>Ancho de sangría en píxeles (~16px por nivel) para el aplanado visual del árbol.</summary>
    public double IndentWidth => Depth * 16d;

    /// <summary>false cuando la categoría tiene subcategorías detectables en el cliente.</summary>
    public bool CanDelete { get; set; } = true;

    /// <summary>
    /// Tooltip de la papelera: explica el bloqueo por subcategorías y el 409 por productos
    /// asignados (el contrato de <see cref="CategoryDto"/> no expone productos).
    /// </summary>
    public string DeleteToolTip { get; set; } =
        "Eliminar categoría. El servidor bloquea el borrado si tiene productos asignados.";

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>Callback de cambio de selección; lo asigna el contenedor dueño de la lista.</summary>
    public Action<CategoryOption>? SelectionChanged { get; set; }

    public CategoryOption(int id, string name, int? parentCategoryId, int depth, string path)
    {
        Id = id;
        Name = name;
        ParentCategoryId = parentCategoryId;
        Depth = depth;
        Path = path;
    }

    /// <summary>Aplana el listado del servidor en orden de ruta (padres antes que hijas).</summary>
    public static List<CategoryOption> BuildFlat(IEnumerable<CategoryDto> categories) =>
        categories
            .OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Id)
            .Select(c => new CategoryOption(c.Id, c.Name, c.ParentCategoryId, c.Depth, c.Path))
            .ToList();

    partial void OnIsSelectedChanged(bool value) => SelectionChanged?.Invoke(this);

    public override string ToString() => Path;
}

/// <summary>
/// V0.15 (S1): explorador a ancho completo del árbol de categorías. La ventana ya no contiene el
/// formulario embebido: las altas, ediciones y borrados se delegan a los modales dedicados vía
/// <see cref="IDialogService"/> y el árbol se recarga tras cada mutación conservando la selección
/// por Id. El cierre devuelve si hubo cambios para que el diálogo de producto refresque su tarjeta.
/// </summary>
public partial class CategoryManagementDialogViewModel : ObservableObject, IDisposable
{
    private const string DefaultDeleteToolTip =
        "Eliminar categoría. El servidor bloquea el borrado si tiene productos asignados.";

    private readonly ICategoryService _categoryService;
    private readonly IDialogService? _dialogService;

    /// <summary>Snapshot plano del servidor; alimenta los modales de crear/editar.</summary>
    private List<CategoryDto> _allCategories = new();

    /// <summary>Árbol aplanado completo; la colección visible aplica el buscador encima.</summary>
    private List<CategoryOption> _allOptions = new();

    public Action<bool>? RequestClose;

    /// <summary>true cuando al menos una mutación se persistió durante la sesión del diálogo.</summary>
    public bool HasChanges { get; private set; }

    /// <summary>Carga inicial del árbol (awaitable en pruebas).</summary>
    public Task LoadTask { get; }

    /// <summary>Filas visibles del árbol (todas o filtradas por <see cref="SearchText"/>).</summary>
    public ObservableCollection<CategoryOption> Categories { get; } = new();

    [ObservableProperty]
    private CategoryOption? _selectedCategory;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private int _totalCategoryCount;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _statusIsSuccess;

    /// <summary>Contador de la cabecera con pluralización exacta (nunca "categoría(s)").</summary>
    public string CategoryCountText => TotalCategoryCount == 1
        ? "1 categoría"
        : $"{TotalCategoryCount} categorías";

    /// <summary>true cuando el catálogo no tiene ninguna categoría (estado vacío).</summary>
    public bool IsEmpty => !IsBusy && TotalCategoryCount == 0;

    /// <summary>true cuando el buscador oculta todas las filas existentes.</summary>
    public bool IsFilterEmpty => !IsBusy && TotalCategoryCount > 0 && Categories.Count == 0;

    public CategoryManagementDialogViewModel(ICategoryService categoryService, IDialogService? dialogService = null)
    {
        ArgumentNullException.ThrowIfNull(categoryService);
        _categoryService = categoryService;
        _dialogService = dialogService;
        LoadTask = LoadAsync();
    }

    /// <summary>Recarga el árbol completo; opcionalmente reselecciona por Id (post mutación).</summary>
    public async Task LoadAsync(int? selectId = null)
    {
        var previousSelectedId = selectId ?? SelectedCategory?.Id;
        StatusIsSuccess = false;
        IsBusy = true;
        try
        {
            var categories = await _categoryService.GetCategoriesAsync();
            _allCategories = categories;
            _allOptions = CategoryOption.BuildFlat(categories);

            foreach (var option in _allOptions)
            {
                var hasChildren = _allOptions.Any(o => o.ParentCategoryId == option.Id);
                option.CanDelete = !hasChildren;
                option.DeleteToolTip = hasChildren
                    ? "No se puede eliminar: tiene subcategorías."
                    : DefaultDeleteToolTip;
            }

            TotalCategoryCount = categories.Count;
            ApplyFilter(previousSelectedId);

            StatusMessage = TotalCategoryCount switch
            {
                0 => "No hay categorías registradas; cree la primera.",
                1 => "1 categoría en el catálogo.",
                var count => $"{count} categorías en el catálogo."
            };
        }
        catch (Exception ex)
        {
            ErrorMessage = $"No se pudieron cargar las categorías: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task NewCategoryAsync()
    {
        if (_dialogService is null || IsBusy)
        {
            return;
        }

        ErrorMessage = string.Empty;
        var dialogViewModel = new CreateCategoryDialogViewModel(_categoryService, _allCategories);
        var created = _dialogService.ShowCreateCategoryDialog(dialogViewModel);
        await HandleCreatedCategoryAsync(created);
    }

    [RelayCommand]
    private async Task AddSubcategoryAsync(CategoryOption? category)
    {
        if (_dialogService is null || IsBusy || category is null)
        {
            return;
        }

        var parent = _allCategories.FirstOrDefault(c => c.Id == category.Id);
        if (parent is null)
        {
            return;
        }

        ErrorMessage = string.Empty;
        var dialogViewModel = new CreateCategoryDialogViewModel(_categoryService, _allCategories, parent);
        var created = _dialogService.ShowCreateCategoryDialog(dialogViewModel);
        await HandleCreatedCategoryAsync(created);
    }

    [RelayCommand]
    private async Task EditCategoryAsync(CategoryOption? category)
    {
        if (_dialogService is null || IsBusy || category is null)
        {
            return;
        }

        var dto = _allCategories.FirstOrDefault(c => c.Id == category.Id);
        if (dto is null)
        {
            return;
        }

        ErrorMessage = string.Empty;
        var dialogViewModel = new EditCategoryDialogViewModel(_categoryService, _dialogService, dto, _allCategories);
        var result = _dialogService.ShowEditCategoryDialog(dialogViewModel);
        if (result is null)
        {
            return;
        }

        HasChanges = true;
        await LoadAsync(result.WasDeleted ? null : result.UpdatedCategory?.Id);
        StatusMessage = result.WasDeleted
            ? "Categoría eliminada."
            : $"Cambios guardados en «{result.UpdatedCategory?.Name}».";
        StatusIsSuccess = true;
    }

    [RelayCommand(CanExecute = nameof(CanDeleteCategory))]
    private async Task DeleteCategoryAsync(CategoryOption? category)
    {
        if (category is null || !category.CanDelete || IsBusy)
        {
            return;
        }

        if (_dialogService is not null &&
            !_dialogService.ShowConfirm(
                "Eliminar categoría",
                $"¿Eliminar la categoría '{category.Path}'?\n\nEl borrado es permanente y se bloquea si la categoría tiene subcategorías o productos asignados."))
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        StatusIsSuccess = false;
        try
        {
            await _categoryService.DeleteAsync(category.Id);
            HasChanges = true;
            SelectedCategory = null;
            await LoadAsync();
            // La recarga reemplaza el mensaje neutro; el éxito de la mutación se reafirma después.
            StatusMessage = "Categoría eliminada.";
            StatusIsSuccess = true;
        }
        catch (Exception ex)
        {
            // 409 por productos asignados (legible): el explorador sigue operativo con el árbol cargado.
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Close() => RequestClose?.Invoke(HasChanges);

    partial void OnSearchTextChanged(string value) => ApplyFilter(SelectedCategory?.Id);

    partial void OnTotalCategoryCountChanged(int value)
    {
        OnPropertyChanged(nameof(CategoryCountText));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsFilterEmpty));
    }

    partial void OnIsBusyChanged(bool value)
    {
        DeleteCategoryCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsFilterEmpty));
    }

    private async Task HandleCreatedCategoryAsync(CategoryDto? created)
    {
        if (created is null)
        {
            return;
        }

        HasChanges = true;
        await LoadAsync(created.Id);
        StatusMessage = $"Categoría «{created.Name}» creada.";
        StatusIsSuccess = true;
    }

    private void ApplyFilter(int? selectId = null)
    {
        var term = SearchText?.Trim() ?? string.Empty;
        var visible = term.Length == 0
            ? _allOptions
            : _allOptions
                .Where(o => o.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                            || o.Path.Contains(term, StringComparison.OrdinalIgnoreCase))
                .ToList();

        Categories.Clear();
        foreach (var option in visible)
        {
            Categories.Add(option);
        }

        SelectedCategory = selectId is int id
            ? Categories.FirstOrDefault(o => o.Id == id)
            : null;

        OnPropertyChanged(nameof(IsFilterEmpty));
    }

    private bool CanDeleteCategory(CategoryOption? category) =>
        category?.CanDelete == true && !IsBusy;

    public void Dispose() => RequestClose = null;
}
