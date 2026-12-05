using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Core.Security;

/// <summary>
/// Lote 10 (S7): canonicalizacion del egreso de caja chica compartida por Backend.API (hash del
/// token) y Sales.Module (verificacion del ContextHash contra los montos/textos finales). El
/// contexto visible y el hash se derivan de los mismos valores normalizados; ExpenseId solo
/// participa cuando la operacion es una anulacion.
/// </summary>
public static class PettyCashExpenseCanonicalizer
{
    public const int MaxBeneficiaryLength = 150;
    public const int MaxConceptLength = 500;

    private const string DecimalFormat = "0.############################";

    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.Compiled);

    public static string NormalizeText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string normalized = WhitespaceRun.Replace(value.Trim(), " ");
        return normalized.Length > maxLength ? normalized[..maxLength] : normalized;
    }

    public static string ComputeHash(
        int sessionId,
        int currency,
        decimal amountBsS,
        decimal amountUsd,
        int category,
        bool isCancellation,
        int? expenseId,
        string? beneficiary,
        string? concept)
    {
        string canonicalJson = string.Concat(
            "{\"sessionId\":", sessionId.ToString(CultureInfo.InvariantCulture),
            ",\"currency\":", currency.ToString(CultureInfo.InvariantCulture),
            ",\"amountBsS\":", FormatDecimal(amountBsS),
            ",\"amountUsd\":", FormatDecimal(amountUsd),
            ",\"category\":", category.ToString(CultureInfo.InvariantCulture),
            ",\"isCancellation\":", isCancellation ? "true" : "false",
            ",\"expenseId\":", expenseId?.ToString(CultureInfo.InvariantCulture) ?? "null",
            ",\"beneficiary\":", JsonSerializer.Serialize(NormalizeText(beneficiary, MaxBeneficiaryLength)),
            ",\"concept\":", JsonSerializer.Serialize(NormalizeText(concept, MaxConceptLength)),
            "}");

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));
    }

    public static string BuildDisplayJson(
        int sessionId,
        int currency,
        decimal amountBsS,
        decimal amountUsd,
        int category,
        bool isCancellation,
        int? expenseId,
        string? beneficiary,
        string? concept)
        => JsonSerializer.Serialize(new
        {
            sessionId,
            currency,
            amountBsS,
            amountUsd,
            category,
            isCancellation,
            expenseId,
            beneficiary = NormalizeText(beneficiary, MaxBeneficiaryLength),
            concept = NormalizeText(concept, MaxConceptLength)
        });

    private static string FormatDecimal(decimal value)
        => value.ToString(DecimalFormat, CultureInfo.InvariantCulture);
}
