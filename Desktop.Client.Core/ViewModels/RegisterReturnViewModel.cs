using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Messages;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public sealed record ReturnReasonChoice(SalesReturnReasonCategory Category, string Label)
{
    // Records print their structure by default; every ItemsControl/ComboBox must show the readable label.
    public override string ToString() => Label;
}

public sealed record ReturnResolutionChoice(SalesReturnResolutionType ResolutionType, string Label, string Description)
{
    public override string ToString() => Label;
}

public sealed record RegisterReturnDialogResult(
    SalesReturnResultDto? CompletedReturn,
    PendingExchangeContext? ExchangeContext);

public partial class ReturnLineEntryViewModel : ObservableObject
{
    private readonly Action _onChanged;
    private readonly string? _localCurrencySymbol;
    private string _goodConditionQtyText = "0";
    private string _damagedMermaQtyText = "0";
    private string _custodyReleasedQtyText = "0";

    public ReturnLineEntryViewModel(ReturnableSaleItemDto source, Action onChanged, string? localCurrencySymbol = null)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));
        _localCurrencySymbol = localCurrencySymbol;
    }

    private string LineLocalCurrencySymbol => !string.IsNullOrWhiteSpace(_localCurrencySymbol)
        ? _localCurrencySymbol.Trim()
        : CurrencyDisplay.LocalCurrencySymbol;

    public ReturnableSaleItemDto Source { get; }
    public int OriginalOrderItemId => Source.OriginalOrderItemId;
    public int ProductId => Source.ProductId;
    public string ProductName => Source.ProductName;
    public bool IsCashAdvance => Source.IsCashAdvance;
    public bool IsFractional => Source.IsFractional;
    public decimal OriginalQuantity => Source.OriginalQuantity;
    public decimal AvailableDeliveredQuantity => Source.AvailableDeliveredQuantity;
    public decimal AvailableCustodyQuantity => Source.AvailableCustodyQuantity;
    public decimal TotalAvailableToReturnQuantity => Source.TotalAvailableToReturnQuantity;
    public bool HasDeliveredAvailable => !IsCashAdvance && AvailableDeliveredQuantity > 0m;
    public bool HasCustodyAvailable => !IsCashAdvance && AvailableCustodyQuantity > 0m;
    public bool CanReturnAny => !IsCashAdvance && TotalAvailableToReturnQuantity > 0m;

    public string OriginalUnitPriceDisplay => $"{LineLocalCurrencySymbol} {Source.OriginalUnitPriceBsS:N2}";
    public decimal OriginalUnitPriceBsS => Source.OriginalUnitPriceBsS;
    public string AvailableSummaryDisplay => HasCustodyAvailable && HasDeliveredAvailable
        ? $"Entreg.: {AvailableDeliveredQuantity:0.###} · Cust.: {AvailableCustodyQuantity:0.###}"
        : HasCustodyAvailable
            ? $"Custodia: {AvailableCustodyQuantity:0.###}"
            : $"Disp.: {AvailableDeliveredQuantity:0.###}";

    public string GoodConditionQtyText
    {
        get => _goodConditionQtyText;
        set
        {
            if (SetProperty(ref _goodConditionQtyText, value))
            {
                NotifyLineComputed();
                _onChanged();
            }
        }
    }

    public string DamagedMermaQtyText
    {
        get => _damagedMermaQtyText;
        set
        {
            if (SetProperty(ref _damagedMermaQtyText, value))
            {
                NotifyLineComputed();
                _onChanged();
            }
        }
    }

    public string CustodyReleasedQtyText
    {
        get => _custodyReleasedQtyText;
        set
        {
            if (SetProperty(ref _custodyReleasedQtyText, value))
            {
                NotifyLineComputed();
                _onChanged();
            }
        }
    }

    public decimal GoodConditionQty => ParseNonNegative(GoodConditionQtyText, IsFractional);
    public decimal DamagedMermaQty => ParseNonNegative(DamagedMermaQtyText, IsFractional);
    public decimal CustodyReleasedQty => ParseNonNegative(CustodyReleasedQtyText, IsFractional);
    public decimal TotalSelectedQty => GoodConditionQty + DamagedMermaQty + CustodyReleasedQty;

    public bool HasSelectedQty => TotalSelectedQty > 0m;
    public bool HasGoodConditionQty => GoodConditionQty > 0m;
    public bool HasDamagedMermaQty => DamagedMermaQty > 0m;
    public bool HasCustodyQty => CustodyReleasedQty > 0m;

    public decimal LineSubtotalBsS => PricingCalculator.RoundToDigital(TotalSelectedQty * Source.OriginalUnitPriceBsS);
    public string LineSubtotalDisplay => $"{LineLocalCurrencySymbol} {LineSubtotalBsS:N2}";

    public string? LineValidationError
    {
        get
        {
            if (IsCashAdvance && TotalSelectedQty > 0m)
            {
                return "Los adelantos de efectivo no admiten devolución.";
            }

            return CustodyLineError ?? DeliveredLineError;
        }
    }

    public string? CustodyLineError => CustodyReleasedQty > AvailableCustodyQuantity + 0.0005m
        ? $"Custodia excede lo pendiente ({AvailableCustodyQuantity:0.###})."
        : null;

    public string? DeliveredLineError
    {
        get
        {
            if (AvailableDeliveredQuantity <= 0m && DamagedMermaQty > 0m)
            {
                return "No aplica merma a mercancía en custodia.";
            }

            return GoodConditionQty + DamagedMermaQty > AvailableDeliveredQuantity + 0.0005m
                ? $"Entregado + Merma excede lo disponible ({AvailableDeliveredQuantity:0.###})."
                : null;
        }
    }

    public bool HasLineValidationError => !string.IsNullOrWhiteSpace(LineValidationError);

    [RelayCommand]
    private void FillMax()
    {
        if (!CanReturnAny) return;
        GoodConditionQtyText = FormatQty(AvailableDeliveredQuantity);
        DamagedMermaQtyText = "0";
        CustodyReleasedQtyText = FormatQty(AvailableCustodyQuantity);
    }

    [RelayCommand]
    private void ClearLine()
    {
        GoodConditionQtyText = "0";
        DamagedMermaQtyText = "0";
        CustodyReleasedQtyText = "0";
    }

    [RelayCommand]
    private void IncrementGoodCondition()
        => GoodConditionQtyText = FormatStepQty(ClampStep(GoodConditionQty, 1m, Math.Max(0m, AvailableDeliveredQuantity - DamagedMermaQty)));

    [RelayCommand]
    private void DecrementGoodCondition()
        => GoodConditionQtyText = FormatStepQty(ClampStep(GoodConditionQty, -1m, Math.Max(0m, AvailableDeliveredQuantity - DamagedMermaQty)));

    [RelayCommand]
    private void IncrementDamagedMerma()
        => DamagedMermaQtyText = FormatStepQty(ClampStep(DamagedMermaQty, 1m, Math.Max(0m, AvailableDeliveredQuantity - GoodConditionQty)));

    [RelayCommand]
    private void DecrementDamagedMerma()
        => DamagedMermaQtyText = FormatStepQty(ClampStep(DamagedMermaQty, -1m, Math.Max(0m, AvailableDeliveredQuantity - GoodConditionQty)));

    [RelayCommand]
    private void IncrementCustody()
        => CustodyReleasedQtyText = FormatStepQty(ClampStep(CustodyReleasedQty, 1m, AvailableCustodyQuantity));

    [RelayCommand]
    private void DecrementCustody()
        => CustodyReleasedQtyText = FormatStepQty(ClampStep(CustodyReleasedQty, -1m, AvailableCustodyQuantity));

    private void NotifyLineComputed()
    {
        OnPropertyChanged(nameof(GoodConditionQty));
        OnPropertyChanged(nameof(DamagedMermaQty));
        OnPropertyChanged(nameof(CustodyReleasedQty));
        OnPropertyChanged(nameof(TotalSelectedQty));
        OnPropertyChanged(nameof(HasSelectedQty));
        OnPropertyChanged(nameof(HasGoodConditionQty));
        OnPropertyChanged(nameof(HasDamagedMermaQty));
        OnPropertyChanged(nameof(HasCustodyQty));
        OnPropertyChanged(nameof(LineSubtotalBsS));
        OnPropertyChanged(nameof(LineSubtotalDisplay));
        OnPropertyChanged(nameof(LineValidationError));
        OnPropertyChanged(nameof(HasLineValidationError));
        OnPropertyChanged(nameof(CustodyLineError));
        OnPropertyChanged(nameof(DeliveredLineError));
    }

    private static decimal ClampStep(decimal current, decimal delta, decimal max)
        => Math.Min(Math.Max(current + delta, 0m), Math.Max(0m, max));

    private string FormatStepQty(decimal value)
        => IsFractional
            ? value.ToString("0.###", Core.Helpers.MoneyFormat.Culture)
            : Math.Truncate(value).ToString("0", CultureInfo.InvariantCulture);

    /// <summary>Formato de cantidad compartido con las filas de presentación.</summary>
    public string FormatQuantity(decimal value) => FormatQty(value);

    private static string FormatQty(decimal value) => value <= 0m ? "0" : value.ToString("0.###", Core.Helpers.MoneyFormat.Culture);

    private static decimal ParseNonNegative(string? text, bool allowFraction)
    {
        if (!DesktopMoneyParser.TryParse(text, out decimal val) || val < 0m)
        {
            return 0m;
        }

        return allowFraction ? Math.Round(val, 3, MidpointRounding.AwayFromZero) : Math.Truncate(val);
    }
}

