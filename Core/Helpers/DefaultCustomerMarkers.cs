using System;
using System.Globalization;
using System.Text;

namespace Core.Helpers;

/// <summary>
/// Exact markers of the generic / walk-in customer, shared by backend and desktop.
/// Name matching uses the two canonical prefixes only (never a substring "general"), so real
/// businesses such as "Comercial General C.A." keep their registered-customer treatment.
/// </summary>
public static class DefaultCustomerMarkers
{
    private const string GenericDocumentId = "V-00000000";

    public static bool IsDefaultCustomer(bool isDefault, string? documentId, string? fullName)
    {
        if (isDefault)
        {
            return true;
        }

        if (string.Equals(documentId?.Trim(), GenericDocumentId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string name = RemoveDiacritics((fullName ?? string.Empty).Trim());
        return name.StartsWith("Consumidor Final", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Cliente General", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Typed names arrive with or without accents ("Cliente Generál"), so the prefix check
    /// compares the canonical form while non-spacing marks are ignored.
    /// </summary>
    private static string RemoveDiacritics(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);
        foreach (char character in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }
}
