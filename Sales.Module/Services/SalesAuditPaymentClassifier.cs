using System.Globalization;
using System.Text;
using Core.DTOs;

namespace Sales.Module.Services;

/// <summary>
/// Clasifica un medio de pago en las tres listas de revisión de la Auditoría a partir de su
/// nombre normalizado (sin acentos ni mayúsculas). Los medios fuera de las tres marcas
/// (efectivo, divisas, Zelle, métodos personalizados) no participan de la Auditoría.
/// </summary>
public static class SalesAuditPaymentClassifier
{
    public static SalesAuditPaymentCategory? Classify(string? paymentMethodName)
    {
        var normalized = Normalize(paymentMethodName);
        if (normalized.Length == 0)
        {
            return null;
        }

        if (normalized.Contains("biopago", StringComparison.Ordinal))
        {
            return SalesAuditPaymentCategory.Biopago;
        }

        if (normalized.Contains("transferencia", StringComparison.Ordinal)
            || normalized.Contains("pago movil", StringComparison.Ordinal)
            || normalized.Contains("transfer", StringComparison.Ordinal))
        {
            return SalesAuditPaymentCategory.TransferenciaPagoMovil;
        }

        if (normalized.Contains("punto", StringComparison.Ordinal)
            || normalized.Contains("tarjeta", StringComparison.Ordinal)
            || normalized.Contains("tdd", StringComparison.Ordinal)
            || normalized.Contains("tdc", StringComparison.Ordinal))
        {
            return SalesAuditPaymentCategory.Punto;
        }

        return null;
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            builder.Append(char.ToLowerInvariant(character));
        }

        return builder.ToString().Normalize(NormalizationForm.FormC).Trim();
    }
}