public partial class RegisterReturnViewModel : ObservableObject, IDisposable
{
    private readonly int _saleId;
    private readonly ISalesReturnClientService _salesReturnService;
    private readonly IPaymentService? _paymentService;
    private readonly IDialogService _dialogService;
    private readonly UserSession? _userSession;
    private readonly SalesReturnClaimClientContext? _claimContext;
    private readonly IdempotentAttemptKey _attemptKey = new();
    private CancellationTokenSource? _previewCts;
    private int _previewVersion;
    private bool _disposed;

    public event EventHandler<bool>? RequestClose;

    public RegisterReturnViewModel(
        int saleId,
        ISalesReturnClientService salesReturnService,
        IDialogService dialogService,
        UserSession? userSession = null,
        SalesReturnClaimClientContext? claimContext = null,
        IPaymentService? paymentService = null)
    {
        _saleId = saleId;
        _salesReturnService = salesReturnService ?? throw new ArgumentNullException(nameof(salesReturnService));
        _paymentService = paymentService;
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _userSession = userSession;
        _claimContext = claimContext;

        ReasonOptions = new[]
        {
            new ReturnReasonChoice(SalesReturnReasonCategory.DefectiveOrDamaged, "Producto defectuoso o dañado"),
            new ReturnReasonChoice(SalesReturnReasonCategory.ProductExchange, "Cambio de producto"),
            new ReturnReasonChoice(SalesReturnReasonCategory.CustomerPurchaseError, "Error de compra del cliente"),
            new ReturnReasonChoice(SalesReturnReasonCategory.BillingError, "Error de facturación / despacho"),
            new ReturnReasonChoice(SalesReturnReasonCategory.ExpiredProduct, "Producto vencido"),
            new ReturnReasonChoice(SalesReturnReasonCategory.Other, "Otro (especificar motivo)")
        };
        _selectedReason = ReasonOptions[0];

        ResolutionOptions = BuildResolutionOptions(includeMoneyRefund: false, LocalCurrencySymbol);
        _selectedResolution = ResolutionOptions[0];
    }

    public IReadOnlyList<ReturnReasonChoice> ReasonOptions { get; }

    // Wave 2 Money Refund: "Devolución de dinero" (resolución 3) solo se ofrece en ventas pagadas
    // en su totalidad (OpenDebtUsd &lt;= 0); se reconstruye al cargar la venta (InitializeAsync).
    public IReadOnlyList<ReturnResolutionChoice> ResolutionOptions { get; private set; }

    private static IReadOnlyList<ReturnResolutionChoice> BuildResolutionOptions(bool includeMoneyRefund, string localSymbol)
    {
        string symbol = string.IsNullOrWhiteSpace(localSymbol) ? CurrencyDisplay.LocalCurrencySymbol : localSymbol.Trim();
        var options = new List<ReturnResolutionChoice>
        {
            new(
                SalesReturnResolutionType.StoreCredit,
                $"Acreditar a Saldo a Favor ({symbol})",
                $"Se abona al Bolsillo {symbol} del cliente tras liquidar cualquier deuda abierta en CxC."),
            new(
                SalesReturnResolutionType.MerchandiseExchange,
                "Cambio por Mercancía",
                $"Traslada el crédito neto en {symbol} directamente al POS para llevar otros artículos en la misma transacción.")
        };

        if (includeMoneyRefund)
        {
            options.Add(new ReturnResolutionChoice(
                SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
                "Devolución de dinero",
                "Devuelve el monto efectivamente pagado en efectivo desde caja o por transferencia / pago móvil, según el método elegido."));
        }

        return options;
    }
    public ObservableCollection<ReturnLineEntryViewModel> Lines { get; } = new();
    public ObservableCollection<ReturnLineRowViewModel> Rows { get; } = new();

