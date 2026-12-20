using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Core.Helpers;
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

    [RelayCommand(CanExecute = nameof(CanAddPayment))]
    private void AddPayment()
    {
        if (SelectedMethod == null)
        {
            ShowWarning("Método Requerido", "Por favor seleccione un método de pago antes de agregar el pago.");
            return;
        }

        if (IsSalesLocked)
        {
            ShowWarning("Ventas Cerradas", ShiftOperationalLockConstants.SalesLockedMessage);
            return;
        }

        if (IsCashOperationsLocked && SelectedMethod.IsCash)
        {
            ShowWarning("Efectivo Bloqueado", ShiftOperationalLockConstants.CashOperationsLockedMessage);
            return;
        }

        if (IsPaymentLimitReached)
        {
            ShowWarning("Límite de Pagos", Core.Constants.PaymentLimits.MaxPaymentsReachedMessage);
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
            wireAmountUsd = PricingCalculator.RoundToDigital(rawInput);
            if (wireAmountUsd <= 0) return;
            wireAmountBsS = 0m;
            displayAmountUsd = wireAmountUsd;
            displayAmountBsS = PricingCalculator.ToBsS(wireAmountUsd, rate);
        }
        else
        {
            // S1: todos los métodos (efectivo y electrónicos) aceptan 2 decimales.
            wireAmountBsS = PricingCalculator.RoundToDigital(rawInput);
            if (wireAmountBsS <= 0) return;
            wireAmountUsd = 0m;
            displayAmountBsS = wireAmountBsS;
            displayAmountUsd = PricingCalculator.ToUSD(wireAmountBsS, rate);
        }

        // 8.185-T5 (S4/S5): validación dual-dominio espejo del gate del servidor (T3): rechazar
        // solo si el monto excede el saldo restante en USD Y en Bs.S — cubrir el total efectivo
        // del carrito no es sobrepago aunque difiera de la cuota canónica en USD.
        // CLEAN-05-RES: el saldo restante ya viene del preview canónico del servidor; no se
        // suma una tolerancia local fija que podría aceptar un sobrepago real.
        decimal electronicOverToleranceBsS = _preview?.ApplySaleTolerancesToElectronicMethods == true
            ? Math.Max(0m, _preview.SaleOverpaymentToleranceBsS)
            : 0m;
        bool exceedsUsd = displayAmountUsd > RemainingBalanceUsd;
        bool exceedsBsS = displayAmountBsS > RemainingBalanceLocal + electronicOverToleranceBsS;
        // S3 (1.7): el efectivo físico (IsCash) puede sobrepagarse para calcular vuelto
        // (p. ej. $10 sobre una venta de $1); los métodos electrónicos conservan el rechazo
        // salvo cuando ApplySaleTolerancesToElectronicMethods permite hasta SaleOverpaymentToleranceBsS.
        if (!SelectedMethod.IsCash && exceedsUsd && exceedsBsS)
        {
            ShowWarning("Monto Excedido", "El monto ingresado excede el saldo restante de la venta.");
            return;
        }

        string reference = PaymentReferenceRules.Normalize(CurrentReference) ?? string.Empty;
        if (SelectedMethod.RequiresReference && reference.Length == 0)
        {
            ShowWarning("Referencia Requerida", $"El método de pago '{SelectedMethod.Name}' requiere un número de referencia.");
            return;
        }
        if (SelectedMethod.RequiresReference && !PaymentReferenceRules.MeetsMinimumLength(reference))
        {
            ShowWarning("Referencia Requerida", PaymentReferenceRules.MinimumLengthMessageFor(SelectedMethod.Name));
            return;
        }

        // Rate-immune checkout: el cliente envía solo la pierna nativa ingresada y 0 en la
        // contraparte para que el servidor la derive a la tasa anclada sin falsos descuadres.
        var dto = new SalePaymentDto(SelectedMethod.Id, wireAmountUsd, wireAmountBsS, string.IsNullOrEmpty(reference) ? null : reference);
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
                ? PricingCalculator.ToUSD(RemainingBalanceLocal, rate)
                : RemainingBalanceUsd;
            AmountBsSText = CurrencyDisplay.Number(PricingCalculator.RoundToDigital(balanceUsd), 2);
            return;
        }

        // S1: el remanente sugerido conserva los centavos en todos los métodos (sin RoundToCash).
        decimal balance = RemainingBalanceLocal;

        // 44-checkout: el monto sugerido sigue el formato monetario activo (coma decimal).
        AmountBsSText = CurrencyDisplay.Number(balance, 2);
    }

    public static decimal ParseAmount(string text) => DesktopMoneyParser.ParseOrZero(text);

    /// <summary>
    /// S3/S7: true solo si todos los tenders efectivos del cobro son Bs.S/locales (incluye los
    /// pagos persistidos del pedido en modo override). Cualquier tender USD/otra moneda lo apaga.
    /// </summary>
    public bool PaymentsAreBsSOnly
    {
        get
        {
            bool sawTender = false;
            foreach (var payment in Payments)
            {
                if (payment.Dto.Amount <= 0m && payment.Dto.AmountBsS <= 0m)
                {
                    continue;
                }

                sawTender = true;
                if (!IsBsSOnlyTender(payment.Dto, payment.MethodName))
                {
                    return false;
                }
            }

            if (IsOverrideMode && OverrideSale != null)
            {
                foreach (var payment in OverrideSale.Payments)
                {
                    if (payment.Amount <= 0m && payment.AmountBsS <= 0m)
                    {
                        continue;
                    }

                    sawTender = true;
                    if (!IsBsSOnlyTender(payment))
                    {
                        return false;
                    }
                }
            }

            return sawTender;
        }
    }

    private bool IsBsSOnlyTender(SalePaymentDto dto, string? methodNameHint)
    {
        if (!string.IsNullOrWhiteSpace(dto.CustomerCreditCurrency))
        {
            return ChangeDistributionViewModel.IsLocalCurrencyCode(dto.CustomerCreditCurrency);
        }

        var method = AvailableMethods.FirstOrDefault(m => m.Id == dto.PaymentMethodId);
        if (method != null)
        {
            return ChangeDistributionViewModel.IsLocalCurrencyCode(
                ChangeDistributionViewModel.ResolveMethodCurrencyCode(method, methodNameHint));
        }

        return !IsUsdTenderFallback(methodNameHint, dto.Amount, dto.AmountBsS);
    }

    private bool IsBsSOnlyTender(Core.DTOs.SalePaymentDto dto)
    {
        if (!string.IsNullOrWhiteSpace(dto.CustomerCreditCurrency))
        {
            return ChangeDistributionViewModel.IsLocalCurrencyCode(dto.CustomerCreditCurrency);
        }

        var method = AvailableMethods.FirstOrDefault(m => m.Id == dto.PaymentMethodId);
        if (method != null)
        {
            return ChangeDistributionViewModel.IsLocalCurrencyCode(
                ChangeDistributionViewModel.ResolveMethodCurrencyCode(method, dto.PaymentMethodName));
        }

        if (!string.IsNullOrWhiteSpace(dto.CurrencyCode))
        {
            return ChangeDistributionViewModel.IsLocalCurrencyCode(dto.CurrencyCode);
        }

        return !IsUsdTenderFallback(dto.PaymentMethodName, dto.Amount, dto.AmountBsS);
    }

    private static bool IsUsdTenderFallback(string? methodName, decimal amountUsd, decimal amountBsS)
        => (!string.IsNullOrWhiteSpace(methodName) && methodName.Contains("USD", StringComparison.OrdinalIgnoreCase))
            || (amountUsd > 0m && amountBsS <= 0m);

    /// <summary>
    /// S4/S7: resuelve si el vuelto requiere el modal multi-leg antes de completar la venta.
    /// Con automatismo activo y tenders 100% Bs.S devuelve (true, null) para la ruta automática
    /// del backend; si el modal se cancela devuelve Proceed=false sin tocar la venta ni la clave.
    /// </summary>
    private async Task<(bool Proceed, IReadOnlyList<ChangeLegRequestDto>? Legs)> ResolveChangeLegsForCompletionAsync(
        SaleDto targetSale,
        List<SalePaymentDto> rawPayments)
    {
        if (!HasChange && ChangeDueLocal <= 0m)
        {
            return (true, null);
        }

        bool autoEnabled = _preview?.AutoBsSChangeEnabled ?? true;
        bool paymentsAreBsSOnly = PaymentsAreBsSOnly;
        if (!ChangeDistributionViewModel.ShouldOpenChangeDistributionModal(autoEnabled, paymentsAreBsSOnly))
        {
            return (true, null);
        }

        if (_dialogService == null)
        {
            ShowWarning("Vuelto Requerido", "Debe distribuir el vuelto antes de finalizar el cobro.");
            return (false, null);
        }

        var viewModel = new ChangeDistributionViewModel(
            SelectablePaymentMethods,
            ChangeDueLocal,
            ChangeDueUsd,
            // Misma tasa anclada (4 decimales) que el servidor aplicará a los tramos USD del vuelto.
            _preview?.AppliedRate > 0m ? _preview.AppliedRate : ResolvePreviewRate(),
            paymentsAreBsSOnly,
            cashBsSSettlementToleranceBsS: _preview?.CashBsSSettlementToleranceBsS ?? ChangeDistributionViewModel.DefaultToleranceBsS,
            changeShortfallToleranceBsS: _preview?.ChangeShortfallToleranceBsS ?? ChangeDistributionViewModel.DefaultToleranceBsS,
            changeOverpaymentToleranceBsS: _preview?.ChangeOverpaymentToleranceBsS ?? ChangeDistributionViewModel.DefaultToleranceBsS)
        {
            SubmitAsync = legsToSubmit => SubmitChangeLegsAsync(targetSale, rawPayments, legsToSubmit)
        };

        IReadOnlyList<ChangeLegRequestDto>? legs;
        try
        {
            legs = await _dialogService.ShowChangeDistributionDialogAsync(viewModel);
        }
        catch (System.Exception ex)
        {
            ShowError("Vuelto", $"No se pudo abrir la distribución del vuelto: {ex.Message}");
            return (false, null);
        }

        if (legs == null || legs.Count == 0)
        {
            return (false, null);
        }

        return (true, legs);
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
