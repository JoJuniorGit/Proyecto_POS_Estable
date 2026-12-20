using System;
using System.Linq;

namespace Core.Helpers;

/// <summary>
/// Regla compartida para referencias de pago: el flag RequiresReference del método decide si la
/// referencia es obligatoria; toda referencia provista debe contener solo dígitos y, cuando es
/// obligatoria, se exige una longitud mínima de 5 caracteres sobre el texto recortado.
/// </summary>
public static class PaymentReferenceRules
{
    public const int MinimumLength = 5;
    public const int MaximumLength = 100;

    public const string MinimumLengthMessage = "El número de referencia debe tener al menos 5 dígitos.";

    public static string? Normalize(string? reference)
        => string.IsNullOrWhiteSpace(reference) ? null : reference.Trim();

    /// <summary>Referencia provista que contiene únicamente dígitos ASCII.</summary>
    public static bool IsDigitsOnly(string? reference)
        => Normalize(reference) is { } normalized && normalized.All(char.IsAsciiDigit);

    /// <summary>Referencia provista con solo dígitos y la longitud mínima exigida.</summary>
    public static bool IsValidReference(string? reference)
        => Normalize(reference) is { Length: >= MinimumLength } normalized
           && normalized.All(char.IsAsciiDigit);

    /// <summary>
    /// Una referencia vacía es válida solo si el método no la exige; una provista debe ser
    /// numérica y, cuando es obligatoria, cumplir la longitud mínima.
    /// </summary>
    public static bool IsValidFor(bool requiresReference, string? reference)
        => Normalize(reference) is { } normalized
            ? normalized.All(char.IsAsciiDigit) && (!requiresReference || normalized.Length >= MinimumLength)
            : !requiresReference;

    public static string MinimumLengthMessageFor(string? methodName = null)
        => string.IsNullOrWhiteSpace(methodName)
            ? MinimumLengthMessage
            : $"El número de referencia del método '{methodName}' debe tener al menos {MinimumLength} dígitos.";

    public static string DigitsOnlyMessageFor(string? methodName = null)
        => string.IsNullOrWhiteSpace(methodName)
            ? "El número de referencia debe contener solo números."
            : $"El número de referencia del método '{methodName}' debe contener solo números.";
}
