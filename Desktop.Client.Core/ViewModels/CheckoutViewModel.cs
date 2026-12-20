using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace Desktop.Client.ViewModels;

public partial class CheckoutViewModel : ObservableObject, IRecipient<CartUpdatedMessage>, System.IDisposable
{
    private readonly ISalesService _salesService;
    private readonly SaleDto _sale;
    private readonly IdempotentAttemptKey _attemptKey = new();
    private string? _attemptSignature;
    private CreateSalesReturnRequest? _lastExchangeRequest;
    private System.DateTime _exchangeAttemptStartedUtc;

    // 8.156 (CLEAN-05): preview canónico del servidor (fuente de verdad del gate de cobro).
    private const string CanonicalPreviewConnectionError =
        "No se pudo validar el cobro con el servidor. Verifique la conexión e intente nuevamente (la transacción no puede cerrarse sin la validación canónica).";
    private CheckoutPreviewClientDto? _preview;
    private string? _previewSignature;
    private bool _previewFailed;
    private string? _previewErrorMessage;
    private int _previewVersion;

    /// <summary>Seam determinista de tests: última ejecución del fetch del preview canónico.</summary>
    public Task? PendingPreview { get; private set; }

    public SaleDto? OverrideSale { get; }
    public bool IsOverrideMode => OverrideSale != null;

    public decimal OriginalRemainingDebtUsd => IsOverrideMode
        ? System.Math.Max(0m, (OverrideSale!.RemainingBalanceUSD > 0m
            ? OverrideSale.RemainingBalanceUSD
            : OverrideSale.TotalUSD - OverrideSale.TotalPaidUSD))
        : TotalUSD;

    public string FinalizeSaleButtonLabel => IsExchangeMode
        ? (HasExchangeDifferenceToPay ? "Cobrar Diferencia y Completar Cambio" : "Confirmar Cambio")
        : IsCreditMode
            ? "Registrar venta a crédito"
            : (IsPendingPickup && IsCustodyAllowed)
                ? "Cobrar y enviar a retiro"
                : IsOverrideMode
                    ? (IsFullLiquidation ? "Liquidar pedido" : "Registrar abono")
                    : "Cobrar y Finalizar";

    public bool CanCompleteCreditSale => CanFinalize;

    public string CheckoutTitle => IsExchangeMode
        ? ExchangeBannerTitle
        : IsOverrideMode
            ? $"Liquidar / Abonar — Pedido #{OverrideSale!.Id}"
            : "Finalizar Cobro";

    private decimal _totalUsd;
    public decimal TotalUSD
    {
        get => _totalUsd;
        set
        {
            if (SetProperty(ref _totalUsd, value))
            {
                OnPropertyChanged(nameof(TotalAmountLocal));
                RecalculateBalances();
            }
        }
    }

    public decimal CurrentExchangeRate { get; }

    public decimal TotalAmountLocal => IsOverrideMode
        ? ComputeOverrideTotalLocal()
        : ResolveEffectiveTotalBsS();

    private decimal ComputeOverrideTotalLocal()
    {
        decimal rate = ResolvePreviewRate();
        return System.Math.Max(0m, (OverrideSale!.TotalBsS > 0m
            ? OverrideSale.TotalBsS - OverrideSale.Payments.Sum(p => p.AmountBsS > 0m ? p.AmountBsS : (p.Amount * (p.ExchangeRate > 0m ? p.ExchangeRate : rate)))
            : PricingCalculator.ToBsS(TotalUSD, rate)));
    }

    /// <summary>
    /// 8.185-T5 (S4): total Bs.S a cobrar derivado del precio de venta EFECTIVO del carrito.
    /// Con preview fresco rige el total del servidor (misma derivación por línea que persiste
    /// el checkout, T3 — sin re-decimales canónicos); sin preview vale el total efectivo de la
    /// última sincronización y, como último recurso, la suma efectiva por línea (custom con
    /// snapshot ⇒ Bs.S aprobado; custom sin snapshot ⇒ techo canónico; resto ⇒ regla snapshot)
    /// en lugar del techo canónico global que reintroduciría montos ajenos al precio publicado.
    /// </summary>
    private decimal ResolveEffectiveTotalBsS()
    {
        if (HasUsablePreviewTotal)
        {
            return _preview!.TotalBsS;
        }

        if (_sale.TotalBsS > 0m)
        {
            return _sale.TotalBsS;
        }

        decimal rate = ResolvePreviewRate();
        var items = _sale.Items;
        if (items == null || items.Count == 0)
        {
            return PricingCalculator.ToBsS(TotalUSD, rate);
        }

        decimal total = 0m;
        foreach (var item in items)
        {
            // Espejo del guard del backend (CheckoutCalculationService): la línea manual conserva
            // el Bs.S aprobado y solo cae al techo si el snapshot no existe.
            decimal unitPriceBsS = item.IsCustomPrice && item.UnitPriceBsS > 0m
                ? PricingCalculator.RoundToDigital(item.UnitPriceBsS)
                : item.IsCustomPrice
                    ? PricingCalculator.ToBsSCeiling(item.UnitPrice, rate)
                    : EffectivePriceVesHelper.EffectiveBsS(item.UnitPrice, rate, item.RoundingRuleCashBs, neverRoundDown: true);
            total += PricingCalculator.RoundToDigital(item.Quantity * unitPriceBsS);
        }

        return PricingCalculator.RoundToDigital(total);
    }

    public decimal SubtotalLocal => _sale.SubtotalBsS > 0m ? _sale.SubtotalBsS : PricingCalculator.ToBsS(_sale.Subtotal, ResolvePreviewRate());

    public decimal PaidAmountUsd => Payments.Sum(p => p.AmountUsd);
    public bool HasPaidAmount => PaidAmountLocal > 0m;
    
    public decimal PaidAmountLocal => Payments.Sum(p => p.AmountBsS);

    /// <summary>
    /// 44-checkout: el preview solo rige el display cuando aporta un total Bs.S válido. Un
    /// preview fresco con total cero (venta sin líneas del lado servidor) no puede fijar el
    /// saldo: el TOTAL cae al snapshot local y el RESTANTE debe caer con él para no mostrar
    /// "Cubierto Bs.S 0,00" con pagos en cero.
    /// </summary>
    private bool HasUsablePreviewTotal => IsPreviewFresh && _preview!.TotalBsS > 0m;

    // 8.156 (CLEAN-05): con preview fresco el saldo mostrado es el del servidor; sin preview
    // se conserva el cálculo local SOLO como respaldo de presentación (el gate ya está cerrado).
    public decimal RemainingBalanceLocal => IsExchangeMode
        ? ComputeExchangeRemainingLocal()
        : HasUsablePreviewTotal
            ? _preview!.RemainingBalanceBsS
            : System.Math.Max(0, TotalAmountLocal - PaidAmountLocal);

    public decimal RemainingBalanceUsd => IsExchangeMode
        ? ComputeExchangeRemainingUsd()
        : HasUsablePreviewTotal
            ? _preview!.RemainingBalanceUSD
            : System.Math.Max(0, TotalUSD - PaidAmountUsd);

    /// <summary>
    /// Sincronización USD efectivo (ANEXO XII): $ mostrado = inverso del Bs.S EFECTIVO que se
    /// cobra (TotalAmountLocal / tasa) — mismo criterio con el que AddPayment deriva la pata USD
    /// de cada pago. Solo display: TotalUSD y RemainingBalanceUsd canónicos siguen rigiendo el
    /// gate (CanFinalize/IsFullLiquidation no cambian de semántica).
    /// </summary>
    public decimal TotalUsdEffective => PricingCalculator.ToUSD(TotalAmountLocal, ResolvePreviewRate());

    /// <summary>Restante en USD = inverso del restante Bs.S (servidor con preview fresco; local
    /// como respaldo de presentación) — elimina el desfase contra la cifra Bs.S que se cobra.</summary>
    public decimal RemainingUsdEffective => PricingCalculator.ToUSD(RemainingBalanceLocal, ResolvePreviewRate());

    public bool HasChange => IsExchangeMode
        ? ComputeExchangeHasChange()
        : IsPreviewFresh && _preview is { ChangeDueBsS: > 0m };
    // 44-checkout: el estado verde exige una venta con total real y saldo cubierto; con
    // total cero (o preview sin total utilizable) nunca se muestra "Cubierto". Una venta
    // liquidada por el servidor con perdón físico Bs.S <= 1.00 también queda cubierta.
    public bool IsRemainingCovered => TotalAmountLocal > 0m
        && !HasChange
        && (RemainingBalanceLocal <= 0.005m || (HasUsablePreviewTotal && _preview!.IsFullyPaid));
    public decimal ChangeDueLocal => IsExchangeMode
        ? ComputeExchangeChangeLocal()
        : (IsPreviewFresh ? _preview!.ChangeDueBsS : 0m);
    public decimal ChangeDueUsd => IsExchangeMode
        ? PricingCalculator.ToUSD(ChangeDueLocal, ResolvePreviewRate())
        : (IsPreviewFresh ? _preview!.ChangeDueUSD : 0m);
    public decimal RemainingOrChangeLocal => HasChange ? ChangeDueLocal : RemainingBalanceLocal;
    public decimal RemainingOrChangeUsd => HasChange ? ChangeDueUsd : RemainingUsdEffective;
    public string RemainingLabel => HasChange ? "VUELTO A ENTREGAR" : "RESTANTE";

