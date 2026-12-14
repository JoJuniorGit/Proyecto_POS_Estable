using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.Validation;

namespace Desktop.Client.ViewModels;

public partial class EditSaleDialogViewModel : ObservableObject, IDisposable
{
    private SaleDto? _sale;
    private decimal _exchangeRate = 1m;
    private IProductService? _productService;
    private CancellationTokenSource? _searchCts;

    private readonly ObservableCollection<EditableSaleItemVm> _items = new();
    private readonly Dictionary<int, decimal> _originalQuantities = new();
    private decimal _originalTotalBsS;

    [ObservableProperty]
    private string _title = "Editar Productos del Pedido";

    [ObservableProperty]
    private string _subheader = "-";

    [ObservableProperty]
    private string _newTotalText = "$0.00 (Bs.S 0,00)";

    /// <summary>Total persistido del pedido antes de esta edición (snapshot de la venta).</summary>
    public decimal OriginalTotalBsS => _originalTotalBsS;

    public decimal OriginalTotalUsd
    {
        get
        {
            if (_sale == null) return 0m;
            if (_sale.EffectiveTotalUSD > 0m) return _sale.EffectiveTotalUSD;

            decimal rate = _sale.AppliedRate > 0m ? _sale.AppliedRate : _exchangeRate;
            return rate > 0m
                ? Core.Helpers.PricingCalculator.ToUSD(_originalTotalBsS, rate)
                : _sale.TotalUSD;
        }
    }

    [ObservableProperty]
    private string _totalPaidText = "$0.00";

    [ObservableProperty]
    private string _remainingText = "$0.00";

    [ObservableProperty]
    private decimal _newTotalBsS;

    [ObservableProperty]
    private decimal _newTotalUsd;

    [ObservableProperty]
    private decimal _totalPaidBsS;

    [ObservableProperty]
    private decimal _totalPaidUsd;

    [ObservableProperty]
    private decimal _remainingBsS;

    [ObservableProperty]
    private decimal _remainingUsd;

    [ObservableProperty]
    private decimal _deltaBsS;

    [ObservableProperty]
    private string _deltaText = string.Empty;

    [ObservableProperty]
    private bool _hasTotalDelta;

    [ObservableProperty]
    private bool _deltaIsPositive;

    [ObservableProperty]
    private bool _hasPaid;

    [ObservableProperty]
    private bool _remainingIsPositive;

    [ObservableProperty]
    private bool _remainingIsZero;

    [ObservableProperty]
    private bool _remainingIsNegative;

    [ObservableProperty]
    private bool _isDirty;

    [ObservableProperty]
    private string _productCountText = "0 productos · 0 unidades";

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _validationMessage = string.Empty;

    [ObservableProperty]
    private bool _hasValidationError;

    [ObservableProperty]
    private bool _isSuggestionsOpen;

    [ObservableProperty]
    private IReadOnlyList<ProductQuickInfoDto> _suggestions = Array.Empty<ProductQuickInfoDto>();

    [ObservableProperty]
    private ProductQuickInfoDto? _selectedSuggestion;

    [ObservableProperty]
    private string _searchNotFoundMessage = string.Empty;

    [ObservableProperty]
    private bool _hasSearchNotFound;

    public event EventHandler<EditableSaleItemVm>? ProductAddedOrUpdated;
    public event EventHandler? FocusSearchRequested;
    public event EventHandler? SelectAllSearchRequested;

    public bool HasChanges { get; private set; }

    public bool IsOrderEmpty => _items.Count == 0;

    /// <summary>
    /// The confirmation button only enables for a real, savable edit: at least one line, a dirty
    /// order and a new total that does not fall below the amount already paid.
    /// </summary>
    public bool CanSave => _items.Count > 0 && IsDirty && RemainingBsS >= -0.01m;

    public IEnumerable<UpdateSaleItemDto>? ModifiedItems { get; private set; }

    public ObservableCollection<EditableSaleItemVm> Items => _items;

    public EditSaleDialogViewModel()
    {
    }

