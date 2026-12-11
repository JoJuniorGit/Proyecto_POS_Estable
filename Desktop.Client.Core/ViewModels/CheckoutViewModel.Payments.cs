using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Helpers;
using Desktop.Client.Services;
using System.Globalization;
using System.Linq;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace Desktop.Client.ViewModels;

public partial class CheckoutViewModel
{
    private static bool IsUsdMethod(PaymentMethodDto? method)
        => string.Equals(method?.Currency?.Trim(), "USD", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void AddPayment()
    {
        if (SelectedMethod == null)
        {
            ShowWarning("Método Requerido", "Por favor seleccione un método de pago antes de agregar el pago.");
            return;
        }

        var rawInput = ParseAmount(AmountBsSText);
        if (rawInput <= 0) return;
        decimal rate = ResolvePreviewRate();
        if (rate <= 0) return;

        bool isUsd = IsUsdMethod(SelectedMethod);
        decimal wireAmountUsd;
        decimal wireAmountBsS;
        decimal displayAmountUsd;
        decimal displayAmountBsS;

        if (isUsd)
        {
            wireAmountUsd = PricingHelper.RoundToDigital(rawInput);
            if (wireAmountUsd <= 0) return;
            wireAmountBsS = 0m;
            displayAmountUsd = wireAmountUsd;
            displayAmountBsS = PricingHelper.ToBsS(wireAmountUsd, rate);
        }
        else
        {
            // Apply specialized rounding to the input based on payment type
            wireAmountBsS = SelectedMethod.IsCash
                ? PricingHelper.RoundToCash(rawInput)
                : PricingHelper.RoundToDigital(rawInput);
            if (wireAmountBsS <= 0) return;
            wireAmountUsd = 0m;
            displayAmountBsS = wireAmountBsS;
            displayAmountUsd = PricingHelper.ToUSD(wireAmountBsS, rate);
        }

        // 8.185-T5 (S4/S5): validación dual-dominio espejo del gate del servidor (T3): rechazar
        // solo si el monto excede el saldo restante en USD Y en Bs.S — cubrir el total efectivo
        // del carrito no es sobrepago aunque difiera de la cuota canónica en USD.
        // CLEAN-05-RES: el saldo restante ya viene del preview canónico del servidor; no se
        // suma una tolerancia local fija que podría aceptar un sobrepago real.
        bool exceedsUsd = displayAmountUsd > RemainingBalanceUsd;
        bool exceedsBsS = displayAmountBsS > RemainingBalanceLocal;
        if (exceedsUsd && exceedsBsS)
        {
            ShowWarning("Monto Excedido", "El monto ingresado excede el saldo restante de la venta.");
            return;
        }

        if (SelectedMethod.RequiresReference && string.IsNullOrWhiteSpace(CurrentReference))
        {
            ShowWarning("Referencia Requerida", $"El método de pago '{SelectedMethod.Name}' requiere ingresar un número de referencia.");
            return;
        }

        // Rate-immune checkout: el cliente envía solo la pierna nativa ingresada y 0 en la
        // contraparte para que el servidor la derive a la tasa anclada sin falsos descuadres.
        var dto = new SalePaymentDto(SelectedMethod.Id, wireAmountUsd, wireAmountBsS, CurrentReference);
        Payments.Add(new CheckoutPaymentItem(dto, SelectedMethod.Name, displayAmountBsS, SelectedMethod.IsCash, displayAmountUsd));

        CurrentReference = string.Empty;
        RecalculateBalances();
    }

    [RelayCommand]
    private void RemovePayment(CheckoutPaymentItem? item)
    {
        if (item == null) return;
        Payments.Remove(item);
        RecalculateBalances();
    }

    [RelayCommand]
    private void EditPayment(CheckoutPaymentItem? item)
    {
        if (item == null) return;

        if (item.IsCustomerCredit)
        {
            if (string.Equals(item.CustomerCreditCurrency, "USD", StringComparison.OrdinalIgnoreCase))
            {
                CreditUsdInputText = item.AmountUsd.ToString("N2", CultureInfo.InvariantCulture);
            }
            else
            {
                CreditLocalInputText = item.AmountBsS.ToString("N2", CultureInfo.InvariantCulture);
            }

            Payments.Remove(item);
            RecalculateBalances();
            return;
        }

        var method = AvailableMethods.FirstOrDefault(m => m.Id == item.Dto.PaymentMethodId);
        string editedAmount = CurrencyDisplay.Number(IsUsdMethod(method) ? item.AmountUsd : item.AmountBsS, 2);

        SelectedMethod = method;
        CurrentReference = item.Dto.ReferenceNumber ?? string.Empty;

        Payments.Remove(item);
        RecalculateBalances();
        AmountBsSText = editedAmount;
        FocusAmountInput = true;
    }

    private void SetAmountToRemainingBalance()
    {
        if (IsUsdMethod(SelectedMethod))
        {
            decimal rate = ResolvePreviewRate();
            decimal balanceUsd = RemainingBalanceLocal > 0m && rate > 0m
                ? PricingHelper.ToUSD(RemainingBalanceLocal, rate)
                : RemainingBalanceUsd;
            AmountBsSText = CurrencyDisplay.Number(PricingHelper.RoundToDigital(balanceUsd), 2);
            return;
        }

        decimal balance = RemainingBalanceLocal;
        if (SelectedMethod != null && SelectedMethod.IsCash)
        {
            balance = PricingHelper.RoundToCash(balance);
        }
        
        // 44-checkout: el monto sugerido sigue el formato monetario activo (coma decimal).
        AmountBsSText = CurrencyDisplay.Number(balance, 2);
    }

    public static decimal ParseAmount(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0m;
        string clean = text.Trim();

        // 44-checkout: acepta ambos formatos monetarios (1.234,56 y 1,234.56) además de la
        // coma decimal simple, para que el monto sugerido formateado no rompa al agregarse.
        if (clean.Contains(',') && clean.Contains('.'))
        {
            clean = clean.LastIndexOf(',') > clean.LastIndexOf('.')
                ? clean.Replace(".", string.Empty).Replace(',', '.')
                : clean.Replace(",", string.Empty);
        }
        else if (clean.Contains(','))
        {
            clean = clean.Replace(',', '.');
        }

        if (decimal.TryParse(clean, NumberStyles.Any, CultureInfo.InvariantCulture, out var valInvariant))
            return valInvariant;

        if (decimal.TryParse(clean, NumberStyles.Any, CultureInfo.CurrentCulture, out var valCurrent))
            return valCurrent;

        return 0m;
    }

    private void ShowWarning(string title, string message)
    {
        if (_dialogService != null)
        {
            _dialogService.ShowWarning(title, message);
        }
    }

    private void ShowError(string title, string message)
    {
        if (_dialogService != null)
        {
            _dialogService.ShowError(title, message);
        }
    }
}

public class CheckoutPaymentItem
{
    public SalePaymentDto Dto { get; }
    public string MethodName { get; }
    public decimal AmountBsS { get; }
    public bool IsCash { get; }
    public string? CustomerCreditCurrency => Dto.CustomerCreditCurrency;
    public bool IsCustomerCredit => !string.IsNullOrWhiteSpace(Dto.CustomerCreditCurrency);
    public decimal AmountUsd { get; }
    public string ReferenceDisplay => string.IsNullOrWhiteSpace(Dto.ReferenceNumber) ? "—" : Dto.ReferenceNumber!;

    public CheckoutPaymentItem(SalePaymentDto dto, string methodName, decimal amountBsS, bool isCash)
        : this(dto, methodName, amountBsS, isCash, dto.Amount)
    {
    }

    public CheckoutPaymentItem(SalePaymentDto dto, string methodName, decimal amountBsS, bool isCash, decimal amountUsd)
    {
        Dto = dto;
        MethodName = methodName;
        AmountBsS = amountBsS;
        IsCash = isCash;
        AmountUsd = amountUsd;
    }
}
