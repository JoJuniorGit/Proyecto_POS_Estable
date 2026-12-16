using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Core.Common;
using Core.Helpers;
using Core.Logging;
using Desktop.Client.Helpers;
using Desktop.Client.Messages;
using Desktop.Client.Presentation;
using Desktop.Client.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

public partial class PendingPickupsViewModel : PaginatedListViewModelBase, IDisposable, ISessionResettable
{
    private readonly ISalesService _salesService;
    private readonly IDialogService _dialogService;
    private readonly Action<DeliveryReceiptClientDto, byte[]>? _openDeliveryNote;
    private readonly UserSession? _userSession;
    private readonly ISalesReturnClientService? _salesReturnService;
    private readonly ClaimLeaseController _claimLease;
    private readonly IdempotentAttemptKey _deliverAttempt = new();

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private string? _successMessage;

    [ObservableProperty]
    private PendingPickupClientDto? _selectedCustody;

    [ObservableProperty]
    private PickupStatusFilter _selectedStatusFilter = PickupStatusFilter.All;

    [ObservableProperty]
    private PickupSortOption _selectedSortOption;

    [ObservableProperty]
    private bool _isDetailOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReturnDetailPickup))]
    private PendingPickupClientDto? _detailPickup;

    [ObservableProperty]
    private OrderDetailDrawerModel? _detailModel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReturnDetailPickup))]
    private bool _isDetailReadOnlyByLock;

    [ObservableProperty]
    private string? _detailLockBannerText;

    [ObservableProperty]
    private bool _canForceReleaseDetail;

    [ObservableProperty]
    private bool _isPhoneCopied;

    public bool CanForceRelease => _userSession?.IsAdmin == true || _userSession?.IsManager == true;

    public event Action<string>? RequestClipboardCopy;

    private const int SearchDebounceMilliseconds = 300;

    private int _loadGeneration;
    private int? _reloadPage;
    private bool _suppressFilterReload;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _copyFeedbackCts;
    private int _allMatchCount;
    private int _notPickedUpMatchCount;
    private int _partialMatchCount;

    /// <summary>Test seam: the load triggered by the last status/sort change.</summary>
    public Task FilterReloadTask { get; private set; } = Task.CompletedTask;

    /// <summary>Test seam: the debounced reload triggered by the last search change.</summary>
    public Task SearchRefreshTask { get; private set; } = Task.CompletedTask;

    public ObservableCollection<PendingPickupClientDto> Pickups { get; } = new();

    /// <summary>S2: bound by the tray; holds the current server page (no client-side filtering).</summary>
    public ObservableCollection<PendingPickupClientDto> FilteredPickups { get; } = new();

    public IReadOnlyList<PickupSortOption> SortOptions { get; }

    protected override bool IsPaginationBusy => IsLoading;

    public PendingPickupsViewModel(
        ISalesService salesService,
        IDialogService dialogService,
        Action<DeliveryReceiptClientDto, byte[]>? openDeliveryNote = null,
        UserSession? userSession = null,
        ISalesReturnClientService? salesReturnService = null)
        : base(PaginationSupport.DefaultPageSize, "retiro", "retiros")
    {
        _salesService = salesService;
        _dialogService = dialogService;
        _openDeliveryNote = openDeliveryNote;
        _userSession = userSession;
        _salesReturnService = salesReturnService;
        _claimLease = new ClaimLeaseController(
            acquireAsync: (saleId, ct) => _salesService.ClaimPendingPickupAsync(saleId, "Management", false, ct),
            heartbeatAsync: (saleId, token, ct) => _salesService.HeartbeatPendingPickupAsync(saleId, token, ct),
            releaseAsync: (saleId, token, force, ct) => _salesService.ReleasePendingPickupAsync(saleId, token, force, ct));
        _claimLease.LeaseLost += OnClaimLeaseLost;

        WeakReferenceMessenger.Default.Register<PendingPickupsRefreshMessage>(this, async (r, _) =>
        {
            try
            {
                var vm = (PendingPickupsViewModel)r;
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
                    $"Fallo al refrescar retiros pendientes: {ex.Message}",
                    nameof(PendingPickupsViewModel));
            }
        });

        WeakReferenceMessenger.Default.Register<SalesReturnCompletedMessage>(this, async (r, _) =>
        {
            try
            {
                var vm = (PendingPickupsViewModel)r;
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
                    $"Fallo al refrescar retiros pendientes tras una devolución: {ex.Message}",
                    nameof(PendingPickupsViewModel));
            }
        });

        SortOptions = new[]
        {
            new PickupSortOption("Más recientes primero", PickupSortMode.NewestFirst),
            new PickupSortOption("Más antiguas primero", PickupSortMode.OldestFirst),
            new PickupSortOption("Mayor cantidad pendiente", PickupSortMode.MostPendingUnits)
        };
        _selectedSortOption = SortOptions[0];
    }

    // ── KPIs (full loaded collection; A4) ──

    public int ActiveCustodyCount => Pickups.Count;

    public int DistinctCustomersCount => Pickups
        .Select(CustomerKey)
        .Where(key => key.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Count();

    public string ActiveCustodySubtitle => DistinctCustomersCount == 1
        ? "1 cliente con retiros abiertos"
        : $"{DistinctCustomersCount} clientes con retiros abiertos";

    public decimal UnitsToDeliver => Pickups.Sum(p => p.PendingUnits);

    public string UnitsToDeliverDisplay => $"{UnitsToDeliver.ToString("0.###", MoneyFormat.Culture)} uds.";

    public bool IsDualCurrency => !CurrencyDisplay.IsSingle;

    public string UnitsToDeliverSubtitle
    {
        get
        {
            int productLines = Pickups.Sum(p => p.PendingLineCount);
            return productLines == 1
                ? "1 línea de producto por despachar"
                : $"{productLines} líneas de producto por despachar";
        }
    }

    public int PartialPickupsCount => Pickups.Count(p => p.DeliveredUnits > 0m && p.PendingUnits > 0m);

    public string PartialPickupsValue => PartialPickupsCount == 0
        ? "0 parciales"
        : PartialPickupsCount.ToString(CultureInfo.InvariantCulture);

    public string PartialPickupsSubtitle => PartialPickupsCount == 0
        ? "Sin entregas parciales registradas"
        : "Facturas con retiro parcial en curso";

    public decimal CustodyValueBsS => Pickups.Sum(p => p.PendingValueBsS);

    public decimal CustodyValueUSD => Pickups.Sum(p => p.PendingValueUSD);

    // ── Filter labels and empty state ──

    public string AllFilterLabel => $"Todas ({_allMatchCount})";

    public string NotPickedUpFilterLabel => $"Sin retirar ({_notPickedUpMatchCount})";

    public string PartialFilterLabel => $"Parciales ({_partialMatchCount})";

    public string VisiblePickupCountLabel => FilteredPickups.Count == 1
        ? "1 mostrada"
        : $"{FilteredPickups.Count} mostradas";

    public string DetailItemsCountLabel => DetailPickup is null
        ? string.Empty
        : (DetailPickup.Items?.Count ?? 0) == 1
            ? "1 ítem"
            : $"{DetailPickup.Items?.Count ?? 0} ítems";

    public bool HasActiveFilters => !string.IsNullOrWhiteSpace(SearchQuery)
        || SelectedStatusFilter != PickupStatusFilter.All;

    public bool IsListEmpty => FilteredPickups.Count == 0;

    public string EmptyStateTitle => !HasActiveFilters && TotalCount == 0
        ? "No hay retiros pendientes"
        : "Sin resultados para tu búsqueda";

    public string EmptyStateDescription => !HasActiveFilters && TotalCount == 0
        ? "Las facturas pagadas pendientes de entrega física aparecerán aquí."
        : "Prueba con otro número de factura, cliente, cédula/RIF o producto.";

    private void NotifyPresentationChanged()
    {
        OnPropertyChanged(nameof(FilteredPickups));
        OnPropertyChanged(nameof(ActiveCustodyCount));
        OnPropertyChanged(nameof(DistinctCustomersCount));
        OnPropertyChanged(nameof(ActiveCustodySubtitle));
        OnPropertyChanged(nameof(UnitsToDeliver));
        OnPropertyChanged(nameof(UnitsToDeliverDisplay));
        OnPropertyChanged(nameof(UnitsToDeliverSubtitle));
        OnPropertyChanged(nameof(IsDualCurrency));
        OnPropertyChanged(nameof(PartialPickupsCount));
        OnPropertyChanged(nameof(PartialPickupsValue));
        OnPropertyChanged(nameof(PartialPickupsSubtitle));
        OnPropertyChanged(nameof(CustodyValueBsS));
        OnPropertyChanged(nameof(CustodyValueUSD));
        OnPropertyChanged(nameof(AllFilterLabel));
        OnPropertyChanged(nameof(NotPickedUpFilterLabel));
        OnPropertyChanged(nameof(PartialFilterLabel));
        OnPropertyChanged(nameof(VisiblePickupCountLabel));
        OnPropertyChanged(nameof(HasActiveFilters));
        OnPropertyChanged(nameof(IsListEmpty));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateDescription));
    }

    private static string CustomerKey(PendingPickupClientDto pickup)
    {
        var cedula = pickup.CustomerCedula?.Trim();
        if (!string.IsNullOrEmpty(cedula)) return $"C:{cedula}";
        var name = pickup.CustomerName?.Trim();
        return string.IsNullOrEmpty(name) ? string.Empty : $"N:{name}";
    }

    partial void OnSearchQueryChanged(string value)
    {
        NotifyPresentationChanged();
        if (_suppressFilterReload)
        {
            CancelPendingSearch();
            return;
        }

        ScheduleSearchReload();
    }

    partial void OnSelectedStatusFilterChanged(PickupStatusFilter value)
    {
        if (_suppressFilterReload) return;
        FilterReloadTask = LoadPageAsync(1);
    }

    partial void OnSelectedSortOptionChanged(PickupSortOption value)
    {
        if (_suppressFilterReload) return;
        FilterReloadTask = LoadPageAsync(1);
    }

    partial void OnIsLoadingChanged(bool value)
    {
        NotifyPresentationChanged();
        NotifyPaginationBusyChanged();
        NotifyDetailNavigation();
    }

    partial void OnDetailPickupChanged(PendingPickupClientDto? value)
    {
        DetailModel = value is null ? null : OrderDetailProjection.FromPendingPickup(value);
        OnPropertyChanged(nameof(DetailItemsCountLabel));
        CancelCopyFeedback();
        IsPhoneCopied = false;
        NotifyDetailNavigation();
    }

    private (int Index, PendingPickupClientDto? Previous, PendingPickupClientDto? Next) ResolveDetailNeighbors()
    {
        if (DetailPickup is null || FilteredPickups.Count == 0)
        {
            return (-1, null, null);
        }

        int index = -1;
        for (int i = 0; i < FilteredPickups.Count; i++)
        {
            if (FilteredPickups[i].SaleId == DetailPickup.SaleId)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return (-1, null, null);
        }

        var prev = index > 0 ? FilteredPickups[index - 1] : null;
        var next = index + 1 < FilteredPickups.Count ? FilteredPickups[index + 1] : null;
        return (index, prev, next);
    }

    public bool CanGoPreviousDetail => ResolveDetailNeighbors().Previous is not null;

    public bool CanGoNextDetail => ResolveDetailNeighbors().Next is not null;

    private bool CanActOnDetail => DetailPickup is not null
        && !IsLoading
        && !IsDetailReadOnlyByLock
        && !(DetailPickup?.IsLockedByOther ?? false);

    private bool CanCopyDetailPhone => DetailPickup?.HasCustomerPhone == true;

    private void NotifyDetailNavigation()
    {
        OnPropertyChanged(nameof(CanGoPreviousDetail));
        OnPropertyChanged(nameof(CanGoNextDetail));
        OnPropertyChanged(nameof(CanForceRelease));
        PreviousDetailCommand.NotifyCanExecuteChanged();
        NextDetailCommand.NotifyCanExecuteChanged();
        DetailPartialDeliveryCommand.NotifyCanExecuteChanged();
        DetailDeliverAllCommand.NotifyCanExecuteChanged();
        ForceReleaseDetailClaimCommand.NotifyCanExecuteChanged();
        ForceReleasePickupClaimCommand.NotifyCanExecuteChanged();
        CopyDetailPhoneCommand.NotifyCanExecuteChanged();
    }

    private void ReconcileDetailAfterReload()
    {
        if (!IsDetailOpen || DetailPickup is null)
        {
            return;
        }

        var refreshed = FilteredPickups.FirstOrDefault(p => p.SaleId == DetailPickup.SaleId);
        if (refreshed is null)
        {
            CloseDetail();
            return;
        }

        SelectedCustody = refreshed;
        DetailPickup = refreshed;
        if (refreshed.IsLockedByOther)
        {
            SetDetailLockedByOther(refreshed.ActiveClaim?.LockTooltipText
                ?? $"Este retiro está siendo gestionado por {refreshed.ActiveClaim?.ClaimedByUser ?? "otra caja"}.");
        }
        else if (_claimLease.ActiveResourceId == refreshed.SaleId || !refreshed.IsLockedByOther)
        {
            ClearDetailLockState();
        }
    }

    [RelayCommand]
    private async Task OpenDetailAsync(PendingPickupClientDto? pickup)
    {
        if (pickup is null) return;
        SelectedCustody = pickup;
        DetailPickup = pickup;
        IsDetailOpen = true;
        await AcquireDetailClaimAsync(pickup);
    }

    [RelayCommand]
    private void CloseDetail()
    {
        IsDetailOpen = false;
        DetailPickup = null;
        ClearDetailLockState();
        ReleaseActiveClaimAsync().SafeFireAndForget("PendingPickupsViewModel.CloseDetail");
    }

    public Task ReleaseActiveClaimAsync() => _claimLease.ReleaseAsync();

    [RelayCommand(CanExecute = nameof(CanGoPreviousDetail))]
    private async Task PreviousDetailAsync()
    {
        var (_, previous, _) = ResolveDetailNeighbors();
        if (previous is not null)
        {
            SelectedCustody = previous;
            DetailPickup = previous;
            await AcquireDetailClaimAsync(previous);
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoNextDetail))]
    private async Task NextDetailAsync()
    {
        var (_, _, next) = ResolveDetailNeighbors();
        if (next is not null)
        {
            SelectedCustody = next;
            DetailPickup = next;
            await AcquireDetailClaimAsync(next);
        }
    }

    private async Task AcquireDetailClaimAsync(PendingPickupClientDto pickup)
    {
        ClearDetailLockState();
        if (pickup.IsLockedByOther)
        {
            await _claimLease.ReleaseAsync();
            SetDetailLockedByOther(pickup.LockTooltipText);
            return;
        }

        try
        {
            var claim = await _claimLease.AcquireAsync(pickup.SaleId);
            if (DetailPickup?.SaleId != pickup.SaleId)
            {
                return;
            }

            if (claim != null)
            {
                pickup.ActiveClaim = claim;
            }

            ClearDetailLockState();
        }
        catch (ClaimConflictException ex)
        {
            if (ex.ActiveClaim != null)
            {
                pickup.ActiveClaim = ex.ActiveClaim;
            }

            if (DetailPickup?.SaleId == pickup.SaleId)
            {
                SetDetailLockedByOther(ex.Message);
            }

            await EnsureLoadedAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ClientStateLogger.LogWarning($"[LOCK] Error reclamando retiro #{pickup.SaleId}: {ex.Message}", nameof(PendingPickupsViewModel));
        }
    }

    private void SetDetailLockedByOther(string message)
    {
        IsDetailReadOnlyByLock = true;
        DetailLockBannerText = message;
        CanForceReleaseDetail = CanForceRelease;
        NotifyDetailNavigation();
    }

    private void ClearDetailLockState()
    {
        IsDetailReadOnlyByLock = false;
        DetailLockBannerText = null;
        CanForceReleaseDetail = false;
        NotifyDetailNavigation();
    }

    private void OnClaimLeaseLost(int saleId, ClaimConflictException ex)
    {
        if (DetailPickup?.SaleId == saleId)
        {
            SetDetailLockedByOther(ex.Message);
        }

        _dialogService.ShowError("Control perdido", ex.Message);
        EnsureLoadedAsync().SafeFireAndForget("PendingPickupsViewModel.OnClaimLeaseLost");
    }

    [RelayCommand(CanExecute = nameof(CanForceRelease))]
    private async Task ForceReleaseDetailClaimAsync()
    {
        if (DetailPickup is null) return;
        await ForceReleasePickupClaimAsync(DetailPickup);
    }

    [RelayCommand(CanExecute = nameof(CanForceRelease))]
    private async Task ForceReleasePickupClaimAsync(PendingPickupClientDto? pickup)
    {
        if (pickup == null || !CanForceRelease) return;

        string invoiceLabel = pickup.InvoiceNumber.HasValue
            ? $"Factura N° {pickup.InvoiceNumber:D5}"
            : $"Pedido #{pickup.SaleId}";

        if (!_dialogService.ShowConfirm(
                "Forzar liberación",
                $"¿Desea liberar el reclamo activo sobre {invoiceLabel}? El cajero actual perderá el control del retiro."))
        {
            return;
        }

        try
        {
            await _claimLease.ForceReleaseAsync(pickup.SaleId);
            await EnsureLoadedAsync();
            SuccessMessage = $"Bloqueo de {invoiceLabel} liberado.";

            if (IsDetailOpen && DetailPickup?.SaleId == pickup.SaleId)
            {
                var updated = FilteredPickups.FirstOrDefault(p => p.SaleId == pickup.SaleId) ?? pickup;
                await AcquireDetailClaimAsync(updated);
            }
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Error", $"No se pudo liberar el bloqueo: {ex.Message}");
            await EnsureLoadedAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanActOnDetail))]
    private async Task DetailPartialDeliveryAsync()
    {
        if (DetailPickup is null) return;
        await ConfirmPickupAsync(DetailPickup);
    }

    [RelayCommand(CanExecute = nameof(CanActOnDetail))]
    private async Task DetailDeliverAllAsync()
    {
        if (DetailPickup is null) return;
        await DeliverAllAsync(DetailPickup);
    }

    [RelayCommand(CanExecute = nameof(CanCopyDetailPhone))]
    private void CopyDetailPhone()
    {
        var phone = DetailPickup?.CustomerPhone;
        if (string.IsNullOrWhiteSpace(phone)) return;

        RequestClipboardCopy?.Invoke(phone.Trim());
        TriggerCopyFeedback();
    }

    [RelayCommand]
    private void CopyPickupPhone(PendingPickupClientDto? pickup)
    {
        var phone = pickup?.CustomerPhone;
        if (!string.IsNullOrWhiteSpace(phone))
        {
            RequestClipboardCopy?.Invoke(phone.Trim());
        }
    }

    private void TriggerCopyFeedback()
    {
        CancelCopyFeedback();
        var cts = new CancellationTokenSource();
        _copyFeedbackCts = cts;
        IsPhoneCopied = true;
        _ = ResetCopyFeedbackAsync(cts.Token);
    }

    private async Task ResetCopyFeedbackAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(2000, token);
            if (!token.IsCancellationRequested)
            {
                IsPhoneCopied = false;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CancelCopyFeedback()
    {
        CancelSearchSource(Interlocked.Exchange(ref _copyFeedbackCts, null));
    }

    [RelayCommand]
    private void ClearSearch() => SearchQuery = string.Empty;

    [RelayCommand]
    private async Task ClearFiltersAsync()
    {
        _suppressFilterReload = true;
        try
        {
            SearchQuery = string.Empty;
            SelectedStatusFilter = PickupStatusFilter.All;
            SelectedSortOption = SortOptions[0];
        }
        finally
        {
            _suppressFilterReload = false;
        }

        await LoadPageAsync(1);
    }

    [RelayCommand]
    private void SetStatusFilter(PickupStatusFilter filter) => SelectedStatusFilter = filter;

    [RelayCommand]
    private void CopyCustomerPhone()
    {
        var phone = SelectedCustody?.CustomerPhone;
        if (!string.IsNullOrWhiteSpace(phone))
        {
            RequestClipboardCopy?.Invoke(phone!);
        }
    }

    public Task EnsureLoadedAsync() => LoadPageAsync(CurrentPage);

    protected override async Task LoadPageAsync(int page)
    {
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
            var (list, totalCount, notPickedUpCount, partialCount) =
                await _salesService.GetPendingPickupsPagedAsync(
                    PageSize,
                    (requestedPage - 1) * PageSize,
                    BuildSearchFilter(),
                    MapStatusFilter(SelectedStatusFilter),
                    MapSortOption(SelectedSortOption));

            if (generation != _loadGeneration) return;

            int totalPages = PaginationSupport.ComputeTotalPages(totalCount, PageSize);
            int appliedPage = PaginationSupport.ClampPage(requestedPage, totalPages);
            if (totalPages > 0 && appliedPage != requestedPage)
            {
                _reloadPage = appliedPage;
            }

            // S2: chips reflect the whole search-filtered dataset, never the current page length.
            _notPickedUpMatchCount = Math.Max(0, notPickedUpCount);
            _partialMatchCount = Math.Max(0, partialCount);
            _allMatchCount = _notPickedUpMatchCount + _partialMatchCount;

            ReplaceCurrentPage(list);
            ApplyPagination(appliedPage, totalCount);
            NotifyPresentationChanged();
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Error", $"Error al cargar retiros pendientes: {ex.Message}");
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

    private void ReplaceCurrentPage(IEnumerable<PendingPickupClientDto>? list)
    {
        var uniqueItems = (list ?? Enumerable.Empty<PendingPickupClientDto>())
            .Where(p => p != null)
            .GroupBy(p => p.SaleId)
            .Select(g => g.First())
            .ToList();

        int? selectedSaleId = SelectedCustody?.SaleId;

        Pickups.Clear();
        FilteredPickups.Clear();
        foreach (var item in uniqueItems)
        {
            Pickups.Add(item);
            FilteredPickups.Add(item);
        }

        SelectedCustody = selectedSaleId.HasValue
            ? FilteredPickups.FirstOrDefault(p => p.SaleId == selectedSaleId.Value)
                ?? FilteredPickups.FirstOrDefault()
            : FilteredPickups.FirstOrDefault();

        ReconcileDetailAfterReload();
    }

    private string? BuildSearchFilter() =>
        string.IsNullOrWhiteSpace(SearchQuery) ? null : SearchQuery.Trim();

    private static string? MapStatusFilter(PickupStatusFilter filter) => filter switch
    {
        PickupStatusFilter.NotPickedUp => "NotPickedUp",
        PickupStatusFilter.Partial => "Partial",
        _ => null
    };

    private static string? MapSortOption(PickupSortOption option) => option.Mode switch
    {
        PickupSortMode.OldestFirst => "OldestFirst",
        PickupSortMode.MostPendingUnits => "MostPendingUnits",
        _ => null
    };

    private void ScheduleSearchReload()
    {
        var newCts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _searchCts, newCts);
        CancelSearchSource(oldCts);
        SearchRefreshTask = DebouncedSearchReloadAsync(newCts.Token);
    }

    private void CancelPendingSearch()
    {
        CancelSearchSource(Interlocked.Exchange(ref _searchCts, null));
    }

    private static void CancelSearchSource(CancellationTokenSource? source)
    {
        try
        {
            source?.Cancel();
            source?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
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
    private async Task DeliverAllAsync(PendingPickupClientDto? pickup)
    {
        if (pickup == null) return;

        pickup.PendingDraft = new PartialDeliveryDialogResult
        {
            Items = pickup.Items
                .Where(item => item.PendingQuantity > 0m)
                .Select(item => new PartialDeliveryItemRequestDto
                {
                    SaleItemId = item.SaleItemId,
                    Quantity = item.PendingQuantity
                })
                .ToList()
        };

        await ConfirmPickupAsync(pickup);
    }

    [RelayCommand]
    private async Task ConfirmPickupAsync(PendingPickupClientDto? pickup)
    {
        if (pickup == null) return;

        if (pickup.IsLockedByOther)
        {
            _dialogService.ShowWarning("Retiro en gestión", pickup.LockTooltipText);
            return;
        }

        bool ownsBeforeDialog = _claimLease.ActiveResourceId == pickup.SaleId;
        if (!ownsBeforeDialog)
        {
            try
            {
                await _claimLease.AcquireAsync(pickup.SaleId);
            }
            catch (ClaimConflictException ex)
            {
                _dialogService.ShowError("Retiro bloqueado", ex.Message);
                await EnsureLoadedAsync();
                return;
            }
        }

        var dialogResult = await _dialogService.ShowPartialDeliveryDialogAsync(pickup);
        var requestedItems = dialogResult?.Items?
            .Where(item => item is not null && item.Quantity > 0m)
            .ToList();
        if (requestedItems is not { Count: > 0 })
        {
            if (!ownsBeforeDialog)
            {
                await _claimLease.ReleaseAsync();
            }
            return;
        }

        string invoiceLabel = pickup.InvoiceNumber.HasValue
            ? $"Factura N° {pickup.InvoiceNumber:D5}"
            : $"Pedido #{pickup.SaleId}";

        IsLoading = true;
        try
        {
            var claimToken = _claimLease.ActiveClaimToken;
            // Exclude claimToken so re-acquiring the lease after a network failure preserves the idempotency key.
            var signature = IdempotentAttemptSignature.Build(new
            {
                pickup.SaleId,
                Items = requestedItems
                    .OrderBy(i => i.SaleItemId)
                    .Select(i => new { i.SaleItemId, i.Quantity }),
                Notes = dialogResult!.Notes
            });
            var idempotencyKey = _deliverAttempt.GetOrCreate(signature);
            var receipt = claimToken.HasValue
                ? await _salesService.DeliverPartialAsync(
                    pickup.SaleId,
                    requestedItems,
                    dialogResult!.Notes,
                    idempotencyKey,
                    claimToken)
                : await _salesService.DeliverPartialAsync(
                    pickup.SaleId,
                    requestedItems,
                    dialogResult!.Notes,
                    idempotencyKey);

            _deliverAttempt.Reset();
            _claimLease.ClearAfterServerCompletion(pickup.SaleId);
            IsLoading = false;
            await EnsureLoadedAsync();

            if (IsDetailOpen && DetailPickup?.SaleId == pickup.SaleId)
            {
                await AcquireDetailClaimAsync(DetailPickup);
            }

            SuccessMessage = $"Retiro registrado para {invoiceLabel} de {pickup.CustomerName}.";

            if (_dialogService.ShowConfirm(
                "Nota de Despacho",
                "Retiro registrado. ¿Desea imprimir la Nota de Despacho?"))
            {
                await PrintDeliveryNoteAsync(receipt);
            }
        }
        catch (ClaimConflictException ex)
        {
            _deliverAttempt.Reset();
            _claimLease.ClearAfterServerCompletion(pickup.SaleId);
            _dialogService.ShowError("Conflicto de gestión", ex.Message);
            IsLoading = false;
            await EnsureLoadedAsync();
        }
        catch (Exception ex)
        {
            _deliverAttempt.ResetIfConfirmedRejection(ex);
            _dialogService.ShowError("Error", ex.Message);
            IsLoading = false;
            if (!ownsBeforeDialog)
            {
                await _claimLease.ReleaseAsync();
            }
            await EnsureLoadedAsync();

            var refreshedPickup = Pickups.FirstOrDefault(x => x != null && x.SaleId == pickup.SaleId);
            if (refreshedPickup != null && !refreshedPickup.IsLockedByOther)
            {
                refreshedPickup.PendingDraft = new PartialDeliveryDialogResult
                {
                    Items = requestedItems,
                    Notes = dialogResult!.Notes
                };
                await ConfirmPickupAsync(refreshedPickup);
            }
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task ReturnDetailPickupAsync()
    {
        if (DetailPickup == null || _salesReturnService == null) return;
        if (_userSession?.IsDriver == true)
        {
            _dialogService.ShowWarning("Acceso denegado", "Los conductores no tienen permiso para procesar devoluciones.");
            return;
        }
        if (DetailPickup.IsLockedByOther)
        {
            _dialogService.ShowWarning("Retiro en gestión", DetailPickup.LockTooltipText);
            return;
        }

        int saleId = DetailPickup.SaleId;
        var claimContext = new SalesReturnClaimClientContext(
            ClaimToken: _claimLease.ActiveClaimToken,
            SessionId: null,
            RequireActiveClaim: _claimLease.ActiveClaimToken.HasValue);

        await ReturnFlowHelper.OpenRegisterReturnFlowAsync(
            saleId,
            _salesReturnService,
            _dialogService,
            _userSession,
            claimContext,
            onCompletedAsync: async () =>
            {
                _claimLease.ClearAfterServerCompletion(saleId);
                IsDetailOpen = false;
                DetailPickup = null;
                await EnsureLoadedAsync();
            });
    }

    public bool CanReturnDetailPickup =>
        DetailPickup != null
        && !IsDetailReadOnlyByLock
        && _salesReturnService != null
        && _userSession?.IsDriver != true;

    private async Task PrintDeliveryNoteAsync(DeliveryReceiptClientDto receipt)
    {
        try
        {
            var bytes = await _salesService.GetDeliveryNoteAsync(receipt.SaleId, receipt.DeliveryId);
            if (bytes.Length == 0)
            {
                _dialogService.ShowWarning("Nota de Despacho", "La nota de despacho no está disponible.");
                return;
            }

            if (_openDeliveryNote != null)
            {
                _openDeliveryNote(receipt, bytes);
            }
            else
            {
                await SaveAndOpenDeliveryNoteAsync(receipt, bytes);
            }
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Nota de Despacho", $"No se pudo abrir la nota de despacho: {ex.Message}");
        }
    }

    private static async Task SaveAndOpenDeliveryNoteAsync(DeliveryReceiptClientDto receipt, byte[] bytes)
    {
        var directory = Path.Combine(Path.GetTempPath(), "CommandCenterDeliveryNotes");
        Directory.CreateDirectory(directory);
        var filePath = Path.Combine(
            directory,
            $"Nota_Despacho_{receipt.SaleId}_{receipt.DeliveryId}_{DateTime.Now:yyyyMMdd_HHmmss}.pdf");
        await File.WriteAllBytesAsync(filePath, bytes);
        Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
    }

    public void ResetForLogout()
    {
        CancelSearchSource(Interlocked.Exchange(ref _searchCts, null));
        CancelCopyFeedback();

        _loadGeneration++;
        _reloadPage = null;
        _deliverAttempt.Reset();
        _allMatchCount = 0;
        _notPickedUpMatchCount = 0;
        _partialMatchCount = 0;
        FilterReloadTask = Task.CompletedTask;
        SearchRefreshTask = Task.CompletedTask;

        Pickups.Clear();
        FilteredPickups.Clear();

        _suppressFilterReload = true;
        try
        {
            SearchQuery = string.Empty;
            SelectedStatusFilter = PickupStatusFilter.All;
            SelectedSortOption = SortOptions[0];
        }
        finally
        {
            _suppressFilterReload = false;
        }

        IsLoading = false;
        SuccessMessage = null;
        SelectedCustody = null;
        IsDetailOpen = false;
        DetailPickup = null;
        DetailModel = null;
        IsPhoneCopied = false;
        ClearDetailLockState();

        ApplyPagination(1, 0);
        CurrentPage = 1;
        TargetPageInput = "1";
        NotifyPresentationChanged();

        RefreshSessionPermissions();
    }

    public void RefreshSessionPermissions()
    {
        if (!CanForceRelease)
        {
            CanForceReleaseDetail = false;
        }

        OnPropertyChanged(nameof(CanForceRelease));
        OnPropertyChanged(nameof(CanReturnDetailPickup));
        NotifyDetailNavigation();
    }

    private bool _disposed;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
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

            CancelCopyFeedback();
            _claimLease.LeaseLost -= OnClaimLeaseLost;
            _claimLease.Dispose();
            WeakReferenceMessenger.Default.UnregisterAll(this);
            Pickups.Clear();
            FilteredPickups.Clear();
        }
        _disposed = true;
    }
}

public enum PickupStatusFilter
{
    All,
    NotPickedUp,
    Partial
}

public enum PickupSortMode
{
    NewestFirst,
    OldestFirst,
    MostPendingUnits
}

public sealed record PickupSortOption(string Label, PickupSortMode Mode)
{
    public override string ToString() => Label;
}
