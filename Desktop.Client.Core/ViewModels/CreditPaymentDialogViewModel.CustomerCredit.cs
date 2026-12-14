using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public partial class CreditPaymentDialogViewModel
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
                NotifyCustomerCreditDerived();
            }
        }
    }

    [ObservableProperty]
    private bool _isCreditBalancesLoading;

    [ObservableProperty]
    private string? _creditBalancesError;

    [ObservableProperty]
    private string _creditUsdInputText = string.Empty;

    [ObservableProperty]
    private string _creditLocalInputText = string.Empty;

    private int _creditBalancesVersion;

    public ObservableCollection<CreditMixedPaymentLineItem> MixedPaymentLines { get; } = new();

    /// <summary>Seam determinista de tests: última consulta de bolsillos del cliente.</summary>
    public Task? PendingCreditBalances { get; private set; }

    public bool HasMixedPaymentLines => MixedPaymentLines.Count > 0;

    public bool IsDualCreditMode => CreditBalances?.IsDual ?? IsDual;

    private string LocalCreditCurrencyCode => !string.IsNullOrWhiteSpace(CreditBalances?.LocalCurrencyCode)
        ? CreditBalances!.LocalCurrencyCode
        : CurrencyDisplay.LocalCurrencyCode;

    public decimal AppliedCreditPocketUsd => MixedPaymentLines
        .Where(l => string.Equals(l.CustomerCreditCurrency, "USD", StringComparison.OrdinalIgnoreCase))
        .Sum(l => l.PocketDebitAmount);

    public decimal AppliedCreditPocketLocal => MixedPaymentLines
        .Where(l => string.Equals(l.CustomerCreditCurrency, LocalCreditCurrencyCode, StringComparison.OrdinalIgnoreCase))
        .Sum(l => l.PocketDebitAmount);

    public decimal AvailableCreditPocketUsd =>
        Math.Max(0m, (CreditBalances?.BalanceUsd ?? 0m) - AppliedCreditPocketUsd);

    public decimal AvailableCreditPocketLocal =>
        Math.Max(0m, (CreditBalances?.BalanceLocal ?? 0m) - AppliedCreditPocketLocal);

    public bool HasAnyAvailableCustomerCredit =>
        CreditBalances is { IsEligible: true }
        && (CreditBalances.BalanceUsd > 0m || (IsDualCreditMode && CreditBalances.BalanceLocal > 0m));

    public bool ShowCustomerCreditPanel =>
        _customerCreditService != null
        && (HasAnyAvailableCustomerCredit || HasMixedPaymentLines || !string.IsNullOrWhiteSpace(CreditBalancesError));

    public string AvailableCreditUsdLabel =>
        $"{CurrencyDisplay.PrimaryCurrencySymbol} {AvailableCreditPocketUsd:N2}";

    public string AvailableCreditLocalLabel =>
        $"{CurrencyDisplay.LocalCurrencySymbol} {AvailableCreditPocketLocal:N2}";

    public decimal MixedTotalUsd =>
        Math.Round(MixedPaymentLines.Sum(l => l.AmountUsd), 4, MidpointRounding.AwayFromZero);

    public decimal MixedRemainingDueUsd =>
        Math.Max(0m, Math.Round(DueUSD - MixedTotalUsd, 4, MidpointRounding.AwayFromZero));

    public bool CanAddCurrentMethodLine =>
        SelectedMethod != null
        && ParseAmount(AmountText) > 0m
        && (!CreditPaymentReferencePolicy.RequiresReference(SelectedMethod) || !string.IsNullOrWhiteSpace(Reference));

    public bool CanApplyCreditUsd =>
        AvailableCreditPocketUsd > 0m
        && MixedRemainingDueUsd > 0m;

    public bool CanApplyCreditLocal =>
        IsDualCreditMode
        && AvailableCreditPocketLocal > 0m
        && TodayRate > 0m
        && MixedRemainingDueUsd > 0m;

    private void TriggerCreditBalancesFetch()
    {
        if (_customerCreditService == null || CustomerId <= 0)
        {
            PendingCreditBalances = Task.CompletedTask;
            return;
        }

        int version = ++_creditBalancesVersion;
        PendingCreditBalances = FetchCreditBalancesAsync(version);
    }

    private async Task FetchCreditBalancesAsync(int version)
    {
        IsCreditBalancesLoading = true;
        CreditBalancesError = null;
        try
        {
            var balances = await _customerCreditService!.GetCustomerBalancesAsync(CustomerId);
            if (version != _creditBalancesVersion) return;
            CreditBalances = balances;
        }
        catch (Exception ex)
        {
            if (version != _creditBalancesVersion) return;
            CreditBalances = null;
            CreditBalancesError = $"No se pudo consultar Saldo a Favor: {ex.Message}";
        }
        finally
        {
            if (version == _creditBalancesVersion)
            {
                IsCreditBalancesLoading = false;
                NotifyCustomerCreditDerived();
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanApplyCreditUsd))]
    private void AddCreditUsdLine()
    {
        if (!CanApplyCreditUsd) return;

        decimal custom = ParseAmount(CreditUsdInputText);
        decimal remainingUsd = Math.Max(0m, MixedRemainingDueUsd);
        decimal defaultUsd = Math.Min(AvailableCreditPocketUsd, Math.Round(remainingUsd, 2, MidpointRounding.AwayFromZero));
        if (defaultUsd <= 0m && remainingUsd > 0m && AvailableCreditPocketUsd > 0m)
        {
            defaultUsd = Math.Min(AvailableCreditPocketUsd, Math.Round(remainingUsd, 2, MidpointRounding.ToPositiveInfinity));
        }

        decimal debitUsd = custom > 0m ? Math.Round(custom, 2, MidpointRounding.AwayFromZero) : defaultUsd;
        if (debitUsd <= 0m) return;

        if (debitUsd > AvailableCreditPocketUsd + 0.0001m)
        {
            _dialogService.ShowWarning("Saldo Insuficiente", $"Disponible en bolsillo $: {CurrencyDisplay.PrimaryCurrencySymbol} {AvailableCreditPocketUsd:N2}.");
            return;
        }

        decimal appliedUsd = Math.Abs(debitUsd - remainingUsd) <= AmountTolerance ? remainingUsd : debitUsd;
        if (appliedUsd > remainingUsd + AmountTolerance)
        {
            _dialogService.ShowWarning("Monto Excedido", "El monto aplicado supera la deuda pendiente por cubrir.");
            return;
        }

        decimal equivBsS = TodayRate > 0m ? PricingCalculator.ToBsS(appliedUsd, TodayRate) : 0m;
        MixedPaymentLines.Add(new CreditMixedPaymentLineItem(
            paymentMethodId: null,
            customerCreditCurrency: "USD",
            methodName: "Saldo a Favor ($)",
            currencyCode: "USD",
            pocketDebitAmount: debitUsd,
            amountUsd: appliedUsd,
            amountLocal: 0m,
            displayAmount: $"{CurrencyDisplay.PrimaryCurrencySymbol} {debitUsd:N2}",
            amountUsdDisplay: CurrencyDisplay.FormatPrimary(appliedUsd),
            referenceNumber: null,
            equivalentLocalForDisplay: equivBsS));

        CreditUsdInputText = string.Empty;
        NotifyDerived();
    }

    [RelayCommand(CanExecute = nameof(CanApplyCreditLocal))]
    private void AddCreditLocalLine()
    {
        if (!CanApplyCreditLocal) return;

        decimal custom = ParseAmount(CreditLocalInputText);
        decimal remainingUsd = Math.Max(0m, MixedRemainingDueUsd);
        decimal remainingBsS = PricingCalculator.ToBsS(remainingUsd, TodayRate);
        decimal defaultBsS = Math.Min(AvailableCreditPocketLocal, remainingBsS);

        decimal debitBsS = custom > 0m ? PricingCalculator.RoundToDigital(custom) : defaultBsS;
        if (debitBsS <= 0m) return;

        if (debitBsS > AvailableCreditPocketLocal + 0.01m)
        {
            _dialogService.ShowWarning("Saldo Insuficiente", $"Disponible en bolsillo Bs.S: {CurrencyDisplay.LocalCurrencySymbol} {AvailableCreditPocketLocal:N2}.");
            return;
        }

        decimal appliedUsd = Math.Abs(debitBsS - remainingBsS) <= AmountTolerance
            ? remainingUsd
            : PricingCalculator.ToUSD(debitBsS, TodayRate, decimals: 4);

        if (appliedUsd > remainingUsd + AmountTolerance)
        {
            _dialogService.ShowWarning("Monto Excedido", "El monto en Bs.S supera la deuda pendiente por cubrir.");
            return;
        }

        MixedPaymentLines.Add(new CreditMixedPaymentLineItem(
            paymentMethodId: null,
            customerCreditCurrency: LocalCreditCurrencyCode,
            methodName: $"Saldo a Favor ({CurrencyDisplay.LocalCurrencySymbol})",
            currencyCode: CurrencyDisplay.LocalCurrencySymbol,
            pocketDebitAmount: debitBsS,
            amountUsd: appliedUsd,
            amountLocal: debitBsS,
            displayAmount: $"{CurrencyDisplay.LocalCurrencySymbol} {debitBsS:N2}",
            amountUsdDisplay: CurrencyDisplay.FormatPrimary(appliedUsd),
            referenceNumber: null,
            equivalentLocalForDisplay: debitBsS));

        CreditLocalInputText = string.Empty;
        NotifyDerived();
    }

    [RelayCommand]
    private void AddMethodMixedLine()
    {
        if (SelectedMethod == null)
        {
            _dialogService.ShowWarning("Abono CxC", "Seleccione un método de pago para agregarlo a la lista.");
            return;
        }

        decimal typed = ParseAmount(AmountText);
        if (typed <= 0m)
        {
            _dialogService.ShowWarning("Abono CxC", "Ingrese un monto mayor a cero para agregar el método.");
            return;
        }

        if (CreditPaymentReferencePolicy.RequiresReference(SelectedMethod) && string.IsNullOrWhiteSpace(Reference))
        {
            _dialogService.ShowWarning("Abono CxC", "El método seleccionado exige número de referencia.");
            return;
        }

        decimal remainingUsd = MixedRemainingDueUsd;
        decimal lineUsd;
        decimal lineLocal;
        string displayAmt;

        if (IsInputUsd)
        {
            lineUsd = remainingUsd > 0m && Math.Abs(typed - remainingUsd) <= AmountTolerance ? remainingUsd : typed;
            lineLocal = 0m;
            displayAmt = $"{CurrencyDisplay.PrimaryCurrencySymbol} {typed:N2}";
        }
        else
        {
            if (TodayRate <= 0m)
            {
                _dialogService.ShowWarning("Abono CxC", "La tasa del día debe ser mayor a cero.");
                return;
            }
            decimal remainingLocal = PricingCalculator.ToBsS(remainingUsd, TodayRate);
            lineUsd = remainingUsd > 0m && Math.Abs(typed - remainingLocal) <= AmountTolerance
                ? remainingUsd
                : PricingCalculator.ToUSD(typed, TodayRate, decimals: 4);
            lineLocal = typed;
            displayAmt = $"{CurrencyDisplay.LocalCurrencySymbol} {typed:N2}";
        }

        if (lineUsd > remainingUsd + AmountTolerance)
        {
            _dialogService.ShowWarning("Monto Excedido", "La línea agregada supera la deuda pendiente por cubrir.");
            return;
        }

        MixedPaymentLines.Add(new CreditMixedPaymentLineItem(
            paymentMethodId: SelectedMethod.Id,
            customerCreditCurrency: null,
            methodName: SelectedMethod.Name,
            currencyCode: IsInputUsd ? "USD" : "Bs.S",
            pocketDebitAmount: 0m,
            amountUsd: lineUsd,
            amountLocal: lineLocal,
            displayAmount: displayAmt,
            amountUsdDisplay: CurrencyDisplay.FormatPrimary(lineUsd),
            referenceNumber: string.IsNullOrWhiteSpace(Reference) ? null : Reference.Trim(),
            equivalentLocalForDisplay: lineLocal > 0m ? lineLocal : (TodayRate > 0m ? PricingCalculator.ToBsS(lineUsd, TodayRate) : 0m)));

        AmountText = FormatInputAmount(0m);
        Reference = string.Empty;
        NotifyDerived();
    }

    [RelayCommand]
    private void RemoveMixedLine(CreditMixedPaymentLineItem? line)
    {
        if (line == null) return;
        MixedPaymentLines.Remove(line);
        NotifyDerived();
    }

    private string? ValidateMixedLines()
    {
        if (MixedTotalUsd <= 0m)
        {
            return "Agregue al menos un medio o Saldo a Favor mayor a cero.";
        }

        if (AppliedCreditPocketUsd > (CreditBalances?.BalanceUsd ?? 0m) + 0.0001m)
        {
            return "El monto en Saldo USD supera el saldo disponible del bolsillo.";
        }

        if (AppliedCreditPocketLocal > (CreditBalances?.BalanceLocal ?? 0m) + 0.01m)
        {
            return "El monto en Saldo Bs.S supera el saldo disponible del bolsillo.";
        }

        if (IsExplicitAllocation && !OpenReceivables.Any(o => o.IsSelected))
        {
            return "Seleccione al menos una factura para imputar el abono.";
        }

        if (MixedTotalUsd > DueUSD + AmountTolerance)
        {
            return IsExplicitAllocation
                ? "El total combinado excede el saldo de las facturas seleccionadas."
                : "El total combinado excede el saldo pendiente del cliente.";
        }

        return null;
    }

    private void NotifyCustomerCreditDerived()
    {
        OnPropertyChanged(nameof(HasMixedPaymentLines));
        OnPropertyChanged(nameof(IsDualCreditMode));
        OnPropertyChanged(nameof(AppliedCreditPocketUsd));
        OnPropertyChanged(nameof(AppliedCreditPocketLocal));
        OnPropertyChanged(nameof(AvailableCreditPocketUsd));
        OnPropertyChanged(nameof(AvailableCreditPocketLocal));
        OnPropertyChanged(nameof(HasAnyAvailableCustomerCredit));
        OnPropertyChanged(nameof(ShowCustomerCreditPanel));
        OnPropertyChanged(nameof(AvailableCreditUsdLabel));
        OnPropertyChanged(nameof(AvailableCreditLocalLabel));
        OnPropertyChanged(nameof(MixedTotalUsd));
        OnPropertyChanged(nameof(MixedRemainingDueUsd));
        OnPropertyChanged(nameof(CanAddCurrentMethodLine));
        OnPropertyChanged(nameof(CanApplyCreditUsd));
        OnPropertyChanged(nameof(CanApplyCreditLocal));
        AddCreditUsdLineCommand.NotifyCanExecuteChanged();
        AddCreditLocalLineCommand.NotifyCanExecuteChanged();
    }
}

