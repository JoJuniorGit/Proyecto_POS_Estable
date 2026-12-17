using System;

namespace Core.Helpers;

/// <summary>
/// Regla compartida para referencias de pago: el flag RequiresReference del método decide si la
/// referencia es obligatoria; cuando lo es, se exige una longitud mínima de 5 caracteres sobre
/// el texto recortado.
/// </summary>
public static class PaymentReferenceRules
{
    public const int MinimumLength = 5;
    public const int MaximumLength = 100;

    public const string MinimumLengthMessage = "El número de referencia debe tener al menos 5 dígitos.";

    public static string? Normalize(string? reference)
        => string.IsNullOrWhiteSpace(reference) ? null : reference.Trim();

    public static bool MeetsMinimumLength(string? reference)
        => Normalize(reference) is { Length: >= MinimumLength };

    public static bool IsValidFor(bool requiresReference, string? reference)
        => !requiresReference || MeetsMinimumLength(reference);

    public static string MinimumLengthMessageFor(string? methodName = null)
        => string.IsNullOrWhiteSpace(methodName)
            ? MinimumLengthMessage
            : $"El número de referencia del método '{methodName}' debe tener al menos {MinimumLength} dígitos.";
}
