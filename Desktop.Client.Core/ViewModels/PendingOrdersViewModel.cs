using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Desktop.Client.Messages;
using Desktop.Client.Presentation;
using Desktop.Client.Services;
using Core.DTOs;
using Core.Entities;
using Core.Diagnostics;
using Core.Logging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

public partial class PendingOrdersViewModel : PaginatedListViewModelBase, IDisposable, ISessionResettable
{
    private readonly ISalesService _salesService;
    private readonly IExchangeRateService _exchangeRateService;
    private readonly IPaymentService _paymentService;
    private readonly IDialogService _dialogService;
    private readonly UserSession? _userSession;
    private readonly ICustomerCreditClientService? _customerCreditService;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExchangeRateDisplay))]
    private decimal _currentExchangeRate = 1m;

    [ObservableProperty]
    private string? _successMessage;

    [ObservableProperty]
    private bool _isDetailOpen;

    [ObservableProperty]
    private OrderDetailDrawerModel? _detailModel;

    [ObservableProperty]
    private bool _isDetailBusy;

    private SaleDto? _detailSale;
    public SaleDto? DetailSale
    {
        get => _detailSale;
        private set
        {
            if (!SetProperty(ref _detailSale, value)) return;

            DetailModel = value is null
                ? null
                : OrderDetailProjection.FromPendingSale(value, CurrentExchangeRate);
            NotifyDetailNavigation();
        }
    }

    private const int SearchDebounceMilliseconds = 300;

    private bool _loaded;
    private int _loadGeneration;
    private int? _reloadPage;
    private CancellationTokenSource? _searchCts;

    /// <summary>Test seam: the debounced reload triggered by the last search change.</summary>
    public Task SearchRefreshTask { get; private set; } = Task.CompletedTask;

    public ObservableCollection<SaleDto> PendingSales { get; } = new();

    /// <summary>S1: the grid holds the current server page; text search runs on the backend.</summary>
    public IEnumerable<SaleDto> FilteredPendingSales => PendingSales;

    protected override bool IsPaginationBusy => IsLoading;

    partial void OnSearchQueryChanged(string value)
    {
        NotifyListPresentation();
        ScheduleSearchReload();
    }

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEmptyState));
        NotifyPaginationBusyChanged();
    }

    partial void OnCurrentExchangeRateChanged(decimal value)
    {
        if (IsDetailOpen && _detailSale is not null)
        {
            DetailModel = OrderDetailProjection.FromPendingSale(_detailSale, value);
        }
    }

    partial void OnIsDetailBusyChanged(bool value) => NotifyDetailActionState();

    public int PendingCount => TotalCount;
    public int VisibleCount => PendingSales.Count;
    public decimal FilteredTotalLocal => PendingSales.Sum(item => item.TotalBsS);
    public decimal FilteredTotalUsd => PendingSales.Sum(item => item.EffectiveTotalUSD);
    public bool ShowEmptyState => _loaded && !IsLoading && PendingSales.Count == 0;
    public string EmptyStateTitle => TotalCount == 0
        ? "No hay pedidos en espera"
        : "Sin resultados para tu búsqueda";
    public string EmptyStateSubtitle => TotalCount == 0
        ? "Los pedidos pendientes de pago aparecerán aquí."
        : "Prueba con otro cliente, cédula/RIF o número de pedido.";
    public string VisibleCountText => TotalCount == 0
        ? "Mostrando 0 pedidos en espera"
        : $"Mostrando {PendingSales.Count} de {TotalCount} pedidos en espera";
    public string ExchangeRateDisplay => CurrencyDisplay.Number(CurrentExchangeRate, 2);

    private void NotifyListPresentation()
    {
        OnPropertyChanged(nameof(FilteredPendingSales));
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(VisibleCount));
        OnPropertyChanged(nameof(FilteredTotalLocal));
        OnPropertyChanged(nameof(FilteredTotalUsd));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateSubtitle));
        OnPropertyChanged(nameof(VisibleCountText));
        NotifyDetailNavigation();
    }

    public bool CanForceRelease => _userSession?.IsAdmin == true || _userSession?.IsManager == true;

    public bool CanCancelOrders => _userSession?.CurrentUser?.Role is UserRole.Admin or UserRole.Manager or UserRole.Cashier;

    public bool CanCheckoutDetail => CanActOnCurrentDetail;
    public bool CanEditDetail => CanActOnCurrentDetail;
    public bool CanCancelDetail => CanCancelCurrentDetail;
    public bool CanCloseDetail => !IsDetailBusy;

    public string? DetailCheckoutToolTip => CanCheckoutDetail
        ? null
        : (IsDetailBusy ? "Procesando..." : "El pedido está bloqueado por otra terminal.");

    public string? DetailEditToolTip => CanEditDetail
        ? null
        : (IsDetailBusy ? "Procesando..." : "El pedido está bloqueado por otra terminal.");

    public string? DetailCancelToolTip
    {
        get
        {
            if (CanCancelDetail) return null;
            if (IsDetailBusy) return "Procesando...";
            if (_detailSale?.Payments is { Count: > 0 }) return "No se puede anular un pedido con abonos acumulados.";
            if (_detailSale is not null && !CanActOnOrder(_detailSale)) return "El pedido está bloqueado por otra terminal.";
            return "No tiene permisos para anular este pedido.";
        }
    }

    private bool CanCancelOrder(SaleDto? sale) => CanCancelOrders
        && CanActOnOrder(sale)
        && (sale?.Payments is null || sale.Payments.Count == 0);

    private bool CanActOnOrder(SaleDto? sale) => sale != null && (sale.ClaimedByUserId == null || sale.ClaimedByUserId == _userSession?.CurrentUser?.Id);

    public PendingOrdersViewModel(
        ISalesService salesService,
        IExchangeRateService exchangeRateService,
        IPaymentService paymentService,
        IDialogService dialogService,
        UserSession? userSession = null,
        ICustomerCreditClientService? customerCreditService = null)
        : base(PaginationSupport.DefaultPageSize, "pedido", "pedidos")
    {
        _salesService = salesService;
        _exchangeRateService = exchangeRateService;
        _paymentService = paymentService;
        _dialogService = dialogService;
        _userSession = userSession;
        _customerCreditService = customerCreditService;

        PendingSales.CollectionChanged += (_, _) => NotifyListPresentation();

        WeakReferenceMessenger.Default.Register<OnHoldSalesRefreshMessage>(this, async (r, m) =>
        {
            try
            {
                var vm = (PendingOrdersViewModel)r;
                if (vm._userSession == null || vm._userSession.IsLoggedIn)
                {
                    await vm.EnsureLoadedAsync();
                }
            }
            catch (ObjectDisposedException)
            {
                // El ViewModel se descartó mientras el hub notificaba; no hay estado que refrescar.
            }
            catch (Exception ex)
            {
                ClientStateLogger.LogError(
                    $"Fallo al refrescar pedidos en espera: {ex.Message}",
                    nameof(PendingOrdersViewModel));
            }
        });

        WeakReferenceMessenger.Default.Register<ExchangeRateChangedMessage>(this, async (r, m) =>
        {
            try
            {
                var vm = (PendingOrdersViewModel)r;
                if (vm._userSession == null || vm._userSession.IsLoggedIn)
                {
                    await vm.EnsureLoadedAsync();
                }
            }
            catch (ObjectDisposedException)
            {
                // El ViewModel se descartó mientras el hub notificaba; no hay estado que refrescar.
            }
            catch (Exception ex)
            {
                ClientStateLogger.LogError(
                    $"Fallo al refrescar pedidos en espera tras el cambio de tasa: {ex.Message}",
                    nameof(PendingOrdersViewModel));
            }
        });
    }

    public Task EnsureLoadedAsync() => LoadPageAsync(CurrentPage);

    protected override async Task LoadPageAsync(int page)
    {
        if (_userSession != null && !_userSession.IsLoggedIn) return;
        if (IsLoading)
        {
            _reloadPage = page;
            return;
        }

        int requestedPage = TotalPages > 0
            ? PaginationSupport.ClampPage(page, TotalPages)
            : Math.Max(1, page);

        IsLoading = true;
        var generation = ++_loadGeneration;
        SuccessMessage = null;
        try
        {
            StartupTimeline.Mark("Wpf.PendingOrders.Load.Start");
            var rateTask = _exchangeRateService.GetCurrentRateAsync();
            var salesTask = _salesService.GetPendingSalesPagedAsync(
                PageSize,
                (requestedPage - 1) * PageSize,
                BuildSearchFilter());
            await Task.WhenAll(rateTask, salesTask);

            var rateInfo = await rateTask;
            if (rateInfo.Rate > 0) CurrentExchangeRate = rateInfo.Rate;

            var (list, totalCount) = await salesTask;
            if (generation != _loadGeneration) return;

            int totalPages = PaginationSupport.ComputeTotalPages(totalCount, PageSize);
            int appliedPage = PaginationSupport.ClampPage(requestedPage, totalPages);
            if (totalPages > 0 && appliedPage != requestedPage)
            {
                // S5: the dataset shrank between requests; clamp after the reload.
                _reloadPage = appliedPage;
            }

            PendingSales.Clear();
            foreach (var item in (list ?? Enumerable.Empty<SaleDto>()).OrderByDescending(s => s.Date))
            {
                PendingSales.Add(item);
            }

            _loaded = true;
            ApplyPagination(appliedPage, totalCount);
            NotifyListPresentation();
            ReconcileDetailAfterReload();
            LiquidarAbonarCommand.NotifyCanExecuteChanged();
            EditarCommand.NotifyCanExecuteChanged();
            AnularPedidoCommand.NotifyCanExecuteChanged();
        }
        catch (System.Net.Http.HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Error", $"Error al cargar pedidos guardados: {ex.Message}");
        }
        finally
        {
            IsLoading = false;
            var reloadPage = _reloadPage;
            _reloadPage = null;
            if (reloadPage.HasValue)
            {
                await LoadPageAsync(reloadPage.Value);
            }
        }
    }

    private string? BuildSearchFilter()
    {
        return string.IsNullOrWhiteSpace(SearchQuery) ? null : SearchQuery.Trim();
    }

    private void ScheduleSearchReload()
    {
        var newCts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _searchCts, newCts);
        try
        {
            oldCts?.Cancel();
            oldCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        SearchRefreshTask = DebouncedSearchReloadAsync(newCts.Token);
    }

    private async Task DebouncedSearchReloadAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(SearchDebounceMilliseconds, token);
            await LoadPageAsync(1);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task RefreshAsync() => await EnsureLoadedAsync();

    [RelayCommand]
    private void ClearSearch() => SearchQuery = string.Empty;

    private (List<SaleDto> Items, int Index) ResolveDetailPosition()
    {
        var items = FilteredPendingSales.ToList();
        var index = _detailSale is null ? -1 : items.FindIndex(s => s.Id == _detailSale.Id);
        return (items, index);
    }

    public bool CanGoPreviousDetail => ResolveDetailPosition().Index > 0;

    public bool CanGoNextDetail
    {
        get
        {
            var (items, index) = ResolveDetailPosition();
            return index >= 0 && index < items.Count - 1;
        }
    }

    private bool CanActOnCurrentDetail => !IsDetailBusy && _detailSale is not null && CanActOnOrder(_detailSale);

    private bool CanCancelCurrentDetail => !IsDetailBusy && _detailSale is not null && CanCancelOrder(_detailSale);

    private void NotifyDetailNavigation()
    {
        OnPropertyChanged(nameof(CanGoPreviousDetail));
        OnPropertyChanged(nameof(CanGoNextDetail));
        PreviousDetailCommand.NotifyCanExecuteChanged();
        NextDetailCommand.NotifyCanExecuteChanged();
        NotifyDetailActionState();
    }

    private void NotifyDetailActionState()
    {
        OnPropertyChanged(nameof(CanCheckoutDetail));
        OnPropertyChanged(nameof(CanEditDetail));
        OnPropertyChanged(nameof(CanCancelDetail));
        OnPropertyChanged(nameof(CanCloseDetail));
        OnPropertyChanged(nameof(DetailCheckoutToolTip));
        OnPropertyChanged(nameof(DetailEditToolTip));
        OnPropertyChanged(nameof(DetailCancelToolTip));
        DetailCheckoutCommand.NotifyCanExecuteChanged();
        DetailEditCommand.NotifyCanExecuteChanged();
        DetailCancelCommand.NotifyCanExecuteChanged();
        CloseDetailCommand.NotifyCanExecuteChanged();
    }

    private void ReconcileDetailAfterReload()
    {
        if (!IsDetailOpen || _detailSale is null)
        {
            return;
        }

        var refreshed = PendingSales.FirstOrDefault(s => s.Id == _detailSale.Id);
        if (refreshed is null)
        {
            CloseDetail();
            return;
        }

        DetailSale = refreshed;
    }

    [RelayCommand]
    private void OpenDetail(SaleDto? sale)
    {
        if (sale is null) return;

        DetailSale = sale;
        IsDetailOpen = true;
    }

    [RelayCommand(CanExecute = nameof(CanCloseDetail))]
    private void CloseDetail()
    {
        IsDetailOpen = false;
        DetailSale = null;
    }

    [RelayCommand(CanExecute = nameof(CanGoPreviousDetail))]
    private void PreviousDetail()
    {
        var (items, index) = ResolveDetailPosition();
        if (index > 0)
        {
            DetailSale = items[index - 1];
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoNextDetail))]
    private void NextDetail()
    {
        var (items, index) = ResolveDetailPosition();
        if (index >= 0 && index < items.Count - 1)
        {
            DetailSale = items[index + 1];
        }
    }

    [RelayCommand(CanExecute = nameof(CanActOnCurrentDetail))]
    private async Task DetailCheckoutAsync()
    {
        var sale = _detailSale;
        if (sale is not null)
        {
            await LiquidarAbonarAsync(sale);
        }
    }

    [RelayCommand(CanExecute = nameof(CanActOnCurrentDetail))]
    private async Task DetailEditAsync()
    {
        var sale = _detailSale;
        if (sale is not null)
        {
            await EditarAsync(sale);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelCurrentDetail))]
    private async Task DetailCancelAsync()
    {
        var sale = _detailSale;
        if (sale is not null)
        {
            await AnularPedidoAsync(sale);
        }
    }

    [RelayCommand(CanExecute = nameof(CanActOnOrder))]
    private async Task LiquidarAbonarAsync(SaleDto? sale)
    {
        if (!CanActOnOrder(sale)) return;

        IsDetailBusy = true;
        try
        {
            try
            {
                await _salesService.ClaimSaleAsync(sale!.Id, "Checkout");
            }
            catch (Exception ex)
            {
                _dialogService.ShowError("Pedido bloqueado", ex.Message);
                await EnsureLoadedAsync();
                return;
            }

            object? result = null;
            CheckoutViewModel? checkoutVm = null;
            try
            {
                var paymentMethods = new ObservableCollection<PaymentMethodDto>(
                    (await _paymentService.GetActiveMethodsAsync()).ToList());

                checkoutVm = new CheckoutViewModel(
                    sale: sale!,
                    availableMethods: paymentMethods,
                    salesService: _salesService,
                    currentExchangeRate: CurrentExchangeRate,
                    userSession: _userSession,
                    overrideSale: sale,
                    dialogService: _dialogService,
                    customerCreditService: _customerCreditService);

                result = await _dialogService.ShowModalAsync(checkoutVm, "RootDialog");
            }
            catch (Exception ex)
            {
                _dialogService.ShowError("Error", $"Error al abrir cobro: {ex.Message}");
            }
            finally
            {
                try
                {
                    await _salesService.ReleaseSaleAsync(sale!.Id);
                }
                catch (Exception ex)
                {
                    ClientStateLogger.LogWarning($"[LOCK] Failed to release claim on sale #{sale?.Id}: {ex.Message}", nameof(PendingOrdersViewModel));
                }
                checkoutVm?.Dispose();
                await EnsureLoadedAsync();
                if (result is int invoiceId && invoiceId > 0)
                    SuccessMessage = $"¡Cuenta #{sale!.Id} liquidada! Factura N° {invoiceId:D5} completada.";
                else if (result is int abono && abono == -1)
                    SuccessMessage = $"Abono registrado exitosamente en la cuenta #{sale!.Id}.";
            }
        }
        finally
        {
            IsDetailBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanActOnOrder))]
    private async Task EditarAsync(SaleDto? sale)
    {
        if (!CanActOnOrder(sale)) return;

        IsDetailBusy = true;
        try
        {
            try
            {
                await _salesService.ClaimSaleAsync(sale!.Id, "Editing");
            }
            catch (Exception ex)
            {
                _dialogService.ShowError("Pedido bloqueado", ex.Message);
                await EnsureLoadedAsync();
                return;
            }

            bool updated = false;
            try
            {
                var (confirmed, modifiedItems) = await _dialogService.ShowEditSaleDialogAsync(sale!, CurrentExchangeRate);
                if (confirmed && modifiedItems != null && modifiedItems.Any())
                {
                    await _salesService.UpdateSaleItemsAsync(sale!.Id, modifiedItems, CurrentExchangeRate);
                    updated = true;
                }
            }
            catch (Exception ex)
            {
                _dialogService.ShowError("Error", $"Error al editar pedido: {ex.Message}");
            }
            finally
            {
                try
                {
                    await _salesService.ReleaseSaleAsync(sale!.Id);
                }
                catch (Exception ex)
                {
                    ClientStateLogger.LogWarning($"[LOCK] Failed to release claim on sale #{sale?.Id}: {ex.Message}", nameof(PendingOrdersViewModel));
                }
                await EnsureLoadedAsync();
                if (updated)
                    SuccessMessage = $"Pedido #{sale!.Id} actualizado correctamente.";
            }
        }
        finally
        {
            IsDetailBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelOrder))]
    private async Task AnularPedidoAsync(SaleDto? sale)
    {
        if (!CanCancelOrder(sale)) return;

        var customer = string.IsNullOrWhiteSpace(sale!.CustomerName) ? "Cliente general" : sale.CustomerName;
        var amount = CurrencyDisplay.FormatSecondary(sale.TotalBsS);
        if (!_dialogService.ShowConfirm(
                "Anular pedido",
                $"¿Anular el pedido #{sale.Id} del cliente '{customer}' por {amount}? " +
                "El pedido se descartará de los pedidos guardados."))
        {
            return;
        }

        IsDetailBusy = true;
        try
        {
            try
            {
                // El backend exige que la anulación la ejecute el mismo usuario que reclamó el
                // pedido (`EnsureHoldClaimAccess`). La Web ya reclama antes de anular; la WPF debe
                // hacer lo mismo o el endpoint responde "pedido no reclamado".
                await _salesService.ClaimSaleAsync(sale.Id, "Editing");
            }
            catch (Exception ex)
            {
                _dialogService.ShowError("Pedido bloqueado", ex.Message);
                await EnsureLoadedAsync();
                return;
            }

            bool cancelled = false;
            try
            {
                await _salesService.CancelSaleAsync(sale.Id);
                cancelled = true;
                if (_detailSale?.Id == sale.Id)
                {
                    CloseDetail();
                }

                await EnsureLoadedAsync();
                SuccessMessage = $"Pedido #{sale.Id} anulado correctamente.";
            }
            catch (Exception ex)
            {
                _dialogService.ShowError("Anular pedido", $"No se pudo anular el pedido: {ex.Message}");
            }
            finally
            {
                if (!cancelled)
                {
                    // Si la anulación falla (por ejemplo, el pedido tiene abonos), liberar el claim
                    // para no dejar el pedido bloqueado por este intento.
                    try
                    {
                        await _salesService.ReleaseSaleAsync(sale.Id);
                    }
                    catch (Exception ex)
                    {
                        ClientStateLogger.LogWarning(
                            $"[LOCK] Failed to release claim after cancel failure on sale #{sale.Id}: {ex.Message}",
                            nameof(PendingOrdersViewModel));
                    }
                }
            }
        }
        finally
        {
            IsDetailBusy = false;
        }
    }
    [RelayCommand(CanExecute = nameof(CanForceRelease))]
    private async Task LiberarBloqueoAsync(SaleDto? sale)
    {
        if (sale == null || !CanForceRelease) return;

        string? releaseMessage = null;
        try
        {
            await _salesService.ReleaseSaleAsync(sale.Id, force: true);
            releaseMessage = $"Bloqueo del pedido #{sale.Id} liberado.";
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Error", $"Error al liberar bloqueo: {ex.Message}");
        }
        finally
        {
            await EnsureLoadedAsync();
            if (releaseMessage != null) SuccessMessage = releaseMessage;
        }
    }

    public void ResetForLogout()
    {
        var cts = Interlocked.Exchange(ref _searchCts, null);
        try
        {
            cts?.Cancel();
            cts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        _loadGeneration++;
        _reloadPage = null;
        _loaded = false;
        SearchRefreshTask = Task.CompletedTask;

        PendingSales.Clear();
        SearchQuery = string.Empty;
        OnPropertyChanged(nameof(SearchQuery));
        CurrentExchangeRate = 1m;
        SuccessMessage = null;
        IsDetailOpen = false;
        DetailSale = null;
        DetailModel = null;
        IsDetailBusy = false;
        IsLoading = false;

        ApplyPagination(1, 0);
        CurrentPage = 1;
        TargetPageInput = "1";
        NotifyListPresentation();
        NotifyDetailNavigation();

        RefreshSessionPermissions();
    }

    public void RefreshSessionPermissions()
    {
        OnPropertyChanged(nameof(CanForceRelease));
        OnPropertyChanged(nameof(CanCancelOrders));
        NotifyDetailNavigation();
        LiquidarAbonarCommand.NotifyCanExecuteChanged();
        EditarCommand.NotifyCanExecuteChanged();
        AnularPedidoCommand.NotifyCanExecuteChanged();
        LiberarBloqueoCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        var cts = Interlocked.Exchange(ref _searchCts, null);
        try
        {
            cts?.Cancel();
            cts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        WeakReferenceMessenger.Default.UnregisterAll(this);
    }
}


