using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Presentation;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// T4 (F3, S3/S6): modal de abono CxC. La deuda vive en USD, pero la captura por defecto es la
/// moneda local (Bs.S en Dual) y sólo cambia a USD cuando el método elegido opera en divisas.
/// La conversión hacia el servicio se hace en USD y el saldo exacto se liquida sin residuo de
/// redondeo. La imputación es FIFO de cartera o explícita por factura. El monto de captura
/// arranca en cero: el operador lo digita y nunca se precarga el saldo de la deuda.
/// </summary>
public partial class CreditPaymentDialogViewModel : ObservableObject, IDisposable
{
    private const decimal AmountTolerance = 0.005m;

    private readonly ISalesService _salesService;
    private readonly IDialogService _dialogService;
    private readonly Guid? _claimToken;
    private readonly IdempotentAttemptKey _attemptKey = new();
    private string _inputCurrencyCode;
    private CancellationTokenSource? _orderDetailCts;
    private CreditPaymentAllocationOption? _orderDetailOption;

    public ClaimConflictException? LostClaimConflict { get; private set; }

    public CreditPaymentDialogViewModel(
        ISalesService salesService,
        IDialogService dialogService,
        int customerId,
        string customerName,
        IEnumerable<CreditReceivableClientItemDto> openReceivables,
        IEnumerable<PaymentMethodDto> methods,
        decimal todayRate,
        string? customerCedulaOrRif = null,
        Guid? claimToken = null,
        ICustomerCreditClientService? customerCreditService = null)
    {
        _salesService = salesService ?? throw new ArgumentNullException(nameof(salesService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _claimToken = claimToken;
        _customerCreditService = customerCreditService;
        CustomerId = customerId;
        CustomerName = string.IsNullOrWhiteSpace(customerName) ? "Cliente" : customerName;
        CustomerCedulaOrRif = string.IsNullOrWhiteSpace(customerCedulaOrRif) ? string.Empty : customerCedulaOrRif.Trim();
        TodayRate = todayRate;

        AvailableMethods = new ObservableCollection<PaymentMethodDto>(methods ?? Enumerable.Empty<PaymentMethodDto>());
        OpenReceivables = new ObservableCollection<CreditPaymentAllocationOption>(
            (openReceivables ?? Enumerable.Empty<CreditReceivableClientItemDto>())
                .Select(row => new CreditPaymentAllocationOption(row, todayRate, OnAllocationSelectionChanged)));

        _inputCurrencyCode = DefaultInputCurrencyCode;
        _amountText = FormatInputAmount(0m);
        _reference = string.Empty;

        TriggerCreditBalancesFetch();
    }

    public int CustomerId { get; }

    public string CustomerName { get; }

    public string CustomerCedulaOrRif { get; }

    public decimal TodayRate { get; }

    public ObservableCollection<PaymentMethodDto> AvailableMethods { get; }

    public ObservableCollection<CreditPaymentAllocationOption> OpenReceivables { get; }

    [ObservableProperty]
    private bool _isOrderDetailOpen;

    [ObservableProperty]
    private OrderDetailDrawerModel? _orderDetailModel;

    public bool CanGoPreviousOrderDetail
    {
        get
        {
            if (_orderDetailOption is null) return false;
            return OpenReceivables.IndexOf(_orderDetailOption) > 0;
        }
    }

    public bool CanGoNextOrderDetail
    {
        get
        {
            if (_orderDetailOption is null) return false;
            var index = OpenReceivables.IndexOf(_orderDetailOption);
            return index >= 0 && index < OpenReceivables.Count - 1;
        }
    }

    public decimal TotalOpenUSD => OpenReceivables.Sum(option => option.Receivable.BalanceUSD);

    public bool IsDual => CurrencyDisplay.Mode == MonetaryMode.Dual;

    public string CustomerContextDisplay => string.IsNullOrWhiteSpace(CustomerCedulaOrRif)
        ? CustomerName
        : $"{CustomerName} · {CustomerCedulaOrRif}";

    public string RateContextDisplay => TodayRate <= 0m
        ? string.Empty
        : $"Tasa: 1 {DisplayCode(CurrencyDisplay.PrimaryCurrencyCode)} = {CurrencyDisplay.Number(TodayRate)} {DisplayCode(CurrencyDisplay.LocalCurrencyCode)}";

    [ObservableProperty]
    private string _amountText;

    [ObservableProperty]
    private PaymentMethodDto? _selectedMethod;

    [ObservableProperty]
    private string _reference;

    [ObservableProperty]
    private bool _isExplicitAllocation;

    [ObservableProperty]
    private bool _isProcessing;

    [ObservableProperty]
    private CreditPaymentResultClientDto? _result;

    [ObservableProperty]
    private bool _dialogResult;

    public bool IsFifoAllocation => !IsExplicitAllocation;

    /// <summary>Moneda de captura activa; USD sólo cuando el método opera en divisas.</summary>
    public string InputCurrencyCode => _inputCurrencyCode;

    public bool IsInputUsd => string.Equals(_inputCurrencyCode, "USD", StringComparison.OrdinalIgnoreCase);

    /// <summary>Prefijo interno del campo Monto: "Bs.S" por defecto, "USD" para métodos USD.</summary>
    public string InputCurrencyLabel => IsInputUsd ? "USD" : DisplayCode(_inputCurrencyCode);

    public bool IsReferenceRequired => CreditPaymentReferencePolicy.RequiresReference(SelectedMethod);

    public string ReferencePlaceholder => IsReferenceRequired
        ? "N° de referencia / comprobante (obligatorio)"
        : "Referencia / comprobante (opcional)";

    public bool ShowReferencePlaceholder => string.IsNullOrWhiteSpace(Reference);

    public string AllocationHint => IsFifoAllocation
        ? "Se aplicará de la factura más antigua a la más reciente."
        : "Seleccione la factura específica a la cual aplicar el abono.";

    public string PaymentLimitBannerText
    {
        get
        {
            var targets = IsExplicitAllocation
                ? OpenReceivables.Where(o => o.IsSelected).Select(o => o.Receivable).ToList()
                : OpenReceivables.Select(o => o.Receivable).ToList();
            if (targets.Count == 0)
            {
                return string.Empty;
            }

            var critical = targets
                .OrderBy(r => r.RemainingPaymentSlots)
                .First();
            if (critical.RemainingPaymentSlots <= 0)
            {
                return $"Pagos: {critical.CurrentPaymentCount} / {critical.MaxPaymentsPerOrder} — este pedido alcanzó el límite máximo de {critical.MaxPaymentsPerOrder} pagos registrados.";
            }

            if (critical.RemainingPaymentSlots == 1)
            {
                return $"Pagos: {critical.CurrentPaymentCount} / {critical.MaxPaymentsPerOrder} — el último cupo disponible debe liquidar el saldo restante.";
            }

            return $"Pagos: {critical.CurrentPaymentCount} / {critical.MaxPaymentsPerOrder}";
        }
    }

    public bool HasPaymentLimitBanner => !string.IsNullOrEmpty(PaymentLimitBannerText);

    /// <summary>Saldo pendiente que la imputación activa puede cubrir (cartera o selección).</summary>
    public decimal DueUSD => IsExplicitAllocation ? SelectedTotalUSD : TotalOpenUSD;

    /// <summary>Valor USD que viaja al servicio; el monto local exacto se liquida sin residuo.</summary>
    public decimal AmountUSD => HasMixedPaymentLines ? MixedTotalUsd : ComputeSingleAmountUsd();

    private decimal ComputeSingleAmountUsd()
    {
        decimal typed = ParseAmount(AmountText);
        if (typed <= 0m)
        {
            return 0m;
        }

        decimal due = DueUSD;
        if (IsInputUsd)
        {
            return due > 0m && Math.Abs(typed - due) <= AmountTolerance ? due : typed;
        }

        if (TodayRate <= 0m)
        {
            return 0m;
        }

        decimal dueLocal = PricingCalculator.ToBsS(due, TodayRate);
        if (due > 0m && Math.Abs(typed - dueLocal) <= AmountTolerance)
        {
            return due;
        }

        return PricingCalculator.ToUSD(typed, TodayRate, decimals: 4);
    }

    /// <summary>
    /// Equivalente local del abono a la tasa del día. La pierna local es la fuente de verdad:
    /// se usa el monto exacto capturado, sin reconstruirlo desde el USD redondeado.
    /// </summary>
    public decimal AmountBsS
    {
        get
        {
            if (HasMixedPaymentLines)
            {
                return Math.Round(MixedPaymentLines.Sum(line => line.AmountLocal > 0m
                    ? line.AmountLocal
                    : PricingCalculator.ToBsS(line.AmountUsd, TodayRate)), 2, MidpointRounding.AwayFromZero);
            }

            if (IsInputUsd)
            {
                return PricingCalculator.ToBsS(AmountUSD, TodayRate);
            }

            return ParseAmount(AmountText);
        }
    }

    /// <summary>Saldo restante local desde los totales locales (S3), no desde el USD redondeado.</summary>
    public decimal RemainingBsS => Math.Max(0m, Math.Round(
        PricingCalculator.ToBsS(TotalOpenUSD, TodayRate) - AmountBsS, 2, MidpointRounding.AwayFromZero));

    public decimal SelectedTotalUSD => OpenReceivables
        .Where(option => option.IsSelected)
        .Sum(option => option.Receivable.BalanceUSD);

    /// <summary>Saldo resultante del cliente tras aplicar el monto capturado (USD).</summary>
    public decimal RemainingAfterUSD => Math.Max(0m, TotalOpenUSD - AmountUSD);

    public bool HasPositiveAmount => AmountUSD > 0m;

    public bool IsRemainingZero => AmountUSD > 0m && Math.Abs(AmountUSD - TotalOpenUSD) <= AmountTolerance;

    public string PendingLocalDisplay => FormatLocalAmount(PricingCalculator.ToBsS(TotalOpenUSD, TodayRate), TotalOpenUSD);

    public string PendingUsdDisplay => CurrencyDisplay.FormatPrimary(TotalOpenUSD);

    public string PaymentLocalDisplay => FormatLocalAmount(AmountBsS, AmountUSD);

    public string PaymentUsdDisplay => CurrencyDisplay.FormatPrimary(AmountUSD);

    public string RemainingLocalDisplay => FormatLocalAmount(RemainingBsS, RemainingAfterUSD);

    public string RemainingUsdDisplay => CurrencyDisplay.FormatPrimary(RemainingAfterUSD);

    /// <summary>Conversión en vivo de la tarjeta de captura, según la moneda del método.</summary>
    public string LiveConversionDisplay => IsInputUsd
        ? $"≈ {FormatLocalAmount(PricingCalculator.ToBsS(ParseAmount(AmountText), TodayRate), ParseAmount(AmountText))}"
        : $"≈ {CurrencyDisplay.FormatPrimary(AmountUSD)}";

    public string? ValidationMessage
    {
        get
        {
            if (HasMixedPaymentLines)
            {
                return ValidateMixedLines();
            }

            if (AmountUSD <= 0m) return "Ingrese un monto de abono mayor a cero.";
            if (SelectedMethod == null) return "Seleccione el método de pago del abono.";
            if (CreditPaymentReferencePolicy.ValidationMessage(SelectedMethod, Reference) is { } referenceError)
                return referenceError;
            if (IsExplicitAllocation && !OpenReceivables.Any(option => option.IsSelected))
                return "Seleccione al menos una factura para imputar el abono.";
            if (IsExplicitAllocation && ExceedsInputBalance(SelectedTotalUSD))
                return "El monto excede el saldo de las facturas seleccionadas.";
            if (!IsExplicitAllocation && ExceedsInputBalance(TotalOpenUSD))
                return "El monto excede el saldo pendiente del cliente.";
            return null;
        }
    }

    public bool CanConfirm => !IsProcessing && ValidationMessage == null;

    partial void OnAmountTextChanged(string value) => NotifyDerived();

    partial void OnSelectedMethodChanged(PaymentMethodDto? value)
    {
        if (!string.IsNullOrEmpty(_reference))
        {
            Reference = string.Empty;
        }

        string next = ResolveInputCurrency(value);
        if (!string.Equals(next, _inputCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            decimal currentUsd = ConvertTypedToUsd(ParseAmount(AmountText), _inputCurrencyCode);
            _inputCurrencyCode = next;
            _amountText = FormatInputAmount(currentUsd);
            OnPropertyChanged(nameof(AmountText));
        }

        NotifyDerived();
    }

    partial void OnReferenceChanged(string value)
    {
        OnPropertyChanged(nameof(ShowReferencePlaceholder));
        NotifyDerived();
    }

    partial void OnIsExplicitAllocationChanged(bool value) => NotifyDerived();

    partial void OnIsProcessingChanged(bool value)
    {
        NotifyDerived();
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void SelectFifoMode()
    {
        IsExplicitAllocation = false;
        foreach (var option in OpenReceivables)
        {
            option.IsSelected = false;
        }
    }

    [RelayCommand]
    private void SelectExplicitMode()
    {
        IsExplicitAllocation = true;
    }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private async Task ConfirmAsync()
    {
        if (IsProcessing) return;

        List<int>? receivableIds = null;
        if (IsExplicitAllocation)
        {
            if (!OpenReceivables.Any(option => option.IsSelected))
            {
                _dialogService.ShowWarning("Abono CxC", "Seleccione al menos una factura para imputar el abono.");
                return;
            }

            receivableIds = OpenReceivables
                .Where(option => option.IsSelected)
                .Select(option => option.Receivable.ReceivableId)
                .ToList();
        }

        CreditPaymentRequestClientDto request;
        if (HasMixedPaymentLines)
        {
            var mixedError = ValidateMixedLines();
            if (!string.IsNullOrWhiteSpace(mixedError))
            {
                _dialogService.ShowWarning("Abono CxC", mixedError);
                return;
            }

            request = new CreditPaymentRequestClientDto
            {
                CustomerId = CustomerId,
                AmountUSD = AmountUSD,
                PaymentMethodId = 0,
                Payments = MixedPaymentLines.Select(l => l.ToRequestDto()).ToList(),
                ReceivableIds = receivableIds
            };
        }
        else
        {
            if (AmountUSD <= 0m)
            {
                _dialogService.ShowWarning("Abono CxC", "Ingrese un monto de abono mayor a cero.");
                return;
            }

            if (SelectedMethod == null)
            {
                _dialogService.ShowWarning("Abono CxC", "Seleccione el método de pago del abono.");
                return;
            }

            if (CreditPaymentReferencePolicy.ValidationMessage(SelectedMethod, Reference) is { } referenceError)
            {
                _dialogService.ShowWarning("Abono CxC", referenceError);
                return;
            }

            if (IsExplicitAllocation)
            {
                if (ExceedsInputBalance(SelectedTotalUSD))
                {
                    _dialogService.ShowWarning("Abono CxC", "El monto excede el saldo de las facturas seleccionadas.");
                    return;
                }
            }
            else if (ExceedsInputBalance(TotalOpenUSD))
            {
                _dialogService.ShowWarning("Abono CxC", "El monto excede el saldo pendiente del cliente.");
                return;
            }

            request = new CreditPaymentRequestClientDto
            {
                CustomerId = CustomerId,
                AmountUSD = AmountUSD,
                AmountLocal = IsInputUsd ? 0m : ParseAmount(AmountText),
                PaymentMethodId = SelectedMethod.Id,
                ReferenceNumber = string.IsNullOrWhiteSpace(Reference) ? null : Reference.Trim(),
                ReceivableIds = receivableIds
            };
        }

        string signature = IdempotentAttemptSignature.Build(new
        {
            request.CustomerId,
            request.AmountUSD,
            request.AmountLocal,
            request.PaymentMethodId,
            request.ReferenceNumber,
            request.ReceivableIds,
            request.Payments
        });
        request.IdempotencyKey = _attemptKey.GetOrCreate(signature);

        IsProcessing = true;
        try
        {

            Result = _claimToken.HasValue
                ? await _salesService.RegisterCreditPaymentAsync(request, _claimToken)
                : await _salesService.RegisterCreditPaymentAsync(request);
            _attemptKey.Reset();
            DialogResult = true;
            _dialogService.CloseCurrentModal(Result);
        }
        catch (ClaimConflictException ex)
        {
            LostClaimConflict = ex;
            _dialogService.ShowError("Conflicto de gestión", ex.Message);
            DialogResult = false;
            _dialogService.CloseCurrentModal(null);
        }
        catch (System.Net.Http.HttpRequestException)
        {
            _dialogService.ShowError("Abono CxC", RecoverableOperationMessage.ConnectionInterrupted);
        }
        catch (System.Threading.Tasks.TaskCanceledException)
        {
            _dialogService.ShowError("Abono CxC", RecoverableOperationMessage.ConnectionInterrupted);
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Abono CxC", $"No se pudo registrar el abono: {ex.Message}");
        }
        finally
        {
            IsProcessing = false;
        }
    }

    [RelayCommand]
    private void Close()
    {
        _attemptKey.Reset();
        _dialogService.CloseCurrentModal(null);
    }

    private void OnAllocationSelectionChanged() => NotifyDerived();

    /// <summary>
    /// Abre el detalle del pedido en el mismo slide-over compartido que usan Historial y CxC.
    /// Carga el encabezado placeholder y luego reemplaza el modelo con el detalle real.
    /// </summary>
    [RelayCommand]
    public async Task OpenOrderDetailAsync(CreditPaymentAllocationOption? option)
    {
        if (option is null) return;

        var receivable = option.Receivable;
        _orderDetailOption = option;
        OnPropertyChanged(nameof(CanGoPreviousOrderDetail));
        OnPropertyChanged(nameof(CanGoNextOrderDetail));

        var placeholderSale = new SaleHistoryDto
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
            var detail = await _salesService.GetSaleHistoryDetailAsync(receivable.SaleId, cts.Token);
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
        _orderDetailOption = null;
        OnPropertyChanged(nameof(CanGoPreviousOrderDetail));
        OnPropertyChanged(nameof(CanGoNextOrderDetail));
    }

    [RelayCommand]
    public async Task PreviousOrderDetailAsync()
    {
        if (!CanGoPreviousOrderDetail || _orderDetailOption is null) return;
        var index = OpenReceivables.IndexOf(_orderDetailOption);
        if (index > 0)
            await OpenOrderDetailAsync(OpenReceivables[index - 1]);
    }

    [RelayCommand]
    public async Task NextOrderDetailAsync()
    {
        if (!CanGoNextOrderDetail || _orderDetailOption is null) return;
        var index = OpenReceivables.IndexOf(_orderDetailOption);
        if (index >= 0 && index < OpenReceivables.Count - 1)
            await OpenOrderDetailAsync(OpenReceivables[index + 1]);
    }

    private bool ExceedsInputBalance(decimal dueUsd)
    {
        decimal typed = ParseAmount(AmountText);
        if (typed <= 0m) return false;

        if (IsInputUsd)
        {
            return typed > dueUsd + AmountTolerance;
        }

        return TodayRate > 0m && typed > PricingCalculator.ToBsS(dueUsd, TodayRate) + AmountTolerance;
    }

    private string DefaultInputCurrencyCode
    {
        get
        {
            string code = NormalizeCurrencyCode(
                CurrencyDisplay.IsSingle ? CurrencyDisplay.PrimaryCurrencyCode : CurrencyDisplay.LocalCurrencyCode);
            if (string.IsNullOrWhiteSpace(code))
            {
                code = "USD";
            }

            return !string.Equals(code, "USD", StringComparison.OrdinalIgnoreCase) && TodayRate <= 0m
                ? "USD"
                : code;
        }
    }

    private string ResolveInputCurrency(PaymentMethodDto? method)
    {
        // Regla del modal: la captura es local salvo que el método opere en USD. No se adopta
        // la moneda arbitraria del método (un método local con código legacy sigue capturando
        // en la moneda local del perfil).
        string code = NormalizeCurrencyCode(method?.Currency);
        return string.Equals(code, "USD", StringComparison.OrdinalIgnoreCase)
            ? "USD"
            : DefaultInputCurrencyCode;
    }

    private string FormatInputAmount(decimal usd) => CurrencyDisplay.Number(ConvertUsdToInput(usd, _inputCurrencyCode));

    private decimal ConvertUsdToInput(decimal usd, string currencyCode) =>
        string.Equals(currencyCode, "USD", StringComparison.OrdinalIgnoreCase) || TodayRate <= 0m
            ? usd
            : PricingCalculator.ToBsS(usd, TodayRate);

    private decimal ConvertTypedToUsd(decimal typed, string currencyCode) =>
        string.Equals(currencyCode, "USD", StringComparison.OrdinalIgnoreCase)
            ? typed
            : TodayRate > 0m ? PricingCalculator.ToUSD(typed, TodayRate, decimals: 4) : 0m;

    private string FormatLocalAmount(decimal localAmount, decimal usdAmount)
    {
        if (IsDual)
        {
            return CurrencyDisplay.FormatSecondary(localAmount);
        }

        decimal primaryValue = string.Equals(CurrencyDisplay.PrimaryCurrencyCode, "USD", StringComparison.OrdinalIgnoreCase)
            ? usdAmount
            : localAmount;
        return CurrencyDisplay.FormatPrimary(primaryValue);
    }

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(InputCurrencyCode));
        OnPropertyChanged(nameof(IsInputUsd));
        OnPropertyChanged(nameof(InputCurrencyLabel));
        OnPropertyChanged(nameof(IsReferenceRequired));
        OnPropertyChanged(nameof(ReferencePlaceholder));
        OnPropertyChanged(nameof(IsFifoAllocation));
        OnPropertyChanged(nameof(AllocationHint));
        OnPropertyChanged(nameof(PaymentLimitBannerText));
        OnPropertyChanged(nameof(HasPaymentLimitBanner));
        OnPropertyChanged(nameof(DueUSD));
        OnPropertyChanged(nameof(AmountUSD));
        OnPropertyChanged(nameof(AmountBsS));
        OnPropertyChanged(nameof(RemainingBsS));
        OnPropertyChanged(nameof(SelectedTotalUSD));
        OnPropertyChanged(nameof(RemainingAfterUSD));
        OnPropertyChanged(nameof(HasPositiveAmount));
        OnPropertyChanged(nameof(IsRemainingZero));
        OnPropertyChanged(nameof(PendingLocalDisplay));
        OnPropertyChanged(nameof(PendingUsdDisplay));
        OnPropertyChanged(nameof(PaymentLocalDisplay));
        OnPropertyChanged(nameof(PaymentUsdDisplay));
        OnPropertyChanged(nameof(RemainingLocalDisplay));
        OnPropertyChanged(nameof(RemainingUsdDisplay));
        OnPropertyChanged(nameof(LiveConversionDisplay));
        OnPropertyChanged(nameof(ValidationMessage));
        OnPropertyChanged(nameof(CanConfirm));
        ConfirmCommand.NotifyCanExecuteChanged();
        NotifyCustomerCreditDerived();
    }

    private static string NormalizeCurrencyCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string normalized = value.Trim().ToUpperInvariant();
        return normalized is "VES" or "BS.S" or "BSS" ? "VES" : normalized;
    }

    private static string DisplayCode(string? code) =>
        string.Equals(code, "VES", StringComparison.OrdinalIgnoreCase) ? "Bs.S" : code ?? string.Empty;

    /// <summary>Acepta el formato configurado del POS y capturas con punto decimal.</summary>
    private static decimal ParseAmount(string? text) => DesktopMoneyParser.ParseOrZero(text);

    public void Dispose()
    {
        _attemptKey.Reset();
        _orderDetailCts?.Cancel();
        _orderDetailCts?.Dispose();
    }
}

/// <summary>Fila seleccionable del modal de abono; conserva la obligación y su saldo USD.</summary>
public partial class CreditPaymentAllocationOption : ObservableObject
{
    private readonly Action? _selectionChanged;
    private readonly decimal _todayRate;

