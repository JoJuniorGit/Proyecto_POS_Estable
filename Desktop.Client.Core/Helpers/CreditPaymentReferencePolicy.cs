using Core.Helpers;
using Desktop.Client.Services;

namespace Desktop.Client.Helpers;

/// <summary>
/// Regla única de referencia de pago para la UI: el flag <see cref="PaymentMethodDto.RequiresReference"/>
/// del método seleccionado decide si la referencia es obligatoria. Cuando lo es, se exigen al
/// menos 5 caracteres sobre el texto recortado.
/// </summary>
public static class CreditPaymentReferencePolicy
{
    public static bool RequiresReference(PaymentMethodDto? method)
        => method?.RequiresReference == true;

    public static bool HasValidReference(PaymentMethodDto? method, string? reference)
        => !RequiresReference(method) || PaymentReferenceRules.MeetsMinimumLength(reference);

    public static string RequiredMessage(string? methodName)
    {
        string normalizedName = methodName?.Trim() ?? string.Empty;
        return string.IsNullOrWhiteSpace(normalizedName)
            ? "El método de pago seleccionado requiere un número de referencia."
            : $"El método de pago '{normalizedName}' requiere un número de referencia.";
    }

    /// <summary>Null cuando la referencia cumple; mensaje de bloqueo cuando falta o es demasiado corta.</summary>
    public static string? ValidationMessage(PaymentMethodDto? method, string? reference)
    {
        if (!RequiresReference(method))
        {
            return null;
        }

        string methodName = method?.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(reference))
        {
            return RequiredMessage(methodName);
        }

        return PaymentReferenceRules.MeetsMinimumLength(reference)
            ? null
            : PaymentReferenceRules.MinimumLengthMessageFor(methodName);
    }
}
