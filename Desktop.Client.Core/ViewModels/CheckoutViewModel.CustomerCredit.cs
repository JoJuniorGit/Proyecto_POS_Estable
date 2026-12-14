using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Services;
using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace Desktop.Client.ViewModels;

public partial class CheckoutViewModel
{
    private readonly ICustomerCreditClientService? _customerCreditService;

    private CustomerCreditBalancesDto? _creditBalances;
    public CustomerCreditBalancesDto? CreditBalances
    {
        get => _creditBalances;
        private set
        {
            if (SetProperty(ref _creditBalances, value))
            {
                NotifyCustomerCreditProperties();
            }
        }
    }

    private bool _isCreditBalancesLoading;
    public bool IsCreditBalancesLoading
    {
        get => _isCreditBalancesLoading;
        private set
        {
            if (SetProperty(ref _isCreditBalancesLoading, value))
            {
                NotifyCustomerCreditProperties();
            }
        }
    }

    private string? _creditBalancesError;
    public string? CreditBalancesError
    {
        get => _creditBalancesError;
        private set
        {
            if (SetProperty(ref _creditBalancesError, value))
            {
                NotifyCustomerCreditProperties();
            }
        }
    }

    private string _creditUsdInputText = string.Empty;
    public string CreditUsdInputText
    {
        get => _creditUsdInputText;
        set => SetProperty(ref _creditUsdInputText, value);
    }

    private string _creditLocalInputText = string.Empty;
    public string CreditLocalInputText
    {
        get => _creditLocalInputText;
        set => SetProperty(ref _creditLocalInputText, value);
    }

    private int _creditBalancesVersion;

    /// <summary>Seam determinista de tests: última consulta de bolsillos de saldo a favor.</summary>
    public Task? PendingCreditBalances { get; private set; }

    public bool IsDualCreditMode => CreditBalances?.IsDual ?? !CurrencyDisplay.IsSingle;

    public string LocalCreditCurrencyCode =>
        CreditBalances?.LocalCurrencyCode is { } code && !string.IsNullOrWhiteSpace(code)
            ? code.Trim()
            : (!string.IsNullOrWhiteSpace(CurrencyDisplay.LocalCurrencyCode)
                ? CurrencyDisplay.LocalCurrencyCode.Trim()
                : "VES");

    public string LocalCreditCurrencySymbol =>
        CreditBalances?.LocalCurrencySymbol is { } symbol && !string.IsNullOrWhiteSpace(symbol)
            ? symbol.Trim()
            : CurrencyDisplay.LocalCurrencySymbol;

    public bool HasLocalCreditPocket =>
        IsDualCreditMode || !string.Equals(LocalCreditCurrencyCode, "USD", StringComparison.OrdinalIgnoreCase);

    public decimal AppliedCreditUsdAmount => Payments
        .Where(p => p.IsCustomerCredit && string.Equals(p.CustomerCreditCurrency, "USD", StringComparison.OrdinalIgnoreCase))
        .Sum(p => p.AmountUsd);

    public decimal AppliedCreditLocalAmount => Payments
        .Where(p => p.IsCustomerCredit && string.Equals(p.CustomerCreditCurrency, LocalCreditCurrencyCode, StringComparison.OrdinalIgnoreCase))
        .Sum(p => p.AmountBsS);

    public decimal AvailableCreditPocketUsd =>
        Math.Max(0m, (CreditBalances?.BalanceUsd ?? 0m) - AppliedCreditUsdAmount);

    public decimal AvailableCreditPocketLocal =>
        Math.Max(0m, (CreditBalances?.BalanceLocal ?? 0m) - AppliedCreditLocalAmount);

    public bool HasAnyAvailableCustomerCredit =>
        HasRegisteredCustomer
        && CreditBalances is { IsEligible: true }
        && (CreditBalances.BalanceUsd > 0m || (HasLocalCreditPocket && CreditBalances.BalanceLocal > 0m));

    public bool ShowCustomerCreditBanner =>
        HasRegisteredCustomer
        && _customerCreditService != null
        && (HasAnyAvailableCustomerCredit || !string.IsNullOrWhiteSpace(CreditBalancesError));

