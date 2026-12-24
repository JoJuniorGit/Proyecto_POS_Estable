using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Core.Common;
using Desktop.Client.Services;
using Core.DTOs;
using Desktop.Client.Helpers;
using Desktop.Client.Messages;
using Desktop.Client.Presentation;
using Desktop.Client.Sync;

namespace Desktop.Client.ViewModels;

public partial class SalesHistoryViewModel : ObservableObject, IDisposable
{
    private readonly ISalesService _salesService;
    private readonly ISettingsService? _settingsService;
    private readonly OfflineSalesService? _offlineSales;
    private readonly IDailyClosureClientService? _closureClient;
    private readonly Action<Action> _dispatchAction;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _selectionCts;
    private bool _hasLoaded;
    private bool _isDirty;
    private bool _invoicingEnabled;
    private DateTime _currentBusinessDay;
    private bool _userSelectedBusinessDay;

    public bool InvoicingEnabled
    {
        get => _invoicingEnabled;
        private set
        {
            if (SetProperty(ref _invoicingEnabled, value))
            {
                OnPropertyChanged(nameof(InvoiceColumnHeader));
                OnPropertyChanged(nameof(HistorySearchLabel));
            }
        }
    }

    public string InvoiceColumnHeader => InvoicingEnabled ? "N° Factura" : "Comprobante";
    public string HistorySearchLabel => InvoicingEnabled
        ? "Buscar (Factura / Cliente / Cajero)"
        : "Buscar (Comprobante / Cliente / Cajero)";

    private ObservableCollection<SaleHistoryDto> _sales = new();
    public ObservableCollection<SaleHistoryDto> Sales
    {
        get => _sales;
        private set => SetProperty(ref _sales, value);
    }

    private SaleHistoryDto? _selectedSale;
    public SaleHistoryDto? SelectedSale
    {
        get => _selectedSale;
        set
        {
            if (SetProperty(ref _selectedSale, value))
            {
                OnSelectedSaleChanged(value);
            }
        }
    }

    private ObservableCollection<SaleItemHistoryDto> _selectedSaleItems = new();
    public ObservableCollection<SaleItemHistoryDto> SelectedSaleItems
    {
        get => _selectedSaleItems;
        private set => SetProperty(ref _selectedSaleItems, value);
    }

    private ObservableCollection<PaymentDetailDto> _selectedSalePayments = new();
    public ObservableCollection<PaymentDetailDto> SelectedSalePayments
    {
        get => _selectedSalePayments;
        private set => SetProperty(ref _selectedSalePayments, value);
    }

    private bool _isDetailDebouncing;
    public bool IsDetailDebouncing
    {
        get => _isDetailDebouncing;
        set => SetProperty(ref _isDetailDebouncing, value);
    }

    private bool _isDetailFetching;
    public bool IsDetailFetching
    {
        get => _isDetailFetching;
        set => SetProperty(ref _isDetailFetching, value);
    }

    private string? _detailErrorMessage;
    public string? DetailErrorMessage
    {
        get => _detailErrorMessage;
        set => SetProperty(ref _detailErrorMessage, value);
    }

    private decimal _detailSubtotalBsS;
    public decimal DetailSubtotalBsS
    {
        get => _detailSubtotalBsS;
        set => SetProperty(ref _detailSubtotalBsS, value);
    }

    private decimal _detailAppliedRate;
    public decimal DetailAppliedRate
    {
        get => _detailAppliedRate;
        set => SetProperty(ref _detailAppliedRate, value);
    }

    private decimal _detailTotalUsd;
    public decimal DetailTotalUSD
    {
        get => _detailTotalUsd;
        set => SetProperty(ref _detailTotalUsd, value);
    }

    private decimal _detailTotalBsS;
    public decimal DetailTotalBsS
    {
        get => _detailTotalBsS;
        set => SetProperty(ref _detailTotalBsS, value);
    }

    private string _detailDateLocalFormatted = string.Empty;
    public string DetailDateLocalFormatted
    {
        get => _detailDateLocalFormatted;
        set => SetProperty(ref _detailDateLocalFormatted, value);
    }

    private bool _isDetailOpen;
    /// <summary>Estado del slide-over de inspección de factura; se abre al seleccionar una venta.</summary>
    public bool IsDetailOpen
    {
        get => _isDetailOpen;
        set => SetProperty(ref _isDetailOpen, value);
    }

