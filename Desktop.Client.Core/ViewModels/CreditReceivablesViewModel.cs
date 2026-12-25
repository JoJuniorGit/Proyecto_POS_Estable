using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Presentation;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// T4 (F3, S3): dashboard global de Cuentas por Cobrar. La cartera y los totales los calcula el
/// servidor; la UI solo filtra, presenta alertas de mora y orquesta abonos, anulación, devolución
/// y comprobantes. El dinero se muestra en USD y Bs.S a la tasa del día sin recalcular políticas.
/// </summary>
public partial class CreditReceivablesViewModel : PaginatedListViewModelBase, IDisposable
{
    private const string AllStatuses = "Todas las pendientes";
    private const string DefaultCustomerFilterNote = "Busque por cliente, cédula/RIF o factura.";

    private readonly ISalesService _salesService;
    private readonly IPaymentService _paymentService;
    private readonly IDialogService _dialogService;
    private readonly UserSession? _userSession;
    private readonly IProductService? _productService;
    private readonly ICategoryService? _categoryService;
    private readonly IExchangeRateService? _exchangeRateService;
    private int _loadGeneration;
    private int? _reloadPage;
    private CancellationTokenSource? _orderDetailCts;
    private CreditReceivableClientItemDto? _orderDetailReceivable;

    public CreditReceivablesViewModel(
        ISalesService salesService,
        IPaymentService paymentService,
        IDialogService dialogService,
        UserSession? userSession = null,
        IProductService? productService = null,
        ICategoryService? categoryService = null,
        IExchangeRateService? exchangeRateService = null)
        : base(PaginationSupport.DefaultPageSize, "obligación", "obligaciones")
    {
        _salesService = salesService ?? throw new ArgumentNullException(nameof(salesService));
        _paymentService = paymentService ?? throw new ArgumentNullException(nameof(paymentService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _userSession = userSession;
        _productService = productService;
        _categoryService = categoryService;
        _exchangeRateService = exchangeRateService;
        ReceiptOpener = OpenPdfAsync;
        Receivables.CollectionChanged += (_, _) => NotifyDerivedPresentation();
        MonetaryProfilePresenter.Instance.PropertyChanged += OnMonetaryProfileChanged;
    }

    /// <summary>8.254 (S1): acceso rápido a clientes con deuda abierta (global a los filtros).</summary>
    public ObservableCollection<CreditFrequentDebtorClientDto> FrequentDebtors { get; } = new();

    public bool HasFrequentDebtors => FrequentDebtors.Count > 0;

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

    public bool CanManageCreditReturns => _userSession?.IsAdmin == true || _userSession?.IsManager == true;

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

            FrequentDebtors.Clear();
            if (result.FrequentDebtors != null)
            {
                foreach (var debtor in result.FrequentDebtors)
                {
                    FrequentDebtors.Add(debtor);
                }
            }

            OnPropertyChanged(nameof(HasFrequentDebtors));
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
        if (SelectedReceivable is null) return;
        if (!Receivables.Any(item => item.ReceivableId == SelectedReceivable.ReceivableId))
        {
            SelectedReceivable = null;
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

        try
        {
            // El diálogo de abono necesita todas las obligaciones abiertas del cliente, no una página.
            var book = await _salesService.GetCreditReceivablesAsync(new CreditReceivablesFilterClientDto
            {
                CustomerId = row.CustomerId,
                Page = 1,
                PageSize = 200
            });
            var openReceivables = book.Items.Where(item => item.IsOpen).ToList();
            var methods = (await _paymentService.GetActiveMethodsAsync()).ToList();

            var dialogVm = new CreditPaymentDialogViewModel(
                _salesService,
                _dialogService,
                row.CustomerId,
                row.CustomerName,
                openReceivables,
                methods,
                book.TodayRate,
                row.CustomerCedulaOrRif);

            var result = await _dialogService.ShowModalAsync(dialogVm, "RootDialog") as CreditPaymentResultClientDto;
            if (result == null) return;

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
        catch (Exception ex)
        {
            _dialogService.ShowError("Abono CxC", $"No se pudo registrar el abono: {ex.Message}");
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

        if (row.IsCxCOnlyDebt)
        {
            _dialogService.ShowWarning(
                "Comprobante de Crédito",
                $"La deuda #{row.ReceivableId} se creó desde Cuentas por Cobrar sin factura; no posee comprobante de venta a crédito.");
            return;
        }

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

    /// <summary>8.254 (S2): abre el alta de deuda sin cliente precargado.</summary>
    [RelayCommand]
    public Task CreateDebtAsync() => OpenCreateDebtAsync(null);

    /// <summary>8.254 (S1/S2): acceso rápido desde deudores frecuentes con el cliente precargado.</summary>
    [RelayCommand]
    public Task CreateDebtForDebtorAsync(CreditFrequentDebtorClientDto? debtor) => OpenCreateDebtAsync(debtor);

    private async Task OpenCreateDebtAsync(CreditFrequentDebtorClientDto? debtor)
    {
        if (_productService == null)
        {
            _dialogService.ShowError("Nueva deuda", "El selector de productos no está disponible en este equipo.");
            return;
        }

        try
        {
            var dialogVm = new NewCreditDebtDialogViewModel(
                _salesService,
                _dialogService,
                _productService,
                _categoryService,
                _exchangeRateService,
                debtor);
            var result = await _dialogService.ShowModalAsync(dialogVm, "RootDialog") as CreateCreditDebtResultClientDto;
            if (result == null) return;

            await EnsureLoadedAsync();
            string concept = string.IsNullOrWhiteSpace(result.Concept) ? string.Empty : $" · {result.Concept}";
            SuccessMessage = $"Deuda #{result.ReceivableId} registrada para {result.CustomerName}: " +
                $"{CurrencyDisplay.FormatPrimary(result.BalanceUSD)} ({CurrencyDisplay.FormatSecondary(result.OriginalBsS)}){concept}. " +
                $"Deuda total acumulada del deudor: {CurrencyDisplay.FormatPrimary(result.TotalOpenDebtUSD)}. " +
                "Sin factura ni historial de ventas hasta su cobro.";
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Nueva deuda", $"No se pudo registrar la deuda: {ex.Message}");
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

        string documentLabel = row.IsCxCOnlyDebt ? $"la deuda #{row.ReceivableId}" : $"la venta a crédito {row.InvoiceDisplay}";
        if (!_dialogService.ShowConfirm(
                "Anulación CxC",
                $"¿Desea anular {documentLabel} del cliente '{row.CustomerName}'? " +
                "Se restituirán el stock y el cupo, sin movimientos de caja."))
        {
            return;
        }

        try
        {
            await _salesService.CancelCreditSaleAsync(row.SaleId, "Anulación desde la cartera CxC");
            await EnsureLoadedAsync();
            SuccessMessage = row.IsCxCOnlyDebt
                ? $"Deuda #{row.ReceivableId} anulada correctamente. El cupo fue restituido."
                : $"Venta a crédito {row.InvoiceDisplay} anulada correctamente. El cupo fue restituido.";
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Anulación CxC", $"No se pudo anular la venta a crédito: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task ReturnAsync(CreditReceivableClientItemDto? row)
    {
        if (row == null) return;

        if (!CanManageCreditReturns)
        {
            _dialogService.ShowWarning(
                "Devolución CxC",
                "La devolución de ventas a crédito requiere autorización de un Administrador o Supervisor.");
            return;
        }

        try
        {
            var sale = await _salesService.GetSaleAsync(row.SaleId);
            var dialogVm = new CreditReturnDialogViewModel(_salesService, _dialogService, row, sale);
            var result = await _dialogService.ShowModalAsync(dialogVm, "RootDialog") as CreditReturnClientResultDto;
            if (result == null) return;

            await EnsureLoadedAsync();

            SuccessMessage = result.RefundedUSD > 0m
                ? $"Devolución registrada. La caja reembolsó {CurrencyDisplay.FormatPrimary(result.RefundedUSD)} ({CurrencyDisplay.FormatSecondary(result.RefundedBsS)}). Saldo pendiente: {CurrencyDisplay.FormatPrimary(result.BalanceAfterUSD)}."
                : $"Devolución registrada. Saldo pendiente actualizado: {CurrencyDisplay.FormatPrimary(result.BalanceAfterUSD)}.";
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Devolución CxC", $"No se pudo registrar la devolución: {ex.Message}");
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
        OnPropertyChanged(nameof(CanGoPreviousOrderDetail));
        OnPropertyChanged(nameof(CanGoNextOrderDetail));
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

    public void Dispose()
    {
        _orderDetailCts?.Cancel();
        _orderDetailCts?.Dispose();
        MonetaryProfilePresenter.Instance.PropertyChanged -= OnMonetaryProfileChanged;
    }
}


