using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Core.Common;
using Core.DTOs;
using Core.Helpers;
using Core.Logging;
using Desktop.Client.Messages;
using Desktop.Client.Presentation;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// T4 (F3, S3): dashboard global de Cuentas por Cobrar. La cartera y los totales los calcula el
/// servidor; la UI solo filtra, presenta alertas de mora y orquesta abonos, anulación, devolución
/// y comprobantes. El dinero se muestra en USD y Bs.S a la tasa del día sin recalcular políticas.
/// </summary>
public partial class CreditReceivablesViewModel : PaginatedListViewModelBase, IDisposable, ISessionResettable
{
    private const string AllStatuses = "Todas las pendientes";
    private const string DefaultCustomerFilterNote = "Busque por cliente, cédula/RIF o factura.";

    private readonly ISalesService _salesService;
    private readonly IPaymentService _paymentService;
    private readonly IDialogService _dialogService;
    private readonly UserSession? _userSession;
    private readonly ICustomerCreditClientService? _customerCreditService;
    private readonly ISalesReturnClientService? _salesReturnService;
    private readonly ClaimLeaseController _claimLease;
    private int _loadGeneration;
    private int? _reloadPage;
    private CancellationTokenSource? _orderDetailCts;
    private CreditReceivableClientItemDto? _orderDetailReceivable;
    private int? _orderDetailSaleId;

    public CreditReceivablesViewModel(
        ISalesService salesService,
        IPaymentService paymentService,
        IDialogService dialogService,
        UserSession? userSession = null,
        ICustomerCreditClientService? customerCreditService = null,
        ISalesReturnClientService? salesReturnService = null)
        : base(PaginationSupport.DefaultPageSize, "obligación", "obligaciones")
    {
        _salesService = salesService ?? throw new ArgumentNullException(nameof(salesService));
        _paymentService = paymentService ?? throw new ArgumentNullException(nameof(paymentService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _userSession = userSession;
        _customerCreditService = customerCreditService;
        _salesReturnService = salesReturnService;
        _claimLease = new ClaimLeaseController(
            acquireAsync: (customerId, ct) => _salesService.ClaimCustomerCreditAsync(customerId, "Management", false, ct),
            heartbeatAsync: (customerId, token, ct) => _salesService.HeartbeatCustomerCreditAsync(customerId, token, ct),
            releaseAsync: (customerId, token, force, ct) => _salesService.ReleaseCustomerCreditAsync(customerId, token, force, ct));
        _claimLease.LeaseLost += OnClaimLeaseLost;

        WeakReferenceMessenger.Default.Register<CreditReceivablesRefreshMessage>(this, async (r, _) =>
        {
            try
            {
                var vm = (CreditReceivablesViewModel)r;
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
                    $"Fallo al refrescar cuentas por cobrar: {ex.Message}",
                    nameof(CreditReceivablesViewModel));
            }
        });

        WeakReferenceMessenger.Default.Register<Desktop.Client.Messages.SalesReturnCompletedMessage>(this, async (r, _) =>
        {
            try
            {
                var vm = (CreditReceivablesViewModel)r;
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
                    $"Fallo al refrescar cuentas por cobrar tras una devolución: {ex.Message}",
                    nameof(CreditReceivablesViewModel));
            }
        });

        ReceiptOpener = OpenPdfAsync;
        Receivables.CollectionChanged += (_, _) => NotifyDerivedPresentation();
        MonetaryProfilePresenter.Instance.PropertyChanged += OnMonetaryProfileChanged;
    }

    public IReadOnlyList<string> StatusOptions { get; } = new[]
    {
        AllStatuses, "Vigente", "Parcial", "En mora"
    };