    private OrderDetailDrawerModel? _detailModel;
    /// <summary>Proyección completa que consume el slide-over compartido (Historial y Pedidos).</summary>
    public OrderDetailDrawerModel? DetailModel
    {
        get => _detailModel;
        set => SetProperty(ref _detailModel, value);
    }

    private decimal _totalUsdForThePeriod;
    /// <summary>Equivalente primario del período filtrado; solo se presenta en régimen Dual.</summary>
    public decimal TotalUsdForThePeriod
    {
        get => _totalUsdForThePeriod;
        set => SetProperty(ref _totalUsdForThePeriod, value);
    }

    private DateTime? _selectedBusinessDay;
    /// <summary>
    /// Fecha de caja seleccionada en el historial. Filtra por BusinessDay (el mismo día como
    /// inicio y fin); por defecto sigue al día de caja abierto actual y cambia tras un cierre.
    /// </summary>
    public DateTime? SelectedBusinessDay
    {
        get => _selectedBusinessDay;
        set
        {
            var normalized = value?.Date;
            if (SetProperty(ref _selectedBusinessDay, normalized))
            {
                _userSelectedBusinessDay = true;
                LoadHistoryAsync().SafeFireAndForget("SalesHistoryViewModel.SelectedBusinessDayChanged");
            }
        }
    }

