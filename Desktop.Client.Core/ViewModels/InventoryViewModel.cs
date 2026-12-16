using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Logging;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

public partial class InventoryViewModel : ObservableObject, IDisposable, ISessionResettable
{
    private readonly IProductService _productService;
    private readonly IExchangeRateService _exchangeRateService;
    private readonly IDialogService? _dialogService;
    private readonly IDispatcherInvoker _dispatcherInvoker;
    private readonly ICategoryService? _categoryService;
    private readonly ISettingsService? _settingsService;
    // Paso 15: el reporte vive en un dialogo dedicado; null mantiene las composiciones de tests
    // existentes sin abrir la funcionalidad.
    private readonly IInventoryRotationService? _inventoryRotationService;
    private CancellationTokenSource? _cancellationTokenSource;
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    // 8.185-T4 (S1/S2): política global de redondeo para el Bs.S efectivo de las filas. Una lectura
    // al iniciar (0 consultas por listado/búsqueda) y refresco por mensaje, siempre en memoria.
    private RoundingRuleType? _globalCashRoundingRule;
    private bool _neverRoundDownCashBs = true;

    public UserSession? UserSession { get; }
    public decimal CurrentRate => _exchangeRateService.CurrentRate;

    private ObservableCollection<ProductItemViewModel> _products = new();
    public ObservableCollection<ProductItemViewModel> Products
    {
        get => _products;
        set => SetProperty(ref _products, value);
    }

