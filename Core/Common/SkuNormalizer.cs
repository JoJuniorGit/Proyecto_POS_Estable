namespace Core.Common;

/// <summary>
/// Single source of truth for product SKU normalization. SKUs are stored, searched and
/// uniqueness-checked with the same canonical value so case variants never split a product.
/// </summary>
public static class SkuNormalizer
{
    public const int MaxLength = 50;

    public static string Normalize(string? sku) => (sku ?? string.Empty).Trim().ToUpperInvariant();
}
