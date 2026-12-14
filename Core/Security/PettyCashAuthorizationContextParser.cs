using System;
using System.Globalization;
using System.Text.Json;

namespace Core.Security;

/// <summary>
/// Audit Round 4 (#6): ONE shared fail-closed parser for the display ContextJson of a petty-cash
/// authorization grant, used identically by the expense path (Sales.Module PettyCashService) and
/// the resolver-hierarchy check (AuthorizationService). <c>isCancellation</c> is a REQUIRED JSON
/// boolean and <c>amountUsd</c> is REQUIRED and non-negative; a missing/non-boolean flag or a
/// missing/invalid amount fails closed (returns false) with NO fail-open defaults. Property
/// lookup is exact first, then case-insensitive, matching the canonical display JSON emitted by
/// <see cref="PettyCashExpenseCanonicalizer.BuildDisplayJson"/>.
/// </summary>
public static class PettyCashAuthorizationContextParser
{
    public static bool TryParse(string? contextJson, out decimal amountUsd, out bool isCancellation)
    {
        amountUsd = 0m;
        isCancellation = false;

        if (string.IsNullOrWhiteSpace(contextJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(contextJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!TryGetJsonPropertyIgnoreCase(root, "isCancellation", out var cancelElement)
                || cancelElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return false;
            }

            isCancellation = cancelElement.GetBoolean();

            if (!TryGetJsonPropertyIgnoreCase(root, "amountUsd", out var usdElement)
                || !TryReadDecimal(usdElement, out amountUsd)
                || amountUsd < 0m)
            {
                amountUsd = 0m;
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            amountUsd = 0m;
            isCancellation = false;
            return false;
        }
    }

    private static bool TryGetJsonPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryReadDecimal(JsonElement element, out decimal value)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out value))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.String
            && decimal.TryParse(element.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0m;
        return false;
    }
}