    public void LoadSale(SaleDto sale, decimal exchangeRate, IProductService? productService = null)
    {
        _sale = sale;
        _exchangeRate = exchangeRate > 0 ? exchangeRate : 1m;
        _productService = productService;

        Title = $"Editar Productos del Pedido #{sale.Id}";
        string customerName = sale.CustomerName ?? sale.Customer?.Name ?? "Consumidor Final";
        string customerCedula = sale.CustomerCedula ?? sale.Customer?.CedulaOrRif ?? "-";
        Subheader = $"{customerName} · {customerCedula}";

        _originalQuantities.Clear();
        foreach (var group in (sale.Items ?? new List<SaleItemDto>())
                     .GroupBy(item => item.ProductId))
        {
            _originalQuantities[group.Key] = group.Sum(item => item.Quantity);
        }

        _originalTotalBsS = sale.TotalBsS > 0m
            ? sale.TotalBsS
            : (sale.Items ?? new List<SaleItemDto>()).Sum(item => item.SubtotalBsS);

        _items.Clear();
        if (sale.Items != null)
        {
            bool isWholesaleSale = string.Equals(sale.PriceListType, "Wholesale", StringComparison.OrdinalIgnoreCase);
            foreach (var item in sale.Items)
            {
                var itemVm = new EditableSaleItemVm
                {
                    SaleItemId = item.Id,
                    ProductId = item.ProductId,
                    ProductName = item.ProductName,
                    IsFractional = item.IsFractional,
                    UnitOfMeasure = item.UnitOfMeasure,
                    // Referencias de catálogo: permiten recalcular en vivo la tarifa Mayor/Detal
                    // sin reenviar un precio de confianza. Sin ellas (payload previo) se conserva
                    // el precio persistido de la línea.
                    UnitPriceRetailUSD = item.RetailUnitPrice > 0m ? item.RetailUnitPrice : item.UnitPrice,
                    UnitPriceWholesaleUSD = item.WholesaleUnitPrice,
                    MinWholesaleQuantity = item.MinWholesaleQuantity,
                    HasWholesale = item.HasWholesale,
                    IsCustomPrice = item.IsCustomPrice,
                    ManualUnitPrice = item.UnitPrice,
                    Quantity = item.Quantity,
                    ExchangeRate = _exchangeRate,
                    RoundingRuleCashBs = item.RoundingRuleCashBs,
                    IsWholesaleSale = isWholesaleSale
                };

                AttachItemEvents(itemVm);
                _items.Add(itemVm);
            }
        }

        OnPropertyChanged(nameof(IsOrderEmpty));
        RefreshSummary();
    }

    private void AttachItemEvents(EditableSaleItemVm itemVm)
    {
        itemVm.OnQuantityChangedAction = RefreshSummary;
        itemVm.OnRemoveAction = () =>
        {
            _items.Remove(itemVm);
            RefreshSummary();
        };
    }

    [RelayCommand]
    private void SelectSuggestion()
    {
        if (SelectedSuggestion == null) return;
        AddOrIncrementProduct(SelectedSuggestion);
    }

    /// <summary>
    /// Enter contract shared with the POS search box: the popup's active/first item wins;
    /// without a selectable suggestion the typed value is resolved as a code/single result.
    /// </summary>
    [RelayCommand]
    private Task SubmitSearchOrScan(ProductQuickInfoDto? selected) => SubmitSearchOrScanAsync(selected);

    public async Task SubmitSearchOrScanAsync(ProductQuickInfoDto? selected = null)
    {
        if (selected is { Id: > 0 })
        {
            SelectedSuggestion = selected;
            AddOrIncrementProduct(selected);
            return;
        }

        if (IsSuggestionsOpen && SelectedSuggestion != null)
        {
            AddOrIncrementProduct(SelectedSuggestion);
            return;
        }

        if (IsSuggestionsOpen && Suggestions.Count > 0)
        {
            var exact = FindExactSkuMatch(Suggestions, SearchText);
            AddOrIncrementProduct(exact ?? Suggestions[0]);
            return;
        }

        var query = SearchText?.Trim();
        if (string.IsNullOrWhiteSpace(query) || _productService == null)
        {
            return;
        }

        CancelPendingSearch();
        try
        {
            var results = await _productService.GetSuggestionsAsync(query, activeOnly: true, CancellationToken.None);
            var valid = results?.Where(s => s.Id > 0).ToList() ?? new List<ProductQuickInfoDto>();

            if (valid.Count == 0)
            {
                HasSearchNotFound = true;
                SearchNotFoundMessage = "No se encontró ningún producto para ese código.";
                IsSuggestionsOpen = false;
                Suggestions = Array.Empty<ProductQuickInfoDto>();
                SelectAllSearchRequested?.Invoke(this, EventArgs.Empty);
                return;
            }

            var exactMatch = FindExactSkuMatch(valid, query);
            if (exactMatch != null || valid.Count == 1)
            {
                AddOrIncrementProduct(exactMatch ?? valid[0]);
                return;
            }

            Suggestions = valid;
            SelectedSuggestion = valid[0];
            IsSuggestionsOpen = true;
            HasSearchNotFound = false;
            SearchNotFoundMessage = string.Empty;
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogCrash(ex, "EditSaleDialogViewModel.SubmitSearchOrScanAsync");
        }
    }