    private string _searchText = string.Empty;
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                DebounceSearchAsync(value).SafeFireAndForget("SalesHistoryViewModel.DebounceSearch");
            }
        }
    }

    private CancellationTokenSource? _searchDebounceCts;

    private async Task DebounceSearchAsync(string term)
    {
        var newCts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _searchDebounceCts, newCts);
        try
        {
            oldCts?.Cancel();
            oldCts?.Dispose();
        }
        catch (ObjectDisposedException) { }

        var token = newCts.Token;
        try
        {
            await Task.Delay(300, token);
            if (token.IsCancellationRequested) return;
            CurrentPage = 1;
            await LoadHistoryAsync();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private int _currentPage = 1;
    public int CurrentPage
    {
        get => _currentPage;
        set
        {
            if (SetProperty(ref _currentPage, value))
            {
                NotifyPaginationCanExecute();
            }
        }
    }

    private int _pageSize = 25;
    public int PageSize
    {
        get => _pageSize;
        set
        {
            if (SetProperty(ref _pageSize, value))
            {
                NotifyPaginationCanExecute();
            }
        }
    }

    private int _totalItems = 0;
    public int TotalItems
    {
        get => _totalItems;
        set
        {
            if (SetProperty(ref _totalItems, value))
            {
                NotifyPaginationCanExecute();
            }
        }
    }

    public ObservableCollection<PageNumberItem> PageNumbers { get; } = new();

    private string _pageSummary = string.Empty;
    public string PageSummary
    {
        get => _pageSummary;
        set => SetProperty(ref _pageSummary, value);
    }

    private string _targetPageInput = "1";
    public string TargetPageInput
    {
        get => _targetPageInput;
        set => SetProperty(ref _targetPageInput, value);
    }

    public int TotalPages => _totalItems > 0 ? (int)Math.Ceiling((double)_totalItems / _pageSize) : 1;

    public bool CanGoFirst => _currentPage > 1 && TotalPages > 1;
    public bool CanGoPrevious => _currentPage > 1 && TotalPages > 1;
    public bool CanGoNext => _currentPage < TotalPages && TotalPages > 1;
    public bool CanGoLast => _currentPage < TotalPages && TotalPages > 1;
    public bool CanGoToPreviousPage => CanGoPrevious;
    public bool CanGoToNextPage => CanGoNext;

    public string PaginationPageText => $"Página {_currentPage} de {TotalPages}";

    public string PaginationSummaryText
    {
        get
        {
            if (_totalItems <= 0) return "Mostrando 0 registros";
            int start = (_currentPage - 1) * _pageSize + 1;
            int end = Math.Min(_currentPage * _pageSize, _totalItems);
            return $"Mostrando {start}-{end} de {_totalItems}";
        }
    }

    public void UpdatePageNumbers()
    {
        PageNumbers.Clear();

        if (TotalPages <= 0 || _totalItems == 0)
        {
            CurrentPage = 0;
            PageSummary = "Pág. 0 de 0 · 0 ventas";
            TargetPageInput = "0";
            NotifyPaginationCanExecute();
            return;
        }

        if (CurrentPage <= 0) CurrentPage = 1;
        if (CurrentPage > TotalPages) CurrentPage = TotalPages;

        int startPage = Math.Max(1, CurrentPage - 2);
        int endPage = Math.Min(TotalPages, CurrentPage + 2);

        for (int p = startPage; p <= endPage; p++)
        {
            PageNumbers.Add(new PageNumberItem
            {
                PageNumber = p,
                IsActive = (p == CurrentPage)
            });
        }

        PageSummary = $"Pág. {CurrentPage} de {TotalPages} · {_totalItems} ventas";
        TargetPageInput = CurrentPage.ToString();
        NotifyPaginationCanExecute();
    }

    public void NotifyPaginationCanExecute()
    {
        OnPropertyChanged(nameof(TotalPages));
        OnPropertyChanged(nameof(PaginationPageText));
        OnPropertyChanged(nameof(PaginationSummaryText));
        OnPropertyChanged(nameof(CanGoFirst));
        OnPropertyChanged(nameof(CanGoPrevious));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(CanGoLast));
        OnPropertyChanged(nameof(CanGoToPreviousPage));
        OnPropertyChanged(nameof(CanGoToNextPage));
    }

    private bool _isLoading = false;
    public bool IsLoading
    {
        get => _isLoading;
        set => SetProperty(ref _isLoading, value);
    }

    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        set => SetProperty(ref _errorMessage, value);
    }

    private decimal _totalBsSForThePeriod;
    public decimal TotalBsSForThePeriod
    {
        get => _totalBsSForThePeriod;
        set => SetProperty(ref _totalBsSForThePeriod, value);
    }

    public SalesHistoryViewModel(
        ISalesService salesService,
        Action<Action>? dispatchAction = null,
        ISettingsService? settingsService = null,
        OfflineSalesService? offlineSales = null,
        IDailyClosureClientService? closureClient = null)
    {
        _salesService = salesService;
        _settingsService = settingsService;
        _offlineSales = offlineSales;
        _closureClient = closureClient;
        _dispatchAction = dispatchAction ?? (action => action());

        // Hotfix (CI/timezone): el backend interpreta las fechas del historial como DÍAS CALENDARIO
        // DE VENEZUELA (UTC-4; ver TimeZoneHelper.GetUtcRange) — el default debe ser la jornada VE,
        // no la fecha local de la máquina: en un cliente fuera de VE divergían y la venta recién
        // hecha quedaba fuera del rango "Hoy" (fallo determinista entre 00:00Z y 04:00Z).
        var venezuelaToday = Core.Helpers.TimeZoneHelper.GetVenezuelaDate().ToDateTime(TimeOnly.MinValue);
        _currentBusinessDay = venezuelaToday;
        _selectedBusinessDay = venezuelaToday;

        WeakReferenceMessenger.Default.Register<TimeZoneChangedMessage>(this, (_r, _m) =>
        {
            _dispatchAction(() => LoadHistoryAsync().SafeFireAndForget("SalesHistoryViewModel.TimeZoneChanged"));
        });

        WeakReferenceMessenger.Default.Register<SaleCompletedNotificationMessage>(this, (_r, _m) =>
        {
            _isDirty = true;
        });

        WeakReferenceMessenger.Default.Register<ShiftClosedMessage>(this, (_r, _m) =>
        {
            _dispatchAction(() => OnShiftClosedAsync().SafeFireAndForget("SalesHistoryViewModel.ShiftClosed"));
        });
    }

    public async Task EnsureLoadedAsync()
    {
        if (_settingsService is not null)
        {
            InvoicingEnabled = await _settingsService.GetInvoicingEnabledAsync();
        }

        if (await RefreshCurrentBusinessDayAsync())
        {
            CurrentPage = 1;
            _isDirty = true;
        }

        if (!_hasLoaded || _isDirty)
        {
            _hasLoaded = true;
            _isDirty = false;
            await LoadHistoryAsync();
        }
    }

    private async Task OnShiftClosedAsync()
    {
        if (!await RefreshCurrentBusinessDayAsync())
        {
            return;
        }

        CurrentPage = 1;
        _isDirty = false;
        _hasLoaded = true;
        await LoadHistoryAsync();
    }

    /// <summary>
    /// Sincroniza el día de caja abierto con el servidor (último cierre + 1). Devuelve true solo
    /// si el valor por defecto cambió y el usuario no había elegido otra fecha manualmente.
    /// </summary>
    private async Task<bool> RefreshCurrentBusinessDayAsync()
    {
        DateOnly? serverDay = null;
        if (_closureClient is not null)
        {
            try
            {
                serverDay = await _closureClient.GetCurrentBusinessDayAsync();
            }
            catch
            {
                // Sin red o endpoint no disponible: se conserva la fecha local como fallback.
            }
        }

        var next = (serverDay ?? Core.Helpers.TimeZoneHelper.GetVenezuelaDate()).ToDateTime(TimeOnly.MinValue);
        _currentBusinessDay = next;
        if (_userSelectedBusinessDay || _selectedBusinessDay?.Date == next.Date)
        {
            return false;
        }

        _selectedBusinessDay = next;
        OnPropertyChanged(nameof(SelectedBusinessDay));
        return true;
    }

    private void OnSelectedSaleChanged(SaleHistoryDto? _value)
    {
        if (_value != null)
        {
            IsDetailOpen = true;
            DetailDateLocalFormatted = _value.DateLocal.ToString("dd/MM/yyyy · hh:mm tt", CultureInfo.CurrentCulture);
            DetailAppliedRate = _value.AppliedRate;
            // ANEXO XIII: el "Total USD" del panel muestra el efectivo (inverso del Bs.S cobrado).
            DetailTotalUSD = _value.EffectiveTotalUSD;
            DetailTotalBsS = _value.TotalBsS;
            DetailSubtotalBsS = 0;
            DetailErrorMessage = null;
        }
        else
        {
            IsDetailOpen = false;
        }

        NotifyInvoiceNavigationCanExecute();
        LoadSelectedSaleDetailsWithDebounceAsync(_value).SafeFireAndForget("SalesHistoryViewModel.SelectedSaleDetails");
        RefreshDetailModel();
    }

    /// <summary>Índice de la venta inspeccionada dentro de la página actual (-1 si no hay selección).</summary>
    private int SelectedInvoiceIndex => SelectedSale is null ? -1 : Sales.IndexOf(SelectedSale);

    public bool CanGoPreviousInvoice => SelectedInvoiceIndex > 0;
    public bool CanGoNextInvoice => SelectedInvoiceIndex >= 0 && SelectedInvoiceIndex < Sales.Count - 1;

    /// <summary>Abre el slide-over para la fila indicada (botón "Ver" y clic de fila).</summary>
    [RelayCommand]
    private void OpenDetail(SaleHistoryDto? sale)
    {
        if (sale is null) return;

        if (!ReferenceEquals(SelectedSale, sale))
        {
            SelectedSale = sale;
        }

        IsDetailOpen = true;
        NotifyInvoiceNavigationCanExecute();
    }

    [RelayCommand(CanExecute = nameof(CanGoPreviousInvoice))]
    private void PreviousInvoice()
    {
        int index = SelectedInvoiceIndex;
        if (index > 0)
        {
            SelectedSale = Sales[index - 1];
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoNextInvoice))]
    private void NextInvoice()
    {
        int index = SelectedInvoiceIndex;
        if (index >= 0 && index < Sales.Count - 1)
        {
            SelectedSale = Sales[index + 1];
        }
    }

    private void NotifyInvoiceNavigationCanExecute()
    {
        OnPropertyChanged(nameof(CanGoPreviousInvoice));
        OnPropertyChanged(nameof(CanGoNextInvoice));
        PreviousInvoiceCommand.NotifyCanExecuteChanged();
        NextInvoiceCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void CloseDetail()
    {
        // Limpia la selección: el DataGrid vuelve a reposo y cualquier clic reabre el inspector.
        SelectedSale = null;
    }

    [RelayCommand]
    private async Task RetryQuarantinedSaleAsync(SaleHistoryDto? sale)
    {
        if (sale is null || !sale.CanRetrySync || _offlineSales is null)
        {
            return;
        }

        try
        {
            if (await _offlineSales.RetryLocalSaleAsync(sale.SyncId))
            {
                ErrorMessage = null;
                await LoadHistoryAsync();
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"No se pudo reencolar la venta en cuarentena: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task LoadHistoryAsync()
    {
        var newCts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _searchCts, newCts);
        try
        {
            oldCts?.Cancel();
            oldCts?.Dispose();
        }
        catch (ObjectDisposedException) { }

        var _token = newCts.Token;

        IsLoading = true;
        ErrorMessage = null;

        try
        {
            int serverPage = CurrentPage > 0 ? CurrentPage : 1;
            var businessDay = SelectedBusinessDay;
            var (_items, _total) = await _salesService.GetSalesHistoryAsync(serverPage, PageSize, businessDay, businessDay, SearchText, _token);

            if (_token.IsCancellationRequested) return;

            var buffer = _items;
            int total = _total;
            int skipGuard = 0;
            while (serverPage * PageSize < total && skipGuard < 50 && buffer.Any() && !buffer.Any(IsSaleVisible))
            {
                serverPage++;
                skipGuard++;
                buffer = (await _salesService.GetSalesHistoryAsync(serverPage, PageSize, businessDay, businessDay, SearchText, _token)).Item1;
                if (_token.IsCancellationRequested) return;
            }

            if (CurrentPage != serverPage)
            {
                CurrentPage = serverPage;
            }

            foreach (var _item in buffer)
            {
                _knownCashiers.Add(_item.CashierName);
            }
            ReplaceCollection(Cashiers, _knownCashiers.OrderBy(_c => _c, StringComparer.OrdinalIgnoreCase));

            _pageBuffer = buffer.ToList();
            TotalItems = total;
            ApplyCurrentPageFilter();
            UpdatePageNumbers();
            SelectedSale = null;
            ClearSelectedDetailState();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception _ex)
        {
            if (!_token.IsCancellationRequested)
            {
                ErrorMessage = $"Error al cargar historial de ventas: {_ex.Message}";
            }
        }
        finally
        {
            if (!_token.IsCancellationRequested)
            {
                IsLoading = false;
            }
        }
    }

    [RelayCommand]
    private async Task FirstPageAsync()
    {
        if (CanGoFirst)
        {
            CurrentPage = 1;
            await LoadHistoryAsync();
        }
    }

    [RelayCommand]
    private async Task PreviousPageAsync()
    {
        if (CanGoPrevious)
        {
            CurrentPage--;
            await LoadHistoryAsync();
        }
    }

    [RelayCommand]
    private async Task NextPageAsync()
    {
        if (CanGoNext)
        {
            CurrentPage++;
            await LoadHistoryAsync();
        }
    }

    [RelayCommand]
    private async Task LastPageAsync()
    {
        if (CanGoLast)
        {
            CurrentPage = TotalPages;
            await LoadHistoryAsync();
        }
    }

    [RelayCommand]
    private async Task GoToPageAsync(int page)
    {
        if (page >= 1 && page <= TotalPages && page != CurrentPage)
        {
            CurrentPage = page;
            await LoadHistoryAsync();
        }
    }

    [RelayCommand]
    private async Task SubmitGoToPageAsync()
    {
        if (int.TryParse(TargetPageInput, out int target) && TotalPages > 0)
        {
            int clamped = Math.Clamp(target, 1, TotalPages);
            if (clamped != CurrentPage)
            {
                CurrentPage = clamped;
                await LoadHistoryAsync();
            }
            else
            {
                TargetPageInput = CurrentPage.ToString();
            }
        }
        else
        {
            TargetPageInput = CurrentPage > 0 ? CurrentPage.ToString() : "1";
        }
    }

    private async Task LoadSelectedSaleDetailsWithDebounceAsync(SaleHistoryDto? _selectedSaleItem)
    {
        var newCts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _selectionCts, newCts);
        try
        {
            oldCts?.Cancel();
            oldCts?.Dispose();
        }
        catch (ObjectDisposedException) { }

        if (_selectedSaleItem is null)
        {
            ClearSelectedDetailState();
            return;
        }

        var _token = newCts.Token;
        var _saleId = _selectedSaleItem.Id;

        _dispatchAction(() =>
        {
            ReplaceCollection(SelectedSaleItems, Array.Empty<SaleItemHistoryDto>());
            ReplaceCollection(SelectedSalePayments, Array.Empty<PaymentDetailDto>());
        });
        IsDetailDebouncing = true;
        IsDetailFetching = false;
        DetailErrorMessage = null;

        try
        {
            await Task.Delay(200, _token);

            if (_token.IsCancellationRequested)
                return;

            IsDetailDebouncing = false;
            IsDetailFetching = true;
            RefreshDetailModel();

            var _detail = await _salesService.GetSaleHistoryDetailAsync(_saleId, _token);

            if (_token.IsCancellationRequested)
                return;

            _dispatchAction(() =>
            {
                ReplaceCollection(SelectedSaleItems, _detail.Items);
                ReplaceCollection(SelectedSalePayments, _detail.Payments);
                DetailDateLocalFormatted = _detail.DateLocal.ToString("dd/MM/yyyy · hh:mm tt", CultureInfo.CurrentCulture);
                DetailAppliedRate = _detail.AppliedRate;
                // ANEXO XIII: idem precarga — el detalle confirmado tambien muestra el efectivo.
                DetailTotalUSD = _detail.EffectiveTotalUSD;
                DetailTotalBsS = _detail.TotalBsS;
                DetailSubtotalBsS = _detail.Items.Sum(_i => _i.SubtotalBsS);
                IsDetailFetching = false;
                RefreshDetailModel();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception _ex)
        {
            if (!_token.IsCancellationRequested)
            {
                _dispatchAction(() =>
                {
                    DetailErrorMessage = $"Error al cargar detalle de la venta: {_ex.Message}";
                    ReplaceCollection(SelectedSaleItems, Array.Empty<SaleItemHistoryDto>());
                    ReplaceCollection(SelectedSalePayments, Array.Empty<PaymentDetailDto>());
                    DetailSubtotalBsS = 0;
                    IsDetailFetching = false;
                    RefreshDetailModel();
                });
            }
        }
    }

    private void ClearSelectedDetailState()
    {
        IsDetailDebouncing = false;
        IsDetailFetching = false;
        DetailErrorMessage = null;
        IsDetailOpen = false;
        DetailModel = null;
        DetailAppliedRate = 0;
        DetailTotalUSD = 0;
        DetailTotalBsS = 0;
        DetailDateLocalFormatted = string.Empty;
        DetailSubtotalBsS = 0;
        _dispatchAction(() =>
        {
            ReplaceCollection(SelectedSaleItems, Array.Empty<SaleItemHistoryDto>());
            ReplaceCollection(SelectedSalePayments, Array.Empty<PaymentDetailDto>());
        });
    }

    /// <summary>
    /// Rebuilds the shared drawer projection from the current selection, headers, items, payments
    /// and loading/error state. Called after every mutation so the control stays a dumb renderer.
    /// </summary>
    private void RefreshDetailModel()
    {
        if (SelectedSale is null)
        {
            DetailModel = null;
            return;
        }

        DetailModel = OrderDetailProjection.FromCompletedSale(
            SelectedSale,
            SelectedSaleItems,
            SelectedSalePayments,
            DetailAppliedRate,
            DetailTotalUSD,
            DetailTotalBsS,
            IsDetailDebouncing || IsDetailFetching,
            IsDetailFetching ? "Obteniendo datos..." : "Cargando detalles...",
            DetailErrorMessage,
            InvoicingEnabled ? "Factura" : "Comprobante");
    }

    private static void ReplaceCollection<T>(ObservableCollection<T> _target, IEnumerable<T> _source)
    {
        _target.Clear();
        foreach (var _item in _source)
        {
            _target.Add(_item);
        }
    }

    public void Dispose()
    {
        foreach (var cts in new[] { _searchCts, _selectionCts, _searchDebounceCts })
        {
            if (cts == null) continue;
            cts.Cancel();
            cts.Dispose();
        }
        _searchCts = null;
        _selectionCts = null;
        _searchDebounceCts = null;
        WeakReferenceMessenger.Default.UnregisterAll(this);
        GC.SuppressFinalize(this);
    }
}
