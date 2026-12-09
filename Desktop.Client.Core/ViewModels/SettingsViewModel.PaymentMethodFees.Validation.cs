using Desktop.Client.Services;
using Desktop.Client.Validation;
using System;
using System.Linq;

namespace Desktop.Client.ViewModels;

/// <summary>
/// F4-WU1 (Paso 14): validación local del formulario de comisiones. Reproduce las reglas del
/// servicio F3 (porcentaje 0-100 exclusivo del 0, fijo positivo, vigencia ordenada y moneda
/// obligatoria) y agrega el nombre libre del método: trim, espacios colapsados y 2-80 caracteres.
/// El texto numérico usa el mismo parser estricto del editor (solo dígitos, un separador y hasta
/// dos decimales), por lo que un valor inválido nunca llega a la API.
/// </summary>
public partial class SettingsViewModel
{
    public const int FeeMethodNameMinLength = 2;
    public const int FeeMethodNameMaxLength = 80;

    private enum FeeValidationTarget
    {
        None,
        Method,
        Value,
        Date,
        Currency,
        Type
    }

    private bool TryBuildFeeValues(
        out string normalizedMethodName,
        out PaymentMethodFeeTypeClient feeType,
        out decimal? percentage,
        out decimal? fixedAmount,
        out DateTime effectiveFromUtc,
        out DateTime? effectiveToUtc,
        out string error)
    {
        normalizedMethodName = string.Empty;
        percentage = null;
        fixedAmount = null;
        effectiveFromUtc = DateTime.UtcNow;
        effectiveToUtc = null;
        error = string.Empty;
        feeType = SelectedFeeTypeOption?.Value ?? PaymentMethodFeeTypeClient.Percentage;

        if (!TryValidateFeeMethodName(out normalizedMethodName, out error))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(FeeCurrencyCode))
        {
            error = "La moneda de la comisión es obligatoria.";
            return false;
        }

        if (!FeeEffectiveFromDate.HasValue)
        {
            error = "La fecha de inicio de vigencia es obligatoria.";
            return false;
        }

        effectiveFromUtc = DateTime.SpecifyKind(FeeEffectiveFromDate.Value.Date, DateTimeKind.Utc);
        if (FeeEffectiveToDate.HasValue)
        {
            effectiveToUtc = DateTime.SpecifyKind(FeeEffectiveToDate.Value.Date, DateTimeKind.Utc);
            if (effectiveFromUtc >= effectiveToUtc.Value)
            {
                error = "La fecha de inicio de vigencia debe ser anterior a la fecha de fin de vigencia.";
                return false;
            }
        }

