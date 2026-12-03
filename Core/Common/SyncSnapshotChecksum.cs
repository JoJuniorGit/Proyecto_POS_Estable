using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Core.DTOs;

namespace Core.Common;

/// <summary>
/// Handoff 02 (S2): checksum canónico del catálogo. El cliente reconstruye las mismas líneas con
/// lo recibido y detecta corrupción o mezcla de páginas. Orden estable por SyncId (no por Id
/// local), de modo que el valor no depende de la base que lo generó.
/// </summary>
public static class SyncSnapshotChecksum
{
    public static string Compute(
        IEnumerable<SyncSnapshotProductDto> products,
        IEnumerable<SyncSnapshotCategoryDto> categories)
    {
        ArgumentNullException.ThrowIfNull(products);
        ArgumentNullException.ThrowIfNull(categories);

        var lines = new List<string>();
        foreach (var product in products.OrderBy(candidate => candidate.SyncId))
        {
            lines.Add(ProductLine(
                product.SyncId,
                product.SKU,
                product.PriceRetailUsd,
                product.PriceWholesaleUsd,
                product.ActivePriceVersion?.SyncId,
                product.ActivePriceVersion?.VersionNumber));
        }

        foreach (var category in categories.OrderBy(candidate => candidate.SyncId))
        {
            lines.Add(CategoryLine(category.SyncId, category.NormalizedName, category.ParentCategorySyncId));
        }

        return Hash(string.Join('\n', lines));
    }

    public static string ProductLine(
        Guid syncId,
        string sku,
        decimal priceRetailUsd,
        decimal priceWholesaleUsd,
        Guid? activeVersionSyncId,
        int? versionNumber)
        => string.Join('|',
            "p",
            syncId.ToString("D"),
            sku,
            priceRetailUsd.ToString(CultureInfo.InvariantCulture),
            priceWholesaleUsd.ToString(CultureInfo.InvariantCulture),
            activeVersionSyncId?.ToString("D") ?? "-",
            versionNumber?.ToString(CultureInfo.InvariantCulture) ?? "-");

    public static string CategoryLine(Guid syncId, string normalizedName, Guid? parentCategorySyncId)
        => string.Join('|',
            "c",
            syncId.ToString("D"),
            normalizedName,
            parentCategorySyncId?.ToString("D") ?? "-");

    public static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