    public CreditPaymentAllocationOption(
        CreditReceivableClientItemDto receivable,
        decimal todayRate,
        Action? selectionChanged = null)
    {
        Receivable = receivable ?? throw new ArgumentNullException(nameof(receivable));
        _todayRate = todayRate;
        _selectionChanged = selectionChanged;
    }

    public CreditReceivableClientItemDto Receivable { get; }

    [ObservableProperty]
    private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => _selectionChanged?.Invoke();

    public string InvoiceDisplay => Receivable.InvoiceDisplay;

    public string StatusDisplay => Receivable.StatusDisplay;

    public decimal BalanceUSD => Receivable.BalanceUSD;

    public string BalanceLocalDisplay => CurrencyDisplay.Mode == MonetaryMode.Dual
        ? CurrencyDisplay.FormatSecondary(PricingCalculator.ToBsS(BalanceUSD, _todayRate))
        : CurrencyDisplay.FormatPrimary(PrimaryCurrencyCodeValue);

    public string BalanceUsdDisplay => CurrencyDisplay.FormatPrimary(BalanceUSD);

    private decimal PrimaryCurrencyCodeValue =>
        string.Equals(CurrencyDisplay.PrimaryCurrencyCode, "USD", StringComparison.OrdinalIgnoreCase)
            ? BalanceUSD
            : PricingCalculator.ToBsS(BalanceUSD, _todayRate);
}