    [ObservableProperty] private ReturnableSaleDto? _returnableSale;
    [ObservableProperty] private SalesReturnPreviewDto? _preview;
    [ObservableProperty] private ReturnReasonChoice? _selectedReason;
    [ObservableProperty] private ReturnResolutionChoice? _selectedResolution;
    [ObservableProperty] private string _notes = string.Empty;
    [ObservableProperty] private CustomerDto? _reassignedCustomer;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isPreviewing;
    [ObservableProperty] private bool _isSubmitting;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private PaymentMethodDto? _selectedPayoutMethod;
    [ObservableProperty] private string _refundReferenceNumber = string.Empty;

    /// <summary>
    /// Wave 2: active methods flagged AllowsRefundPayout AND AllowForRefund (S17 composes both;
    /// Card etc. excluded).
    /// </summary>
    public ObservableCollection<PaymentMethodDto> RefundPayoutMethods { get; } = new();

    public RegisterReturnDialogResult? DialogResult { get; private set; }

    public string HeaderTitle => ReturnableSale?.InvoiceNumber.HasValue == true
        ? $"Registrar Devolución · Factura N° {ReturnableSale.InvoiceNumber.Value:D6}"
        : $"Registrar Devolución · Venta #{_saleId}";

    public string CustomerBadgeDisplay
    {
        get
        {
            if (ReassignedCustomer != null)
            {
                string name = ReassignedCustomer.Name?.Trim() ?? string.Empty;
                string cedula = ReassignedCustomer.CedulaOrRif?.Trim() ?? string.Empty;
                if (name.Length == 0 && cedula.Length == 0) return string.Empty;
                return name.Length == 0 ? $"Reasignado: {cedula}" : $"Reasignado: {name} ({cedula})";
            }

            if (ReturnableSale == null) return string.Empty;

            string customerName = ReturnableSale.CustomerName?.Trim() ?? string.Empty;
            string customerCedula = ReturnableSale.CustomerCedula?.Trim() ?? string.Empty;
            if (customerName.Length == 0) return customerCedula;
            return customerCedula.Length == 0 ? customerName : $"{customerName} · {customerCedula}";
        }
    }

    public string InvoiceBadgeDisplay => ReturnableSale?.InvoiceNumber.HasValue == true
        ? $"Factura N° {ReturnableSale.InvoiceNumber.Value:D6}"
        : $"Venta #{_saleId}";

    public string OriginalRateDisplay => ReturnableSale != null
        ? $"Tasa histórica factura: 1 $ = {ReturnableSale.OriginalExchangeRate:N2} {LocalCurrencySymbol}"
        : string.Empty;

    public bool HasAnyCustodyLines => Lines.Any(l => l.HasCustodyAvailable);

    public int SelectedLineCount => Rows.Count(r => r.HasQuantity);

    public string SelectionSummary => $"{SelectedLineCount} de {Rows.Count} seleccionados";

    public bool HasAnySelectedQuantity => TotalSelectedUnits > 0m;

    public bool HasOpenReceivable => ReturnableSale?.HasOpenReceivable == true;

    /// <summary>
    /// Wave 2 Money Refund gate: Wave 1 canRefundMoney flag AND no open debt (OpenDebtUsd &lt;= 0
    /// within tolerance). Server sets the flag only when eligible with zero pending debt.
    /// </summary>
    public bool CanRefundMoney => ReturnableSale != null
        && ReturnableSale.CanRefundMoney
        && ReturnableSale.OpenDebtUsd <= 0.005m;

    public bool ShowMoneyRefundDebtNote => ReturnableSale != null && ReturnableSale.OpenDebtUsd > 0m;

    public string MoneyRefundDebtNoteDisplay => ShowMoneyRefundDebtNote
        ? "Las ventas a crédito con deuda pendiente solo reducen la deuda pendiente."
        : string.Empty;

    public bool ShowRefundReferenceInput => SelectedPayoutMethod?.RequiresReference == true;

    public bool IsElectronicRefundPayout => SelectedPayoutMethod != null && !SelectedPayoutMethod.IsCash;

    public int? RefundPayoutMethodId => SelectedPayoutMethod?.Id;

    public string? RefundCurrencyCode => string.IsNullOrWhiteSpace(SelectedPayoutMethod?.Currency)
        ? null
        : SelectedPayoutMethod.Currency.Trim();

    public string RefundPayoutCurrencyDisplay => SelectedPayoutMethod?.Currency ?? string.Empty;

    public string RefundPayoutKindDisplay => SelectedPayoutMethod == null
        ? string.Empty
        : SelectedPayoutMethod.IsCash ? "Efectivo" : "Transferencia / Pago Móvil";

    public string RefundPayoutStatusDisplay => SelectedPayoutMethod == null
        ? string.Empty
        : SelectedPayoutMethod.IsCash
            ? "Egreso físico de caja"
            : "Registro electrónico en turno · no afecta efectivo en caja";

    public bool IsEffectiveGeneralCustomer => ReassignedCustomer == null && ReturnableSale?.IsGeneralCustomer == true;

    public decimal LocalTotalReturnedBsS => Preview?.TotalReturnedBsS
        ?? PricingCalculator.RoundToDigital(Lines.Sum(l => l.LineSubtotalBsS));

    public decimal LocalTotalReturnedUsd
    {
        get
        {
            if (Preview != null) return Preview.TotalReturnedUsd;
            decimal rate = ReturnableSale?.OriginalExchangeRate > 0m ? ReturnableSale.OriginalExchangeRate : 1m;
            return Math.Round(LocalTotalReturnedBsS / rate, 4, MidpointRounding.AwayFromZero);
        }
    }

    public decimal LocalCxcReducedUsd
    {
        get
        {
            if (Preview != null) return Preview.CxcDebtReducedUsd;
            if (ReturnableSale == null || !ReturnableSale.HasOpenReceivable) return 0m;
            return Math.Min(LocalTotalReturnedUsd, ReturnableSale.OpenDebtUsd);
        }
    }