    private static ProductQuickInfoDto? FindExactSkuMatch(IEnumerable<ProductQuickInfoDto> candidates, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var trimmed = query.Trim();
        return candidates.FirstOrDefault(p =>
            !string.IsNullOrWhiteSpace(p.SKU)
            && string.Equals(p.SKU.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private void AddOrIncrementProduct(ProductQuickInfoDto selectedProduct)
    {
        CancelPendingSearch();
        IsSuggestionsOpen = false;
        Suggestions = Array.Empty<ProductQuickInfoDto>();
        SearchText = string.Empty;
        SelectedSuggestion = null;
        HasSearchNotFound = false;
        SearchNotFoundMessage = string.Empty;

        EditableSaleItemVm targetItem;
        // Nunca fusionar con una línea bloqueada por precio manual: el mismo SKU entra como
        // línea nueva a catálogo y la manual conserva cantidad y precio.
        var existing = _items.FirstOrDefault(i => i.ProductId == selectedProduct.Id && !i.IsManualPrice);
        if (existing != null)
        {
            existing.Quantity += existing.StepAmount;
            targetItem = existing;
        }
        else
        {
            var newItem = new EditableSaleItemVm
            {
                SaleItemId = 0,
                ProductId = selectedProduct.Id,
                SKU = selectedProduct.SKU,
                ProductName = selectedProduct.Name,
                IsFractional = selectedProduct.IsFractional,
                UnitOfMeasure = selectedProduct.UnitOfMeasure,
                UnitPriceRetailUSD = selectedProduct.PriceRetailUSD > 0 ? selectedProduct.PriceRetailUSD : selectedProduct.PriceUSD,
                UnitPriceWholesaleUSD = selectedProduct.PriceWholesaleUSD > 0 ? selectedProduct.PriceWholesaleUSD : selectedProduct.PriceUSD,
                MinWholesaleQuantity = selectedProduct.MinWholesaleQuantity,
                HasWholesale = selectedProduct.HasWholesale,
                Quantity = 1m,
                ExchangeRate = _exchangeRate,
                RoundingRuleCashBs = selectedProduct.RoundingRuleCashBs,
                IsWholesaleSale = string.Equals(_sale?.PriceListType, "Wholesale", StringComparison.OrdinalIgnoreCase)
            };

            AttachItemEvents(newItem);
            _items.Add(newItem);
            targetItem = newItem;
        }

        OnPropertyChanged(nameof(IsOrderEmpty));
        RefreshSummary();
        ProductAddedOrUpdated?.Invoke(this, targetItem);
        FocusSearchRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSearchTextChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            HasSearchNotFound = false;
            SearchNotFoundMessage = string.Empty;
        }

        SearchProductsAsync(value).SafeFireAndForget("EditSaleDialogViewModel.SearchTextChanged");
    }

    private void CancelPendingSearch()
    {
        try
        {
            var cts = Interlocked.Exchange(ref _searchCts, null);
            cts?.Cancel();
            cts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task SearchProductsAsync(string query)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(query) || _productService == null)
            {
                IsSuggestionsOpen = false;
                Suggestions = Array.Empty<ProductQuickInfoDto>();
                SelectedSuggestion = null;
                HasSearchNotFound = false;
                SearchNotFoundMessage = string.Empty;
                return;
            }

            try
            {
                _searchCts?.Cancel();
                _searchCts?.Dispose();
            }
            catch (ObjectDisposedException) { }

            _searchCts = new CancellationTokenSource();
            var token = _searchCts.Token;

            await Task.Delay(200, token);
            if (token.IsCancellationRequested) return;

            var suggestions = await _productService.GetSuggestionsAsync(query, activeOnly: true, token);
            if (token.IsCancellationRequested) return;

            var validSuggestions = suggestions?.Where(s => s.Id > 0).ToList() ?? new List<ProductQuickInfoDto>();

            Suggestions = validSuggestions;
            SelectedSuggestion = null;

            IsSuggestionsOpen = validSuggestions.Any() && SearchText.Trim().Length > 0;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_searchCts?.IsCancellationRequested == true) return;

            Core.Logging.AppLogger.LogCrash(ex, "EditSaleDialogViewModel.SearchProductsAsync");
            Suggestions = Array.Empty<ProductQuickInfoDto>();
            SelectedSuggestion = null;
            IsSuggestionsOpen = false;
        }
    }

