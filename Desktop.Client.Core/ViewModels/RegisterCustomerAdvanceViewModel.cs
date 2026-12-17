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
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public partial class RegisterCustomerAdvanceViewModel : ObservableObject, IDisposable
{
    private readonly ISalesService _salesService;
    private readonly IPaymentService _paymentService;
    private readonly ICustomerCreditClientService _customerCreditService;
    private readonly IDialogService _dialogService;
    private readonly IdempotentAttemptKey _registerAttempt = new();
    private CancellationTokenSource? _searchCts;
    private int _balancesVersion;
    private List<PaymentMethodDto> _allActiveMethods = new();
    private bool _suppressSearchReload;

    public event EventHandler<bool>? RequestClose;

    public RegisterCustomerAdvanceViewModel(
        ISalesService salesService,
        IPaymentService paymentService,
        ICustomerCreditClientService customerCreditService,
        IDialogService dialogService,
        CustomerDto? preselectedCustomer = null)
    {
        _salesService = salesService ?? throw new ArgumentNullException(nameof(salesService));
        _paymentService = paymentService ?? throw new ArgumentNullException(nameof(paymentService));
        _customerCreditService = customerCreditService ?? throw new ArgumentNullException(nameof(customerCreditService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));

        if (preselectedCustomer != null && IsEligibleCustomer(preselectedCustomer))
        {
            Customers.Add(preselectedCustomer);
            _suppressSearchReload = true;
            CustomerSearchText = preselectedCustomer.Name;
            _suppressSearchReload = false;
            SelectedCustomer = preselectedCustomer;
        }
    }

    public ObservableCollection<CustomerDto> Customers { get; } = new();
    public ObservableCollection<PaymentMethodDto> FilteredMethods { get; } = new();

    [ObservableProperty] private string _customerSearchText = string.Empty;
    [ObservableProperty] private CustomerDto? _selectedCustomer;
    [ObservableProperty] private CustomerCreditBalancesDto? _balances;
    [ObservableProperty] private PaymentMethodDto? _selectedMethod;
    [ObservableProperty] private string _amountText = string.Empty;
    [ObservableProperty] private string _paymentReference = string.Empty;
    [ObservableProperty] private string _notes = string.Empty;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isSubmitting;
    [ObservableProperty] private bool _isCustomerDropdownOpen;
    [ObservableProperty] private string? _errorMessage;

    public RegisterCustomerAdvanceResultDto? Result { get; private set; }

    public bool IsDual => Balances?.IsDual ?? !CurrencyDisplay.IsSingle;
    public bool HasSelectedCustomer => SelectedCustomer != null;
    public bool HasNoCustomerResults => !HasSelectedCustomer && !string.IsNullOrWhiteSpace(CustomerSearchText) && Customers.Count == 0 && !IsLoading;
    public bool RequiresReference => SelectedMethod?.RequiresReference == true;
    public bool HasSearchText => !string.IsNullOrWhiteSpace(CustomerSearchText);
    public bool IsUsdPocketSelected => string.Equals(SelectedMethodIsoCurrency, "USD", StringComparison.OrdinalIgnoreCase);
    public bool HasPositiveAmount => ParsedAmount > 0m;

    public decimal ParsedAmount => ParseAmount(AmountText);

    public string SelectedMethodIsoCurrency
    {
        get
        {
            if (SelectedMethod == null) return "VES";
            string raw = (SelectedMethod.Currency ?? string.Empty).Trim().ToUpperInvariant();
            if (raw is "USD" or "$") return "USD";
            if (raw is "VES" or "BS.S" or "BSS") return "VES";
            string name = (SelectedMethod.Name ?? string.Empty).ToUpperInvariant();
            return name.Contains("USD") || name.Contains("ZELLE") || name.Contains("BINANCE") || name.Contains("EFECTIVO $")
                ? "USD"
                : "VES";
        }
    }

    public string SelectedMethodSymbol => string.Equals(SelectedMethodIsoCurrency, "USD", StringComparison.OrdinalIgnoreCase)
        ? (Balances?.PrimaryCurrencySymbol ?? CurrencyDisplay.PrimaryCurrencySymbol)
        : (Balances?.LocalCurrencySymbol ?? CurrencyDisplay.LocalCurrencySymbol);

    public decimal BalanceBeforeSelectedPocket => Balances == null
        ? 0m
        : string.Equals(SelectedMethodIsoCurrency, "USD", StringComparison.OrdinalIgnoreCase)
            ? Balances.BalanceUsd
            : Balances.BalanceLocal;

    public decimal BalanceAfterSelectedPocket => BalanceBeforeSelectedPocket + Math.Max(0m, ParsedAmount);

    public string BalanceBeforeDisplay => $"{SelectedMethodSymbol} {BalanceBeforeSelectedPocket:N2}";
    public string BalanceAfterDisplay => $"{SelectedMethodSymbol} {BalanceAfterSelectedPocket:N2}";

    public string KpiBalanceBeforeDisplay => HasSelectedCustomer ? BalanceBeforeDisplay : "—";
    public string KpiAdvanceAmountDisplay => ParsedAmount > 0m
        ? $"+ {SelectedMethodSymbol} {ParsedAmount:N2}"
        : $"{SelectedMethodSymbol} {0m:N2}";

    public string DestinationPocketBadgeText
    {
        get
        {
            string code = IsUsdPocketSelected
                ? (Balances?.PrimaryCurrencyCode ?? CurrencyDisplay.PrimaryCurrencyCode)
                : (Balances?.LocalCurrencyCode ?? CurrencyDisplay.LocalCurrencyCode);
            string displayCode = string.Equals(code, "VES", StringComparison.OrdinalIgnoreCase)
                ? "Bs.S"
                : code;
            return $"● Acredita a Bolsillo {displayCode}";
        }
    }

    public string ReferenceRequirementBadge => RequiresReference ? "Obligatorio" : "Opcional";
    public string ReferencePlaceholder => RequiresReference
        ? "Número de referencia (obligatorio para este método)"
        : "Número de referencia (opcional)";

    public string FooterExpirationLabel
    {
        get
        {
            int days = Balances?.AdvanceExpirationDays ?? 0;
            return days <= 0
                ? "Sin vencimiento"
                : $"Vigencia: vence el {DateTime.Today.AddDays(days):dd/MM/yyyy}";
        }
    }

    public string ExpirationPreviewLabel
    {
        get
        {
            int days = Balances?.AdvanceExpirationDays ?? 0;
            return days <= 0
                ? "Sin fecha de vencimiento (vigencia ilimitada)"
                : $"Vence en {days} días ({DateTime.Today.AddDays(days):dd/MM/yyyy})";
        }
    }

    public string? ValidationMessage
    {
        get
        {
            if (SelectedCustomer == null) return "Seleccione un cliente registrado.";
            if (!IsEligibleCustomer(SelectedCustomer)) return "No se permiten anticipos para Cliente General.";
            if (SelectedMethod == null) return "Seleccione el método de pago de ingreso.";
            if (ParsedAmount <= 0m) return "Ingrese un monto mayor a cero.";
            if (RequiresReference && string.IsNullOrWhiteSpace(PaymentReference))
                return $"El método de pago '{SelectedMethod.Name}' requiere un número de referencia.";
            if (RequiresReference && !PaymentReferenceRules.MeetsMinimumLength(PaymentReference))
                return PaymentReferenceRules.MinimumLengthMessageFor(SelectedMethod.Name);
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
            _allActiveMethods = (await _paymentService.GetActiveMethodsAsync())
                .Where(m => m.IsActive)
                .ToList();

            RebuildFilteredMethods();

            if (!string.IsNullOrWhiteSpace(CustomerSearchText))
            {
                await SearchCustomersCoreAsync(CustomerSearchText);
            }

            if (SelectedCustomer != null)
            {
                await LoadCustomerBalancesAsync(SelectedCustomer.Id);
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"No se pudieron cargar datos iniciales: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
            NotifyDerived();
        }
    }

    partial void OnCustomerSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchText));
        if (_suppressSearchReload) return;
        if (string.IsNullOrWhiteSpace(value))
        {
            var prev = Interlocked.Exchange(ref _searchCts, null);
            if (prev != null)
            {
                try { prev.Cancel(); } catch (ObjectDisposedException) { }
                prev.Dispose();
            }
            Customers.Clear();
            IsCustomerDropdownOpen = false;
            OnPropertyChanged(nameof(HasNoCustomerResults));
            return;
        }
        DebouncedSearchAsync(value).SafeFireAndForget("RegisterCustomerAdvanceViewModel.Search");
    }

    partial void OnSelectedCustomerChanged(CustomerDto? value)
    {
        ErrorMessage = null;
        if (value != null)
        {
            IsCustomerDropdownOpen = false;
            LoadCustomerBalancesAsync(value.Id).SafeFireAndForget("RegisterCustomerAdvanceViewModel.LoadBalances");
        }
        else
        {
            Balances = null;
            RebuildFilteredMethods();
        }
        NotifyDerived();
    }

    partial void OnSelectedMethodChanged(PaymentMethodDto? value)
    {
        if (!string.IsNullOrEmpty(_paymentReference))
        {
            PaymentReference = string.Empty;
        }

        ErrorMessage = null;
        NotifyDerived();
    }

    partial void OnAmountTextChanged(string value) => NotifyDerived();

    partial void OnPaymentReferenceChanged(string value)
    {
        ErrorMessage = null;
        NotifyDerived();
    }

    partial void OnIsSubmittingChanged(bool value) => NotifyDerived();

    [RelayCommand]
    private void ClearSearch()
    {
        CustomerSearchText = string.Empty;
        Customers.Clear();
        IsCustomerDropdownOpen = false;
        OnPropertyChanged(nameof(HasNoCustomerResults));
    }

    [RelayCommand]
    private void ClearSelectedCustomer()
    {
        SelectedCustomer = null;
        CustomerSearchText = string.Empty;
        Customers.Clear();
        IsCustomerDropdownOpen = false;
        OnPropertyChanged(nameof(HasNoCustomerResults));
    }

    [RelayCommand]
    private async Task SearchCustomersAsync()
    {
        if (string.IsNullOrWhiteSpace(CustomerSearchText))
        {
            Customers.Clear();
            IsCustomerDropdownOpen = false;
            OnPropertyChanged(nameof(HasNoCustomerResults));
            return;
        }
        await SearchCustomersCoreAsync(CustomerSearchText);
    }

    [RelayCommand]
    private void SelectCustomer(CustomerDto? customer)
    {
        if (customer == null || !IsEligibleCustomer(customer)) return;
        SelectedCustomer = customer;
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
        try
        {
            var amount = Math.Round(ParsedAmount, 2, MidpointRounding.AwayFromZero);
            var paymentReference = string.IsNullOrWhiteSpace(PaymentReference) ? null : PaymentReference.Trim();
            var notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes.Trim();
            var signature = IdempotentAttemptSignature.Build(new
            {
                CustomerId = SelectedCustomer!.Id,
                PaymentMethodId = SelectedMethod!.Id,
                Amount = amount,
                PaymentReference = paymentReference,
                Notes = notes
            });

            var request = new RegisterCustomerAdvanceRequest
            {
                CustomerId = SelectedCustomer!.Id,
                PaymentMethodId = SelectedMethod!.Id,
                Amount = amount,
                PaymentReference = paymentReference,
                Notes = notes,
                IdempotencyKey = _registerAttempt.GetOrCreate(signature)
            };

            Result = await _customerCreditService.RegisterAdvanceAsync(request);
            _registerAttempt.Reset();
            RequestClose?.Invoke(this, true);
        }
        catch (Exception ex)
        {
            _registerAttempt.ResetIfConfirmedRejection(ex);
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        _registerAttempt.Reset();
        Result = null;
        RequestClose?.Invoke(this, false);
    }

    private async Task DebouncedSearchAsync(string query)
    {
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _searchCts, cts);
        if (prev != null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
            prev.Dispose();
        }

        try
        {
            await Task.Delay(250, cts.Token);
            if (!cts.IsCancellationRequested)
            {
                await SearchCustomersCoreAsync(query);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SearchCustomersCoreAsync(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            Customers.Clear();
            IsCustomerDropdownOpen = false;
            OnPropertyChanged(nameof(HasNoCustomerResults));
            return;
        }

        try
        {
            var (items, _) = await _salesService.GetCustomersAsync(
                query: query.Trim(),
                page: 1,
                pageSize: 30,
                recentOnly: false,
                isActive: true);

            var eligible = items.Where(IsEligibleCustomer).ToList();
            Customers.Clear();
            foreach (var c in eligible)
            {
                Customers.Add(c);
            }
            OnPropertyChanged(nameof(HasNoCustomerResults));
            IsCustomerDropdownOpen = !HasSelectedCustomer;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Error buscando clientes: {ex.Message}";
        }
    }

    private async Task LoadCustomerBalancesAsync(int customerId)
    {
        int version = ++_balancesVersion;
        try
        {
            var balances = await _customerCreditService.GetCustomerBalancesAsync(customerId);
            if (version != _balancesVersion) return;
            Balances = balances;
            RebuildFilteredMethods();
        }
        catch (Exception ex)
        {
            if (version == _balancesVersion)
            {
                ErrorMessage = $"Error al consultar saldo del cliente: {ex.Message}";
            }
        }
        finally
        {
            NotifyDerived();
        }
    }

    private void RebuildFilteredMethods()
    {
        bool isDual = IsDual;
        string primaryIso = Balances?.PrimaryCurrencyCode ?? CurrencyDisplay.PrimaryCurrencyCode;
        var prevId = SelectedMethod?.Id;

        FilteredMethods.Clear();
        foreach (var method in _allActiveMethods)
        {
            if (!isDual && !IsMethodInCurrency(method, primaryIso))
            {
                continue;
            }
            FilteredMethods.Add(method);
        }

        SelectedMethod = FilteredMethods.FirstOrDefault(m => m.Id == prevId)
            ?? FilteredMethods.FirstOrDefault();
    }

    private static bool IsMethodInCurrency(PaymentMethodDto method, string targetIso)
    {
        string raw = (method.Currency ?? string.Empty).Trim().ToUpperInvariant();
        string norm = raw is "BS.S" or "BSS" ? "VES" : raw;
        return string.Equals(norm, targetIso, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEligibleCustomer(CustomerDto c) =>
        c.IsActive
        && !DefaultCustomerMarkers.IsDefaultCustomer(c.IsDefault, c.CedulaOrRif, c.Name);

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(IsDual));
        OnPropertyChanged(nameof(HasSelectedCustomer));
        OnPropertyChanged(nameof(HasNoCustomerResults));
        OnPropertyChanged(nameof(HasSearchText));
        OnPropertyChanged(nameof(RequiresReference));
        OnPropertyChanged(nameof(ParsedAmount));
        OnPropertyChanged(nameof(HasPositiveAmount));
        OnPropertyChanged(nameof(SelectedMethodIsoCurrency));
        OnPropertyChanged(nameof(IsUsdPocketSelected));
        OnPropertyChanged(nameof(SelectedMethodSymbol));
        OnPropertyChanged(nameof(DestinationPocketBadgeText));
        OnPropertyChanged(nameof(BalanceBeforeSelectedPocket));
        OnPropertyChanged(nameof(BalanceAfterSelectedPocket));
        OnPropertyChanged(nameof(BalanceBeforeDisplay));
        OnPropertyChanged(nameof(BalanceAfterDisplay));
        OnPropertyChanged(nameof(KpiBalanceBeforeDisplay));
        OnPropertyChanged(nameof(KpiAdvanceAmountDisplay));
        OnPropertyChanged(nameof(ReferenceRequirementBadge));
        OnPropertyChanged(nameof(ReferencePlaceholder));
        OnPropertyChanged(nameof(FooterExpirationLabel));
        OnPropertyChanged(nameof(ExpirationPreviewLabel));
        OnPropertyChanged(nameof(ValidationMessage));
        OnPropertyChanged(nameof(CanConfirm));
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    private static decimal ParseAmount(string? text) => DesktopMoneyParser.ParseOrZero(text);

    public void Dispose()
    {
        var cts = Interlocked.Exchange(ref _searchCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
    }
}