public sealed class CreditMixedPaymentLineItem
{
    public int? PaymentMethodId { get; }
    public string? CustomerCreditCurrency { get; }
    public string MethodName { get; }
    public string CurrencyCode { get; }
    public decimal PocketDebitAmount { get; }
    public decimal AmountUsd { get; }
    public decimal AmountLocal { get; }
    public string DisplayAmount { get; }
    public string AmountUsdDisplay { get; }
    public string? ReferenceNumber { get; }
    public decimal EquivalentLocalForDisplay { get; }
    public string ReferenceDisplay => string.IsNullOrWhiteSpace(ReferenceNumber) ? "—" : ReferenceNumber!;
    public bool IsCustomerCredit => !string.IsNullOrWhiteSpace(CustomerCreditCurrency);

    public CreditMixedPaymentLineItem(
        int? paymentMethodId,
        string? customerCreditCurrency,
        string methodName,
        string currencyCode,
        decimal pocketDebitAmount,
        decimal amountUsd,
        decimal amountLocal,
        string displayAmount,
        string amountUsdDisplay,
        string? referenceNumber,
        decimal equivalentLocalForDisplay)
    {
        PaymentMethodId = paymentMethodId;
        CustomerCreditCurrency = customerCreditCurrency;
        MethodName = methodName;
        CurrencyCode = currencyCode;
        PocketDebitAmount = pocketDebitAmount;
        AmountUsd = amountUsd;
        AmountLocal = amountLocal;
        DisplayAmount = displayAmount;
        AmountUsdDisplay = amountUsdDisplay;
        ReferenceNumber = referenceNumber;
        EquivalentLocalForDisplay = equivalentLocalForDisplay;
    }

    public CreditPaymentMethodLineClientDto ToRequestDto() => new()
    {
        PaymentMethodId = PaymentMethodId,
        CustomerCreditCurrency = CustomerCreditCurrency,
        AmountUSD = AmountUsd,
        AmountLocal = AmountLocal,
        ReferenceNumber = ReferenceNumber
    };
}