    private string _searchText = string.Empty;
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                // 8.181-T2 (S5): el modo "todos los filtrados" referencia los filtros vigentes; al
                // cambiar la búsqueda la selección deja de representarlos.
                ClearFilteredSelectionOnFilterChange();
                RestartSearchTimerAsync().SafeFireAndForget("InventoryViewModel.RestartSearchTimer");
            }
        }
    }

    private int _currentPage = 1;
    public int CurrentPage
    {
        get => _currentPage;
        set => SetProperty(ref _currentPage, value);
    }

    private const int PageSize = 25; // Requisito: Paginación de 25 elementos

    private string _selectedCurrency = CurrencyDisplay.LocalCurrencyCode; // Local (secondary in Dual, primary in Single)
    public string SelectedCurrency
    {
        get => _selectedCurrency;
        set
        {
            if (SetProperty(ref _selectedCurrency, value))
            {
                OnPropertyChanged(nameof(RetailPriceHeader));
                OnPropertyChanged(nameof(WholesalePriceHeader));
                foreach (var product in Products)
                {
                    product.NotifyCurrencyChanged(value);
                }
            }
        }
    }

    public string RetailPriceHeader => $"Precio Detal ({SelectedCurrency})";
    public string WholesalePriceHeader => $"Precio Mayor ({SelectedCurrency})";

    [ObservableProperty]
    private bool _showWholesale = false; // Requisito: Desactivado por defecto al entrar al catálogo

    public string WholesaleButtonText => ShowWholesale ? "Ocultar Precios al Mayor" : "Mostrar Precios al Mayor";

    partial void OnShowWholesaleChanged(bool value)
    {
        OnPropertyChanged(nameof(WholesaleButtonText));
    }

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private int _totalPages = 1;

    [ObservableProperty]
    private string _pageSummary = "Página 1 de 1 (0 productos)";

    [ObservableProperty]
    private string _targetPageInput = "1";

    [ObservableProperty]
    private string _sortBy = "name";

    [ObservableProperty]
    private bool _isSortDescending = false;

    public bool IsSortedByName => SortBy.Equals("name", StringComparison.OrdinalIgnoreCase);
    public bool IsSortedBySku => SortBy.Equals("sku", StringComparison.OrdinalIgnoreCase);
    public bool IsSortedByStock => SortBy.Equals("stock", StringComparison.OrdinalIgnoreCase);
    public bool IsSortedByCost => SortBy.Equals("cost", StringComparison.OrdinalIgnoreCase);
    public bool IsSortedByPrice => SortBy.Equals("price", StringComparison.OrdinalIgnoreCase);

    public ObservableCollection<PageNumberItem> PageNumbers { get; } = new();

    public bool CanGoFirst => CurrentPage > 1 && TotalPages > 1;
    public bool CanGoPrevious => CurrentPage > 1 && TotalPages > 1;
    public bool CanGoNext => CurrentPage < TotalPages && TotalPages > 1;
    public bool CanGoLast => CurrentPage < TotalPages && TotalPages > 1;

    [ObservableProperty]
    private bool _hasMore;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private bool _isRefreshing;

    private string _selectedStatusFilter = "active";
    public string SelectedStatusFilter
    {
        get => _selectedStatusFilter;
        set
        {
            if (SetProperty(ref _selectedStatusFilter, value))
            {
                ClearFilteredSelectionOnFilterChange();
                LoadDataAsync(false).SafeFireAndForget("InventoryViewModel.StatusFilterChanged");
            }
        }
    }

    // 8.179-T2 (S4): filtro por categoría (subárbol completo). "Todas" es el sentinel Id 0 y viaja
    // como null al servicio; el árbol aplanado preserva profundidad y ruta para el combo.
    private CategoryOption? _selectedCategoryFilter = CategoryOption.AllFilter;
    public CategoryOption? SelectedCategoryFilter
    {
        get => _selectedCategoryFilter;
        set
        {
            if (SetProperty(ref _selectedCategoryFilter, value))
            {
                ClearFilteredSelectionOnFilterChange();
                LoadDataAsync(false).SafeFireAndForget("InventoryViewModel.CategoryFilterChanged");
            }
        }
    }

    public ObservableCollection<CategoryOption> CategoryFilterOptions { get; } = new();

    /// <summary>Tarea de la carga inicial del filtro de categorías (awaitable en pruebas).</summary>
    public Task CategoryFilterLoadTask { get; private set; } = Task.CompletedTask;

    /// <summary>8.185-T4 (S2): tarea de la lectura única de políticas globales (awaitable en pruebas).</summary>
    public Task PricingPoliciesLoadTask { get; private set; } = Task.CompletedTask;

    private int? CategoryFilterIdForQuery => _selectedCategoryFilter is { Id: > 0 } selected ? selected.Id : null;

    private async Task LoadCategoryFilterAsync()
    {
        if (_categoryService is null)
        {
            return;
        }

        try
        {
            var categories = await _categoryService.GetCategoriesAsync();
            var options = CategoryOption.BuildFlat(categories);

            void Apply()
            {
                // El binding TwoWay del ComboBox empuja SelectedItem = null cuando el ItemsSource
                // se vacía (Clear). Si no se re-selecciona tras repoblar, el combo queda en blanco.
                var previousId = _selectedCategoryFilter?.Id;

                CategoryFilterOptions.Clear();
                CategoryFilterOptions.Add(CategoryOption.AllFilter);
                foreach (var option in options)
                {
                    CategoryFilterOptions.Add(option);
                }

                SelectedCategoryFilter = options.FirstOrDefault(o => o.Id == previousId)
                    ?? CategoryOption.AllFilter;
            }

            if (!_dispatcherInvoker.CheckAccess())
            {
                _dispatcherInvoker.Invoke(Apply);
            }
            else
            {
                Apply();
            }
        }
        catch (Exception ex)
        {
            // No bloqueante: el filtro queda solo con "Todas" y el catálogo sigue operativo.
            ClientStateLogger.LogError($"Fallo al cargar el filtro de categorías: {ex.Message}", nameof(InventoryViewModel));
        }
    }

    public InventoryViewModel(
        IProductService productService,
        IExchangeRateService exchangeRateService,
        UserSession? userSession = null,
        IDialogService? dialogService = null,
        IDispatcherInvoker? dispatcherInvoker = null,
        ICategoryService? categoryService = null,
        ISettingsService? settingsService = null,
        IInventoryRotationService? inventoryRotationService = null)
    {
        _productService = productService;
        _exchangeRateService = exchangeRateService;
        _inventoryRotationService = inventoryRotationService;
        UserSession = userSession;
        _dialogService = dialogService;
        _dispatcherInvoker = dispatcherInvoker ?? new InlineDispatcherInvoker();
        _categoryService = categoryService;
        // 8.184-T3 (S4): el modal de producto precarga las políticas globales de redondeo; el
        // contenedor DI ya registra ISettingsService, así que el parámetro opcional se resuelve solo.
        _settingsService = settingsService;

        // RBAC de la barra de edición: re-evaluar los comandos si la sesión cambia en caliente.
        if (UserSession != null)
        {
            UserSession.PropertyChanged += OnUserSessionPropertyChanged;
        }

        WeakReferenceMessenger.Default.Register<ExchangeRateChangedMessage>(this, (r, m) =>
        {
            OnPropertyChanged(nameof(CurrentRate));
            foreach (var product in Products)
            {
                product.UpdateExchangeRate();
            }
        });

        // 8.143: cambio en caliente del ajuste de moneda; re-notificar los displays de las filas.
        WeakReferenceMessenger.Default.Register<CurrencyFormatChangedMessage>(this, (r, m) =>
        {
            foreach (var product in Products)
            {
                product.NotifyCurrencyFormatChanged();
            }
        });

        WeakReferenceMessenger.Default.Register<CatalogUpdatedMessage>(this, async (r, m) =>
        {
            try
            {
                await MergeProductsAsync();
            }
            catch (ObjectDisposedException)
            {
                // El ViewModel se descartó mientras el hub notificaba; no hay estado que fusionar.
            }
            catch (Exception ex)
            {
                ClientStateLogger.LogError(
                    $"Fallo al fusionar el catálogo tras la actualización global: {ex.Message}",
                    nameof(InventoryViewModel));
            }
        });

        // 8.185-T4 (S2b): políticas globales recién guardadas en Ajustes → aplicar en memoria
        // (el payload viaja en el mensaje: 0 consultas) y recomputar el Bs.S de las filas.
        WeakReferenceMessenger.Default.Register<PricingPoliciesChangedMessage>(this, (r, m) =>
        {
            ((InventoryViewModel)r).ApplyPricingPolicies(m.Value);
        });

        // 8.185-T4 (S1/S2): la regla cash global y el toggle se leen UNA vez al iniciar; sin
        // servicio rigen los defaults del sistema (ExactMath + piso activo ⇒ techo canónico S7).
        PricingPoliciesLoadTask = _settingsService is null ? Task.CompletedTask : LoadPricingPoliciesAsync();

        if (UserSession == null || UserSession.IsLoggedIn)
        {
            LoadDataAsync(false).SafeFireAndForget("InventoryViewModel.InitialLoad");
            CategoryFilterLoadTask = _categoryService is null ? Task.CompletedTask : LoadCategoryFilterAsync();
        }
    }

    /// <summary>
    /// Contrato RBAC de la barra de edición: la sesión legacy (null) conserva el comportamiento
    /// previo; una sesión creada sin usuario autenticado se bloquea, igual que el Visibility
    /// CanMutateCatalog del XAML y el guard runtime de <see cref="OpenBulkPriceEdit"/>.
    /// </summary>
    private bool CanMutateCatalogBar() => UserSession == null || UserSession.CanMutateCatalog;

    private void OnUserSessionPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Services.UserSession.CurrentUser)
            || e.PropertyName == nameof(Services.UserSession.CanMutateCatalog))
        {
            NotifyCatalogMutationCommands();
        }
    }

    private void NotifyCatalogMutationCommands()
    {
        OpenAddProductCommand.NotifyCanExecuteChanged();
        OpenBulkPriceEditCommand.NotifyCanExecuteChanged();
        OpenInventoryHealthCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanUseInventoryHealth));
        SelectAllFilteredCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
    }

    private async Task LoadPricingPoliciesAsync()
    {
        try
        {
            var policies = await _settingsService!.GetPricingPoliciesAsync() ?? new PricingPoliciesDto();
            ApplyPricingPolicies(policies);
        }
        catch (Exception ex)
        {
            // Fallback silencioso: rigen los defaults (ExactMath + piso activo ⇒ techo, S7).
            ClientStateLogger.LogError($"Fallo al cargar las políticas globales de redondeo del catálogo: {ex.Message}", nameof(InventoryViewModel));
        }
    }

    /// <summary>
    /// 8.185-T4 (S2): adopta la política global vigente y la propaga a las filas visibles; los
    /// ítems creados después la reciben en <c>CreateItemViewModel</c>. Sin consultas adicionales.
    /// </summary>
    private void ApplyPricingPolicies(PricingPoliciesDto policies)
    {
        _globalCashRoundingRule = policies.CashBsRoundingRule;
        _neverRoundDownCashBs = policies.EnforceMinimumMarginFloor;

        void Apply()
        {
            foreach (var product in Products)
            {
                product.ApplyPricingPolicies(_globalCashRoundingRule, _neverRoundDownCashBs);
            }
        }

        if (!_dispatcherInvoker.CheckAccess())
        {
            _dispatcherInvoker.Invoke(Apply);
        }
        else
        {
            Apply();
        }
    }

    public async Task EnsureLoadedAsync()
    {
        if (UserSession != null && !UserSession.IsLoggedIn)
        {
            return;
        }

        // Productos y filtro de categorías son lecturas independientes: se solapan.
        var dataTask = Products.Any() ? Task.CompletedTask : LoadDataAsync(false);

        // 8.179-T2 (fix verificación B2): en un arranque con login fresco el constructor corre ANTES
        // del login y no carga el filtro de categorías; al entrar a la vista se carga (o refresca)
        // aquí para que el combo nunca quede vacío en ese flujo.
        CategoryFilterLoadTask = _categoryService is null ? Task.CompletedTask : LoadCategoryFilterAsync();
        await Task.WhenAll(dataTask, CategoryFilterLoadTask);
    }

    [RelayCommand]
    public async Task Refresh()
    {
        if (IsRefreshing) return;
        IsRefreshing = true;
        try
        {
            await _exchangeRateService.GetCurrentRateAsync();
            OnPropertyChanged(nameof(CurrentRate));
            await LoadDataAsync(false, targetPage: CurrentPage > 0 ? CurrentPage : 1);
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogError($"Fallo al refrescar el catálogo: {ex.Message}", nameof(InventoryViewModel));
            _dialogService?.ShowError("Error de Actualización", $"No se pudo actualizar el catálogo: {ex.Message}");
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    [RelayCommand]
    private void ToggleWholesale()
    {
        ShowWholesale = !ShowWholesale;
    }

    private async Task LoadDataAsync(bool incremental, int? targetPage = null, CancellationToken token = default)
    {
        if (UserSession != null && !UserSession.IsLoggedIn) return;

        try
        {
            await _loadLock.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        
        try
        {
            IsSearching = true;
            
            if (targetPage.HasValue)
            {
                CurrentPage = targetPage.Value;
            }
            else if (!incremental)
            {
                CurrentPage = 1;
            }
            else
            {
                CurrentPage++;
            }

            if (_exchangeRateService.CurrentRate <= 0)
            {
                await _exchangeRateService.GetCurrentRateAsync();
            }

            var queryText = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
            var result = await _productService.GetPagedAsync(queryText, CurrentPage, PageSize, statusFilter: SelectedStatusFilter, sortBy: SortBy, isDescending: IsSortDescending, token: token, categoryId: CategoryFilterIdForQuery);
            
            // Build ProductItemViewModel instances on background thread to prevent UI thread stutter
            var newItems = new System.Collections.Generic.List<ProductItemViewModel>();
            foreach (var dto in result.Items)
            {
                newItems.Add(CreateItemViewModel(dto));
            }

            var totalPages = result.TotalCount > 0 ? (int)Math.Ceiling((double)result.TotalCount / PageSize) : 0;
            var pageSummary = totalPages > 0
                ? $"Página {CurrentPage} de {totalPages} ({result.TotalCount} productos)"
                : "Página 0 de 0 (0 productos)";

            void UpdateState()
            {
                if (!incremental)
                {
                    Products.Clear();
                }

                foreach (var item in newItems)
                {
                    Products.Add(item);
                }

                HasMore = result.HasMore;
                TotalCount = result.TotalCount;
                TotalPages = totalPages;
                PageSummary = pageSummary;
                UpdatePageNumbers();
                // 8.181-T2 (S5): dimensión del modo "todos los filtrados" tras cada listado.
                UpdateFilteredMatchCount(result.TotalCount);
            }

            if (!_dispatcherInvoker.CheckAccess())
            {
                _dispatcherInvoker.Invoke(UpdateState);
            }
            else
            {
                UpdateState();
            }
        }
        catch (OperationCanceledException)
        {
            ClientStateLogger.LogInfo("Carga de productos cancelada.", nameof(InventoryViewModel));
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogError($"Fallo al cargar los productos: {ex.Message}", nameof(InventoryViewModel));
            _dialogService?.ShowError("Error de Carga", $"Error al cargar productos: {ex.Message}");
        }
        finally
        {
            IsSearching = false;
            try
            {
                _loadLock.Release();
            }
            catch (ObjectDisposedException ex)
            {
                ClientStateLogger.LogWarning($"_loadLock ya descartado al liberar en LoadProductsAsync: {ex.Message}", nameof(InventoryViewModel));
            }
            catch (SemaphoreFullException ex)
            {
                ClientStateLogger.LogWarning($"_loadLock ya liberado en LoadProductsAsync: {ex.Message}", nameof(InventoryViewModel));
            }
        }
    }

    private async Task MergeProductsAsync(CancellationToken token = default)
    {
        try
        {
            await _loadLock.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            IsSearching = true;

            var queryText = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
            var result = await _productService.GetPagedAsync(queryText, _currentPage, PageSize, statusFilter: SelectedStatusFilter, token: token, categoryId: CategoryFilterIdForQuery);

            var fetchedDict = result.Items.ToDictionary(dto => dto.SKU, dto => dto);
            var existingSkus = Products.Select(p => p.SKU).ToHashSet();
            var newItemsToAdd = new System.Collections.Generic.List<ProductItemViewModel>();

            foreach (var dto in result.Items)
            {
                if (!existingSkus.Contains(dto.SKU))
                {
                    newItemsToAdd.Add(CreateItemViewModel(dto));
                }
            }

            void UpdateMerge()
            {
                // 1. Update existing items in place
                foreach (var item in Products.ToList())
                {
                    if (fetchedDict.TryGetValue(item.SKU, out var updatedDto))
                    {
                        item.UpdateFromDto(updatedDto);
                    }
                }

                // 2. Add new items
                foreach (var newItem in newItemsToAdd)
                {
                    Products.Add(newItem);
                }

                HasMore = result.HasMore;
                // 8.181-T2 (S5): el merge tambien re-dimensiona el modo "todos los filtrados".
                UpdateFilteredMatchCount(result.TotalCount);
            }

            if (!_dispatcherInvoker.CheckAccess())
            {
                _dispatcherInvoker.Invoke(UpdateMerge);
            }
            else
            {
                UpdateMerge();
            }
        }
        catch (OperationCanceledException)
        {
            ClientStateLogger.LogInfo("Fusión de productos cancelada.", nameof(InventoryViewModel));
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogError($"Fallo al fusionar los cambios del catálogo: {ex.Message}", nameof(InventoryViewModel));
            _dialogService?.ShowError("Error de Catálogo", $"Error al actualizar catálogo: {ex.Message}");
        }
        finally
        {
            IsSearching = false;
            try
            {
                _loadLock.Release();
            }
            catch (ObjectDisposedException ex)
            {
                ClientStateLogger.LogWarning($"_loadLock ya descartado al liberar en MergeProductsAsync: {ex.Message}", nameof(InventoryViewModel));
            }
            catch (SemaphoreFullException ex)
            {
                ClientStateLogger.LogWarning($"_loadLock ya liberado en MergeProductsAsync: {ex.Message}", nameof(InventoryViewModel));
            }
        }
    }

    public void ResetForLogout()
    {
        var oldCts = Interlocked.Exchange(ref _cancellationTokenSource, null);
        try
        {
            oldCts?.Cancel();
            oldCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        Products.Clear();
        CategoryFilterOptions.Clear();
        PageNumbers.Clear();

        _searchText = string.Empty;
        OnPropertyChanged(nameof(SearchText));
        _selectedCurrency = CurrencyDisplay.LocalCurrencyCode;
        OnPropertyChanged(nameof(SelectedCurrency));
        OnPropertyChanged(nameof(RetailPriceHeader));
        OnPropertyChanged(nameof(WholesalePriceHeader));
        ShowWholesale = false;
        _selectedStatusFilter = "active";
        OnPropertyChanged(nameof(SelectedStatusFilter));
        _selectedCategoryFilter = CategoryOption.AllFilter;
        OnPropertyChanged(nameof(SelectedCategoryFilter));

        CurrentPage = 1;
        TotalCount = 0;
        TotalPages = 1;
        PageSummary = "Página 1 de 1 (0 productos)";
        TargetPageInput = "1";
        SortBy = "name";
        IsSortDescending = false;
        HasMore = false;
        IsSearching = false;
        IsScanning = false;
        IsRefreshing = false;

        _selectedProductIds.Clear();
        _selectAllFiltered = false;
        _filteredMatchCount = 0;
        _isApplyingSelection = false;
        NotifySelectionChanged();

        _lastQuickActionKind = null;
        _lastQuickTarget = null;
        OnPropertyChanged(nameof(HasLastQuickRepeat));
        OnPropertyChanged(nameof(LastQuickRepeatIcon));
        OnPropertyChanged(nameof(LastQuickRepeatToolTip));
        RepeatLastActionCommand.NotifyCanExecuteChanged();

        InventoryHealth?.Dispose();
        InventoryHealth = null;
        IsHealthSectionActive = false;

        OnPropertyChanged(nameof(CanGoFirst));
        OnPropertyChanged(nameof(CanGoPrevious));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(CanGoLast));
        OnPropertyChanged(nameof(IsSortedByName));
        OnPropertyChanged(nameof(IsSortedBySku));
        OnPropertyChanged(nameof(IsSortedByStock));
        OnPropertyChanged(nameof(IsSortedByCost));
        OnPropertyChanged(nameof(IsSortedByPrice));
        NotifyPaginationCanExecute();

        RefreshSessionPermissions();
    }

    public void RefreshSessionPermissions()
    {
        NotifyCatalogMutationCommands();
    }

    public void Dispose()
    {
        InventoryHealth?.Dispose();
        InventoryHealth = null;

        var oldCts = Interlocked.Exchange(ref _cancellationTokenSource, null);
        try
        {
            oldCts?.Cancel();
            oldCts?.Dispose();
        }
        catch (ObjectDisposedException ex)
        {
            ClientStateLogger.LogWarning($"CTS ya descartado durante Dispose: {ex.Message}", nameof(InventoryViewModel));
        }

        try
        {
            _loadLock.Dispose();
        }
        catch (ObjectDisposedException ex)
        {
            ClientStateLogger.LogWarning($"_loadLock ya descartado durante Dispose: {ex.Message}", nameof(InventoryViewModel));
        }

        if (UserSession != null)
        {
            UserSession.PropertyChanged -= OnUserSessionPropertyChanged;
        }

        WeakReferenceMessenger.Default.UnregisterAll(this);
    }
}