    public decimal RoundingAdjustment => IsPreviewFresh ? _preview!.RoundingAdjustment : 0m;

    private decimal ResolveSaleUnderpaymentTolerance()
        => _preview == null
            ? 0m
            : Math.Max(0m, _preview.SaleUnderpaymentToleranceBsS >= 0m ? _preview.SaleUnderpaymentToleranceBsS : _preview.CashBsSSettlementToleranceBsS);

    private decimal ResolveSaleOverpaymentTolerance()
        => _preview == null ? 0m : Math.Max(0m, _preview.SaleOverpaymentToleranceBsS);

    /// <summary>
    /// Ajuste real de redondeo/tolerancia de una venta liquidada (impago tolerado negativo o
    /// sobrepago retenido sin vuelto positivo). Reemplaza el aviso rojo junto al CTA habilitado.
    /// </summary>
    public bool HasCashRoundingAdjustment
    {
        get
        {
            if (!IsPreviewFresh || !_preview!.IsFullyPaid || HasChange)
            {
                return false;
            }

            decimal adj = _preview.RoundingAdjustment;
            if (Math.Abs(adj) < 0.005m)
            {
                return false;
            }

            return adj < 0m
                ? Math.Abs(adj) <= ResolveSaleUnderpaymentTolerance() + 0.005m
                : adj <= ResolveSaleOverpaymentTolerance() + 0.005m;
        }
    }

    public string RoundingAdjustmentDisplay => HasCashRoundingAdjustment
        ? RoundingAdjustment < 0m
            ? $"Ajuste por impago tolerado: -{CurrencyDisplay.FormatSecondary(Math.Abs(RoundingAdjustment))}"
            : $"Sobrepago retenido (sin vuelto): +{CurrencyDisplay.FormatSecondary(RoundingAdjustment)}"
        : string.Empty;

    public int MaxPaymentsPerOrder => _preview?.MaxPaymentsPerOrder > 0
        ? _preview.MaxPaymentsPerOrder
        : Core.Constants.PaymentLimits.MaxPaymentsPerOrder;

    public int PersistedPaymentCount => _preview?.CurrentPaymentCount
        ?? (IsOverrideMode && OverrideSale != null ? OverrideSale.Payments.Count(p => p.Amount > 0m || p.AmountBsS > 0m) : 0);

    public int CurrentTotalPaymentCount => PersistedPaymentCount + Payments.Count(p => p.Dto.Amount > 0m || p.Dto.AmountBsS > 0m);

    public int RemainingPaymentSlots => Math.Max(0, MaxPaymentsPerOrder - CurrentTotalPaymentCount);

    public bool IsPaymentLimitReached => CurrentTotalPaymentCount >= MaxPaymentsPerOrder;

    public string PaymentLimitNotice => IsPaymentLimitReached
        ? $"Este pedido alcanzó el límite máximo de {MaxPaymentsPerOrder} pagos registrados."
        : RemainingPaymentSlots == 1
            ? $"Pagos: {CurrentTotalPaymentCount} / {MaxPaymentsPerOrder} — el último pago debe liquidar el saldo restante."
            : string.Empty;

    public bool HasPaymentLimitNotice => !string.IsNullOrEmpty(PaymentLimitNotice);

    public ObservableCollection<CheckoutPaymentItem> Payments { get; } = new();
    public ObservableCollection<PaymentMethodDto> AvailableMethods { get; }

    private CheckoutPaymentItem? _selectedPayment;
    public CheckoutPaymentItem? SelectedPayment
    {
        get => _selectedPayment;
        set => SetProperty(ref _selectedPayment, value);
    }

    private PaymentMethodDto? _selectedMethod;
    public PaymentMethodDto? SelectedMethod
    {
        get => _selectedMethod;
        set
        {
            if (SetProperty(ref _selectedMethod, value))
            {
                if (!string.IsNullOrEmpty(_currentReference))
                {
                    CurrentReference = string.Empty;
                }
                OnPropertyChanged(nameof(SelectedPaymentCurrencySymbol));
                OnPropertyChanged(nameof(PaymentEntryTitle));
                OnPropertyChanged(nameof(AmountUsdPreview));
                OnPropertyChanged(nameof(IsReferenceRequired));
                OnPropertyChanged(nameof(ReferencePlaceholder));
                OnPropertyChanged(nameof(ReferenceValidationMessage));
                OnPropertyChanged(nameof(CanAddPayment));
                AddPaymentCommand.NotifyCanExecuteChanged();
                SetAmountToRemainingBalance();
            }
        }
    }

    public bool IsReferenceRequired => SelectedMethod?.RequiresReference == true;

    public string ReferencePlaceholder => IsReferenceRequired
        ? "N° de referencia (obligatorio)"
        : "Referencia (opcional)";