    /// <summary>
    /// Equivalente local del abono a CxC a la tasa congelada de la factura (nunca la del día).
    /// </summary>
    public decimal LocalCxcReducedBsS
    {
        get
        {
            decimal rate = Preview?.OriginalExchangeRate > 0m
                ? Preview.OriginalExchangeRate
                : (ReturnableSale?.OriginalExchangeRate > 0m ? ReturnableSale.OriginalExchangeRate : 0m);
            return rate > 0m
                ? PricingCalculator.RoundToDigital(LocalCxcReducedUsd * rate)
                : 0m;
        }
    }

    public bool HasCxcReduction => LocalCxcReducedUsd > 0.005m;

    /// <summary>El KPI de CxC solo aplica a ventas a crédito con deuda abierta o abono real.</summary>
    public bool ShowCxcKpi => HasOpenReceivable || HasCxcReduction;

    public decimal LocalAvailableCreditBsS
    {
        get
        {
            if (Preview != null) return Preview.AvailableCreditBsS;
            if (ReturnableSale == null) return 0m;
            if (!ReturnableSale.HasOpenReceivable) return LocalTotalReturnedBsS;
            decimal excessUsd = Math.Max(0m, LocalTotalReturnedUsd - ReturnableSale.OpenDebtUsd);
            if (excessUsd <= 0.005m) return 0m;
            decimal rate = ReturnableSale.OriginalExchangeRate > 0m ? ReturnableSale.OriginalExchangeRate : 1m;
            return PricingCalculator.RoundToDigital(excessUsd * rate);
        }
    }

    public decimal TotalMermaUnits => Lines.Sum(l => l.DamagedMermaQty);
    public decimal TotalSelectedUnits => Lines.Sum(l => l.TotalSelectedQty);
    public decimal TotalRestockUnits => Lines.Sum(l => l.GoodConditionQty);
    public decimal TotalCustodyUnits => Lines.Sum(l => l.CustodyReleasedQty);
    public bool HasImpactSummary => TotalRestockUnits > 0m || TotalCustodyUnits > 0m || TotalMermaUnits > 0m;
    public string ImpactSummary => BuildImpactSummary();

    private string BuildImpactSummary()
    {
        var parts = new List<string>(3);
        if (TotalRestockUnits > 0m)
        {
            parts.Add($"Reingresa {FormatUnits(TotalRestockUnits)} al stock");
        }
        if (TotalCustodyUnits > 0m)
        {
            parts.Add($"Libera {FormatUnits(TotalCustodyUnits)} de custodia");
        }
        if (TotalMermaUnits > 0m)
        {
            parts.Add($"Merma {FormatUnits(TotalMermaUnits)}");
        }
        return string.Join(" · ", parts);
    }

    private static string FormatUnits(decimal value) => Validation.QuantityInputParser.Format(value);

    public string TotalReturnedSummaryDisplay => $"{LocalCurrencySymbol} {LocalTotalReturnedBsS:N2}";
    public string TotalReturnedUsdSummaryDisplay => $"$ {LocalTotalReturnedUsd:N2}";
    public string CxcReducedBsSDisplay => $"{LocalCurrencySymbol} {LocalCxcReducedBsS:N2}";
    public string CxcReducedSummaryDisplay => $"$ {LocalCxcReducedUsd:N2}";
    public bool HasPositiveAvailableCredit => LocalAvailableCreditBsS > 0.005m;
    public bool IsCxcOnlyResolution => TotalSelectedUnits > 0m && !HasPositiveAvailableCredit && HasOpenReceivable && !IsCashRefundResolutionSelected;

    /// <summary>Símbolo local de la venta (perfil monetario del servidor); nunca recalcular el del día.</summary>
    public string LocalCurrencySymbol =>
        ReturnableSale?.LocalCurrencySymbol is { } symbol && !string.IsNullOrWhiteSpace(symbol)
            ? symbol.Trim()
            : (!string.IsNullOrWhiteSpace(CurrencyDisplay.LocalCurrencySymbol)
                ? CurrencyDisplay.LocalCurrencySymbol
                : "Bs.S");

    public bool IsCashRefundResolutionSelected =>
        SelectedResolution?.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund;

    /// <summary>El selector permanece visible con reembolso en efectivo elegido aunque el excedente caiga a cero.</summary>
    public bool ShowResolutionPicker => HasPositiveAvailableCredit || IsCashRefundResolutionSelected;

    /// <summary>
    /// Reembolso en efectivo elegible según el preview del servidor (excedente efectivamente
    /// pagado, topeado). Sin preview es solo una estimación local: exceso sobre la deuda abierta.
    /// </summary>
    public decimal LocalEligibleCashRefundUsd
    {
        get
        {
            if (Preview != null) return Preview.EligibleCashRefundUsd;
            if (ReturnableSale == null) return 0m;
            return Math.Max(0m, LocalTotalReturnedUsd - ReturnableSale.OpenDebtUsd);
        }
    }

    public decimal LocalEligibleCashRefundBsS
    {
        get
        {
            if (Preview != null) return Preview.EligibleCashRefundBsS;
            decimal rate = ReturnableSale?.OriginalExchangeRate > 0m ? ReturnableSale.OriginalExchangeRate : 0m;
            return rate > 0m
                ? PricingCalculator.RoundToDigital(LocalEligibleCashRefundUsd * rate)
                : 0m;
        }
    }

    public bool HasEligibleCashRefund => LocalEligibleCashRefundUsd > 0.005m;

    public string CashRefundSummaryDisplay =>
        $"$ {LocalEligibleCashRefundUsd.ToString("N2", MoneyFormat.Culture)} · {LocalCurrencySymbol} {LocalEligibleCashRefundBsS.ToString("N2", MoneyFormat.Culture)}";

    /// <summary>Admin/Manager sellan el reembolso en el servidor; el cajero exige autorización de supervisor.</summary>
    public bool RequiresSupervisorForCashRefund =>
        IsCashRefundResolutionSelected && _userSession?.IsAdmin != true && _userSession?.IsManager != true;

    public string CashRefundNoticeDisplay => RequiresSupervisorForCashRefund
        ? "La devolución de dinero requiere autorización de un Administrador o Supervisor al confirmar."
        : IsElectronicRefundPayout
            ? "Registro electrónico en turno · no afecta efectivo en caja."
            : "El monto se devuelve físicamente desde caja tras registrar la devolución.";
    public bool RequiresMandatoryNotes => SelectedReason?.Category == SalesReturnReasonCategory.Other || TotalMermaUnits > 0m;

