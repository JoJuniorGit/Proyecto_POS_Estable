using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public partial class CashRefundAdvanceViewModel : ObservableObject
{
    private readonly ICustomerCreditClientService _customerCreditService;
    private readonly IPaymentService _paymentService;
    private readonly IDialogService _dialogService;
    private readonly UserSession? _userSession;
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
            CurrencyOptions.Add(new AdvanceCurrencyChoice("VES", $"{detail.LocalCurrencySymbol} (Bs.S)"));
            CurrencyOptions.Add(new AdvanceCurrencyChoice("USD", $"{detail.PrimaryCurrencySymbol} (Divisas USD)"));
        }
        else
        {
            CurrencyOptions.Add(new AdvanceCurrencyChoice(detail.PrimaryCurrencyCode, detail.PrimaryCurrencySymbol));
        }

        string preferred = string.Equals(initialCurrency, "USD", StringComparison.OrdinalIgnoreCase) && detail.IsDual
            ? "USD"
            : CurrencyOptions[0].Code;

        SelectedCurrency = CurrencyOptions.FirstOrDefault(c => string.Equals(c.Code, preferred, StringComparison.OrdinalIgnoreCase))
            ?? CurrencyOptions[0];
    }

    public CustomerCreditDetailDto Detail { get; }
    public ObservableCollection<AdvanceCurrencyChoice> CurrencyOptions { get; } = new();
    public ObservableCollection<PaymentMethodDto> FilteredCashMethods { get; } = new();

    [ObservableProperty] private AdvanceCurrencyChoice? _selectedCurrency;
    [ObservableProperty] private PaymentMethodDto? _selectedCashMethod;
    [ObservableProperty] private string _amountText = string.Empty;
    [ObservableProperty] private string _reason = string.Empty;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isSubmitting;
    [ObservableProperty] private string? _errorMessage;

    public RefundCustomerAdvanceResultDto? Result { get; private set; }

    public bool IsAdminUser => _userSession?.IsAdmin == true;
    public decimal ParsedAmount => ParseAmount(AmountText);

    public decimal AvailablePocketBalance
    {
        get
        {
            if (SelectedCurrency == null) return 0m;
            return string.Equals(SelectedCurrency.Code, "USD", StringComparison.OrdinalIgnoreCase)
                ? Detail.BalanceUsd
                : Detail.BalanceLocal;
        }
    }

    public string CurrencySymbol => SelectedCurrency != null
        && string.Equals(SelectedCurrency.Code, "USD", StringComparison.OrdinalIgnoreCase)
            ? Detail.PrimaryCurrencySymbol
            : Detail.LocalCurrencySymbol;

    public string AvailablePocketDisplay => $"{CurrencySymbol} {AvailablePocketBalance:N2}";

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
            _cashMethods = (await _paymentService.GetActiveMethodsAsync())
                .Where(m => m.IsActive && m.IsCash)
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
        RebuildCashMethods();
        NotifyDerived();
    }

    partial void OnSelectedCashMethodChanged(PaymentMethodDto? value) => NotifyDerived();
    partial void OnAmountTextChanged(string value) => NotifyDerived();
    partial void OnReasonChanged(string value) => NotifyDerived();
    partial void OnIsSubmittingChanged(bool value) => NotifyDerived();

    [RelayCommand]
    private void FillFullPocketBalance()
    {
        AmountText = AvailablePocketBalance > 0m
            ? AvailablePocketBalance.ToString("N2", CultureInfo.InvariantCulture)
            : string.Empty;
    }

    [RelayCommand]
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
        var request = new RefundCustomerAdvanceRequest
        {
            Currency = SelectedCurrency!.Code,
            Amount = Math.Round(ParsedAmount, 2, MidpointRounding.AwayFromZero),
            DispensedCashPaymentMethodId = SelectedCashMethod!.Id,
            Reason = Reason.Trim(),
            IdempotencyKey = Guid.NewGuid().ToString("N")
        };

        try
        {
            Result = await _customerCreditService.RefundAdvanceCashAsync(Detail.CustomerId, request);
            RequestClose?.Invoke(this, true);
        }
        catch (CustomerAdvanceRefundAuthorizationException authEx)
        {
            await RequestAdminAuthorizationAndRetryAsync(request, authEx);
        }
        catch (Exception ex)
        {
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
            ErrorMessage = $"No se pudo solicitar autorización de Administrador: {ex.Message}";
            return;
        }

        if (waitResult?.Outcome == AuthorizationWaitOutcome.Granted && authorizedResult != null)
        {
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
        Result = null;
        RequestClose?.Invoke(this, false);
    }

    private void RebuildCashMethods()
    {
        string targetIso = SelectedCurrency?.Code ?? "VES";
        var previousId = SelectedCashMethod?.Id;

        FilteredCashMethods.Clear();
        foreach (var m in _cashMethods)
        {
            string raw = (m.Currency ?? string.Empty).Trim().ToUpperInvariant();
            string norm = raw is "BS.S" or "BSS" ? "VES" : raw;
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
        OnPropertyChanged(nameof(ValidationMessage));
        OnPropertyChanged(nameof(CanConfirm));
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    private static decimal ParseAmount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0m;
        string clean = text.Trim();
        if (clean.Contains(',') && !clean.Contains('.')) clean = clean.Replace(',', '.');
        return decimal.TryParse(clean, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : 0m;
    }
}

public sealed record AdvanceCurrencyChoice(string Code, string Label);