    public string AvailableCreditUsdLabel =>
        $"{CurrencyDisplay.PrimaryCurrencySymbol} {AvailableCreditPocketUsd:N2}";

    public string AvailableCreditLocalLabel =>
        $"{LocalCreditCurrencySymbol} {AvailableCreditPocketLocal:N2}";

    public string? NextCreditExpirationHint
    {
        get
        {
            if (CreditBalances == null) return null;
            DateTime? earliest = null;
            if (CreditBalances.BalanceUsd > 0m && CreditBalances.NextExpirationUsdUtc.HasValue)
            {
                earliest = CreditBalances.NextExpirationUsdUtc;
            }
            if (HasLocalCreditPocket && CreditBalances.BalanceLocal > 0m && CreditBalances.NextExpirationLocalUtc.HasValue)
            {
                if (!earliest.HasValue || CreditBalances.NextExpirationLocalUtc < earliest)
                {
                    earliest = CreditBalances.NextExpirationLocalUtc;
                }
            }

            return earliest.HasValue
                ? $"Próximo vencimiento: {earliest.Value.ToLocalTime():dd/MM/yyyy}"
                : null;
        }
    }

    public bool CanApplyCreditUsd =>
        HasRegisteredCustomer
        && AvailableCreditPocketUsd > 0m
        && ResolvePreviewRate() > 0m
        && (RemainingBalanceUsd > 0m || RemainingBalanceLocal > 0m);

    public bool CanApplyCreditLocal =>
        HasRegisteredCustomer
        && HasLocalCreditPocket
        && AvailableCreditPocketLocal > 0m
        && ResolvePreviewRate() > 0m
        && (RemainingBalanceLocal > 0m || RemainingBalanceUsd > 0m);

    private void TriggerCreditBalancesFetch()
    {
        if (_customerCreditService == null || !HasRegisteredCustomer || !_sale.CustomerId.HasValue)
        {
            ClearCreditBalances();
            return;
        }

        int version = ++_creditBalancesVersion;
        int customerId = _sale.CustomerId.Value;
        PendingCreditBalances = FetchCreditBalancesAsync(customerId, version);
    }

    private async Task FetchCreditBalancesAsync(int customerId, int version)
    {
        IsCreditBalancesLoading = true;
        CreditBalancesError = null;
        try
        {
            var balances = await _customerCreditService!.GetCustomerBalancesAsync(customerId);
            if (version != _creditBalancesVersion) return;
            CreditBalances = balances;
        }
        catch (Exception ex)
        {
            if (version != _creditBalancesVersion) return;
            CreditBalances = null;
            CreditBalancesError = $"No se pudo consultar el saldo a favor: {ex.Message}";
        }
        finally
        {
            if (version == _creditBalancesVersion)
            {
                IsCreditBalancesLoading = false;
            }
        }
    }

    private void ClearCreditBalances()
    {
        ++_creditBalancesVersion;
        CreditBalances = null;
        CreditBalancesError = null;
        IsCreditBalancesLoading = false;
        PendingCreditBalances = Task.CompletedTask;
        NotifyCustomerCreditProperties();
    }

    private void RemoveCustomerCreditPaymentsIfCustomerChanged()
    {
        bool removed = false;
        for (int i = Payments.Count - 1; i >= 0; i--)
        {
            if (Payments[i].IsCustomerCredit)
            {
                Payments.RemoveAt(i);
                removed = true;
            }
        }

        if (removed)
        {
            RecalculateBalances();
        }
    }