    [RelayCommand]
    private void ClearSearch()
    {
        SearchText = string.Empty;
        Suggestions = Array.Empty<ProductQuickInfoDto>();
        IsSuggestionsOpen = false;
        HasSearchNotFound = false;
        SearchNotFoundMessage = string.Empty;
        FocusSearchRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Close()
    {
        HasChanges = false;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel()
    {
        // Esc/atrás: primero limpia el buscador y el desplegable; luego cierra el modal.
        if (IsSuggestionsOpen || !string.IsNullOrWhiteSpace(SearchText) || HasSearchNotFound)
        {
            ClearSearch();
            return;
        }

        Close();
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save()
    {
        if (_sale == null)
        {
            Close();
            return;
        }

        if (_items.Count == 0)
        {
            return;
        }

        HasValidationError = false;
        ValidationMessage = string.Empty;

        decimal newTotalUsd = _items.Sum(i => i.Subtotal);
        if (newTotalUsd < _sale.TotalPaidUSD - 0.01m)
        {
            HasValidationError = true;
            ValidationMessage = $"El nuevo total del pedido (${CurrencyDisplay.Number(newTotalUsd)}) no puede ser menor al monto ya abonado por el cliente (${CurrencyDisplay.Number(_sale.TotalPaidUSD)}).";
            return;
        }

        ModifiedItems = _items.Select(i => new UpdateSaleItemDto
        {
            SaleItemId = i.SaleItemId,
            ProductId = i.ProductId,
            Quantity = i.Quantity,
            UnitPrice = i.UnitPrice
        }).ToList();

        HasChanges = true;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    public void RefreshSummary()
    {
        if (_sale == null) return;

        decimal newTotalUsd = _items.Sum(i => i.Subtotal);
        decimal newTotalBsS = _items.Sum(i => i.SubtotalBsS);

        // ANEXO XV: paridad del monto redondeado en cuentas abiertas — el $ del resumen es el
        // inverso del Bs.S EFECTIVO (suma por linea) a la tasa anclada de la venta; el restante
        // refleja lo ya abonado en Bs.S (mismo criterio de la liquidacion del checkout).
        decimal rate = _sale.AppliedRate > 0m ? _sale.AppliedRate : _exchangeRate;
        decimal effectiveTotalUsd = newTotalBsS > 0m && rate > 0m
            ? Core.Helpers.PricingCalculator.ToUSD(newTotalBsS, rate)
            : newTotalUsd;

        decimal paidBsS = _sale.Payments?.Sum(p => p.AmountBsS > 0m
            ? p.AmountBsS
            : p.Amount * (p.ExchangeRate > 0m ? p.ExchangeRate : rate)) ?? 0m;
        decimal remainingBsS = newTotalBsS - paidBsS;
        decimal remainingUsd = rate > 0m
            ? Core.Helpers.PricingCalculator.ToUSD(remainingBsS, rate)
            : newTotalUsd - _sale.TotalPaidUSD;

        NewTotalBsS = newTotalBsS;
        NewTotalUsd = effectiveTotalUsd;
        TotalPaidBsS = paidBsS;
        TotalPaidUsd = _sale.TotalPaidUSD;
        RemainingBsS = remainingBsS;
        RemainingUsd = remainingUsd;
        DeltaBsS = newTotalBsS - _originalTotalBsS;
        HasTotalDelta = Math.Abs(DeltaBsS) >= 0.01m;
        DeltaIsPositive = DeltaBsS > 0m;
        DeltaText = HasTotalDelta
            ? $"{(DeltaIsPositive ? "+" : "-")}{CurrencyDisplay.FormatSecondary(Math.Abs(DeltaBsS))}"
            : string.Empty;
        HasPaid = paidBsS > 0.005m;
        RemainingIsPositive = remainingBsS > 0.005m;
        RemainingIsZero = Math.Abs(remainingBsS) <= 0.005m;
        RemainingIsNegative = remainingBsS < -0.005m;

        IsDirty = ComputeIsDirty();
        ProductCountText = BuildProductCountText();

        NewTotalText = $"{CurrencyDisplay.FormatPrimary(effectiveTotalUsd)} ({CurrencyDisplay.FormatSecondary(newTotalBsS)})";
        TotalPaidText = CurrencyDisplay.FormatPrimary(_sale.TotalPaidUSD);
        RemainingText = CurrencyDisplay.FormatPrimary(remainingUsd);

        OnPropertyChanged(nameof(OriginalTotalBsS));
        OnPropertyChanged(nameof(OriginalTotalUsd));
        OnPropertyChanged(nameof(IsOrderEmpty));
        OnPropertyChanged(nameof(CanSave));
        SaveCommand.NotifyCanExecuteChanged();
    }

    private bool ComputeIsDirty()
    {
        if (_items.Count != _originalQuantities.Count) return true;

        foreach (var item in _items)
        {
            if (!_originalQuantities.TryGetValue(item.ProductId, out var originalQuantity)
                || originalQuantity != item.Quantity)
            {
                return true;
            }
        }

        return false;
    }

    private string BuildProductCountText()
    {
        int products = _items.Count;
        decimal units = _items.Sum(item => item.Quantity);
        string productLabel = products == 1 ? "producto" : "productos";
        string unitLabel = units == 1m ? "unidad" : "unidades";
        return $"{products} {productLabel} · {QuantityInputParser.Format(units)} {unitLabel}";
    }

    public event EventHandler? CloseRequested;

    public void Dispose()
    {
        var oldCts = Interlocked.Exchange(ref _searchCts, null);
        try
        {
            oldCts?.Cancel();
            oldCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}