    public string NotesHint => RequiresMandatoryNotes
        ? "Observación obligatoria (merma o motivo 'Otro')"
        : "Observaciones opcionales sobre la devolución";

    public bool NeedsRegisteredCustomerForStoreCredit =>
        SelectedResolution?.ResolutionType == SalesReturnResolutionType.StoreCredit
        && HasPositiveAvailableCredit
        && IsEffectiveGeneralCustomer;

    public bool RequiresSupervisorAuthNotice =>
        _userSession?.IsAdmin != true && _userSession?.IsManager != true;

    public string ConfirmButtonLabel =>
        !IsCxcOnlyResolution && SelectedResolution?.ResolutionType == SalesReturnResolutionType.MerchandiseExchange
            ? "Ir al POS para Cambio →"
            : "Confirmar Devolución";

    public string? ValidationMessage
    {
        get
        {
            if (ReturnableSale == null) return null;
            if (!ReturnableSale.IsEligible) return ReturnableSale.IneligibilityReason ?? "La factura no es elegible para devolución.";
            if (Lines.Any(l => l.HasLineValidationError)) return Lines.First(l => l.HasLineValidationError).LineValidationError;
            if (TotalSelectedUnits <= 0m) return "Indique al menos 1 artículo para devolver.";
            if (RequiresMandatoryNotes && string.IsNullOrWhiteSpace(Notes))
                return "La observación es obligatoria cuando el motivo es 'Otro' o incluye unidades en merma.";
            if (IsCashRefundResolutionSelected)
            {
                if (!CanRefundMoney)
                    return "Las ventas a crédito con deuda pendiente solo reducen la deuda pendiente; la devolución de dinero aplica a ventas pagadas en su totalidad.";
                if (SelectedPayoutMethod == null)
                    return "Seleccione un método de devolución válido antes de confirmar.";
                if (ShowRefundReferenceInput && string.IsNullOrWhiteSpace(RefundReferenceNumber))
                    return $"El método de pago '{SelectedPayoutMethod!.Name}' requiere un número de referencia.";
                if (ShowRefundReferenceInput && !PaymentReferenceRules.MeetsMinimumLength(RefundReferenceNumber))
                    return PaymentReferenceRules.MinimumLengthMessageFor(SelectedPayoutMethod!.Name);
                if (LocalAvailableCreditBsS <= 0.005m)
                    return "Sin monto efectivamente pagado por devolver: la devolución de dinero no aplica a esta devolución.";
                if (Preview != null && Preview.EligibleCashRefundUsd <= 0.005m && Preview.AvailableCreditUsd > 0.005m)
                    return "El excedente no corresponde a dinero efectivamente pagado: no existe devolución de dinero elegible para esta devolución.";
            }
            if (NeedsRegisteredCustomerForStoreCredit)
                return "CLIENTE GENERAL no puede acumular Saldo a Favor. Cambie a 'Cambio por Mercancía' o asigne un cliente registrado.";
            return null;
        }
    }

    public bool CanConfirm =>
        !IsLoading
        && !IsSubmitting
        && ReturnableSale is { IsEligible: true }
        && string.IsNullOrWhiteSpace(ValidationMessage);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (IsLoading) return;
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var data = await _salesReturnService.GetReturnableSaleAsync(_saleId, cancellationToken);
            var previousResolutionType = SelectedResolution?.ResolutionType;
            ReturnableSale = data;
            ResolutionOptions = BuildResolutionOptions(
                includeMoneyRefund: data.CanRefundMoney && data.OpenDebtUsd <= 0.005m,
                LocalCurrencySymbol);
            OnPropertyChanged(nameof(ResolutionOptions));
            SelectedResolution = ResolutionOptions.FirstOrDefault(o => o.ResolutionType == previousResolutionType)
                ?? ResolutionOptions[0];
            OnPropertyChanged(nameof(SelectedResolution));
            await LoadRefundPayoutMethodsAsync(cancellationToken);

            Lines.Clear();
            foreach (var item in data.Items)
            {
                if (!item.IsCashAdvance)
                {
                    Lines.Add(new ReturnLineEntryViewModel(item, OnLineQuantitiesChanged, LocalCurrencySymbol));
                }
            }

            RebuildRows();