    [RelayCommand(CanExecute = nameof(CanApplyCreditUsd))]
    private void ApplyCreditUsd()
    {
        if (!CanApplyCreditUsd) return;

        decimal rate = ResolvePreviewRate();
        decimal parsedCustom = ParseAmount(CreditUsdInputText);
        decimal targetUsd = RemainingBalanceLocal > 0m
            ? PricingCalculator.ToUSD(RemainingBalanceLocal, rate)
            : RemainingBalanceUsd;

        decimal defaultUsd = Math.Min(AvailableCreditPocketUsd, Math.Round(targetUsd, 2, MidpointRounding.AwayFromZero));
        decimal applyUsd = parsedCustom > 0m ? Math.Round(parsedCustom, 2, MidpointRounding.AwayFromZero) : defaultUsd;
        if (applyUsd <= 0m) return;

        if (applyUsd > AvailableCreditPocketUsd + 0.0001m)
        {
            ShowWarning("Saldo Insuficiente", $"El cliente solo dispone de {CurrencyDisplay.PrimaryCurrencySymbol} {AvailableCreditPocketUsd:N2} en el bolsillo de divisas.");
            return;
        }

        decimal applyBsS = Math.Min(RemainingBalanceLocal > 0m ? RemainingBalanceLocal : decimal.MaxValue,
            PricingCalculator.RoundToDigital(applyUsd * rate));
        if (applyBsS <= 0m)
        {
            applyBsS = PricingCalculator.RoundToDigital(applyUsd * rate);
        }

        if (applyUsd > RemainingBalanceUsd + 0.05m && applyBsS > RemainingBalanceLocal + 0.05m * rate)
        {
            ShowWarning("Monto Excedido", "El saldo a aplicar supera el monto pendiente de la venta.");
            return;
        }

        var dto = new SalePaymentDto(0, applyUsd, 0m, null, "USD");
        Payments.Add(new CheckoutPaymentItem(dto, "Saldo a Favor ($)", applyBsS, isCash: false, applyUsd));
        CreditUsdInputText = string.Empty;
        RecalculateBalances();
    }

    [RelayCommand(CanExecute = nameof(CanApplyCreditLocal))]
    private void ApplyCreditLocal()
    {
        if (!CanApplyCreditLocal) return;

        decimal parsedCustom = ParseAmount(CreditLocalInputText);
        decimal defaultBsS = Math.Min(AvailableCreditPocketLocal, PricingCalculator.RoundToDigital(RemainingBalanceLocal));
        decimal applyBsS = parsedCustom > 0m ? PricingCalculator.RoundToDigital(parsedCustom) : defaultBsS;
        if (applyBsS <= 0m) return;

        if (applyBsS > AvailableCreditPocketLocal + 0.01m)
        {
            ShowWarning("Saldo Insuficiente", $"El cliente solo dispone de {LocalCreditCurrencySymbol} {AvailableCreditPocketLocal:N2} en el bolsillo local.");
            return;
        }

        decimal rate = ResolvePreviewRate();
        decimal applyUsd = PricingCalculator.ToUSD(applyBsS, rate);
        if (applyUsd > RemainingBalanceUsd + 0.05m && applyBsS > RemainingBalanceLocal + 0.05m * rate)
        {
            ShowWarning("Monto Excedido", "El saldo a aplicar supera el monto pendiente de la venta.");
            return;
        }

        var dto = new SalePaymentDto(0, 0m, applyBsS, null, LocalCreditCurrencyCode);
        Payments.Add(new CheckoutPaymentItem(dto, $"Saldo a Favor ({LocalCreditCurrencySymbol})", applyBsS, isCash: false, applyUsd));
        CreditLocalInputText = string.Empty;
        RecalculateBalances();
    }

    private void NotifyCustomerCreditProperties()
    {
        OnPropertyChanged(nameof(IsDualCreditMode));
        OnPropertyChanged(nameof(LocalCreditCurrencyCode));
        OnPropertyChanged(nameof(LocalCreditCurrencySymbol));
        OnPropertyChanged(nameof(HasLocalCreditPocket));
        OnPropertyChanged(nameof(AppliedCreditUsdAmount));
        OnPropertyChanged(nameof(AppliedCreditLocalAmount));
        OnPropertyChanged(nameof(AvailableCreditPocketUsd));
        OnPropertyChanged(nameof(AvailableCreditPocketLocal));
        OnPropertyChanged(nameof(HasAnyAvailableCustomerCredit));
        OnPropertyChanged(nameof(ShowCustomerCreditBanner));
        OnPropertyChanged(nameof(AvailableCreditUsdLabel));
        OnPropertyChanged(nameof(AvailableCreditLocalLabel));
        OnPropertyChanged(nameof(NextCreditExpirationHint));
        OnPropertyChanged(nameof(CanApplyCreditUsd));
        OnPropertyChanged(nameof(CanApplyCreditLocal));
        ApplyCreditUsdCommand.NotifyCanExecuteChanged();
        ApplyCreditLocalCommand.NotifyCanExecuteChanged();
    }
}