        switch (feeType)
        {
            case PaymentMethodFeeTypeClient.Percentage:
                if (!TryParsePercentage(out var parsedPercentage, out error))
                {
                    return false;
                }

                percentage = parsedPercentage;
                return true;

            case PaymentMethodFeeTypeClient.Fixed:
                if (!TryParseFixedAmount(out var parsedFixed, out error) || parsedFixed <= 0m)
                {
                    error = "El monto fijo de comisión debe ser mayor que cero.";
                    return false;
                }

                fixedAmount = parsedFixed;
                return true;

            case PaymentMethodFeeTypeClient.PercentagePlusFixed:
                if (!TryParsePercentage(out var combinedPercentage, out error))
                {
                    return false;
                }

                decimal combinedFixed = 0m;
                if (!string.IsNullOrWhiteSpace(FeeFixedAmountText)
                    && (!TryParseFixedAmount(out combinedFixed, out error) || combinedFixed < 0m))
                {
                    if (string.IsNullOrEmpty(error))
                    {
                        error = "El monto fijo de comisión no puede ser negativo.";
                    }

                    return false;
                }

                percentage = combinedPercentage;
                fixedAmount = combinedFixed;
                return true;

            default:
                error = "El tipo de comisión seleccionado no es válido.";
                return false;
        }
    }

    private bool TryValidateFeeMethodName(out string normalized, out string error)
    {
        normalized = NormalizeFeeMethodName(FeePaymentMethodName);
        error = string.Empty;

        if (normalized.Length == 0)
        {
            error = "Ingrese o seleccione un método de pago.";
            return false;
        }

        if (normalized.Length < FeeMethodNameMinLength)
        {
            error = $"El nombre del método de pago debe tener al menos {FeeMethodNameMinLength} caracteres.";
            return false;
        }

        if (normalized.Length > FeeMethodNameMaxLength)
        {
            error = $"El nombre del método de pago no puede superar los {FeeMethodNameMaxLength} caracteres.";
            return false;
        }

        return true;
    }

    private bool TryParsePercentage(out decimal percentage, out string error)
    {
        percentage = 0m;
        if (!PercentageInputParser.TryParse(FeePercentageText, out percentage))
        {
            error = "Ingrese un porcentaje válido (solo números y hasta 2 decimales).";
            return false;
        }

        if (percentage <= 0m || percentage > 100m)
        {
            error = "El porcentaje de comisión debe ser mayor que cero y menor o igual a 100.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private bool TryParseFixedAmount(out decimal fixedAmount, out string error)
    {
        if (!PercentageInputParser.TryParse(FeeFixedAmountText, out fixedAmount))
        {
            error = "Ingrese un monto válido (solo números y hasta 2 decimales).";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private void RevalidateFeeRuleForm()
    {
        if (!IsFeeRuleFormVisible)
        {
            FeeRuleValidationMessage = string.Empty;
            FeeMethodNameHasError = false;
            FeeValueHasError = false;
            FeeDateHasError = false;
            NotifyFeeRuleSaveState();
            return;
        }

        var isValid = TryBuildFeeValues(
            out _,
            out _,
            out _,
            out _,
            out _,
            out _,
            out var error);

        FeeRuleValidationMessage = isValid ? string.Empty : error;
        FeeMethodNameHasError = !isValid && IsFeeMethodError(error);
        FeeValueHasError = !isValid && IsFeeValueError(error);
        FeeDateHasError = !isValid && IsFeeDateError(error);
        NotifyFeeRuleSaveState();
    }

    private void NotifyFeeRuleSaveState()
    {
        OnPropertyChanged(nameof(CanSaveFeeRule));
        SaveFeeRuleCommand.NotifyCanExecuteChanged();
    }

    private static bool IsFeeMethodError(string message) =>
        message.StartsWith("Ingrese o seleccione", StringComparison.Ordinal)
        || message.StartsWith("El nombre del método", StringComparison.Ordinal);

    private static bool IsFeeDateError(string message) =>
        message.StartsWith("La fecha", StringComparison.Ordinal);

    private static bool IsFeeValueError(string message) =>
        message.StartsWith("Ingrese un porcentaje", StringComparison.Ordinal)
        || message.StartsWith("Ingrese un monto", StringComparison.Ordinal)
        || message.StartsWith("El porcentaje", StringComparison.Ordinal)
        || message.StartsWith("El monto fijo", StringComparison.Ordinal);

    internal static string NormalizeFeeMethodName(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private void ReplaceFeeRule(PaymentMethodFeeRuleClientDto saved)
    {
        for (var index = 0; index < PaymentMethodFeeRules.Count; index++)
        {
            if (PaymentMethodFeeRules[index].Id == saved.Id)
            {
                PaymentMethodFeeRules[index] = saved;
                return;
            }
        }

        PaymentMethodFeeRules.Add(saved);
    }

    private void SyncFeeEligiblePaymentMethods()
    {
        FeeEligiblePaymentMethods.Clear();
        foreach (var method in PaymentMethods.Where(method => !method.IsCash && !method.IsDeleted))
        {
            FeeEligiblePaymentMethods.Add(method);
        }

        if (SelectedFeePaymentMethod != null
            && !FeeEligiblePaymentMethods.Any(method => method.Id == SelectedFeePaymentMethod.Id))
        {
            SelectedFeePaymentMethod = FeeEligiblePaymentMethods.FirstOrDefault();
        }
    }

    private void RefreshFeeCurrencyOptions()
    {
        var localCode = CurrencyDisplay.LocalCurrencyCode;
        var codes = new[] { "USD", localCode }
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        FeeCurrencyOptions.Clear();
        foreach (var code in codes)
        {
            FeeCurrencyOptions.Add(code);
        }

        if (!FeeCurrencyOptions.Contains(FeeCurrencyCode, StringComparer.Ordinal))
        {
            FeeCurrencyCode = FeeCurrencyOptions.FirstOrDefault() ?? "USD";
        }
    }

    private static string FormatFeeDecimal(decimal? value)
    {
        if (!value.HasValue)
        {
            return string.Empty;
        }

        return CurrencyDisplay.Number(value.Value, 4).TrimEnd('0').TrimEnd('.', ',');
    }
}
