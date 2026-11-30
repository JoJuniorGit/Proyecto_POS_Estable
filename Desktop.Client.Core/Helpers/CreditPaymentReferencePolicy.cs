using System;
using System.Globalization;
using System.Text;
using Desktop.Client.Services;

namespace Desktop.Client.Helpers;

/// <summary>
/// Regla del abono CxC: el número de referencia sólo es obligatorio para transferencia o Pago Móvil.
/// El flag genérico <see cref="PaymentMethodDto.RequiresReference"/> sigue gobernando otros flujos
/// (por ejemplo, el cobro de una venta); en CxC se ignora para no exigir comprobante en tarjeta.
/// </summary>
public static class CreditPaymentReferencePolicy
{
    public static bool RequiresReference(PaymentMethodDto? method)
    {
        if (method is null || string.IsNullOrWhiteSpace(method.Name))
        {
            return false;
        }

        string normalized = Normalize(method.Name);
        return normalized.Contains("transferencia", StringComparison.Ordinal)
            || normalized.Contains("pago movil", StringComparison.Ordinal);
    }

    private static string Normalize(string value)
    {
        string decomposed = value.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);

        foreach (char character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            builder.Append(char.IsLetterOrDigit(character) ? character : ' ');
        }

        return string.Join(" ", builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