    public ObservableCollection<CreditReceivableClientItemDto> Receivables { get; } = new();

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedStatus = AllStatuses;
    [ObservableProperty] private bool _overdueOnly;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasLoaded;
    [ObservableProperty] private decimal _totalOpenUSD;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOverdueAlert))]
    [NotifyPropertyChangedFor(nameof(OverdueAlertMessage))]
    [NotifyPropertyChangedFor(nameof(OverdueNote))]
    [NotifyPropertyChangedFor(nameof(OverdueCompactNote))]
    [NotifyPropertyChangedFor(nameof(OpenCountSubtitle))]
    private decimal _totalOverdueUSD;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderSubtitle))]
    [NotifyPropertyChangedFor(nameof(OpenCountSubtitle))]
    private int _openCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TodayRateDisplay))]
    [NotifyPropertyChangedFor(nameof(TodayRateShortDisplay))]
    private decimal _todayRate;

    [ObservableProperty] private string? _successMessage;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private CreditReceivableClientItemDto? _selectedReceivable;
    [ObservableProperty] private bool _isOrderDetailOpen;
    [ObservableProperty] private OrderDetailDrawerModel? _orderDetailModel;
    [ObservableProperty] private bool _isOrderDetailReadOnlyByLock;
    [ObservableProperty] private string? _orderDetailLockBannerText;
    [ObservableProperty] private bool _canForceReleaseOrderDetail;

    public bool CanForceRelease => _userSession?.IsAdmin == true || _userSession?.IsManager == true;

    public bool CanGoPreviousOrderDetail
    {
        get
        {
            if (_orderDetailReceivable is null) return false;
            var index = Receivables.IndexOf(_orderDetailReceivable);
            return index > 0;
        }
    }

    public bool CanGoNextOrderDetail
    {
        get
        {
            if (_orderDetailReceivable is null) return false;
            var index = Receivables.IndexOf(_orderDetailReceivable);
            return index >= 0 && index < Receivables.Count - 1;
        }
    }

    // Mirrors the ReturnSaleByIdAsync guard so the row "Devolver" button can reflect merchandise
    // availability without opening the dialog; the command itself still re-checks before routing.
    public bool CanRegisterMerchandiseReturn =>
        _salesReturnService != null && _userSession?.IsDriver != true;

    public bool HasOverdueAlert => TotalOverdueUSD > 0m;
    public bool ShowEmptyState => HasLoaded && !IsLoading && Receivables.Count == 0;

    public decimal TotalOpenLocal => Receivables.Sum(item => item.BalanceTodayBsS);
    public string TotalOpenLocalDisplay => CurrencyDisplay.FormatSecondary(TotalOpenLocal);
    public string TodayRateDisplay => CurrencyDisplay.Number(TodayRate, 4);
    public string TodayRateShortDisplay => CurrencyDisplay.Number(TodayRate, 2);
    public string OverdueNote => HasOverdueAlert ? "Requiere seguimiento" : "Sin mora activa";
    public string OverdueCompactNote => HasOverdueAlert ? "Con mora" : "Sin mora";

    public string OpenCountSubtitle
    {
        get
        {
            // The KPI is a server total; it must not be derived from the current page rows.
            string obligations = OpenCount == 1 ? "obligación abierta" : "obligaciones abiertas";
            string mora = HasOverdueAlert ? "con mora activa" : "sin mora activa";
            return $"{OpenCount} {obligations} · {mora}";
        }
    }

    public string OverdueAlertMessage => HasOverdueAlert
        ? $"Alerta de mora: {CurrencyDisplay.FormatPrimary(TotalOverdueUSD)} vencidos en la cartera filtrada."
        : string.Empty;

    public string HeaderSubtitle
    {
        get
        {
            var noun = OpenCount == 1 ? "obligación" : "obligaciones";
            return $"Cartera abierta: {OpenCount} {noun} · {DefaultCustomerFilterNote}";
        }
    }

    /// <summary>Seam de pruebas para no abrir procesos externos al verificar comprobantes.</summary>
    public Func<byte[], string, Task> ReceiptOpener { get; set; }

    protected override bool IsPaginationBusy => IsLoading;

    partial void OnIsLoadingChanged(bool value)
    {
        NotifyDerivedPresentation();
        NotifyPaginationBusyChanged();
    }

    partial void OnHasLoadedChanged(bool value) => NotifyDerivedPresentation();

    partial void OnSearchQueryChanged(string value) => ResetPendingPage();

    partial void OnSelectedStatusChanged(string value) => ResetPendingPage();

    partial void OnOverdueOnlyChanged(bool value) => ResetPendingPage();

    private void ResetPendingPage()
    {
        if (CurrentPage > 1 || TotalPages > 0)
        {
            CurrentPage = 1;
        }
    }

    private void OnMonetaryProfileChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(TodayRateDisplay));
        OnPropertyChanged(nameof(TodayRateShortDisplay));
        OnPropertyChanged(nameof(TotalOpenLocalDisplay));
    }

    private void NotifyDerivedPresentation()
    {
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(TotalOpenLocal));
        OnPropertyChanged(nameof(TotalOpenLocalDisplay));
        OnPropertyChanged(nameof(OpenCountSubtitle));
        OnPropertyChanged(nameof(HeaderSubtitle));
        OnPropertyChanged(nameof(OverdueNote));
        OnPropertyChanged(nameof(OverdueCompactNote));
    }

    public Task EnsureLoadedAsync() => LoadPageAsync(CurrentPage);

    protected override async Task LoadPageAsync(int page)
    {
        if (_userSession != null && !_userSession.IsLoggedIn) return;

        int requestedPage = TotalPages > 0
            ? PaginationSupport.ClampPage(page, TotalPages)
            : Math.Max(1, page);

        int generation = ++_loadGeneration;
        IsLoading = true;
        SuccessMessage = null;
        ErrorMessage = null;

        try
        {
            var result = await _salesService.GetCreditReceivablesAsync(BuildFilter(requestedPage));
            if (generation != _loadGeneration) return;

            int totalCount = Math.Max(0, result.TotalCount);
            int totalPages = PaginationSupport.ComputeTotalPages(totalCount, PageSize);
            int appliedPage = PaginationSupport.ClampPage(result.Page ?? requestedPage, totalPages);
            if (totalPages > 0 && appliedPage != requestedPage)
            {
                // S3/S5: the filtered set shrank; clamp only after the server response.
                _reloadPage = appliedPage;
            }

            Receivables.Clear();
            foreach (var item in result.Items)
            {
                Receivables.Add(item);
            }

            TotalOpenUSD = result.TotalOpenUSD;
            TotalOverdueUSD = result.TotalOverdueUSD;
            OpenCount = result.OpenCount;
            TodayRate = result.TodayRate;
            HasLoaded = true;
            ApplyPagination(appliedPage, totalCount);
            ReconcileSelectionAfterLoad();
            NotifyDerivedPresentation();

            // El contador de la subseccion Pagadas debe estar vivo desde la primera carga.
            await EnsurePaidLoadedAsync();
        }
        catch (System.Net.Http.HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            // La sesión la gestiona MainViewModel; no se muestra error ruidoso.
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Error al cargar la cartera CxC: {ex.Message}";
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsLoading = false;
                var reloadPage = _reloadPage;
                _reloadPage = null;
                if (reloadPage.HasValue)
                {
                    await EnsureLoadedAsync();
                }
            }
        }
    }

    private void ReconcileSelectionAfterLoad()
    {
        if (SelectedReceivable is not null && !Receivables.Any(item => item.ReceivableId == SelectedReceivable.ReceivableId))
        {
            SelectedReceivable = null;
        }

        if (IsOrderDetailOpen && _orderDetailReceivable is not null)
        {
            var refreshedDetail = Receivables.FirstOrDefault(item => item.ReceivableId == _orderDetailReceivable.ReceivableId);
            if (refreshedDetail is not null)
            {
                _orderDetailReceivable = refreshedDetail;
                UpdateOrderDetailLockState(refreshedDetail);
            }
        }
    }

    private CreditReceivablesFilterClientDto BuildFilter(int page) => new()
    {
        CustomerId = null,
        Status = string.Equals(SelectedStatus, AllStatuses, StringComparison.Ordinal)
            ? null
            : string.Equals(SelectedStatus, "En mora", StringComparison.Ordinal) ? "Vencida" : SelectedStatus,
        OverdueOnly = OverdueOnly,
        Search = string.IsNullOrWhiteSpace(SearchQuery) ? null : SearchQuery.Trim(),
        Page = Math.Max(1, page),
        PageSize = PageSize
    };

    [RelayCommand]
    public Task RefreshAsync() => EnsureLoadedAsync();

    [RelayCommand]
    public Task ApplyFiltersAsync()
    {
        CurrentPage = 1;
        return EnsureLoadedAsync();
    }

    [RelayCommand]
    public async Task ClearFiltersAsync()
    {
        SearchQuery = string.Empty;
        SelectedStatus = AllStatuses;
        OverdueOnly = false;
        CurrentPage = 1;
        await EnsureLoadedAsync();
    }

    [RelayCommand]
    public void ClearSearch() => SearchQuery = string.Empty;

    [RelayCommand]
    public async Task RegisterPaymentAsync(CreditReceivableClientItemDto? row)
    {
        if (row == null) return;
        if (!row.IsOpen)
        {
            _dialogService.ShowWarning("Abono CxC", "La obligación ya está liquidada o anulada; no admite abonos.");
            return;
        }

        if (row.IsLockedByOther)
        {
            _dialogService.ShowWarning("Cartera en gestión", row.LockTooltipText);
            return;
        }

        bool acquired = false;
        try
        {
            await _claimLease.AcquireAsync(row.CustomerId);
            acquired = true;

            // El diálogo de abono necesita todas las obligaciones abiertas del cliente, no una página.
            var book = await _salesService.GetCreditReceivablesAsync(new CreditReceivablesFilterClientDto
            {
                CustomerId = row.CustomerId,
                Page = 1,
                PageSize = 200
            });
            var openReceivables = book.Items.Where(item => item.IsOpen).ToList();
            var foreignLocked = openReceivables.FirstOrDefault(item => item.IsLockedByOther);
            if (foreignLocked != null)
            {
                _dialogService.ShowWarning("Cartera en gestión", foreignLocked.LockTooltipText);
                await EnsureLoadedAsync();
                return;
            }

            var methods = (await _paymentService.GetActiveMethodsAsync()).ToList();

            var dialogVm = new CreditPaymentDialogViewModel(
                _salesService,
                _dialogService,
                row.CustomerId,
                row.CustomerName,
                openReceivables,
                methods,
                book.TodayRate,
                row.CustomerCedulaOrRif,
                _claimLease.ActiveClaimToken,
                _customerCreditService);

            var result = await _dialogService.ShowModalAsync(dialogVm, "RootDialog") as CreditPaymentResultClientDto;
            if (dialogVm.LostClaimConflict != null)
            {
                _claimLease.ClearAfterServerCompletion(row.CustomerId);
                acquired = false;
                await EnsureLoadedAsync();
                return;
            }

            if (result == null) return;

            _claimLease.ClearAfterServerCompletion(row.CustomerId);
            acquired = false;
            await EnsureLoadedAsync();

            bool settled = !Receivables.Any(item => item.ReceivableId == row.ReceivableId);
            ShowViewPaidLink = settled;
            SettledNotice = settled
                ? $"Factura {row.InvoiceDisplay} saldada al 100%. Disponible en Deudas Pagadas."
                : null;

            SuccessMessage = $"Abono registrado exitosamente (comprobante N° {result.PaymentId}): " +
                $"{CurrencyDisplay.FormatPrimary(result.AmountUSD)} ({CurrencyDisplay.FormatSecondary(result.AmountBsS)} a la tasa {result.PaymentRate:N2}).";

            if (_dialogService.ShowSuccessDialog(SuccessMessage, "Imprimir Comprobante"))
            {
                await PrintPaymentReceiptAsync(result.PaymentId);
            }
        }
        catch (ClaimConflictException ex)
        {
            _claimLease.ClearAfterServerCompletion(row.CustomerId);
            acquired = false;
            _dialogService.ShowError("Cartera bloqueada", ex.Message);
            await EnsureLoadedAsync();
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Abono CxC", $"No se pudo registrar el abono: {ex.Message}");
        }
        finally
        {
            if (acquired)
            {
                await _claimLease.ReleaseAsync();
            }
        }
    }

    [RelayCommand]
    public async Task ViewStatementAsync(CreditReceivableClientItemDto? row)
    {
        if (row == null) return;

        try
        {
            var statement = await _salesService.GetCreditStatementAsync(row.CustomerId);
            var dialogVm = new CreditStatementDialogViewModel(statement, _dialogService);
            await _dialogService.ShowModalAsync(dialogVm, "RootDialog");
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Estado de Cuenta", $"No se pudo cargar el estado de cuenta: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task PrintCreditSaleReceiptAsync(CreditReceivableClientItemDto? row)
    {
        if (row == null) return;

        try
        {
            var bytes = await _salesService.GetCreditSaleReceiptAsync(row.SaleId);
            if (bytes == null || bytes.Length == 0)
            {
                _dialogService.ShowWarning("Comprobante de Crédito", "La venta no posee un comprobante de crédito disponible.");
                return;
            }

            await ReceiptOpener(bytes, $"Comprobante_Venta_Credito_{row.InvoiceDisplay}.pdf");
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Comprobante de Crédito", $"No se pudo abrir el comprobante: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task PrintPaymentReceiptAsync(int paymentId)
    {
        try
        {
            var bytes = await _salesService.GetCreditPaymentReceiptAsync(paymentId);
            if (bytes == null || bytes.Length == 0)
            {
                _dialogService.ShowWarning("Comprobante de Abono", "El abono no posee un comprobante disponible.");
                return;
            }

            await ReceiptOpener(bytes, $"Comprobante_Abono_{paymentId}.pdf");
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Comprobante de Abono", $"No se pudo abrir el comprobante: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task CancelAsync(CreditReceivableClientItemDto? row)
    {
        if (row == null) return;

        if (!row.IsCancelable)
        {
            _dialogService.ShowWarning(
                "Anulación CxC",
                "La anulación simple solo procede cuando la obligación no tiene abonos. " +
                "Con abonos registrados utilice la devolución para ajustar el saldo.");
            return;
        }

        if (row.IsLockedByOther)
        {
            _dialogService.ShowWarning("Cartera en gestión", row.LockTooltipText);
            return;
        }

        if (!_dialogService.ShowConfirm(
                "Anulación CxC",
                $"¿Desea anular la venta a crédito {row.InvoiceDisplay} del cliente '{row.CustomerName}'? " +
                "Se restituirán el stock y el cupo, sin movimientos de caja."))
        {
            return;
        }

        bool acquired = false;
        try
        {
            await _claimLease.AcquireAsync(row.CustomerId);
            acquired = true;
            var claimToken = _claimLease.ActiveClaimToken;
            if (claimToken.HasValue)
            {
                await _salesService.CancelCreditSaleAsync(
                    row.SaleId,
                    "Anulación desde la cartera CxC",
                    claimToken);
            }
            else
            {
                await _salesService.CancelCreditSaleAsync(row.SaleId, "Anulación desde la cartera CxC");
            }
            _claimLease.ClearAfterServerCompletion(row.CustomerId);
            acquired = false;
            await EnsureLoadedAsync();
            SuccessMessage = $"Venta a crédito {row.InvoiceDisplay} anulada correctamente. El cupo fue restituido.";
        }
        catch (ClaimConflictException ex)
        {
            _claimLease.ClearAfterServerCompletion(row.CustomerId);
            acquired = false;
            _dialogService.ShowError("Cartera bloqueada", ex.Message);
            await EnsureLoadedAsync();
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Anulación CxC", $"No se pudo anular la venta a crédito: {ex.Message}");
        }
        finally
        {
            if (acquired)
            {
                await _claimLease.ReleaseAsync();
            }
        }
    }

    private static async Task OpenPdfAsync(byte[] bytes, string fileName)
    {
        await Task.Yield();

        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CommandCenterReceipts");
        System.IO.Directory.CreateDirectory(dir);
        string safeName = string.IsNullOrWhiteSpace(fileName)
            ? $"Comprobante_{DateTime.Now:yyyyMMdd_HHmmss}.pdf"
            : fileName;
        string path = System.IO.Path.Combine(dir, safeName);
        System.IO.File.WriteAllBytes(path, bytes);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
    }

    [RelayCommand]
    public async Task OpenOrderDetailAsync(object? item)
    {
        SaleHistoryDto placeholderSale;
        int saleId;

        if (item is CreditReceivableClientItemDto receivable)
        {
            saleId = receivable.SaleId;
            _orderDetailReceivable = receivable;
            _orderDetailSaleId = saleId;
            UpdateOrderDetailLockState(receivable);
            placeholderSale = new SaleHistoryDto
            {
                Id = receivable.SaleId,
                InvoiceNumber = receivable.InvoiceNumber,
                Date = receivable.IssuedAtUtc,
                CustomerName = receivable.CustomerName,
                CustomerCedula = receivable.CustomerCedulaOrRif,
                TotalUSD = receivable.OriginalUSD,
                TotalBsS = receivable.OriginalBsS,
                AppliedRate = receivable.HistoricalRate,
                Status = "Completed"
            };
        }
        else if (item is PaidReceivableClientItemDto paid)
        {
            saleId = paid.SaleId;
            _orderDetailReceivable = null;
            _orderDetailSaleId = saleId;
            UpdateOrderDetailLockState(null);
            placeholderSale = new SaleHistoryDto
            {
                Id = paid.SaleId,
                InvoiceNumber = paid.InvoiceNumber,
                Date = paid.IssuedAt,
                CustomerName = paid.CustomerName,
                CustomerCedula = paid.CustomerDocument,
                TotalUSD = paid.OriginalAmountUsd,
                TotalBsS = paid.TotalPaidLocalHistorical,
                Status = "Completed"
            };
        }
        else
        {
            return;
        }

        OnPropertyChanged(nameof(CanGoPreviousOrderDetail));
        OnPropertyChanged(nameof(CanGoNextOrderDetail));
        OnPropertyChanged(nameof(CanReturnOrderDetail));
        ReturnOrderDetailCommand.NotifyCanExecuteChanged();

        _orderDetailCts?.Cancel();
        _orderDetailCts?.Dispose();
        var cts = new CancellationTokenSource();
        _orderDetailCts = cts;

        IsOrderDetailOpen = true;
        OrderDetailModel = OrderDetailProjection.FromCompletedSale(
            placeholderSale,
            isLoading: true,
            loadingMessage: "Obteniendo datos...");

        try
        {
            var detail = await _salesService.GetSaleHistoryDetailAsync(saleId, cts.Token);
            if (cts.IsCancellationRequested)
                return;

            OrderDetailModel = OrderDetailProjection.FromCompletedSale(
                detail,
                detail.Items,
                detail.Payments,
                detail.AppliedRate,
                detail.EffectiveTotalUSD,
                detail.TotalBsS);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
            {
                OrderDetailModel = OrderDetailProjection.FromCompletedSale(
                    placeholderSale,
                    isLoading: false,
                    errorMessage: $"Error al cargar detalle del pedido: {ex.Message}");
            }
        }
    }

    [RelayCommand]
    public void CloseOrderDetail()
    {
        _orderDetailCts?.Cancel();
        IsOrderDetailOpen = false;
        OrderDetailModel = null;
        _orderDetailReceivable = null;
        _orderDetailSaleId = null;
        UpdateOrderDetailLockState(null);
        OnPropertyChanged(nameof(CanGoPreviousOrderDetail));
        OnPropertyChanged(nameof(CanGoNextOrderDetail));
        OnPropertyChanged(nameof(CanReturnOrderDetail));
        ReturnOrderDetailCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanReturnOrderDetail));
        ReturnOrderDetailCommand.NotifyCanExecuteChanged();
    }

    public bool CanReturnOrderDetail =>
        _orderDetailSaleId.HasValue
        && _salesReturnService != null
        && !IsOrderDetailReadOnlyByLock
        && _userSession?.IsDriver != true;

    [RelayCommand(CanExecute = nameof(CanReturnOrderDetail))]
    public async Task ReturnOrderDetailAsync()
    {
        if (!CanReturnOrderDetail || !_orderDetailSaleId.HasValue) return;
        await ReturnSaleByIdAsync(_orderDetailSaleId.Value, _orderDetailReceivable?.CustomerId);
    }

    [RelayCommand]
    public async Task ReturnReceivableSaleAsync(object? item)
    {
        if (item is CreditReceivableClientItemDto receivable)
        {
            if (receivable.IsLockedByOther)
            {
                _dialogService.ShowWarning("Cartera en gestión", receivable.LockTooltipText);
                return;
            }

            if (_salesReturnService == null || _userSession?.IsDriver == true) return;

            // Mismo lease que abono/anulación: se adquiere antes del flujo unificado, se honra
            // dentro del diálogo (ReturnSaleByIdAsync lee el token activo) y se libera al salir;
            // tras completar en el servidor el lease ya quedó consumido y solo se limpia el estado.
            bool acquired = false;
            try
            {
                await _claimLease.AcquireAsync(receivable.CustomerId);
                acquired = true;

                var completed = await ReturnSaleByIdAsync(receivable.SaleId, receivable.CustomerId);
                if (completed != null)
                {
                    _claimLease.ClearAfterServerCompletion(receivable.CustomerId);
                    acquired = false;
                }
            }
            catch (ClaimConflictException ex)
            {
                _claimLease.ClearAfterServerCompletion(receivable.CustomerId);
                acquired = false;
                _dialogService.ShowError("Cartera bloqueada", ex.Message);
                await EnsureLoadedAsync();
            }
            catch (Exception ex)
            {
                _dialogService.ShowError("Devolución CxC", $"No se pudo registrar la devolución: {ex.Message}");
            }
            finally
            {
                if (acquired)
                {
                    await _claimLease.ReleaseAsync();
                }
            }
        }
        else if (item is PaidReceivableClientItemDto paid)
        {
            await ReturnSaleByIdAsync(paid.SaleId, null);
        }
    }

    [RelayCommand]
    public async Task OpenReturnReceiptAsync(int returnId)
    {
        await ReturnFlowHelper.OpenReturnTicketByIdAsync(returnId, _salesReturnService, _dialogService, ReceiptOpener);
    }

    private async Task<SalesReturnResultDto?> ReturnSaleByIdAsync(int saleId, int? customerId)
    {
        if (_salesReturnService == null || _userSession?.IsDriver == true) return null;
        SalesReturnClaimClientContext? claimCtx = customerId.HasValue && _claimLease.ActiveResourceId == customerId.Value && _claimLease.ActiveClaimToken.HasValue
            ? new SalesReturnClaimClientContext(_claimLease.ActiveClaimToken, SessionId: null, RequireActiveClaim: true)
            : null;

        return await ReturnFlowHelper.OpenRegisterReturnFlowAsync(
            saleId,
            _salesReturnService,
            _dialogService,
            _userSession,
            claimCtx,
            onCompletedAsync: async () =>
            {
                IsOrderDetailOpen = false;
                await EnsureLoadedAsync();
            },
            receiptOpener: ReceiptOpener);
    }

    public Task ReleaseActiveClaimAsync() => _claimLease.ReleaseAsync();

    [RelayCommand(CanExecute = nameof(CanForceRelease))]
    public async Task ForceReleaseOrderDetailClaimAsync()
    {
        if (_orderDetailReceivable is null) return;
        await ForceReleaseCreditClaimAsync(_orderDetailReceivable);
    }

    [RelayCommand(CanExecute = nameof(CanForceRelease))]
    public async Task ForceReleaseCreditClaimAsync(CreditReceivableClientItemDto? row)
    {
        if (row == null || !CanForceRelease) return;

        if (!_dialogService.ShowConfirm(
                "Forzar liberación",
                $"¿Desea liberar el reclamo activo sobre la cartera CxC de '{row.CustomerName}'? El cajero actual perderá el control."))
        {
            return;
        }

        try
        {
            await _claimLease.ForceReleaseAsync(row.CustomerId);
            await EnsureLoadedAsync();
            SuccessMessage = $"Bloqueo de cartera CxC de {row.CustomerName} liberado.";
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Error", $"No se pudo liberar el bloqueo: {ex.Message}");
            await EnsureLoadedAsync();
        }
    }

    private void UpdateOrderDetailLockState(CreditReceivableClientItemDto? receivable)
    {
        if (receivable?.IsLockedByOther == true)
        {
            IsOrderDetailReadOnlyByLock = true;
            OrderDetailLockBannerText = receivable.LockTooltipText;
            CanForceReleaseOrderDetail = CanForceRelease;
        }
        else
        {
            IsOrderDetailReadOnlyByLock = false;
            OrderDetailLockBannerText = null;
            CanForceReleaseOrderDetail = false;
        }
        ForceReleaseOrderDetailClaimCommand.NotifyCanExecuteChanged();
        ForceReleaseCreditClaimCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanReturnOrderDetail));
        ReturnOrderDetailCommand.NotifyCanExecuteChanged();
    }

    private void OnClaimLeaseLost(int customerId, ClaimConflictException ex)
    {
        ClientStateLogger.LogWarning($"[LOCK] Se perdió el reclamo sobre cartera del cliente #{customerId}: {ex.Message}", nameof(CreditReceivablesViewModel));
        EnsureLoadedAsync().SafeFireAndForget("CreditReceivablesViewModel.OnClaimLeaseLost");
    }

    [RelayCommand]
    public async Task PreviousOrderDetailAsync()
    {
        if (!CanGoPreviousOrderDetail || _orderDetailReceivable is null) return;
        var index = Receivables.IndexOf(_orderDetailReceivable);
        if (index > 0)
        {
            var target = Receivables[index - 1];
            SelectedReceivable = target;
            await OpenOrderDetailAsync(target);
        }
    }

    [RelayCommand]
    public async Task NextOrderDetailAsync()
    {
        if (!CanGoNextOrderDetail || _orderDetailReceivable is null) return;
        var index = Receivables.IndexOf(_orderDetailReceivable);
        if (index >= 0 && index < Receivables.Count - 1)
        {
            var target = Receivables[index + 1];
            SelectedReceivable = target;
            await OpenOrderDetailAsync(target);
        }
    }

    public void ResetForLogout()
    {
        _loadGeneration++;
        _reloadPage = null;
        _paidLoadGeneration++;
        _advancesLoadGeneration++;
        _advanceDrawerGeneration++;

        _orderDetailCts?.Cancel();
        _orderDetailCts?.Dispose();
        _orderDetailCts = null;

        Receivables.Clear();
        SearchQuery = string.Empty;
        SelectedStatus = AllStatuses;
        OverdueOnly = false;
        IsLoading = false;
        HasLoaded = false;
        TotalOpenUSD = 0m;
        TotalOverdueUSD = 0m;
        OpenCount = 0;
        TodayRate = 0m;
        SuccessMessage = null;
        ErrorMessage = null;
        SelectedReceivable = null;
        SettledNotice = null;
        ShowViewPaidLink = false;
        _timelineNavigationIds.Clear();
        _timelineNavigationIndex = -1;

        CloseOrderDetail();
        ApplyPagination(1, 0);
        CurrentPage = 1;
        TargetPageInput = "1";

        PaidDebts.Clear();
        PaidPayments.Clear();
        PaidMethods.Clear();
        PaidPageNumbers.Clear();
        IsPaidSelected = false;
        IsPaidLoading = false;
        PaidError = null;
        PaidSearchQuery = string.Empty;
        PaidFrom = null;
        PaidTo = null;
        SelectedPaidMethod = null;
        PaidSummary = new PaidReceivablesSummaryClientDto();
        IsPaidPaymentMode = false;
        PaidTotalCount = 0;
        PaidTotalPages = 0;
        PaidPage = 1;
        PaidPageSize = 25;
        PaidHasMore = false;
        PaidPageSummary = "Página 0 de 0 (0 deudas)";
        PaidTargetPageInput = "1";
        IsTimelineOpen = false;
        IsTimelineLoading = false;
        TimelineError = null;
        Timeline = null;
        OnPropertyChanged(nameof(CanTimelinePrevious));
        OnPropertyChanged(nameof(CanTimelineNext));

        _voidAdvanceAttempt.Reset();
        _hasServerAdvancesKpis = false;
        _advancesCurrencyOptionsKey = null;
        _advancesCurrencyOptions = null;
        CustomerAdvances.Clear();
        AdvanceDrawerLots.Clear();
        AdvanceDrawerMovements.Clear();
        AdvancesPageNumbers.Clear();
        IsAdvancesSelected = false;
        IsAdvancesLoading = false;
        AdvancesError = null;
        AdvancesSearchQuery = string.Empty;
        AdvancesStatusFilter = "WithActiveBalance";
        AdvancesCurrencyFilter = "ALL";
        AdvancesKpis = new CustomerCreditKpiDto();
        AdvancesPage = 1;
        AdvancesPageSize = 25;
        AdvancesTotalCount = 0;
        AdvancesTotalPages = 0;
        AdvancesPageSummary = "Página 0 de 0 (0 clientes)";
        AdvancesTargetPageInput = "1";
        SelectedCustomerAdvance = null;
        IsAdvanceDrawerOpen = false;
        IsAdvanceDrawerLoading = false;
        AdvanceDrawerError = null;
        AdvanceDrawerDetail = null;
        AdvanceDrawerTabIndex = 0;

        NotifyDerivedPresentation();
        NotifyPaidNavigationChanged();
        NotifyAdvancesNavigation();
        OnPropertyChanged(nameof(ShowAdvancesEmptyState));
        OnPropertyChanged(nameof(ShowPaidEmptyState));
        OnPropertyChanged(nameof(ShowPaidPaymentsEmptyState));
        OnPropertyChanged(nameof(IsPendingSelected));
        OnPropertyChanged(nameof(AdvancesCurrencyOptions));

        RefreshSessionPermissions();
    }

    public void RefreshSessionPermissions()
    {
        OnPropertyChanged(nameof(CanForceRelease));
        OnPropertyChanged(nameof(CanRegisterMerchandiseReturn));
        OnPropertyChanged(nameof(CanVoidAdvances));
        OnPropertyChanged(nameof(CanRegisterAdvances));
        UpdateOrderDetailLockState(_orderDetailReceivable);
        ReturnOrderDetailCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        _orderDetailCts?.Cancel();
        _orderDetailCts?.Dispose();
        _claimLease.LeaseLost -= OnClaimLeaseLost;
        _claimLease.Dispose();
        WeakReferenceMessenger.Default.UnregisterAll(this);
        MonetaryProfilePresenter.Instance.PropertyChanged -= OnMonetaryProfileChanged;
    }
}


