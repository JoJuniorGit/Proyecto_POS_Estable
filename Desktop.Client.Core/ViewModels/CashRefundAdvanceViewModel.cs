using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public partial class CashRefundAdvanceViewModel : ObservableObject
{
    private readonly ICustomerCreditClientService _customerCreditService;
    private readonly IPaymentService _paymentService;
    private readonly IDialogService _dialogService;
    private readonly UserSession? _userSession;
    private readonly IdempotentAttemptKey _refundAttempt = new();
    private List<PaymentMethodDto> _cashMethods = new();

    public event EventHandler<bool>? RequestClose;

    public CashRefundAdvanceViewModel(
        ICustomerCreditClientService customerCreditService,
        IPaymentService paymentService,
        IDialogService dialogService,
        UserSession? userSession,
        CustomerCreditDetailDto detail,
        string? initialCurrency = null)
    {
        _customerCreditService = customerCreditService ?? throw new ArgumentNullException(nameof(customerCreditService));
        _paymentService = paymentService ?? throw new ArgumentNullException(nameof(paymentService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _userSession = userSession;
        Detail = detail ?? throw new ArgumentNullException(nameof(detail));

        if (detail.IsDual)
        {
            CurrencyOptions.Add(new AdvanceCurrencyChoice(
                detail.LocalCurrencyCode,
                $"Bolsillo Local ({detail.LocalCurrencySymbol})",
                IsPrimaryPocket: false));
            CurrencyOptions.Add(new AdvanceCurrencyChoice(
                detail.PrimaryCurrencyCode,
                $"Bolsillo USD ({detail.PrimaryCurrencySymbol})",
                IsPrimaryPocket: true));
        }
        else
        {
            // En single, BalanceUsd solo lleva el bolsillo USD; una moneda única distinta (p. ej. COP)
            // se persiste en BalanceLocal.
            bool isUsdPocket = string.Equals(detail.PrimaryCurrencyCode, "USD", StringComparison.OrdinalIgnoreCase);
            string label = string.Equals(detail.PrimaryCurrencyCode, detail.PrimaryCurrencySymbol, StringComparison.OrdinalIgnoreCase)
                ? detail.PrimaryCurrencyCode
                : $"{detail.PrimaryCurrencyCode} ({detail.PrimaryCurrencySymbol})";
            CurrencyOptions.Add(new AdvanceCurrencyChoice(detail.PrimaryCurrencyCode, label, isUsdPocket));
        }

        var preferred = CurrencyOptions.FirstOrDefault(c =>
            !string.IsNullOrWhiteSpace(initialCurrency)
            && string.Equals(c.Code, initialCurrency.Trim(), StringComparison.OrdinalIgnoreCase));

        SelectedCurrency = preferred ?? CurrencyOptions[0];
    }

    public CustomerCreditDetailDto Detail { get; }
    public ObservableCollection<AdvanceCurrencyChoice> CurrencyOptions { get; } = new();
    public ObservableCollection<PaymentMethodDto> FilteredCashMethods { get; } = new();

    [ObservableProperty] private AdvanceCurrencyChoice? _selectedCurrency;
    [ObservableProperty] private PaymentMethodDto? _selectedCashMethod;
    [ObservableProperty] private string _reference = string.Empty;
    [ObservableProperty] private string _amountText = string.Empty;
    [ObservableProperty] private string _reason = string.Empty;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isSubmitting;
    [ObservableProperty] private string? _errorMessage;

    public RefundCustomerAdvanceResultDto? Result { get; private set; }

    public bool IsAdminUser => _userSession?.IsAdmin == true;
    public bool RequiresReference => SelectedCashMethod?.RequiresReference == true;
    public string ReferenceLabel => RequiresReference ? "Referencia *" : "Referencia (opcional)";
    public string ReferencePlaceholder => RequiresReference
        ? "N° de referencia requerido (mín. 5)"
        : "N° de comprobante (opcional)";
    public string? ReferenceValidationMessage => CreditPaymentReferencePolicy.ValidationMessage(SelectedCashMethod, Reference);
    public string? ReferenceNumber => PaymentReferenceRules.Normalize(Reference);
    public decimal ParsedAmount => ParseAmount(AmountText);

    public decimal AvailablePocketBalance => SelectedCurrency?.IsPrimaryPocket == true
        ? Detail.BalanceUsd
        : Detail.BalanceLocal;

    public string CurrencySymbol => SelectedCurrency?.IsPrimaryPocket == true
        ? Detail.PrimaryCurrencySymbol
        : Detail.LocalCurrencySymbol;

    public string AvailablePocketDisplay => $"{CurrencySymbol} {CurrencyDisplay.Number(AvailablePocketBalance)}";

    public decimal RemainingPocketBalance => AvailablePocketBalance - ParsedAmount;

    public string AmountPillState =>
        ParsedAmount == 0m ? "Neutral"
        : ParsedAmount > AvailablePocketBalance + 0.001m ? "Exceeds"
        : "Valid";

    public string AmountPillDisplay => ParsedAmount == 0m
        ? "− 0,00 →"
        : $"− {CurrencySymbol} {CurrencyDisplay.Number(ParsedAmount)} →";

    public string RemainingPocketDisplay => $"{CurrencySymbol} {CurrencyDisplay.Number(RemainingPocketBalance)}";

    public string RemainingPocketState => RemainingPocketBalance < -0.001m ? "Exceeds" : "Valid";

    public string ReasonLengthHint
    {
        get
        {
            int length = Reason.Trim().Length;
            return length >= 5 ? $"✓ {length} caracteres" : $"{length} / 5 mín.";
        }
    }

    public string ReasonHintState
    {
        get
        {
            int length = Reason.Trim().Length;
            return length == 0 ? "Empty" : length < 5 ? "BelowMinimum" : "Valid";
        }
    }

    public string FooterStatusState =>
        !string.IsNullOrWhiteSpace(ErrorMessage) || ParsedAmount > AvailablePocketBalance + 0.001m
            ? "Error"
            : CanConfirm ? "Ready" : "Guide";

    public string FooterStatusText
    {
        get
        {
            if (FooterStatusState == "Error")
            {
                return !string.IsNullOrWhiteSpace(ErrorMessage)
                    ? ErrorMessage!
                    : ValidationMessage ?? string.Empty;
            }

            if (FooterStatusState == "Ready")
            {
                return "Listo para confirmar egreso";
            }

            return ParsedAmount <= 0m
                ? "Ingrese un monto mayor a cero y el motivo."
                : ValidationMessage ?? string.Empty;
        }
    }

    public string AuthorizationNotice => IsAdminUser
        ? "Como Administrador autenticado, la devolución se aprobará de inmediato al confirmar."
        : "Política de seguridad: los retiros de efectivo requieren aprobación remota en tiempo real de un Administrador.";

    public string? ValidationMessage
    {
        get
        {
            if (SelectedCurrency == null) return "Seleccione el bolsillo de moneda.";
            if (AvailablePocketBalance <= 0m) return "Este bolsillo no tiene saldo disponible para devolver.";
            if (SelectedCashMethod == null) return "Seleccione la caja/método físico en efectivo para el egreso.";
            if (ParsedAmount <= 0m) return "Ingrese el monto a devolver (mayor a cero).";
            if (ParsedAmount > AvailablePocketBalance + 0.001m)
                return $"El retiro supera el saldo disponible ({AvailablePocketDisplay}).";
            if (string.IsNullOrWhiteSpace(Reason) || Reason.Trim().Length < 5)
                return "Ingrese un motivo obligatorio (mínimo 5 caracteres).";
            if (ReferenceValidationMessage is { } referenceError)
                return referenceError;
            return null;
        }
    }

    public bool CanConfirm => !IsSubmitting && ValidationMessage == null;

    public async Task InitializeAsync()
    {
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            // S9/S17: only physical methods enabled for refunds; this flow has no access to the
            // cash-operations lock state, so nothing else is composed here.
            _cashMethods = (await _paymentService.GetActiveMethodsAsync())
                .Where(m => m.IsActive && m.IsCash && m.AllowForRefund)
                .ToList();
            RebuildCashMethods();
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Error cargando métodos de efectivo: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
            NotifyDerived();
        }
    }

    partial void OnSelectedCurrencyChanged(AdvanceCurrencyChoice? value)
    {
        ClearReferenceAndError();
        RebuildCashMethods();
        NotifyDerived();
    }

    partial void OnSelectedCashMethodChanged(PaymentMethodDto? value)
    {
        ClearReferenceAndError();
        NotifyDerived();
    }

    partial void OnReferenceChanged(string value)
    {
        if (!string.IsNullOrEmpty(ErrorMessage))
        {
            ErrorMessage = null;
        }
        NotifyDerived();
    }

    partial void OnAmountTextChanged(string value) => NotifyDerived();
    partial void OnReasonChanged(string value) => NotifyDerived();
    partial void OnIsSubmittingChanged(bool value) => NotifyDerived();

    private void ClearReferenceAndError()
    {
        if (!string.IsNullOrEmpty(Reference))
        {
            Reference = string.Empty;
        }
        if (!string.IsNullOrEmpty(ErrorMessage))
        {
            ErrorMessage = null;
        }
    }

    partial void OnErrorMessageChanged(string? value)
    {
        OnPropertyChanged(nameof(FooterStatusState));
        OnPropertyChanged(nameof(FooterStatusText));
    }

    [RelayCommand]
    private void FillFullPocketBalance()
    {
        AmountText = AvailablePocketBalance > 0m
            ? CurrencyDisplay.Number(AvailablePocketBalance)
            : string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private async Task ConfirmAsync()
    {
        if (IsSubmitting) return;
        var error = ValidationMessage;
        if (!string.IsNullOrWhiteSpace(error))
        {
            ErrorMessage = error;
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        var amount = Math.Round(ParsedAmount, 2, MidpointRounding.AwayFromZero);
        var reason = Reason.Trim();
        string? reference = PaymentReferenceRules.Normalize(Reference);
        var signature = IdempotentAttemptSignature.Build(new
        {
            Detail.CustomerId,
            Currency = SelectedCurrency!.Code,
            Amount = amount,
            DispensedCashPaymentMethodId = SelectedCashMethod!.Id,
            Reason = reason,
            ReferenceNumber = reference
        });
        var request = new RefundCustomerAdvanceRequest
        {
            Currency = SelectedCurrency!.Code,
            Amount = amount,
            DispensedCashPaymentMethodId = SelectedCashMethod!.Id,
            Reason = reason,
            ReferenceNumber = reference,
            IdempotencyKey = _refundAttempt.GetOrCreate(signature)
        };

        try
        {
            Result = await _customerCreditService.RefundAdvanceCashAsync(Detail.CustomerId, request);
            _refundAttempt.Reset();
            RequestClose?.Invoke(this, true);
        }
        catch (CustomerAdvanceRefundAuthorizationException authEx)
        {
            await RequestAdminAuthorizationAndRetryAsync(request, authEx);
        }
        catch (Exception ex)
        {
            _refundAttempt.ResetIfConfirmedRejection(ex);
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private async Task RequestAdminAuthorizationAndRetryAsync(
        RefundCustomerAdvanceRequest request,
        CustomerAdvanceRefundAuthorizationException authEx)
    {
        var context = new CustomerAdvanceRefundAuthorizationRequestContext
        {
            CustomerId = Detail.CustomerId,
            CustomerName = Detail.CustomerName,
            Currency = authEx.Currency,
            Amount = authEx.Amount,
            Terminal = Environment.MachineName
        };

        RefundCustomerAdvanceResultDto? authorizedResult = null;
        AuthorizationWaitResult? waitResult;
        try
        {
            waitResult = await _dialogService.ShowAuthorizationWaitAsync(context, async token =>
            {
                authorizedResult = await _customerCreditService.RefundAdvanceCashAsync(
                    Detail.CustomerId,
                    request,
                    authorizationToken: token);
            });
        }
        catch (Exception ex)
        {
            _refundAttempt.ResetIfConfirmedRejection(ex);
            ErrorMessage = $"No se pudo solicitar autorización de Administrador: {ex.Message}";
            return;
        }

        if (waitResult?.Outcome == AuthorizationWaitOutcome.Granted && authorizedResult != null)
        {
            _refundAttempt.Reset();
            Result = authorizedResult;
            RequestClose?.Invoke(this, true);
            return;
        }

        ErrorMessage = waitResult?.Outcome switch
        {
            AuthorizationWaitOutcome.Rejected => string.IsNullOrWhiteSpace(waitResult.RejectionReason)
                ? AuthorizationWaitViewModel.RejectedMessage
                : $"{AuthorizationWaitViewModel.RejectedMessage} {waitResult.RejectionReason}",
            AuthorizationWaitOutcome.Expired => AuthorizationWaitViewModel.ExpiredMessage,
            AuthorizationWaitOutcome.Failed => waitResult.Message ?? "No se pudo completar la autorización de Administrador.",
            AuthorizationWaitOutcome.Cancelled => "Autorización cancelada por el operador.",
            _ => "La autorización de Administrador no se completó."
        };
    }

    [RelayCommand]
    private void Cancel()
    {
        _refundAttempt.Reset();
        Result = null;
        RequestClose?.Invoke(this, false);
    }

    private void RebuildCashMethods()
    {
        string targetIso = NormalizePocketCode(SelectedCurrency?.Code) ?? "VES";
        var previousId = SelectedCashMethod?.Id;

        FilteredCashMethods.Clear();
        foreach (var m in _cashMethods)
        {
            string norm = NormalizePocketCode(m.Currency) ?? string.Empty;
            if (string.Equals(norm, targetIso, StringComparison.OrdinalIgnoreCase))
            {
                FilteredCashMethods.Add(m);
            }
        }

        SelectedCashMethod = FilteredCashMethods.FirstOrDefault(m => m.Id == previousId)
            ?? FilteredCashMethods.FirstOrDefault();
    }

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(ParsedAmount));
        OnPropertyChanged(nameof(AvailablePocketBalance));
        OnPropertyChanged(nameof(CurrencySymbol));
        OnPropertyChanged(nameof(AvailablePocketDisplay));
        OnPropertyChanged(nameof(RemainingPocketBalance));
        OnPropertyChanged(nameof(AmountPillState));
        OnPropertyChanged(nameof(AmountPillDisplay));
        OnPropertyChanged(nameof(RemainingPocketDisplay));
        OnPropertyChanged(nameof(RemainingPocketState));
        OnPropertyChanged(nameof(RequiresReference));
        OnPropertyChanged(nameof(ReferenceLabel));
        OnPropertyChanged(nameof(ReferencePlaceholder));
        OnPropertyChanged(nameof(ReferenceValidationMessage));
        OnPropertyChanged(nameof(ReferenceNumber));
        OnPropertyChanged(nameof(ReasonLengthHint));
        OnPropertyChanged(nameof(ReasonHintState));
        OnPropertyChanged(nameof(FooterStatusState));
        OnPropertyChanged(nameof(FooterStatusText));
        OnPropertyChanged(nameof(ValidationMessage));
        OnPropertyChanged(nameof(CanConfirm));
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    private static string? NormalizePocketCode(string? code)
    {
        string raw = (code ?? string.Empty).Trim().ToUpperInvariant();
        if (raw is "BS.S" or "BSS") return "VES";
        return raw.Length == 0 ? null : raw;
    }

    private static decimal ParseAmount(string? text) => DesktopMoneyParser.ParseOrZero(text);
}

public sealed record AdvanceCurrencyChoice(string Code, string Label, bool IsPrimaryPocket = false)
{
    // El template Enterprise del ComboBox muestra SelectionBoxItem con ToString() cuando
    // DisplayMemberPath no llega a la caja de selección: nunca exponer la representación cruda.
    public override string ToString() => Label;
}