            if (!data.IsEligible && !string.IsNullOrWhiteSpace(data.IneligibilityReason))
            {
                ErrorMessage = data.IneligibilityReason;
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsLoading = false;
            NotifyDerived();
        }
    }

    partial void OnSelectedReasonChanged(ReturnReasonChoice? value) => NotifyDerived();
    partial void OnSelectedResolutionChanged(ReturnResolutionChoice? value)
    {
        NotifyDerived();
        TriggerPreviewAsync().SafeFireAndForget("RegisterReturnViewModel.ResolutionPreview");
    }
    partial void OnNotesChanged(string value) => NotifyDerived();
    partial void OnReassignedCustomerChanged(CustomerDto? value)
    {
        NotifyDerived();
        TriggerPreviewAsync().SafeFireAndForget("RegisterReturnViewModel.CustomerPreview");
    }

    partial void OnSelectedPayoutMethodChanged(PaymentMethodDto? value)
    {
        if (!string.IsNullOrEmpty(_refundReferenceNumber))
        {
            RefundReferenceNumber = string.Empty;
        }

        ErrorMessage = null;
        NotifyDerived();
        TriggerPreviewAsync().SafeFireAndForget("RegisterReturnViewModel.PayoutMethodPreview");
    }

    partial void OnRefundReferenceNumberChanged(string value)
    {
        NotifyDerived();
        TriggerPreviewAsync().SafeFireAndForget("RegisterReturnViewModel.PayoutReferencePreview");
    }

    /// <summary>
    /// Filters strictly to AllowsRefundPayout AND AllowForRefund (S17: the new flag composes with
    /// the existing money-refund guard) and selects the first payout method.
    /// </summary>
    public void ApplyRefundPayoutMethods(IEnumerable<PaymentMethodDto>? methods)
    {
        RefundPayoutMethods.Clear();
        if (methods != null)
        {
            foreach (var method in methods
                .Where(m => m.AllowsRefundPayout && m.AllowForRefund && m.IsActive && !m.IsDeleted)
                .OrderBy(m => m.DisplayOrder)
                .ThenBy(m => m.Id))
            {
                RefundPayoutMethods.Add(method);
            }
        }

        SelectedPayoutMethod = RefundPayoutMethods.FirstOrDefault(m => m.IsCash) ?? RefundPayoutMethods.FirstOrDefault();
        NotifyDerived();
    }

    private async Task LoadRefundPayoutMethodsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            IEnumerable<PaymentMethodDto>? methods = null;
            if (_paymentService != null)
            {
                methods = await _paymentService.GetActiveMethodsAsync();
            }
            else if (_salesReturnService is IRefundPayoutMethodsProvider provider)
            {
                // Real-app path: ReturnFlowHelper constructs this VM with the sales-return service
                // only, so the payout list comes from that same HttpClient plumbing.
                methods = await provider.GetRefundPayoutMethodsAsync(cancellationToken);
            }

            ApplyRefundPayoutMethods(methods);
        }
        catch
        {
            // Load failed: the list stays empty and money-refund validation blocks confirm (fail-closed).
            ApplyRefundPayoutMethods(null);
        }
    }

    [RelayCommand]
    private async Task PickReassignCustomerAsync()
    {
        var chosen = await _dialogService.ShowCustomerPickerAsync(ReassignedCustomer?.Id ?? ReturnableSale?.CustomerId);
        if (chosen == null) return;

        if (chosen.IsDefault || string.Equals(chosen.CedulaOrRif, "V-00000000", StringComparison.OrdinalIgnoreCase))
        {
            _dialogService.ShowWarning("Cliente Inválido", "Debe seleccionar o registrar un cliente nominal distinto de CLIENTE GENERAL.");
            return;
        }

        ReassignedCustomer = chosen;
    }

    [RelayCommand]
    private void ClearReassignedCustomer() => ReassignedCustomer = null;

    [RelayCommand]
    private void FillAllMax()
    {
        foreach (var row in Rows)
        {
            row.FillMaxCommand.Execute(null);
        }
    }

    [RelayCommand]
    private void ClearAllQuantities()
    {
        foreach (var line in Lines)
        {
            line.GoodConditionQtyText = "0";
            line.DamagedMermaQtyText = "0";
            line.CustodyReleasedQtyText = "0";
        }
    }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private async Task ConfirmAsync()
    {
        if (!CanConfirm || ReturnableSale == null) return;

        var selectedLines = Lines
            .Where(l => l.TotalSelectedQty > 0m)
            .Select(l => new SalesReturnLineRequest
            {
                OriginalOrderItemId = l.OriginalOrderItemId,
                GoodConditionQty = l.GoodConditionQty,
                DamagedMermaQty = l.DamagedMermaQty,
                CustodyReleasedQty = l.CustodyReleasedQty
            })
            .ToList();

        if (selectedLines.Count == 0)
        {
            ErrorMessage = "Debe seleccionar al menos un artículo para devolver.";
            return;
        }

        var resolutionType = IsCashRefundResolutionSelected
            ? SalesReturnResolutionType.CxCDebtReductionWithCashRefund
            : IsCxcOnlyResolution
                ? SalesReturnResolutionType.CxCDebtReductionOnly
                : SelectedResolution?.ResolutionType ?? SalesReturnResolutionType.StoreCredit;

        if (resolutionType == SalesReturnResolutionType.MerchandiseExchange && LocalAvailableCreditBsS > 0m)
        {
            var effectiveCustomer = ReassignedCustomer;
            var exchangeCtx = new PendingExchangeContext
            {
                OriginalSaleId = ReturnableSale.SaleId,
                OriginalInvoiceNumber = ReturnableSale.InvoiceNumber,
                CustomerId = effectiveCustomer?.Id ?? ReturnableSale.CustomerId,
                CustomerName = effectiveCustomer?.Name ?? ReturnableSale.CustomerName,
                CustomerCedula = effectiveCustomer?.CedulaOrRif ?? ReturnableSale.CustomerCedula,
                IsGeneralCustomer = effectiveCustomer == null && ReturnableSale.IsGeneralCustomer,
                ReassignCustomerId = effectiveCustomer?.Id,
                ReasonCategory = SelectedReason?.Category ?? SalesReturnReasonCategory.ProductExchange,
                Notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes.Trim(),
                ReturnItems = selectedLines,
                AvailableCreditBsS = LocalAvailableCreditBsS,
                OriginalExchangeRate = ReturnableSale.OriginalExchangeRate,
                TotalReturnedBsS = LocalTotalReturnedBsS,
                CxcDebtReducedUsd = LocalCxcReducedUsd,
                IsDual = ReturnableSale.IsDual,
                LocalCurrencySymbol = LocalCurrencySymbol,
                ClaimContext = _claimContext
            };

            DialogResult = new RegisterReturnDialogResult(null, exchangeCtx);
            _attemptKey.Reset();
            RequestClose?.Invoke(this, true);
            return;
        }

        string? notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes.Trim();
        string signature = IdempotentAttemptSignature.Build(new
        {
            ReturnableSale.SaleId,
            ResolutionType = resolutionType,
            ReasonCategory = SelectedReason?.Category,
            Notes = notes,
            ReassignCustomerId = ReassignedCustomer?.Id,
            RefundPayoutMethodId = IsCashRefundResolutionSelected ? RefundPayoutMethodId : null,
            RefundCurrencyCode = IsCashRefundResolutionSelected ? RefundCurrencyCode : null,
            RefundReferenceNumber = IsCashRefundResolutionSelected && !string.IsNullOrWhiteSpace(RefundReferenceNumber)
                ? RefundReferenceNumber.Trim()
                : null,
            Items = selectedLines
        });

        var request = new CreateSalesReturnRequest
        {
            ResolutionType = resolutionType,
            ReasonCategory = SelectedReason?.Category ?? SalesReturnReasonCategory.DefectiveOrDamaged,
            Notes = notes,
            ReassignCustomerId = ReassignedCustomer?.Id,
            RefundPayoutMethodId = IsCashRefundResolutionSelected ? RefundPayoutMethodId : null,
            RefundReferenceNumber = IsCashRefundResolutionSelected && !string.IsNullOrWhiteSpace(RefundReferenceNumber)
                ? RefundReferenceNumber.Trim()
                : null,
            Items = selectedLines,
            IdempotencyKey = _attemptKey.GetOrCreate(signature)
        };

        IsSubmitting = true;
        ErrorMessage = null;
        NotifyDerived();
        try
        {
            var result = await _salesReturnService.ExecuteReturnAsync(
                ReturnableSale.SaleId,
                request,
                authorizationToken: null,
                claimContext: _claimContext);

            _attemptKey.Reset();
            DialogResult = new RegisterReturnDialogResult(result, null);
            RequestClose?.Invoke(this, true);
        }
        catch (SalesReturnAuthorizationException authEx)
        {
            await RequestSupervisorAuthorizationAndRetryAsync(ReturnableSale.SaleId, request, authEx);
        }
        catch (OperationCanceledException)
        {
            if (!await TryRecoverCommittedReturnAsync(request))
            {
                ErrorMessage = RecoverableOperationMessage.ConnectionInterrupted;
            }
        }
        catch (System.Net.Http.HttpRequestException)
        {
            if (!await TryRecoverCommittedReturnAsync(request))
            {
                ErrorMessage = RecoverableOperationMessage.ConnectionInterrupted;
            }
        }
        catch (SalesReturnUnprocessableException ex)
        {
            if (!await TryRecoverCommittedReturnAsync(request))
            {
                ErrorMessage = ex.Message;
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsSubmitting = false;
            NotifyDerived();
        }
    }

    /// <summary>
    /// After an uncertain POST, the server may already have committed the return. The list endpoint
    /// is the source of truth; a match closes the dialog exactly as a normal success would.
    /// </summary>
    private async Task<bool> TryRecoverCommittedReturnAsync(CreateSalesReturnRequest request)
    {
        try
        {
            var summaries = await _salesReturnService.GetReturnsForSaleAsync(ReturnableSale!.SaleId);
            var expectedTotal = Preview?.TotalReturnedBsS ?? LocalTotalReturnedBsS;
            var match = summaries
                .Where(r => r.ResolutionType == request.ResolutionType)
                .Where(r => string.Equals(r.Notes ?? string.Empty, request.Notes ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.Id)
                .FirstOrDefault(r => Math.Abs(r.TotalReturnedBsS - expectedTotal) <= 0.01m);

            if (match == null)
            {
                return false;
            }

            var full = await _salesReturnService.GetReturnByIdAsync(match.Id);
            if (full == null)
            {
                return false;
            }

            _attemptKey.Reset();
            DialogResult = new RegisterReturnDialogResult(full, null);
            RequestClose?.Invoke(this, true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task RequestSupervisorAuthorizationAndRetryAsync(
        int saleId,
        CreateSalesReturnRequest request,
        SalesReturnAuthorizationException authEx)
    {
        var context = new SalesReturnAuthorizationRequestContext
        {
            SaleId = authEx.SaleId,
            ResolutionType = authEx.ResolutionType,
            TotalReturnedBsS = authEx.TotalReturnedBsS > 0m ? authEx.TotalReturnedBsS : LocalTotalReturnedBsS,
            CustomerId = authEx.CustomerId,
            CustomerName = ReassignedCustomer?.Name ?? ReturnableSale?.CustomerName,
            ReturnLines = request.Items
                .Select(line => new SalesReturnLineClientContext(
                    line.OriginalOrderItemId,
                    line.GoodConditionQty,
                    line.DamagedMermaQty,
                    line.CustodyReleasedQty))
                .ToList(),
            ExchangePriceListType = request.ExchangeOrder?.PriceListType,
            ExchangeCustomPrices = request.ExchangeOrder?.Items
                .Where(item => item.IsCustomPrice || item.CustomUnitPriceUsd.HasValue || item.CustomUnitPriceLocal.HasValue || item.CustomUnitPrice.HasValue)
                .Select(item => new SalesReturnExchangeCustomPriceClientContext(
                    item.ProductId,
                    item.Quantity,
                    item.CustomUnitPriceUsd ?? item.CustomUnitPrice,
                    item.CustomUnitPriceLocal))
                .ToList(),
            Terminal = Environment.MachineName
        };

        SalesReturnResultDto? authorizedResult = null;
        AuthorizationWaitResult? waitResult;
        try
        {
            waitResult = await _dialogService.ShowAuthorizationWaitAsync(context, async token =>
            {
                // Same request instance + same idempotency key; payout fields ride along unchanged.
                authorizedResult = await _salesReturnService.ExecuteReturnAsync(
                    saleId,
                    request,
                    authorizationToken: token,
                    claimContext: _claimContext);
            });
        }
        catch (Exception ex)
        {
            ErrorMessage = $"No se pudo solicitar autorización del Supervisor: {ex.Message}";
            return;
        }

        if (waitResult?.Outcome == AuthorizationWaitOutcome.Granted && authorizedResult != null)
        {
            _attemptKey.Reset();
            DialogResult = new RegisterReturnDialogResult(authorizedResult, null);
            RequestClose?.Invoke(this, true);
            return;
        }

        ErrorMessage = waitResult?.Outcome switch
        {
            AuthorizationWaitOutcome.Rejected => string.IsNullOrWhiteSpace(waitResult.RejectionReason)
                ? AuthorizationWaitViewModel.RejectedMessage
                : $"{AuthorizationWaitViewModel.RejectedMessage} {waitResult.RejectionReason}",
            AuthorizationWaitOutcome.Expired => AuthorizationWaitViewModel.ExpiredMessage,
            AuthorizationWaitOutcome.Failed => waitResult.Message ?? "No se pudo completar la autorización de Supervisor.",
            AuthorizationWaitOutcome.Cancelled => "Autorización cancelada por el operador.",
            _ => "La autorización del Supervisor no se completó."
        };
    }

    [RelayCommand]
    private void Cancel()
    {
        _attemptKey.Reset();
        DialogResult = null;
        RequestClose?.Invoke(this, false);
    }

    private void OnLineQuantitiesChanged()
    {
        Preview = null;
        NotifyDerived();
        TriggerPreviewAsync().SafeFireAndForget("RegisterReturnViewModel.Preview");
    }

    /// <summary>
    /// Separa cada línea en una fila Entregado y/o una fila En custodia. El estado vive en la
    /// línea compartida, así que el payload se consolida por SaleItemId al confirmar.
    /// </summary>
    private void RebuildRows()
    {
        foreach (var row in Rows)
        {
            row.Dispose();
        }
        Rows.Clear();

        foreach (var line in Lines)
        {
            if (line.HasDeliveredAvailable)
            {
                Rows.Add(new ReturnLineRowViewModel(line, ReturnLineRowKind.Delivered));
            }
            if (line.HasCustodyAvailable)
            {
                Rows.Add(new ReturnLineRowViewModel(line, ReturnLineRowKind.Custody));
            }
        }

        OnPropertyChanged(nameof(SelectedLineCount));
        OnPropertyChanged(nameof(SelectionSummary));
    }

    private async Task TriggerPreviewAsync()
    {
        if (_disposed || ReturnableSale == null || !ReturnableSale.IsEligible) return;

        // Wave 2: never preview a money refund whose required bank reference is still blank or
        // shorter than the minimum of the last 5 digits.
        if (IsCashRefundResolutionSelected && ShowRefundReferenceInput && !PaymentReferenceRules.MeetsMinimumLength(RefundReferenceNumber))
        {
            Preview = null;
            NotifyDerived();
            return;
        }

        var selectedLines = Lines
            .Where(l => l.TotalSelectedQty > 0m && !l.HasLineValidationError)
            .Select(l => new SalesReturnLineRequest
            {
                OriginalOrderItemId = l.OriginalOrderItemId,
                GoodConditionQty = l.GoodConditionQty,
                DamagedMermaQty = l.DamagedMermaQty,
                CustodyReleasedQty = l.CustodyReleasedQty
            })
            .ToList();

        var newCts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _previewCts, newCts);
        try { oldCts?.Cancel(); oldCts?.Dispose(); } catch (ObjectDisposedException) { }

        if (selectedLines.Count == 0)
        {
            Preview = null;
            NotifyDerived();
            return;
        }

        int version = ++_previewVersion;
        try
        {
            await Task.Delay(160, newCts.Token);
            IsPreviewing = true;
            var res = await _salesReturnService.PreviewReturnAsync(
                ReturnableSale.SaleId,
                new PreviewSalesReturnRequest
                {
                    ReassignCustomerId = ReassignedCustomer?.Id,
                    ResolutionType = SelectedResolution?.ResolutionType ?? SalesReturnResolutionType.StoreCredit,
                    RefundPayoutMethodId = IsCashRefundResolutionSelected ? RefundPayoutMethodId : null,
                    RefundReferenceNumber = IsCashRefundResolutionSelected && !string.IsNullOrWhiteSpace(RefundReferenceNumber)
                        ? RefundReferenceNumber.Trim()
                        : null,
                    Items = selectedLines
                },
                newCts.Token);

            if (version == _previewVersion && !_disposed)
            {
                Preview = res;
                ErrorMessage = null;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (version == _previewVersion && !_disposed)
            {
                ErrorMessage = ex.Message;
            }
        }
        finally
        {
            if (version == _previewVersion && !_disposed)
            {
                IsPreviewing = false;
                NotifyDerived();
            }
        }
    }

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(CustomerBadgeDisplay));
        OnPropertyChanged(nameof(InvoiceBadgeDisplay));
        OnPropertyChanged(nameof(OriginalRateDisplay));
        OnPropertyChanged(nameof(HasAnyCustodyLines));
        OnPropertyChanged(nameof(SelectedLineCount));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(HasAnySelectedQuantity));
        OnPropertyChanged(nameof(HasOpenReceivable));
        OnPropertyChanged(nameof(CanRefundMoney));
        OnPropertyChanged(nameof(ShowMoneyRefundDebtNote));
        OnPropertyChanged(nameof(MoneyRefundDebtNoteDisplay));
        OnPropertyChanged(nameof(ShowRefundReferenceInput));
        OnPropertyChanged(nameof(IsElectronicRefundPayout));
        OnPropertyChanged(nameof(RefundPayoutMethodId));
        OnPropertyChanged(nameof(RefundCurrencyCode));
        OnPropertyChanged(nameof(RefundPayoutCurrencyDisplay));
        OnPropertyChanged(nameof(RefundPayoutKindDisplay));
        OnPropertyChanged(nameof(RefundPayoutStatusDisplay));
        OnPropertyChanged(nameof(IsEffectiveGeneralCustomer));
        OnPropertyChanged(nameof(LocalTotalReturnedBsS));
        OnPropertyChanged(nameof(LocalTotalReturnedUsd));
        OnPropertyChanged(nameof(LocalCxcReducedUsd));
        OnPropertyChanged(nameof(LocalCxcReducedBsS));
        OnPropertyChanged(nameof(LocalAvailableCreditBsS));
        OnPropertyChanged(nameof(TotalMermaUnits));
        OnPropertyChanged(nameof(TotalSelectedUnits));
        OnPropertyChanged(nameof(TotalRestockUnits));
        OnPropertyChanged(nameof(TotalCustodyUnits));
        OnPropertyChanged(nameof(HasImpactSummary));
        OnPropertyChanged(nameof(ImpactSummary));
        OnPropertyChanged(nameof(TotalReturnedSummaryDisplay));
        OnPropertyChanged(nameof(TotalReturnedUsdSummaryDisplay));
        OnPropertyChanged(nameof(HasCxcReduction));
        OnPropertyChanged(nameof(ShowCxcKpi));
        OnPropertyChanged(nameof(CxcReducedSummaryDisplay));
        OnPropertyChanged(nameof(CxcReducedBsSDisplay));
        OnPropertyChanged(nameof(HasPositiveAvailableCredit));
        OnPropertyChanged(nameof(IsCxcOnlyResolution));
        OnPropertyChanged(nameof(LocalCurrencySymbol));
        OnPropertyChanged(nameof(IsCashRefundResolutionSelected));
        OnPropertyChanged(nameof(ShowResolutionPicker));
        OnPropertyChanged(nameof(LocalEligibleCashRefundUsd));
        OnPropertyChanged(nameof(LocalEligibleCashRefundBsS));
        OnPropertyChanged(nameof(HasEligibleCashRefund));
        OnPropertyChanged(nameof(CashRefundSummaryDisplay));
        OnPropertyChanged(nameof(RequiresSupervisorForCashRefund));
        OnPropertyChanged(nameof(CashRefundNoticeDisplay));
        OnPropertyChanged(nameof(RequiresMandatoryNotes));
        OnPropertyChanged(nameof(NotesHint));
        OnPropertyChanged(nameof(NeedsRegisteredCustomerForStoreCredit));
        OnPropertyChanged(nameof(ConfirmButtonLabel));
        OnPropertyChanged(nameof(ValidationMessage));
        OnPropertyChanged(nameof(CanConfirm));
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var row in Rows)
        {
            row.Dispose();
        }
        Rows.Clear();
        _attemptKey.Reset();
        var oldCts = Interlocked.Exchange(ref _previewCts, null);
        try { oldCts?.Cancel(); oldCts?.Dispose(); } catch (ObjectDisposedException) { }
        GC.SuppressFinalize(this);
    }
}
