using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// S7: estado puro del modal de distribución de vuelto (multi-leg). Filtra los métodos activos
/// habilitados para vueltos (<c>AllowForChange</c>) según la regla de moneda del cobro, pre-carga
/// el remanente en la moneda del método elegido y valida monto, referencia y sobre-asignación sin
/// depender de WPF.
/// </summary>
public partial class ChangeDistributionViewModel : ObservableObject
{
    public const string LocalCurrency = "VES";
    public const string UsdCurrency = "USD";
    public const decimal ExactToleranceBsS = 0.01m;
    public const decimal ExactToleranceUsd = 0.01m;
    public const decimal DefaultCashBsSSettlementToleranceBsS = 1.00m;
    public const decimal DefaultToleranceBsS = 1.00m;

    public ChangeDistributionViewModel(
        IEnumerable<PaymentMethodDto> availableMethods,
        decimal totalChangeBsS,
        decimal totalChangeUsd,
        decimal exchangeRate,
        bool paymentsAreBsSOnly,
        decimal cashBsSSettlementToleranceBsS = DefaultCashBsSSettlementToleranceBsS,
        decimal? changeShortfallToleranceBsS = null,
        decimal? changeOverpaymentToleranceBsS = null)
    {
        ArgumentNullException.ThrowIfNull(availableMethods);

        PaymentsAreBsSOnly = paymentsAreBsSOnly;
        ExchangeRate = exchangeRate > 0m ? exchangeRate : 1m;
        CashBsSSettlementToleranceBsS = Math.Max(0m, cashBsSSettlementToleranceBsS);
        ChangeShortfallToleranceBsS = Math.Max(0m, changeShortfallToleranceBsS ?? cashBsSSettlementToleranceBsS);
        ChangeOverpaymentToleranceBsS = Math.Max(0m, changeOverpaymentToleranceBsS ?? DefaultToleranceBsS);
        TotalChangeBsS = PricingCalculator.RoundToDigital(Math.Max(0m, totalChangeBsS));
        TotalChangeUsd = totalChangeUsd > 0m
            ? PricingCalculator.RoundToDigital(totalChangeUsd)
            : PricingCalculator.ToUSD(TotalChangeBsS, ExchangeRate);

        foreach (var method in availableMethods)
        {
            // S8: only active methods enabled to hand out change. The cash-operations lock is
            // applied upstream by CheckoutViewModel.SelectablePaymentMethods, not duplicated here.
            if (method is null || !method.IsActive || method.IsDeleted || !method.AllowForChange)
            {
                continue;
            }

            string currency = ResolveMethodCurrencyCode(method);
            bool allowed = paymentsAreBsSOnly
                ? IsLocalCurrencyCode(currency)
                : IsLocalCurrencyCode(currency) || IsUsdCurrencyCode(currency);
            if (allowed)
            {
                Methods.Add(method);
            }
        }

        if (Methods.Count > 0)
        {
            SelectedMethod = Methods[0];
        }
    }

    public ObservableCollection<PaymentMethodDto> Methods { get; } = new();

    public ObservableCollection<ChangeLegItem> Legs { get; } = new();

    public decimal TotalChangeBsS { get; }

    public decimal TotalChangeUsd { get; }

    public decimal ExchangeRate { get; }

    public bool PaymentsAreBsSOnly { get; }

    public bool HasNoAvailableMethods => Methods.Count == 0;

    public decimal CashBsSSettlementToleranceBsS { get; }

    public decimal ChangeShortfallToleranceBsS { get; }

    public decimal ChangeOverpaymentToleranceBsS { get; }

    public decimal ToleranceBsS => ExactToleranceBsS;

    public bool LegsAreOnlyPhysicalBsSCash => Legs.Count > 0
        && Legs.All(leg => leg.IsCash && IsLocalCurrencyCode(leg.CurrencyCode));

