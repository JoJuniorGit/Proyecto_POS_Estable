using System.Text;

namespace Core.Common;

/// <summary>
/// Handoff 02 (D9): clave de dedupe de producto. Trim, mayúsculas invariantes y sin espacios
/// internos; el nombre nunca participa. La misma normalización se aplica al SKU entrante y al
/// existente antes de comparar.
/// </summary>
public static class SkuNormalizer
{
    public static string Normalize(string? sku)
    {
        if (string.IsNullOrWhiteSpace(sku))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(sku.Length);
        foreach (var character in sku.Trim())
        {
            if (!char.IsWhiteSpace(character))
            {
                builder.Append(char.ToUpperInvariant(character));
            }
        }

        return builder.ToString();
    }
}
