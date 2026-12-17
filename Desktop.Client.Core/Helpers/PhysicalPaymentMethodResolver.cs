using System;
using System.Collections.Generic;
using System.Linq;
using Desktop.Client.Services;

namespace Desktop.Client.Helpers;

/// <summary>
/// Resuelve el método físico por defecto de la gaveta para una moneda, con la misma regla que
/// <c>resolveDefaultPhysicalPaymentMethod</c> del cliente Web: activo, no borrado, IsCash y
/// moneda canónica coincidente; ordena por DisplayOrder y luego por Id.
/// </summary>
public static class PhysicalPaymentMethodResolver
{
    public static PaymentMethodDto? ResolveDefaultPhysicalPaymentMethod(
        IEnumerable<PaymentMethodDto>? methods,
        string? localCurrencyCode)
    {
        string? target = CanonicalizeCurrency(localCurrencyCode);
        if (target is null || methods is null)
        {
            return null;
        }

        return methods
            .Where(method => method is not null
                && method.IsActive
                && !method.IsDeleted
                && method.IsCash
                && string.Equals(CanonicalizeCurrency(method.Currency), target, StringComparison.OrdinalIgnoreCase))
            .OrderBy(method => method.DisplayOrder)
            .ThenBy(method => method.Id)
            .FirstOrDefault();
    }

    private static string? CanonicalizeCurrency(string? code)
    {
        string raw = (code ?? string.Empty).Trim().ToUpperInvariant();
        if (raw.Length == 0)
        {
            return null;
        }

        if (raw == "$")
        {
            return "USD";
        }

        if (raw is "BS.S" or "BSS" or "VES")
        {
            return "VES";
        }

        return raw.Length == 3 ? raw : null;
    }
}