    public bool HasUsdLeg => Legs.Any(leg => IsUsdCurrencyCode(leg.CurrencyCode));

    public decimal AllowedShortfallBsS => ChangeShortfallToleranceBsS;

    public decimal DiffBsS => PricingCalculator.RoundToDigital(AssignedBsS - TotalChangeBsS);

    public bool HasToleranceNotice => Legs.Count > 0 && Math.Abs(DiffBsS) >= 0.005m;

    public bool IsToleranceNoticeError => HasToleranceNotice
        && ((DiffBsS < 0m && Math.Abs(DiffBsS) > ChangeShortfallToleranceBsS)
            || (DiffBsS > 0m && DiffBsS > ChangeOverpaymentToleranceBsS));

    public string ToleranceNoticeText
    {
        get
        {
            if (!HasToleranceNotice)
            {
                return string.Empty;
            }

            if (DiffBsS < 0m)
            {
                decimal shortfall = Math.Abs(DiffBsS);
                return shortfall <= ChangeShortfallToleranceBsS
                    ? $"Vuelto faltante tomado como excedente: +{CurrencyDisplay.FormatSecondary(shortfall)}"
                    : $"Vuelto faltante fuera de tolerancia (máximo {CurrencyDisplay.FormatSecondary(ChangeShortfallToleranceBsS)}).";
            }

            return DiffBsS <= ChangeOverpaymentToleranceBsS
                ? $"Sobre-vuelto dentro de tolerancia: -{CurrencyDisplay.FormatSecondary(DiffBsS)}"
                : $"Sobre-vuelto fuera de tolerancia (máximo {CurrencyDisplay.FormatSecondary(ChangeOverpaymentToleranceBsS)}).";
        }
    }

    public decimal AssignedBsS => PricingCalculator.RoundToDigital(Legs.Sum(leg => leg.AmountBsS));

    public decimal AssignedUsd => PricingCalculator.RoundToDigital(Legs.Sum(leg => leg.AmountUsd));

    public decimal RemainingBsS => PricingCalculator.RoundToDigital(TotalChangeBsS - AssignedBsS);

    public decimal RemainingUsd => PricingCalculator.ToUSD(Math.Max(0m, RemainingBsS), ExchangeRate);

    public string TotalChangeBsSDisplay => CurrencyDisplay.FormatSecondary(TotalChangeBsS);

    public string TotalChangeUsdDisplay => CurrencyDisplay.FormatPrimary(TotalChangeUsd);

    public string AssignedBsSDisplay => CurrencyDisplay.FormatSecondary(AssignedBsS);

    public string AssignedUsdDisplay => CurrencyDisplay.FormatPrimary(AssignedUsd);

    public string RemainingBsSDisplay => CurrencyDisplay.FormatSecondary(Math.Max(0m, RemainingBsS));

    public string RemainingUsdDisplay => CurrencyDisplay.FormatPrimary(RemainingUsd);

    public bool HasAssignedAmount => AssignedBsS > 0m;

    public double CoverageProgressPercent => TotalChangeBsS <= 0m
        ? (Legs.Count > 0 ? 100d : 0d)
        : Math.Clamp((double)(AssignedBsS / TotalChangeBsS) * 100d, 0d, 100d);

    /// <summary>Estado visual semántico del restante: Pending (ámbar), Covered (esmeralda) u Over (rojo).</summary>
    public string CoverageState
    {
        get
        {
            if (DiffBsS > ChangeOverpaymentToleranceBsS)
            {
                return "Over";
            }

            if ((TotalChangeBsS <= 0m || Legs.Count > 0)
                && DiffBsS >= -ChangeShortfallToleranceBsS
                && DiffBsS <= ChangeOverpaymentToleranceBsS)
            {
                return "Covered";
            }

            return "Pending";
        }
    }