    public string? ReferenceValidationMessage
    {
        get
        {
            if (!IsReferenceRequired)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(CurrentReference))
            {
                return $"El método de pago '{SelectedMethod!.Name}' requiere un número de referencia.";
            }

            return PaymentReferenceRules.MeetsMinimumLength(CurrentReference)
                ? null
                : PaymentReferenceRules.MinimumLengthMessageFor(SelectedMethod!.Name);
        }
    }

    public bool CanAddPayment => SelectedMethod != null
        && !IsSalesLocked
        && !IsPaymentLimitReached
        && !(IsCashOperationsLocked && SelectedMethod.IsCash)
        && ParseAmount(AmountBsSText) > 0m
        && ResolvePreviewRate() > 0m
        && CreditPaymentReferencePolicy.HasValidReference(SelectedMethod, CurrentReference);

    public string SelectedPaymentCurrencySymbol => SelectedMethod?.Currency switch
    {
        "USD" => "$",
        "VES" or "Bs.S" => "Bs.S",
        _ => string.IsNullOrWhiteSpace(SelectedMethod?.Currency) ? "Bs.S" : SelectedMethod!.Currency
    };

    public string PaymentEntryTitle => string.IsNullOrWhiteSpace(SelectedMethod?.Currency)
        ? "Registrar pago"
        : $"Registrar pago ({SelectedPaymentCurrencySymbol})";

    private string _amountBsSText = "0.00";
    public string AmountBsSText
    {
        get => _amountBsSText;
        set
        {
            if (SetProperty(ref _amountBsSText, value))
            {
                OnPropertyChanged(nameof(AmountUsdPreview));
                OnPropertyChanged(nameof(CanAddPayment));
                AddPaymentCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public decimal AmountUsdPreview
    {
        get
        {
            decimal raw = ParseAmount(AmountBsSText);
            if (IsUsdMethod(SelectedMethod))
            {
                return PricingCalculator.RoundToDigital(raw);
            }

            decimal rate = ResolvePreviewRate();
            if (rate <= 0) return 0;
            // 8.185-T5 (S4): misma derivación de par que el pago real (una pata de la otra).
            return PricingCalculator.ToUSD(raw, rate);
        }
    }

    private string _currentReference = string.Empty;
    public string CurrentReference
    {
        get => _currentReference;
        set
        {
            if (SetProperty(ref _currentReference, value))
            {
                OnPropertyChanged(nameof(ReferenceValidationMessage));
                OnPropertyChanged(nameof(CanAddPayment));
                AddPaymentCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private bool _isProcessing;
    public bool IsProcessing
    {
        get => _isProcessing;
        set
        {
            if (SetProperty(ref _isProcessing, value))
            {
                OnPropertyChanged(nameof(CanChangeCustomer));
                SelectCreditCustomerCommand.NotifyCanExecuteChanged();
                FinalizeSaleCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private bool _isChangingCustomer;
    public bool IsChangingCustomer
    {
        get => _isChangingCustomer;
        private set
        {
            if (SetProperty(ref _isChangingCustomer, value))
            {
                OnPropertyChanged(nameof(CanChangeCustomer));
                SelectCreditCustomerCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool CanChangeCustomer => !IsProcessing && !IsChangingCustomer;

    private System.Threading.CancellationTokenSource? _cts;

    public void Dispose()
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _attemptKey.Reset();
        _attemptSignature = null;
        _exchangeAttemptStartedUtc = default;
    }

    [RelayCommand]
    private void CancelCheckout()
    {
        // 22C-S1: the in-flight mutation may already have committed; the key stays until the
        // server outcome is known so a retry replays instead of duplicating.
        _cts?.Cancel();
    }

    public const string DiscardPaymentsTitle = "Descartar cobro";
    public const string DiscardPaymentsConfirmation =
        "Hay pagos cargados en este cobro. ¿Desea descartarlos y salir?";

    /// <summary>
    /// Esc del modal de cobro: sin pagos cargados cierra de inmediato; con pagos exige
    /// confirmación (el título contiene "Descartar", así que el diálogo enfoca la opción segura);
    /// mientras la venta se guarda no cierra nada. La condición de "métodos cargados" es
    /// <see cref="Payments"/><c>.Count</c>, tal como los agrega el operador.
    /// </summary>
    public void HandleEscape()
    {
        if (IsProcessing)
        {
            return;
        }

        if (Payments.Count == 0)
        {
            _dialogService?.CloseCurrentModal(null);
            return;
        }

        if (_dialogService?.ShowConfirm(DiscardPaymentsTitle, DiscardPaymentsConfirmation) == true)
        {
            Payments.Clear();
            _dialogService.CloseCurrentModal(null);
        }
    }

    private bool _focusAmountInput;
    public bool FocusAmountInput
    {
        get => _focusAmountInput;
        set => SetProperty(ref _focusAmountInput, value);
    }

    // ── Paso 11/12 (F3): modo crédito y perfil de solvencia ──

    private bool _isCreditMode;
    /// <summary>Contado (por defecto) o Crédito total/mixto. Solo aplica al checkout de una venta nueva.</summary>
    public bool IsCreditMode
    {
        get => _isCreditMode;
        set
        {
            if (SetProperty(ref _isCreditMode, value))
            {
                OnIsCreditModeChanged(value);
            }
        }
    }

    // Los pedidos guardados (override) también pueden cerrarse como crédito total o mixto;
    // el backend ya acepta OnHold en CompleteCreditSaleAsync.
    public bool CanUseCreditMode => !IsExchangeMode && !IsFullLiquidation;

    private CreditProfileClientDto? _creditProfile;
    public CreditProfileClientDto? CreditProfile
    {
        get => _creditProfile;
        private set
        {
            if (SetProperty(ref _creditProfile, value))
            {
                NotifyCreditDependentProperties();
            }
        }
    }

    private bool _isCreditProfileLoading;
    public bool IsCreditProfileLoading
    {
        get => _isCreditProfileLoading;
        private set
        {
            if (SetProperty(ref _isCreditProfileLoading, value))
            {
                NotifyCreditDependentProperties();
            }
        }
    }

    private string? _creditProfileError;
    public string? CreditProfileError
    {
        get => _creditProfileError;
        private set
        {
            if (SetProperty(ref _creditProfileError, value))
            {
                NotifyCreditDependentProperties();
            }
        }
    }

    private int _creditProfileVersion;

    /// <summary>Seam determinista de tests: última carga del perfil crediticio.</summary>
    public Task? PendingCreditProfile { get; private set; }

    public bool HasRegisteredCustomer => _sale.CustomerId.HasValue && !IsDefaultCustomer;

    public bool HasActiveCreditProfile => CreditProfile is { IsActive: true, IsCreditEnabled: true };

    public string CustomerDisplay => string.IsNullOrWhiteSpace(_sale.CustomerName)
        ? "Sin cliente"
        : _sale.CustomerName!;

    public string CustomerContextDisplay
    {
        get
        {
            if (IsDefaultCustomer)
            {
                return "CLIENTE GENERAL · V-00000000";
            }

            var cedula = _sale.CustomerCedula;
            if (string.IsNullOrWhiteSpace(cedula))
            {
                cedula = _sale.Customer?.CedulaOrRif;
            }

            return $"{CustomerDisplay} · {(string.IsNullOrWhiteSpace(cedula) ? "—" : cedula)}";
        }
    }

    public string ExchangeRateContextDisplay =>
        $"1 {DisplayCode(CurrencyDisplay.PrimaryCurrencyCode)} = {CurrencyDisplay.Number(ResolvePreviewRate(), 2)} {DisplayCode(CurrencyDisplay.LocalCurrencyCode)}";

    private static string DisplayCode(string? code) =>
        string.Equals(code, "VES", System.StringComparison.OrdinalIgnoreCase) ? "Bs.S" : code ?? string.Empty;

    /// <summary>
    /// Monto efectivo que se financia. Con preview fresco rige el saldo canónico del servidor;
    /// sin preview se deriva como respaldo de presentación (el cierre siempre valida en servidor).
    /// </summary>
    public decimal FinancedUSD => IsPreviewFresh
        ? System.Math.Max(0m, _preview!.RemainingBalanceUSD)
        : System.Math.Max(0m, System.Math.Round(TotalUsdEffective - PaidAmountUsd, 2, System.MidpointRounding.AwayFromZero));

    public decimal FinancedBsS => IsPreviewFresh
        ? System.Math.Max(0m, _preview!.RemainingBalanceBsS)
        : System.Math.Max(0m, TotalAmountLocal - PaidAmountLocal);

    public decimal? AvailableCreditUSD => HasActiveCreditProfile ? CreditProfile!.AvailableCreditUSD : null;

    public System.DateTime? CreditDueDate => HasActiveCreditProfile
        ? System.DateTime.Today.AddDays(CreditProfile!.PaymentTermDays)
        : null;

    public bool IsCreditOverLimit => HasActiveCreditProfile
        && FinancedUSD > CreditProfile!.AvailableCreditUSD + 0.005m;

    public string? CreditOverLimitMessage => IsCreditOverLimit
        ? $"El monto financiado ($ {FinancedUSD:N2}) excede el crédito disponible ($ {CreditProfile!.AvailableCreditUSD:N2}). Se solicitará autorización de un Administrador o Supervisor."
        : null;

    public string CreditStatusDisplay => HasActiveCreditProfile
        ? CreditProfile!.StatusLabel
        : "Sin perfil";

    /// <summary>true cuando el perfil del cliente impide operar a crédito (el cupo no bloquea aquí).</summary>
    public bool IsCreditProfileBlocked => CreditProfile == null
        || !CreditProfile.IsActive
        || !CreditProfile.IsCreditEnabled
        || CreditProfile.Status != Core.Entities.CreditStatus.Active
        || CreditProfile.OverdueCount > 0;

    /// <summary>Mensaje de bloqueo del modo crédito; null cuando el cliente puede financiar.</summary>
    public string? CreditValidationMessage
    {
        get
        {
            if (!IsCreditMode) return null;
            if (!HasRegisteredCustomer)
                return "La venta a crédito exige un cliente registrado y con perfil crediticio activo. Seleccione un cliente para continuar.";
            if (IsCreditProfileLoading)
                return "Consultando el perfil crediticio del cliente...";
            if (!string.IsNullOrWhiteSpace(CreditProfileError))
                return CreditProfileError;
            if (CreditProfile == null)
                return "No se pudo consultar el perfil crediticio del cliente.";
            if (!CreditProfile.IsActive)
                return "El cliente está inactivo y no puede operar bajo modalidad de crédito.";
            if (!CreditProfile.IsCreditEnabled)
                return "El cliente no tiene la línea de crédito habilitada.";
            if (CreditProfile.Status == Core.Entities.CreditStatus.SuspendedByMora)
                return "El crédito del cliente está suspendido por mora. Regularice la deuda para rehabilitar la línea.";
            if (CreditProfile.Status == Core.Entities.CreditStatus.ManuallyBlocked)
                return "El crédito del cliente está bloqueado manualmente por un administrador.";
            if (CreditProfile.OverdueCount > 0)
                return "El cliente presenta obligaciones vencidas (mora) y no puede operar a crédito.";
            return null;
        }
    }

    [RelayCommand]
    private void UseCashMode()
    {
        IsCreditMode = false;
    }

    [RelayCommand]
    private void UseCreditMode()
    {
        if (CanUseCreditMode)
        {
            IsCreditMode = true;
        }
    }

    /// <summary>
    /// Cambio de cliente dentro de Finalizar Cobro (contado o crédito). Primero persiste el
    /// cliente en la venta abierta (misma ruta que el web) y sólo tras el éxito actualiza el
    /// estado local, el encabezado, los pagos de saldo a favor y el perfil crediticio.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanChangeCustomer))]
    private async Task SelectCreditCustomerAsync()
    {
        if (_dialogService == null || !CanChangeCustomer) return;

        CustomerDto? customer;
        try
        {
            customer = await _dialogService.ShowCustomerPickerAsync(_sale.CustomerId);
        }
        catch (System.Exception ex)
        {
            ShowError("Cliente", $"No se pudo seleccionar el cliente: {ex.Message}");
            return;
        }

        if (customer == null || customer.Id <= 0) return;

        IsChangingCustomer = true;
        try
        {
            var targetSale = OverrideSale ?? _sale;
            var updated = await _salesService.UpdateSaleCustomerAsync(targetSale.Id, customer.Id);
            ApplySelectedCustomer(customer, updated);

            if (!IsOverrideMode)
            {
                // Mantiene sincronizado el encabezado del POS padre aunque el modal se cierre sin cobrar.
                WeakReferenceMessenger.Default.Send(new CurrentSaleChangedMessage(_sale));
            }
        }
        catch (System.Exception ex)
        {
            // La venta abierta y el estado local quedan intactos si el servidor rechaza el cambio.
            ShowError("Cliente", $"No se pudo asignar el cliente a la venta: {ex.Message}");
        }
        finally
        {
            IsChangingCustomer = false;
        }
    }

    private void ApplySelectedCustomer(CustomerDto selected, SaleDto? updatedSale)
    {
        int? previousCustomerId = _sale.CustomerId;
        string? previousCustomerName = _sale.CustomerName;
        string? previousCustomerCedula = _sale.CustomerCedula;

        int? customerId = updatedSale?.CustomerId ?? selected.Id;
        string? customerName = FirstNonBlank(
            updatedSale?.CustomerName,
            updatedSale?.Customer?.Name,
            selected.Name,
            _sale.CustomerName);
        string? customerCedula = FirstNonBlank(
            updatedSale?.CustomerCedula,
            updatedSale?.Customer?.CedulaOrRif,
            selected.CedulaOrRif,
            _sale.CustomerCedula);

        var sourceCustomer = updatedSale?.Customer is { } updatedCustomer
            && updatedCustomer.Id == (customerId ?? updatedCustomer.Id)
            ? updatedCustomer
            : selected;
        bool isDefault = DefaultCustomerMarkers.IsDefaultCustomer(
            updatedSale?.Customer?.IsDefault == true || selected.IsDefault,
            customerCedula,
            customerName);

        var customer = new CustomerDto
        {
            Id = customerId ?? 0,
            Name = customerName ?? string.Empty,
            CedulaOrRif = customerCedula ?? string.Empty,
            Phone = sourceCustomer.Phone,
            Address = sourceCustomer.Address,
            CreditLimitUSD = sourceCustomer.CreditLimitUSD,
            IsActive = sourceCustomer.IsActive,
            IsDefault = isDefault
        };

        ApplyCustomerIdentityToSale(_sale, customerId, customerName, customerCedula, customer);
        if (OverrideSale != null && !ReferenceEquals(OverrideSale, _sale))
        {
            ApplyCustomerIdentityToSale(OverrideSale, customerId, customerName, customerCedula, customer);
        }

        bool customerChanged = previousCustomerId != customerId
            || !string.Equals(previousCustomerName, customerName, System.StringComparison.Ordinal)
            || !string.Equals(previousCustomerCedula, customerCedula, System.StringComparison.Ordinal);
        if (customerChanged)
        {
            RemoveCustomerCreditPaymentsIfCustomerChanged();
        }

        ResetCreditStateForCustomerChange();
        NotifyCustomerIdentityProperties();
        NotifyExchangeProperties();
        RecalculateBalances();
        TriggerCreditBalancesFetch();
        TriggerCreditProfileFetch();
        NotifyCreditDependentProperties();
        OnPropertyChanged(nameof(CanChangeCustomer));
    }

    private static void ApplyCustomerIdentityToSale(
        SaleDto sale,
        int? customerId,
        string? customerName,
        string? customerCedula,
        CustomerDto customer)
    {
        sale.CustomerId = customerId;
        sale.CustomerName = customerName;
        sale.CustomerCedula = customerCedula;
        sale.Customer = customer;
    }

    private static string? FirstNonBlank(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private void ResetCreditStateForCustomerChange()
    {
        // Invalida cualquier fetch en vuelo y limpia estado de autorización/intento del cliente anterior.
        ClearCreditProfile();
        ClearCreditBalances();
        CreditUsdInputText = string.Empty;
        CreditLocalInputText = string.Empty;
        _attemptKey.Reset();
        _attemptSignature = null;
        _lastExchangeRequest = null;
    }

    private void NotifyCustomerIdentityProperties()
    {
        OnPropertyChanged(nameof(CustomerDisplay));
        OnPropertyChanged(nameof(CustomerContextDisplay));
        OnPropertyChanged(nameof(HasRegisteredCustomer));
        OnPropertyChanged(nameof(IsDefaultCustomer));
        OnPropertyChanged(nameof(IsCustodyAllowed));
        OnPropertyChanged(nameof(PendingPickupErrorMessage));
        OnPropertyChanged(nameof(CanFinalize));
        OnPropertyChanged(nameof(CanCompleteCreditSale));
        OnPropertyChanged(nameof(FinalizeSaleButtonLabel));
        OnPropertyChanged(nameof(ValidationHelperMessage));
        FinalizeSaleCommand.NotifyCanExecuteChanged();
    }

    private void OnIsCreditModeChanged(bool value)
    {
        // Si el cobro ya cubre el 100%, la operación es contado: no se permite registrarla
        // como crédito ni siquiera seleccionando el modo manualmente.
        if (value && IsFullLiquidation)
        {
            IsCreditMode = false;
            return;
        }

        if (value)
        {
            IsPendingPickup = false;
            if (HasRegisteredCustomer)
            {
                bool profileMatchesCurrentCustomer = CreditProfile != null
                    && CreditProfile.CustomerId == _sale.CustomerId
                    && string.IsNullOrWhiteSpace(CreditProfileError);
                if (!profileMatchesCurrentCustomer && !IsCreditProfileLoading)
                {
                    TriggerCreditProfileFetch();
                }
            }
            else
            {
                ClearCreditProfile();
            }
        }
        else
        {
            // Conserva el perfil del cliente actual mientras está en Contado: al volver a Crédito
            // los datos ya están sincronizados (el cambio de cliente lo recarga en ambos modos).
            if (!HasRegisteredCustomer)
            {
                ClearCreditProfile();
            }
        }

        NotifyCreditDependentProperties();
    }

    private void ClearCreditProfile()
    {
        _creditProfileVersion++;
        PendingCreditProfile = Task.CompletedTask;
        CreditProfile = null;
        CreditProfileError = null;
        IsCreditProfileLoading = false;
    }

    private void TriggerCreditProfileFetch()
    {
        if (_sale.CustomerId is not int customerId || customerId <= 0 || IsDefaultCustomer)
        {
            ClearCreditProfile();
            return;
        }

        int version = ++_creditProfileVersion;
        PendingCreditProfile = FetchCreditProfileAsync(customerId, version);
    }

    private async Task FetchCreditProfileAsync(int customerId, int version)
    {
        IsCreditProfileLoading = true;
        CreditProfileError = null;

        try
        {
            var profile = await _salesService.GetCreditProfileAsync(customerId);
            if (version != _creditProfileVersion || _sale.CustomerId != customerId) return;

            CreditProfile = profile;
        }
        catch (System.Exception ex)
        {
            if (version != _creditProfileVersion || _sale.CustomerId != customerId) return;

            CreditProfile = null;
            CreditProfileError = $"No se pudo cargar el perfil crediticio: {ex.Message}";
        }
        finally
        {
            if (version == _creditProfileVersion && _sale.CustomerId == customerId)
            {
                IsCreditProfileLoading = false;
                NotifyCreditDependentProperties();
            }
        }
    }

    private void NotifyCreditDependentProperties()
    {
        OnPropertyChanged(nameof(CustomerDisplay));
        OnPropertyChanged(nameof(CustomerContextDisplay));
        OnPropertyChanged(nameof(HasRegisteredCustomer));
        OnPropertyChanged(nameof(IsDefaultCustomer));
        OnPropertyChanged(nameof(IsCustodyAllowed));
        OnPropertyChanged(nameof(PendingPickupErrorMessage));
        OnPropertyChanged(nameof(CanUseCreditMode));
        OnPropertyChanged(nameof(FinancedUSD));
        OnPropertyChanged(nameof(FinancedBsS));
        OnPropertyChanged(nameof(HasActiveCreditProfile));
        OnPropertyChanged(nameof(AvailableCreditUSD));
        OnPropertyChanged(nameof(CreditDueDate));
        OnPropertyChanged(nameof(IsCreditOverLimit));
        OnPropertyChanged(nameof(CreditOverLimitMessage));
        OnPropertyChanged(nameof(CreditStatusDisplay));
        OnPropertyChanged(nameof(IsCreditProfileBlocked));
        OnPropertyChanged(nameof(CreditValidationMessage));
        OnPropertyChanged(nameof(CanFinalize));
        OnPropertyChanged(nameof(CanCompleteCreditSale));
        OnPropertyChanged(nameof(FinalizeSaleButtonLabel));
        OnPropertyChanged(nameof(ValidationHelperMessage));
        FinalizeSaleCommand.NotifyCanExecuteChanged();
    }

    private readonly UserSession? _userSession;
    private readonly IDialogService? _dialogService;

    public CheckoutViewModel(
        SaleDto sale,
        ObservableCollection<PaymentMethodDto>? availableMethods = null,
        ISalesService? salesService = null,
        decimal currentExchangeRate = 0m,
        UserSession? userSession = null,
        SaleDto? overrideSale = null,
        IDialogService? dialogService = null,
        ICustomerCreditClientService? customerCreditService = null,
        PendingExchangeContext? exchangeContext = null,
        ISalesReturnClientService? salesReturnService = null,
        IDailyClosureClientService? lockService = null,
        bool isSalesLocked = false,
        bool isCashOperationsLocked = false)
    {
        _sale = sale;
        _salesService = salesService ?? throw new System.ArgumentNullException(nameof(salesService));
        _userSession = userSession;
        _dialogService = dialogService;
        _customerCreditService = customerCreditService;
        _exchangeContext = exchangeContext;
        _salesReturnService = salesReturnService;
        _lockService = lockService;
        _isSalesLocked = isSalesLocked;
        _isCashOperationsLocked = isCashOperationsLocked;
        CurrentExchangeRate = currentExchangeRate;
        AvailableMethods = availableMethods ?? new();
        OverrideSale = overrideSale;

        // In override mode, TotalUSD = remaining debt of the OnHold sale.
        // Se asigna el backing field para que el ctor dispare UN solo fetch del preview
        // (el setter de TotalUSD invoca RecalculateBalances, que también lo dispararía).
        _totalUsd = IsOverrideMode ? OriginalRemainingDebtUsd : sale.TotalUSD;

        SelectedMethod = null;
        SetAmountToRemainingBalance();
        WeakReferenceMessenger.Default.Register(this);

        // Paridad con el web: el modal abre con la primera validación canónica ya disparada.
        InitializeOperationalLocks();
        TriggerPreviewFetch();
        TriggerCreditBalancesFetch();
    }

    public void Receive(CartUpdatedMessage message)
    {
        TotalUSD = message.NewTotal;
    }

    public void UpdateCustomer(int? customerId, string? customerName, string? customerCedula = null)
    {
        int? previousCustomerId = _sale.CustomerId;
        string? previousCustomerName = _sale.CustomerName;
        string? previousCustomerCedula = _sale.CustomerCedula;

        bool isDefault = DefaultCustomerMarkers.IsDefaultCustomer(
            !customerId.HasValue || string.IsNullOrWhiteSpace(customerName),
            customerCedula,
            customerName);
        string? resolvedCedula = customerCedula;
        if (isDefault && string.IsNullOrWhiteSpace(resolvedCedula))
        {
            resolvedCedula = "V-00000000";
        }
        else if (!string.Equals(previousCustomerId, customerId) && string.IsNullOrWhiteSpace(resolvedCedula))
        {
            resolvedCedula = null;
        }

        var customer = new CustomerDto
        {
            Id = customerId ?? 0,
            Name = customerName ?? string.Empty,
            CedulaOrRif = resolvedCedula ?? string.Empty,
            IsActive = true,
            IsDefault = isDefault
        };

        ApplyCustomerIdentityToSale(_sale, customerId, customerName, resolvedCedula, customer);
        if (OverrideSale != null && !ReferenceEquals(OverrideSale, _sale))
        {
            ApplyCustomerIdentityToSale(OverrideSale, customerId, customerName, resolvedCedula, customer);
        }

        bool customerChanged = previousCustomerId != customerId
            || !string.Equals(previousCustomerName, customerName, System.StringComparison.Ordinal)
            || !string.Equals(previousCustomerCedula, resolvedCedula, System.StringComparison.Ordinal);
        if (customerChanged)
        {
            RemoveCustomerCreditPaymentsIfCustomerChanged();
        }

        ResetCreditStateForCustomerChange();
        NotifyCustomerIdentityProperties();
        NotifyExchangeProperties();
        RecalculateBalances();
        TriggerCreditBalancesFetch();
        TriggerCreditProfileFetch();
        NotifyCreditDependentProperties();
    }

    private void RecalculateBalances()
    {
        OnPropertyChanged(nameof(PaidAmountUsd));
        OnPropertyChanged(nameof(PaidAmountLocal));
        OnPropertyChanged(nameof(HasPaidAmount));
        OnPropertyChanged(nameof(TotalAmountLocal));
        OnPropertyChanged(nameof(RemainingBalanceUsd));
        OnPropertyChanged(nameof(RemainingBalanceLocal));
        OnPropertyChanged(nameof(HasChange));
        OnPropertyChanged(nameof(IsRemainingCovered));
        OnPropertyChanged(nameof(ChangeDueLocal));
        OnPropertyChanged(nameof(ChangeDueUsd));
        OnPropertyChanged(nameof(RemainingOrChangeLocal));
        OnPropertyChanged(nameof(RemainingOrChangeUsd));
        OnPropertyChanged(nameof(RemainingLabel));
        OnPropertyChanged(nameof(RoundingAdjustment));
        OnPropertyChanged(nameof(HasCashRoundingAdjustment));
        OnPropertyChanged(nameof(RoundingAdjustmentDisplay));
        OnPropertyChanged(nameof(MaxPaymentsPerOrder));
        OnPropertyChanged(nameof(PersistedPaymentCount));
        OnPropertyChanged(nameof(CurrentTotalPaymentCount));
        OnPropertyChanged(nameof(RemainingPaymentSlots));
        OnPropertyChanged(nameof(IsPaymentLimitReached));
        OnPropertyChanged(nameof(PaymentLimitNotice));
        OnPropertyChanged(nameof(HasPaymentLimitNotice));
        OnPropertyChanged(nameof(TotalUsdEffective));
        OnPropertyChanged(nameof(RemainingUsdEffective));
        OnPropertyChanged(nameof(HasValidPayments));
        OnPropertyChanged(nameof(IsPreviewFresh));
        OnPropertyChanged(nameof(IsFullLiquidation));
        OnPropertyChanged(nameof(IsCustodyAllowed));
        OnPropertyChanged(nameof(HasCashPaymentsWhileLocked));
        OnPropertyChanged(nameof(CanFinalize));
        OnPropertyChanged(nameof(FinalizeSaleButtonLabel));
        OnPropertyChanged(nameof(ValidationHelperMessage));

        SetAmountToRemainingBalance();
        TriggerPreviewFetch();
        NotifyCreditDependentProperties();
        NotifyCustomerCreditProperties();
        NotifyExchangeProperties();
        FinalizeSaleCommand.NotifyCanExecuteChanged();
    }

    private static readonly System.Text.Json.JsonSerializerOptions PreviewSignatureJsonOptions =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    private decimal ResolvePreviewRate()
    {
        if (CurrentExchangeRate > 0m) return CurrentExchangeRate;
        var targetSale = OverrideSale ?? _sale;
        return targetSale.AppliedRate > 0m ? targetSale.AppliedRate : 1m;
    }

    /// <summary>Espejo de `buildCheckoutPreviewRequest` del web: en override se anteponen los pagos
    /// persistidos (paymentMethodId/amount/amountBsS) y luego van los pagos actuales.</summary>
    private List<SalePaymentDto> BuildPreviewPayments()
    {
        var payments = new List<SalePaymentDto>();
        if (IsOverrideMode)
        {
            payments.AddRange(OverrideSale!.Payments.Select(p => new SalePaymentDto(p.PaymentMethodId, p.Amount, p.AmountBsS, null, p.CustomerCreditCurrency)));
        }

        payments.AddRange(Payments.Select(p => new SalePaymentDto(p.Dto.PaymentMethodId, p.Dto.Amount, p.Dto.AmountBsS, p.Dto.ReferenceNumber, p.Dto.CustomerCreditCurrency)));
        return payments;
    }

    private static string BuildPreviewSignature(int saleId, decimal exchangeRate, IReadOnlyList<SalePaymentDto> payments)
    {
        // Mismo JSON que viaja en el POST (Web defaults => camelCase): cualquier cambio de venta,
        // tasa o pagos invalida la firma y cierra el gate hasta la próxima respuesta.
        var payload = new { SaleId = saleId, ExchangeRate = exchangeRate, Payments = payments };
        return System.Text.Json.JsonSerializer.Serialize(payload, PreviewSignatureJsonOptions);
    }

    private void TriggerPreviewFetch()
    {
        var targetSale = OverrideSale ?? _sale;
        if (targetSale.Id <= 0)
        {
            _preview = null;
            _previewSignature = null;
            _previewFailed = false;
            _previewErrorMessage = null;
            PendingPreview = Task.CompletedTask;
            NotifyPreviewDependentProperties();
            return;
        }

        int version = ++_previewVersion;
        decimal rate = ResolvePreviewRate();
        var payments = BuildPreviewPayments();
        string signature = BuildPreviewSignature(targetSale.Id, rate, payments);
        PendingPreview = FetchPreviewAsync(targetSale.Id, rate, payments, version, signature);
    }

    private async Task FetchPreviewAsync(int saleId, decimal rate, IReadOnlyList<SalePaymentDto> payments, int version, string signature)
    {
        try
        {
            var preview = await _salesService.GetCheckoutPreviewAsync(saleId, rate, payments);

            // Una respuesta vieja (ya hay un fetch más nuevo) no puede reabrir el gate.
            if (version != _previewVersion) return;

            if (preview == null)
            {
                _preview = null;
                _previewSignature = null;
                _previewFailed = true;
                _previewErrorMessage = null;
            }
            else
            {
                _preview = preview;
                _previewSignature = signature;
                _previewFailed = false;
                _previewErrorMessage = null;
            }
        }
        catch (CheckoutPreviewValidationException ex)
        {
            if (version != _previewVersion) return;
            _preview = null;
            _previewSignature = null;
            _previewFailed = true;
            _previewErrorMessage = string.IsNullOrWhiteSpace(ex.Message) ? "Error de validación del servidor." : ex.Message;
        }
        catch (SaleCheckoutUnprocessableException ex)
        {
            if (version != _previewVersion) return;
            _preview = null;
            _previewSignature = null;
            _previewFailed = true;
            _previewErrorMessage = string.IsNullOrWhiteSpace(ex.Message) ? "Error de validación del servidor." : ex.Message;
        }
        catch (System.Net.Http.HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity)
        {
            if (version != _previewVersion) return;
            _preview = null;
            _previewSignature = null;
            _previewFailed = true;
            _previewErrorMessage = string.IsNullOrWhiteSpace(ex.Message) ? $"Error de validación del servidor ({(int)ex.StatusCode})." : ex.Message;
        }
        catch
        {
            // Fail-closed: el fallo de la última validación cierra el gate (mensaje canónico del web).
            if (version != _previewVersion) return;
            _preview = null;
            _previewSignature = null;
            _previewFailed = true;
            _previewErrorMessage = null;
        }

        // Regla de negocio: si el pago cubrió el total del pedido, el modo Crédito se corrige a
        // Contado automáticamente antes de notificar el nuevo estado a la vista.
        if (IsCreditMode && IsPreviewFresh && _preview?.IsFullyPaid == true)
        {
            IsCreditMode = false;
        }

        NotifyPreviewDependentProperties();
    }

    private void NotifyPreviewDependentProperties()
    {
        OnPropertyChanged(nameof(IsPreviewFresh));
        OnPropertyChanged(nameof(IsFullLiquidation));
        OnPropertyChanged(nameof(IsCustodyAllowed));
        OnPropertyChanged(nameof(CanUseCreditMode));
        OnPropertyChanged(nameof(CanFinalize));
        OnPropertyChanged(nameof(CanCompleteCreditSale));
        OnPropertyChanged(nameof(RoundingAdjustment));
        OnPropertyChanged(nameof(HasCashRoundingAdjustment));
        OnPropertyChanged(nameof(RoundingAdjustmentDisplay));
        OnPropertyChanged(nameof(MaxPaymentsPerOrder));
        OnPropertyChanged(nameof(PersistedPaymentCount));
        OnPropertyChanged(nameof(CurrentTotalPaymentCount));
        OnPropertyChanged(nameof(RemainingPaymentSlots));
        OnPropertyChanged(nameof(IsPaymentLimitReached));
        OnPropertyChanged(nameof(PaymentLimitNotice));
        OnPropertyChanged(nameof(HasPaymentLimitNotice));
        OnPropertyChanged(nameof(TotalAmountLocal));
        OnPropertyChanged(nameof(RemainingBalanceUsd));
        OnPropertyChanged(nameof(RemainingBalanceLocal));
        OnPropertyChanged(nameof(TotalUsdEffective));
        OnPropertyChanged(nameof(RemainingUsdEffective));
        OnPropertyChanged(nameof(HasPaidAmount));
        OnPropertyChanged(nameof(HasChange));
        OnPropertyChanged(nameof(IsRemainingCovered));
        OnPropertyChanged(nameof(ChangeDueLocal));
        OnPropertyChanged(nameof(ChangeDueUsd));
        OnPropertyChanged(nameof(RemainingOrChangeLocal));
        OnPropertyChanged(nameof(RemainingOrChangeUsd));
        OnPropertyChanged(nameof(RemainingLabel));
        OnPropertyChanged(nameof(FinalizeSaleButtonLabel));
        OnPropertyChanged(nameof(ValidationHelperMessage));
        FinalizeSaleCommand.NotifyCanExecuteChanged();
    }

    private bool _isPendingPickup;
    public bool IsPendingPickup
    {
        get => _isPendingPickup;
        set
        {
            if (SetProperty(ref _isPendingPickup, value))
            {
                OnPropertyChanged(nameof(PendingPickupErrorMessage));
                OnPropertyChanged(nameof(IsCustodyAllowed));
                OnPropertyChanged(nameof(CanFinalize));
        OnPropertyChanged(nameof(FinalizeSaleButtonLabel));
        OnPropertyChanged(nameof(ValidationHelperMessage));
        NotifyCreditDependentProperties();
        FinalizeSaleCommand.NotifyCanExecuteChanged();
    }
        }
    }

    public bool HasValidPayments => Payments.Any(p => p.AmountBsS > 0 || p.AmountUsd > 0);

    /// <summary>8.156 (CLEAN-05): espejo de `isPreviewFresh` del web — la respuesta aplicada debe
    /// existir, no haber fallado y su firma (venta|tasa|pagos) debe coincidir con el estado vigente.</summary>
    public bool IsPreviewFresh
    {
        get
        {
            if (_preview == null || _previewFailed || _previewSignature == null) return false;
            var targetSale = OverrideSale ?? _sale;
            var currentSignature = BuildPreviewSignature(targetSale.Id, ResolvePreviewRate(), BuildPreviewPayments());
            return string.Equals(_previewSignature, currentSignature, System.StringComparison.Ordinal);
        }
    }

    // Ya no hay umbral local 0.05: la liquidación completa la define el servidor.
    public bool IsFullLiquidation => IsPreviewFresh && _preview!.IsFullyPaid;
    public bool IsDefaultCustomer => DefaultCustomerMarkers.IsDefaultCustomer(
        !_sale.CustomerId.HasValue
            || string.IsNullOrWhiteSpace(_sale.CustomerName)
            || _sale.Customer?.IsDefault == true,
        _sale.CustomerCedula ?? _sale.Customer?.CedulaOrRif,
        _sale.CustomerName);
    public bool IsCustodyAllowed => (IsExchangeMode ? ComputeExchangeIsFullLiquidation() : IsFullLiquidation) && !IsDefaultCustomer;

    public bool CanFinalize => !IsSalesLocked && !HasCashPaymentsWhileLocked && (IsExchangeMode
        ? ComputeExchangeIsFullLiquidation() && (!IsPendingPickup || IsCustodyAllowed)
        : IsCreditMode
            ? CanUseCreditMode
                && IsPreviewFresh
                && HasRegisteredCustomer
                && CreditProfile != null
                && !IsCreditProfileBlocked
                && CreditValidationMessage == null
            : HasValidPayments &&
                IsPreviewFresh &&
                (IsOverrideMode ? true : IsFullLiquidation) &&
                (!IsPendingPickup || IsCustodyAllowed));

    public string? ValidationHelperMessage
    {
        get
        {
            if (IsSalesLocked)
            {
                return ShiftOperationalLockConstants.SalesLockedMessage;
            }

            if (HasCashPaymentsWhileLocked)
            {
                return ShiftOperationalLockConstants.CashOperationsLockedMessage;
            }

            if (IsExchangeMode)
            {
                if (ExchangeSurplusBlockedByGeneralCustomer)
                    return "El cambio genera saldo a favor (Bs.S). CLIENTE GENERAL no puede acumular saldo a favor; asigne un cliente registrado.";
                if (!ComputeExchangeIsFullLiquidation())
                    return $"Debe cubrir la diferencia comercial del cambio ({ExchangeNetDifferenceDisplay}) para finalizar.";
                if (IsPendingPickup && !IsCustodyAllowed)
                    return "Para enviar el cambio a Mercancía en Custodia se requiere un cliente registrado.";
                return null;
            }

            if (IsCreditMode)
            {
                if (CreditValidationMessage != null)
                    return CreditValidationMessage;

                // Misma validación canónica del cobro que el modo contado.
                if (_previewFailed)
                    return _previewErrorMessage ?? CanonicalPreviewConnectionError;

                return null;
            }

            if (!string.IsNullOrWhiteSpace(_previewErrorMessage))
                return _previewErrorMessage;
            if (!HasValidPayments)
                return "Agregue al menos un método de pago antes de continuar.";
            // Misma prioridad y texto exacto del web cuando falla la validación canónica.
            if (_previewFailed)
                return CanonicalPreviewConnectionError;
            if (!IsOverrideMode && !IsFullLiquidation)
                return "El monto acumulado aún no cubre el 100% del total de la venta.";
            if (IsPendingPickup && !IsCustodyAllowed)
                return "Para registrar un apartado pagado (Mercancía en Custodia), se requiere seleccionar o crear un cliente real (Nombre, Cédula y Teléfono). Asigne un cliente a la venta antes de continuar.";
            return null;
        }
    }

    public string? PendingPickupErrorMessage
    {
        get
        {
            if (!IsPendingPickup) return null;
            if (IsDefaultCustomer)
            {
                return "Para registrar un apartado pagado (Mercancía en Custodia), se requiere seleccionar o crear un cliente real (Nombre, Cédula y Teléfono). Asigne un cliente a la venta antes de continuar.";
            }
            return null;
        }
    }

    private bool CanFinalizeSale() => CanFinalize && !IsProcessing;

    [RelayCommand(CanExecute = nameof(CanFinalizeSale))]
    private async Task FinalizeSale()
    {
        if (IsSalesLocked)
        {
            ShowWarning("Ventas Cerradas", ShiftOperationalLockConstants.SalesLockedMessage);
            return;
        }

        // 8.156 (CLEAN-05): sin validación canónica fresca no se cierra la transacción.
        // S7: tampoco se duplica el cierre mientras el modal de vuelto o el POST están en curso.
        if (!CanFinalize || IsProcessing) return;

        var targetSale = OverrideSale ?? _sale;

        if (IsPendingPickup && !string.IsNullOrEmpty(PendingPickupErrorMessage))
        {
            ShowWarning("Cliente Requerido", PendingPickupErrorMessage);
            return;
        }

        IsProcessing = true;
        _cts = new System.Threading.CancellationTokenSource();
        try
        {
            if (IsExchangeMode)
            {
                await FinalizeExchangeSaleAsync();
                return;
            }

            var rawPayments = Payments.Select(p => new SalePaymentDto(p.Dto.PaymentMethodId, p.Dto.Amount, p.Dto.AmountBsS, p.Dto.ReferenceNumber, p.Dto.CustomerCreditCurrency)).ToList();

            if (IsCreditMode)
            {
                string creditKey = GetAttemptKey(targetSale, rawPayments);
                await FinalizeCreditSaleAsync(targetSale, rawPayments, creditKey);
                return;
            }

            IReadOnlyList<ChangeLegRequestDto>? changeLegs = null;
            _changeFlowCompleted = false;
            if (!IsOverrideMode || IsFullLiquidation)
            {
                var changeResolution = await ResolveChangeLegsForCompletionAsync(targetSale, rawPayments);
                if (!changeResolution.Proceed)
                {
                    // Cancelar el modal de vuelto deja la venta abierta y el estado intacto.
                    return;
                }

                // El modal ya cobró (callback ejecutado antes de cerrarse): no se cobra dos veces.
                if (_changeFlowCompleted)
                {
                    return;
                }

                changeLegs = changeResolution.Legs;
            }

            await CompleteSaleWithLegsAsync(targetSale, rawPayments, changeLegs);
        }
        catch (System.OperationCanceledException)
        {
            if (_cts?.IsCancellationRequested == true)
            {
                // 22C-S1: the canceled request may have committed on the server; keep the key
                // so an operator retry replays the stored result instead of duplicating it.
                ShowWarning("Cobro Cancelado", "El proceso de cobro fue cancelado.");
            }
            else
            {
                await HandleUncertainCheckoutAsync(targetSale);
            }
        }
        catch (System.Exception ex) when (IsOperationalLockRejection(ex))
        {
            // S9/S10: rechazo 423/409 definitivo del servidor; el texto ProblemDetails es exacto.
            _attemptKey.Reset();
            ShowError("Operaciones Bloqueadas", ex.Message);
        }
        catch (System.Net.Http.HttpRequestException)
        {
            await HandleUncertainCheckoutAsync(targetSale);
        }
        catch (SaleCheckoutUnprocessableException ex)
        {
            // 400/422 is a confirmed server rejection (nothing committed): rotate the key.
            if (!await TryReconcileCheckoutAsync(targetSale))
            {
                _attemptKey.Reset();
                ShowError("Error al Procesar Cobro", ex.Message);
            }
        }
        catch (SalesReturnUnprocessableException ex)
        {
            if (!await TryReconcileCheckoutAsync(targetSale))
            {
                _attemptKey.Reset();
                ShowError("Error al Procesar Cobro", ex.Message);
            }
        }
        catch (System.Exception ex)
        {
            ShowError("Error al Procesar Cobro", $"Error al procesar el cobro: {ex.Message}. Verifique la conexión con el servidor e intente nuevamente.");
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            IsProcessing = false;
        }
    }

    private bool _changeFlowCompleted;

    private async Task CompleteSaleWithLegsAsync(
        SaleDto targetSale,
        List<SalePaymentDto> rawPayments,
        IReadOnlyList<ChangeLegRequestDto>? changeLegs)
    {
        var ct = _cts?.Token ?? System.Threading.CancellationToken.None;
        if (IsOverrideMode)
        {
            // 8.156 (CLEAN-05): la liquidación completa la define `preview.IsFullyPaid` del
            // servidor; ya no hay umbral local sobre la deuda.
            if (IsFullLiquidation)
            {
                string fullKey = GetAttemptKey(targetSale, rawPayments, changeLegs);
                targetSale.RoundingAdjustment = RoundingAdjustment;
                int realId = await _salesService.CompleteSaleAsync(
                    targetSale.Id, ResolvePreviewRate(), rawPayments,
                    RoundingAdjustment, _userSession?.CurrentUser?.Id, IsPendingPickup,
                    fullKey, ct, changeLegs);

                CompleteCheckoutSuccess(realId);
            }
            else
            {
                // Un solo POST atómico: el lote completo comparte la clave del intento y un
                // timeout no deja abonos parciales duplicados ni huérfanos.
                string batchKey = GetAttemptKey(targetSale, rawPayments);
                var confirmed = await AddPaymentsBatchAsync(targetSale, rawPayments, batchKey);
                CompleteBatchPaymentSuccess(confirmed);
            }
        }
        else
        {
            string cashKey = GetAttemptKey(targetSale, rawPayments, changeLegs);
            _sale.RoundingAdjustment = RoundingAdjustment;
            int realId = await _salesService.CompleteSaleAsync(
                _sale.Id, ResolvePreviewRate(), rawPayments,
                RoundingAdjustment, _userSession?.CurrentUser?.Id, IsPendingPickup,
                cashKey, ct, changeLegs);

            CompleteCheckoutSuccess(realId);
        }
    }

    /// <summary>
    /// Callback del modal de vuelto: cobra ANTES de cerrarlo. Devuelve null si el servidor
    /// confirmó; el texto exacto del rechazo (400/409/423/red) si no, para mostrarlo inline.
    /// </summary>
    private async Task<string?> SubmitChangeLegsAsync(
        SaleDto targetSale,
        List<SalePaymentDto> rawPayments,
        IReadOnlyList<ChangeLegRequestDto> legs)
    {
        try
        {
            await CompleteSaleWithLegsAsync(targetSale, rawPayments, legs);
            _changeFlowCompleted = true;
            return null;
        }
        catch (System.OperationCanceledException)
        {
            return "El proceso de cobro fue cancelado.";
        }
        catch (System.Net.Http.HttpRequestException ex)
        {
            // Resultado incierto: se conserva la clave para que el reintento reutilice el resultado.
            return $"No se pudo contactar al servidor: {ex.Message}. Intente nuevamente.";
        }
        catch (System.Exception ex)
        {
            if (ex is SaleCheckoutUnprocessableException or SalesReturnUnprocessableException)
            {
                if (await TryReconcileCheckoutAsync(targetSale))
                {
                    _changeFlowCompleted = true;
                    return null;
                }
            }

            if (ex is SaleCheckoutUnprocessableException or SalesReturnUnprocessableException
                || IsOperationalLockRejection(ex))
            {
                _attemptKey.Reset();
            }

            return ex.Message;
        }
    }

    private string GetAttemptKey(SaleDto targetSale, IReadOnlyList<SalePaymentDto> payments, IReadOnlyList<ChangeLegRequestDto>? changeLegs = null)
    {
        string signature = IdempotentAttemptSignature.Build(new
        {
            SaleId = targetSale.Id,
            Rate = ResolvePreviewRate(),
            Rounding = RoundingAdjustment,
            IsPendingPickup,
            IsCreditMode,
            IsOverrideMode,
            IsFullLiquidation,
            Payments = payments.Select(p => new
            {
                p.PaymentMethodId,
                p.Amount,
                p.AmountBsS,
                p.ReferenceNumber,
                p.CustomerCreditCurrency
            }),
            ChangeLegs = changeLegs?.Select(leg => new
            {
                leg.PaymentMethodId,
                leg.Amount,
                leg.ReferenceNumber
            }).ToList()
        });

        _attemptSignature = signature;
        return _attemptKey.GetOrCreate(signature);
    }

    private async Task<SaleDto> AddPaymentsBatchAsync(SaleDto targetSale, IReadOnlyList<SalePaymentDto> rawPayments, string idempotencyKey)
    {
        decimal rate = ResolvePreviewRate();
        var payments = rawPayments.Select(p => new AddPaymentRequestDto
        {
            PaymentMethodId = p.PaymentMethodId,
            CustomerCreditCurrency = p.CustomerCreditCurrency,
            AmountBsS = p.AmountBsS,
            AmountUSD = p.Amount,
            ExchangeRate = rate,
            ReferenceNumber = p.ReferenceNumber
        }).ToList();

        return await _salesService.AddPaymentsBatchToHoldSaleAsync(
            targetSale.Id,
            payments,
            idempotencyKey,
            _cts?.Token ?? default);
    }

    /// <summary>
    /// 22C-S1: only a returned server DTO (fresh commit or idempotent replay) confirms the batch.
    /// The key is rotated here and never on an uncertain timeout/network outcome.
    /// </summary>
    private void CompleteBatchPaymentSuccess(SaleDto confirmed)
    {
        System.ArgumentNullException.ThrowIfNull(confirmed);
        _attemptKey.Reset();
        _attemptSignature = null;
        WeakReferenceMessenger.Default.Unregister<CartUpdatedMessage>(this);
        _dialogService?.CloseCurrentModal(-1);
    }

    private void CompleteCheckoutSuccess(int invoiceNumber)
    {
        _attemptKey.Reset();
        _attemptSignature = null;
        WeakReferenceMessenger.Default.Unregister<CartUpdatedMessage>(this);
        _dialogService?.CloseCurrentModal(invoiceNumber);
    }

    private async Task HandleUncertainCheckoutAsync(SaleDto targetSale)
    {
        if (await TryReconcileCheckoutAsync(targetSale))
        {
            return;
        }

        ShowWarning("Cobro Interrumpido", RecoverableOperationMessage.ConnectionInterrupted);
    }

    /// <summary>
    /// Best-effort reconciliation after a timeout/422: if the server already committed the money
    /// operation, finish the exact success flow instead of asking the cashier to retry.
    /// </summary>
    private async Task<bool> TryReconcileCheckoutAsync(SaleDto targetSale)
    {
        try
        {
            if (IsExchangeMode && _lastExchangeRequest != null && _salesReturnService != null && _exchangeContext != null)
            {
                var returns = await _salesReturnService.GetReturnsForSaleAsync(_exchangeContext.OriginalSaleId);
                var match = returns
                    .Where(r => r.ResolutionType == SalesReturnResolutionType.MerchandiseExchange
                        && r.CreatedAtUtc >= _exchangeAttemptStartedUtc)
                    .OrderByDescending(r => r.Id)
                    .FirstOrDefault(r => Math.Abs(r.TotalReturnedBsS - _exchangeContext.TotalReturnedBsS) <= 0.01m);

                if (match != null)
                {
                    var full = await _salesReturnService.GetReturnByIdAsync(match.Id);
                    if (full != null)
                    {
                        CompleteExchangeClose(full);
                        return true;
                    }
                }

                return false;
            }

            // 22C-S1: an override partial batch is only proven by replaying it with its own key.
            // TotalPaidUSD can be raised by a concurrent terminal, so sale state must never be
            // inferred as this batch's success.
            if (IsOverrideMode && !IsFullLiquidation)
            {
                return false;
            }

            var sale = await _salesService.GetSaleAsync(targetSale.Id);

            if (string.Equals(sale.Status, "Completed", System.StringComparison.OrdinalIgnoreCase)
                && sale.InvoiceNumber is int invoiceNumber)
            {
                _attemptKey.Reset();
                _attemptSignature = null;
                WeakReferenceMessenger.Default.Send(new SaleCompletedNotificationMessage(invoiceNumber));
                WeakReferenceMessenger.Default.Unregister<CartUpdatedMessage>(this);
                _dialogService?.CloseCurrentModal(invoiceNumber);
                return true;
            }
        }
        catch
        {
            // The original uncertain outcome is reported to the operator; reconciliation never hides it.
        }

        return false;
    }

    /// <summary>
    /// Cierre a crédito: envía solo los pagos iniciales y el remanente queda financiado. El 403 de
    /// sobregiro se resuelve con el flujo de espera bloqueante y el token de un supervisor.
    /// </summary>
    private async Task FinalizeCreditSaleAsync(SaleDto targetSale, IReadOnlyList<SalePaymentDto> payments, string idempotencyKey)
    {
        try
        {
            int invoiceNumber = await _salesService.CompleteCreditSaleAsync(
                targetSale.Id,
                ResolvePreviewRate(),
                payments,
                _userSession?.CurrentUser?.Id,
                authorizationToken: null,
                idempotencyKey: idempotencyKey,
                cancellationToken: _cts?.Token ?? default);

            CloseAfterCreditSale(invoiceNumber);
        }
        catch (CreditOverLimitAuthorizationException ex)
        {
            await RunCreditOverLimitAuthorizationAsync(targetSale, payments, ex, idempotencyKey);
        }
    }

    private async Task RunCreditOverLimitAuthorizationAsync(
        SaleDto targetSale,
        IReadOnlyList<SalePaymentDto> payments,
        CreditOverLimitAuthorizationException overLimit,
        string idempotencyKey)
    {
        var dialogService = _dialogService;
        if (dialogService == null)
        {
            return;
        }

        int? authorizedInvoice = null;
        AuthorizationWaitResult? result;
        try
        {
            result = await dialogService.ShowAuthorizationWaitAsync(overLimit.Context, async token =>
            {
                // Misma clave del intento original: el replay tras el 403 no vuelve a consumir la
                // aprobación ni crea una segunda venta a crédito.
                authorizedInvoice = await _salesService.CompleteCreditSaleAsync(
                    targetSale.Id,
                    ResolvePreviewRate(),
                    payments,
                    _userSession?.CurrentUser?.Id,
                    authorizationToken: token,
                    idempotencyKey: idempotencyKey,
                    cancellationToken: _cts?.Token ?? default);
            });
        }
        catch (System.Exception ex)
        {
            ShowError("Autorización", $"No se pudo iniciar la autorización remota: {ex.Message}");
            return;
        }

        if (result?.Outcome == AuthorizationWaitOutcome.Granted && authorizedInvoice.HasValue)
        {
            CloseAfterCreditSale(authorizedInvoice.Value);
            return;
        }

        switch (result?.Outcome)
        {
            case AuthorizationWaitOutcome.Rejected:
                ShowError("Autorización", string.IsNullOrWhiteSpace(result.RejectionReason)
                    ? AuthorizationWaitViewModel.RejectedMessage
                    : $"{AuthorizationWaitViewModel.RejectedMessage} {result.RejectionReason}");
                break;

            case AuthorizationWaitOutcome.Expired:
                ShowWarning("Autorización", AuthorizationWaitViewModel.ExpiredMessage);
                break;

            case AuthorizationWaitOutcome.Failed:
                ShowError("Autorización", string.IsNullOrWhiteSpace(result.Message)
                    ? "No se pudo iniciar la autorización remota."
                    : result.Message);
                break;

            case AuthorizationWaitOutcome.Granted:
                // La aprobación sin comprobante de cierre no puede dejar el POS en silencio.
                ShowWarning("Autorización", "La autorización fue concedida, pero la venta no se completó. Intente nuevamente.");
                break;
        }
    }

    private void CloseAfterCreditSale(int invoiceNumber)
    {
        _attemptKey.Reset();
        _attemptSignature = null;
        WeakReferenceMessenger.Default.Unregister<CartUpdatedMessage>(this);
        _dialogService?.CloseCurrentModal(invoiceNumber);
    }
}