    private PaymentMethodDto? _selectedMethod;
    public PaymentMethodDto? SelectedMethod
    {
        get => _selectedMethod;
        set
        {
            if (SetProperty(ref _selectedMethod, value))
            {
                ReferenceText = string.Empty;
                NotifySelectionChanged();
                PrefillAmountFromRemaining();
            }
        }
    }

    private string _amountText = "0.00";
    public string AmountText
    {
        get => _amountText;
        set
        {
            if (SetProperty(ref _amountText, value))
            {
                ClearSubmitError();
                NotifyAmountChanged();
            }
        }
    }

    private string _referenceText = string.Empty;
    public string ReferenceText
    {
        get => _referenceText;
        set
        {
            if (SetProperty(ref _referenceText, value))
            {
                OnPropertyChanged(nameof(ReferenceValidationMessage));
                OnPropertyChanged(nameof(ValidationMessage));
                OnPropertyChanged(nameof(ShowReferenceValidationMessage));
                OnPropertyChanged(nameof(CanAddLeg));
                AddLegCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsReferenceRequired => SelectedMethod?.RequiresReference == true;

    public string ReferencePlaceholder => IsReferenceRequired
        ? "N° de referencia (obligatorio)"
        : "Referencia (opcional)";

    public string SelectedMethodCurrencySymbol => IsUsdMethod(SelectedMethod) ? "$" : "Bs.S";

    public string? ReferenceValidationMessage =>
        CreditPaymentReferencePolicy.ValidationMessage(SelectedMethod, ReferenceText);

    public string? AmountValidationMessage
    {
        get
        {
            var method = SelectedMethod;
            if (method == null)
            {
                return "Seleccione un método de pago.";
            }

            if (!IsSelectedMethodAllowed(method))
            {
                return "El método de pago seleccionado no está permitido para este vuelto.";
            }

            if (string.IsNullOrWhiteSpace(AmountText) || !DesktopMoneyParser.TryParse(AmountText, out decimal parsed))
            {
                return "Ingrese un monto válido.";
            }

            if (parsed <= 0m)
            {
                return "Ingrese un monto mayor a cero.";
            }

            decimal amount = PricingCalculator.RoundToDigital(parsed);
            if (amount <= 0m)
            {
                return "Ingrese un monto mayor a cero.";
            }

            decimal candidateBsS = ConvertMethodAmountToBsS(amount, method);
            decimal candidateUsd = ConvertMethodAmountToUsd(amount, candidateBsS, method);
            if (candidateBsS <= 0m || candidateUsd <= 0m)
            {
                return "Ingrese un monto mayor a cero.";
            }

            decimal overToleranceBsS = Math.Max(0m, ChangeOverpaymentToleranceBsS);
            if (IsUsdMethod(method))
            {
                decimal maxUsdAllowed = TotalChangeUsd + Math.Max(ExactToleranceUsd, PricingCalculator.ToUSD(overToleranceBsS, ExchangeRate));
                if (AssignedUsd + candidateUsd > maxUsdAllowed + 0.005m)
                {
                    return "El monto excede el vuelto restante.";
                }
            }
            else if (AssignedBsS + candidateBsS > TotalChangeBsS + overToleranceBsS + 0.005m)
            {
                return "El monto excede el vuelto restante.";
            }

            return null;
        }
    }

    public string? ValidationMessage => AmountValidationMessage ?? ReferenceValidationMessage;

    public bool ShowAmountValidationMessage => !CanConfirm && !string.IsNullOrWhiteSpace(AmountValidationMessage);

    public bool ShowReferenceValidationMessage => !string.IsNullOrWhiteSpace(ReferenceValidationMessage);

    public bool CanAddLeg => !IsSubmitting
        && SelectedMethod != null
        && AmountValidationMessage == null
        && ReferenceValidationMessage == null;

    public bool CanConfirm
    {
        get
        {
            // S8: without an enabled method there is nothing to hand the change out with.
            if (IsSubmitting || HasNoAvailableMethods)
            {
                return false;
            }

            if (TotalChangeBsS > 0m && Legs.Count == 0)
            {
                return false;
            }

            return DiffBsS >= -ChangeShortfallToleranceBsS
                && DiffBsS <= ChangeOverpaymentToleranceBsS;
        }
    }

    public IReadOnlyList<ChangeLegRequestDto> BuildRequestLegs()
        => Legs.Select(leg => leg.ToRequest()).ToList();

    public IReadOnlyList<ChangeLegRequestDto>? Result { get; private set; }

    public event EventHandler<bool>? RequestClose;

    /// <summary>
    /// Cobro asíncrono ejecutado ANTES de cerrar el modal. Devuelve null si el servidor confirmó
    /// y el texto exacto del error si lo rechazó (400/409/423/red); en ese caso el modal sigue
    /// abierto con los tramos intactos. Sin callback, Confirmar cierra directamente (legado).
    /// </summary>
    public Func<IReadOnlyList<ChangeLegRequestDto>, System.Threading.Tasks.Task<string?>>? SubmitAsync { get; set; }

    private bool _isSubmitting;
    public bool IsSubmitting
    {
        get => _isSubmitting;
        private set
        {
            if (SetProperty(ref _isSubmitting, value))
            {
                OnPropertyChanged(nameof(IsEditable));
                OnPropertyChanged(nameof(ConfirmButtonText));
                OnPropertyChanged(nameof(CanConfirm));
                OnPropertyChanged(nameof(CanAddLeg));
                AddLegCommand.NotifyCanExecuteChanged();
                ConfirmCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private string? _submitErrorMessage;
    public string? SubmitErrorMessage
    {
        get => _submitErrorMessage;
        private set
        {
            if (SetProperty(ref _submitErrorMessage, value))
            {
                OnPropertyChanged(nameof(HasSubmitError));
            }
        }
    }

    public bool HasSubmitError => !string.IsNullOrWhiteSpace(SubmitErrorMessage);

    public bool IsEditable => !IsSubmitting;

    public string ConfirmButtonText => IsSubmitting ? "Procesando cobro…" : "Confirmar vuelto y finalizar";

    private void ClearSubmitError() => SubmitErrorMessage = null;

    [RelayCommand(CanExecute = nameof(CanAddLeg))]
    private void AddLeg()
    {
        var method = SelectedMethod;
        if (!CanAddLeg || method == null)
        {
            return;
        }

        if (!DesktopMoneyParser.TryParse(AmountText, out decimal parsed))
        {
            return;
        }

        decimal amount = PricingCalculator.RoundToDigital(parsed);
        if (amount <= 0m)
        {
            return;
        }

        ClearSubmitError();
        string currencyCode = ResolveMethodCurrencyCode(method);
        decimal amountBsS = ConvertMethodAmountToBsS(amount, method);
        decimal amountUsd = ConvertMethodAmountToUsd(amount, amountBsS, method);
        string? reference = PaymentReferenceRules.Normalize(ReferenceText);

        Legs.Add(new ChangeLegItem(
            method.Id,
            method.Name,
            currencyCode,
            amount,
            amountBsS,
            amountUsd,
            method.IsCash,
            reference));

        ReferenceText = string.Empty;
        PrefillAmountFromRemaining();
        NotifyLegsChanged();
    }

    [RelayCommand]
    private void RemoveLeg(ChangeLegItem? leg)
    {
        if (IsSubmitting || leg == null || !Legs.Remove(leg))
        {
            return;
        }

        ClearSubmitError();

        PrefillAmountFromRemaining();
        NotifyLegsChanged();
    }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private async System.Threading.Tasks.Task ConfirmAsync()
    {
        if (!CanConfirm)
        {
            return;
        }

        var legs = BuildRequestLegs();
        if (SubmitAsync != null)
        {
            ClearSubmitError();
            IsSubmitting = true;
            try
            {
                string? error = await SubmitAsync(legs);
                if (!string.IsNullOrWhiteSpace(error))
                {
                    SubmitErrorMessage = error;
                    return;
                }
            }
            catch (Exception ex)
            {
                SubmitErrorMessage = ex.Message;
                return;
            }
            finally
            {
                IsSubmitting = false;
            }
        }

        Result = legs;
        RequestClose?.Invoke(this, true);
    }

    private void PrefillAmountFromRemaining()
    {
        if (SelectedMethod == null)
        {
            return;
        }

        decimal remaining = Math.Max(0m, RemainingBsS);
        decimal amount = IsUsdMethod(SelectedMethod)
            ? PricingCalculator.ToUSD(remaining, ExchangeRate)
            : PricingCalculator.RoundToDigital(remaining);
        AmountText = CurrencyDisplay.Number(amount, 2);
    }

    private bool IsSelectedMethodAllowed(PaymentMethodDto method)
        => Methods.Any(m => ReferenceEquals(m, method) || m.Id == method.Id);

    private decimal ConvertMethodAmountToBsS(decimal amount, PaymentMethodDto method)
        => IsUsdMethod(method)
            ? PricingCalculator.ToBsS(amount, ExchangeRate)
            : PricingCalculator.RoundToDigital(amount);

    private decimal ConvertMethodAmountToUsd(decimal amount, decimal amountBsS, PaymentMethodDto method)
        => IsUsdMethod(method)
            ? PricingCalculator.RoundToDigital(amount)
            : PricingCalculator.ToUSD(amountBsS, ExchangeRate);

    private void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(IsReferenceRequired));
        OnPropertyChanged(nameof(ReferencePlaceholder));
        OnPropertyChanged(nameof(SelectedMethodCurrencySymbol));
        OnPropertyChanged(nameof(ReferenceValidationMessage));
        OnPropertyChanged(nameof(AmountValidationMessage));
        OnPropertyChanged(nameof(ValidationMessage));
        OnPropertyChanged(nameof(ShowAmountValidationMessage));
        OnPropertyChanged(nameof(ShowReferenceValidationMessage));
        OnPropertyChanged(nameof(CanAddLeg));
        OnPropertyChanged(nameof(CanConfirm));
        AddLegCommand.NotifyCanExecuteChanged();
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    private void NotifyAmountChanged()
    {
        OnPropertyChanged(nameof(AmountValidationMessage));
        OnPropertyChanged(nameof(ValidationMessage));
        OnPropertyChanged(nameof(ShowAmountValidationMessage));
        OnPropertyChanged(nameof(CanAddLeg));
        OnPropertyChanged(nameof(CanConfirm));
        AddLegCommand.NotifyCanExecuteChanged();
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    private void NotifyLegsChanged()
    {
        OnPropertyChanged(nameof(LegsAreOnlyPhysicalBsSCash));
        OnPropertyChanged(nameof(HasUsdLeg));
        OnPropertyChanged(nameof(AllowedShortfallBsS));
        OnPropertyChanged(nameof(DiffBsS));
        OnPropertyChanged(nameof(HasToleranceNotice));
        OnPropertyChanged(nameof(IsToleranceNoticeError));
        OnPropertyChanged(nameof(ToleranceNoticeText));
        OnPropertyChanged(nameof(AssignedBsS));
        OnPropertyChanged(nameof(AssignedUsd));
        OnPropertyChanged(nameof(AssignedBsSDisplay));
        OnPropertyChanged(nameof(AssignedUsdDisplay));
        OnPropertyChanged(nameof(RemainingBsS));
        OnPropertyChanged(nameof(RemainingUsd));
        OnPropertyChanged(nameof(RemainingBsSDisplay));
        OnPropertyChanged(nameof(RemainingUsdDisplay));
        OnPropertyChanged(nameof(HasAssignedAmount));
        OnPropertyChanged(nameof(CoverageProgressPercent));
        OnPropertyChanged(nameof(CoverageState));
        OnPropertyChanged(nameof(AmountValidationMessage));
        OnPropertyChanged(nameof(ValidationMessage));
        OnPropertyChanged(nameof(ShowAmountValidationMessage));
        OnPropertyChanged(nameof(CanAddLeg));
        OnPropertyChanged(nameof(CanConfirm));
        AddLegCommand.NotifyCanExecuteChanged();
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    private static bool IsUsdMethod(PaymentMethodDto? method)
        => IsUsdCurrencyCode(ResolveMethodCurrencyCode(method));

    /// <summary>El modal se abre siempre que exista vuelto por entregar, incluso en moneda local.</summary>
    public static bool ShouldOpenChangeDistributionModal(bool autoBsSChangeEnabled, bool paymentsAreBsSOnly)
        => true;

    /// <summary>
    /// Moneda del método: usa la almacenada cuando es ISO válido (misma prioridad que el backend)
    /// y cae a la regla histórica por nombre (contiene "USD") sólo para filas legadas.
    /// </summary>
    public static string ResolveMethodCurrencyCode(PaymentMethodDto? method, string? fallbackName = null)
    {
        string name = !string.IsNullOrWhiteSpace(method?.Name) ? method!.Name : fallbackName ?? string.Empty;
        return NormalizeCurrencyCode(method?.Currency, name);
    }

    public static string NormalizeCurrencyCode(string? currency, string? fallbackName = null)
    {
        string? iso = CurrencyCodeNormalizer.NormalizeToIso(currency);
        if (iso is not null)
        {
            return iso;
        }

        return !string.IsNullOrWhiteSpace(fallbackName)
            && fallbackName.Contains(UsdCurrency, StringComparison.OrdinalIgnoreCase)
            ? UsdCurrency
            : LocalCurrency;
    }

    public static bool IsLocalCurrencyCode(string? currency)
        => string.Equals(NormalizeCurrencyCode(currency), LocalCurrency, StringComparison.Ordinal);

    public static bool IsUsdCurrencyCode(string? currency)
        => string.Equals(NormalizeCurrencyCode(currency), UsdCurrency, StringComparison.Ordinal);
}

/// <summary>Una pata de vuelto agregada por el operador; conserva el monto en la moneda del método.</summary>
public sealed class ChangeLegItem
{
    public ChangeLegItem(
        int paymentMethodId,
        string methodName,
        string currencyCode,
        decimal amount,
        decimal amountBsS,
        decimal amountUsd,
        bool isCash,
        string? referenceNumber)
    {
        PaymentMethodId = paymentMethodId;
        MethodName = methodName;
        CurrencyCode = currencyCode;
        Amount = amount;
        AmountBsS = amountBsS;
        AmountUsd = amountUsd;
        IsCash = isCash;
        ReferenceNumber = referenceNumber;
    }

    public int PaymentMethodId { get; }
    public string MethodName { get; }
    public string CurrencyCode { get; }
    public decimal Amount { get; }
    public decimal AmountBsS { get; }
    public decimal AmountUsd { get; }
    public bool IsCash { get; }
    public string? ReferenceNumber { get; }

    public bool IsUsd => string.Equals(CurrencyCode, ChangeDistributionViewModel.UsdCurrency, StringComparison.Ordinal);

    public string AmountDisplay => IsUsd
        ? CurrencyDisplay.FormatPrimary(Amount)
        : CurrencyDisplay.FormatSecondary(Amount);

    public string MethodTypeLabel => IsCash ? "Efectivo" : "Electrónico";

    public bool HasReference => !string.IsNullOrWhiteSpace(ReferenceNumber);

    public string ReferenceDisplay => HasReference ? $"Ref: {ReferenceNumber}" : string.Empty;

    public ChangeLegRequestDto ToRequest() => new()
    {
        PaymentMethodId = PaymentMethodId,
        Amount = Amount,
        ReferenceNumber = ReferenceNumber
    };
}
