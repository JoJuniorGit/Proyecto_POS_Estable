using System.Text.Json;
using Core.Entities;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Module.Services;

/// <summary>
/// Handoff 02 (D5): único punto de creación de versiones de precio. Las versiones son
/// append-only; este writer también deja la proyección de compatibilidad del producto alineada
/// con la versión recién creada (ver odd/tasks/sync-catalogo-precios.md, A1).
/// </summary>
public static class ProductPriceVersionWriter
{
    /// <summary>
    /// Crea la versión con los valores actuales del producto y mueve el puntero activo. El
    /// llamador debe persistir con SaveChanges (la FK se resuelve por navegación).
    /// </summary>
    public static async Task<ProductPriceVersion> AppendAsync(
        InventoryDbContext context,
        Product product,
        ProductPriceVersionSource source,
        Guid? sourceRefSyncId = null,
        Guid? batchSyncId = null,
        DateTime? effectiveAtUtc = null,
        DateTime? createdAtUtc = null,
        int? createdBy = null,
        bool journal = false,
        bool resolveVersionNumberFromDatabase = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(product);

        var version = await BuildAsync(
            context,
            product,
            source,
            sourceRefSyncId,
            batchSyncId,
            effectiveAtUtc,
            createdAtUtc,
            createdBy,
            resolveVersionNumberFromDatabase,
            cancellationToken);

        context.ProductPriceVersions.Add(version);
        context.Entry(product).Reference(candidate => candidate.ActivePriceVersion).CurrentValue = version;
        if (journal)
        {
            JournalVersion(context, product, version, createdBy);
        }

        return version;
    }

    /// <summary>
    /// Crea una versión con valores explícitos (push de otro dispositivo). Si
    /// <paramref name="activate"/> es true, mueve el puntero y la proyección del producto; si no,
    /// la versión queda solo en el historial (la activa sigue siendo la ganadora LWW).
    /// </summary>
    public static async Task<ProductPriceVersion> AppendVersionAsync(
        InventoryDbContext context,
        Product product,
        Guid syncId,
        decimal priceUsd,
        decimal priceRetailUsd,
        decimal priceWholesaleUsd,
        decimal profitMarginRetail,
        decimal profitMarginWholesale,
        Core.DTOs.RoundingRuleType? roundingRuleUsd,
        Core.DTOs.RoundingRuleType? roundingRuleCashBs,
        ProductPriceVersionSource source,
        Guid? sourceRefSyncId,
        Guid? batchSyncId,
        DateTime effectiveAtUtc,
        DateTime createdAtUtc,
        int? createdBy,
        bool activate,
        bool journal = false,
        bool resolveVersionNumberFromDatabase = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(product);

        var versionNumber = await ResolveNextVersionNumberAsync(
            context,
            product,
            resolveVersionNumberFromDatabase,
            cancellationToken);
        product.PriceVersionCounter = versionNumber;
        var version = new ProductPriceVersion
        {
            SyncId = syncId == Guid.Empty ? Guid.CreateVersion7() : syncId,
            ProductId = product.Id,
            Product = product,
            VersionNumber = versionNumber,
            PriceUsd = priceUsd,
            PriceRetailUsd = priceRetailUsd,
            PriceWholesaleUsd = priceWholesaleUsd,
            ProfitMarginRetail = profitMarginRetail,
            ProfitMarginWholesale = profitMarginWholesale,
            RoundingRuleUsd = roundingRuleUsd,
            RoundingRuleCashBs = roundingRuleCashBs,
            Source = source,
            SourceRefSyncId = sourceRefSyncId,
            BatchSyncId = batchSyncId,
            EffectiveAtUtc = effectiveAtUtc,
            CreatedAtUtc = createdAtUtc,
            CreatedBy = createdBy
        };

        context.ProductPriceVersions.Add(version);
        if (activate)
        {
            Activate(product, version);
        }

        if (journal)
        {
            JournalVersion(context, product, version, createdBy);
        }

        return version;
    }

    private static async Task<ProductPriceVersion> BuildAsync(
        InventoryDbContext context,
        Product product,
        ProductPriceVersionSource source,
        Guid? sourceRefSyncId,
        Guid? batchSyncId,
        DateTime? effectiveAtUtc,
        DateTime? createdAtUtc,
        int? createdBy,
        bool resolveVersionNumberFromDatabase,
        CancellationToken cancellationToken)
    {
        var versionNumber = await ResolveNextVersionNumberAsync(
            context,
            product,
            resolveVersionNumberFromDatabase,
            cancellationToken);
        product.PriceVersionCounter = versionNumber;
        var now = DateTime.UtcNow;
        var version = new ProductPriceVersion
        {
            SyncId = Guid.CreateVersion7(),
            ProductId = product.Id,
            Product = product,
            VersionNumber = versionNumber,
            PriceUsd = product.PriceUSD,
            PriceRetailUsd = product.PriceRetailUSD,
            PriceWholesaleUsd = product.PriceWholesaleUSD,
            ProfitMarginRetail = product.ProfitMarginRetail,
            ProfitMarginWholesale = product.ProfitMarginWholesale,
            RoundingRuleUsd = product.RoundingRuleUsd,
            RoundingRuleCashBs = product.RoundingRuleCashBs,
            Source = source,
            SourceRefSyncId = sourceRefSyncId,
            BatchSyncId = batchSyncId,
            EffectiveAtUtc = effectiveAtUtc ?? now,
            CreatedAtUtc = createdAtUtc ?? now,
            CreatedBy = createdBy
        };

        product.ActivePriceVersion = version;
        return version;
    }

    /// <summary>
    /// El correlativo se resuelve contra la base y las versiones aún pendientes en el contexto.
    /// No se confía en <see cref="Product.PriceVersionCounter"/> de un contexto stale: dos
    /// escritores concurrentes chocan por el token xmin del producto (no por el índice único).
    /// </summary>
    private static async Task<int> ResolveNextVersionNumberAsync(
        InventoryDbContext context,
        Product product,
        bool resolveVersionNumberFromDatabase,
        CancellationToken cancellationToken)
    {
        var localMax = context.ProductPriceVersions.Local
            .Where(version => ReferenceEquals(version.Product, product)
                || (product.Id != 0 && version.ProductId == product.Id))
            .Select(version => version.VersionNumber)
            .DefaultIfEmpty(0)
            .Max();

        var databaseMax = 0;
        if (resolveVersionNumberFromDatabase && product.Id != 0)
        {
            databaseMax = await context.ProductPriceVersions
                .AsNoTracking()
                .Where(version => version.ProductId == product.Id)
                .MaxAsync(version => (int?)version.VersionNumber, cancellationToken) ?? 0;
        }

        return Math.Max(Math.Max(localMax, databaseMax), product.PriceVersionCounter) + 1;
    }

    /// <summary>Compara los campos que una versión snapshotea (sin costo).</summary>
    public static bool HasPriceChanged(Product before, Product after)
        => before.PriceUSD != after.PriceUSD
            || before.PriceRetailUSD != after.PriceRetailUSD
            || before.PriceWholesaleUSD != after.PriceWholesaleUSD
            || before.ProfitMarginRetail != after.ProfitMarginRetail
            || before.ProfitMarginWholesale != after.ProfitMarginWholesale
            || before.RoundingRuleUsd != after.RoundingRuleUsd
            || before.RoundingRuleCashBs != after.RoundingRuleCashBs;

    /// <summary>Copia el estado de precios a un producto efímero para comparar antes/después.</summary>
    public static Product CapturePriceState(Product product)
        => new()
        {
            PriceUSD = product.PriceUSD,
            PriceRetailUSD = product.PriceRetailUSD,
            PriceWholesaleUSD = product.PriceWholesaleUSD,
            ProfitMarginRetail = product.ProfitMarginRetail,
            ProfitMarginWholesale = product.ProfitMarginWholesale,
            RoundingRuleUsd = product.RoundingRuleUsd,
            RoundingRuleCashBs = product.RoundingRuleCashBs
        };

    /// <summary>Proyecta una versión sobre las columnas de compatibilidad del producto.</summary>
    public static void Activate(Product product, ProductPriceVersion version)
    {
        product.PriceUSD = version.PriceUsd;
        product.PriceRetailUSD = version.PriceRetailUsd;
        product.PriceWholesaleUSD = version.PriceWholesaleUsd;
        product.ProfitMarginRetail = version.ProfitMarginRetail;
        product.ProfitMarginWholesale = version.ProfitMarginWholesale;
        product.ProfitPercentage = version.ProfitMarginRetail;
        product.RoundingRuleUsd = version.RoundingRuleUsd;
        product.RoundingRuleCashBs = version.RoundingRuleCashBs;
        product.ActivePriceVersion = version;
    }

    /// <summary>Copia los campos de precio de un producto a otro (variantes de grupo).</summary>
    public static void CopyPricingFields(Product source, Product target)
    {
        target.PriceRetailUSD = source.PriceRetailUSD;
        target.PriceWholesaleUSD = source.PriceWholesaleUSD;
        target.CostPriceUSD = source.CostPriceUSD;
        target.ProfitMarginRetail = source.ProfitMarginRetail;
        target.ProfitMarginWholesale = source.ProfitMarginWholesale;
        target.HasWholesale = source.HasWholesale;
        target.MinWholesaleQuantity = source.MinWholesaleQuantity;
        target.PriceUSD = source.PriceRetailUSD;
        target.Cost = source.CostPriceUSD;
        target.ProfitPercentage = source.ProfitMarginRetail;
    }

    public static int? ParseUserId(string? userId)
        => int.TryParse(userId, out var parsed) && parsed > 0 ? parsed : null;

    /// <summary>
    /// Evento de pull para una versión creada en el hub. Los cambios replican la identidad global
    /// de la versión y el estado de canal que el snapshot también transporta.
    /// </summary>
    private static void JournalVersion(
        InventoryDbContext context,
        Product product,
        ProductPriceVersion version,
        int? createdBy)
    {
        var payload = JsonSerializer.Serialize(new
        {
            productSyncId = product.SyncId,
            versionSyncId = version.SyncId,
            versionNumber = version.VersionNumber,
            priceUsd = version.PriceUsd,
            priceRetailUsd = version.PriceRetailUsd,
            priceWholesaleUsd = version.PriceWholesaleUsd,
            profitMarginRetail = version.ProfitMarginRetail,
            profitMarginWholesale = version.ProfitMarginWholesale,
            roundingRuleUsd = (int?)version.RoundingRuleUsd,
            roundingRuleCashBs = (int?)version.RoundingRuleCashBs,
            source = version.Source.ToString(),
            sourceRefSyncId = version.SourceRefSyncId,
            batchSyncId = version.BatchSyncId,
            effectiveAtUtc = version.EffectiveAtUtc,
            createdAtUtc = version.CreatedAtUtc,
            hasWholesale = product.HasWholesale,
            minWholesaleQuantity = product.MinWholesaleQuantity
        });

        context.SyncChanges.Add(new SyncChange
        {
            DeviceId = Guid.Empty,
            ClientChangeId = Guid.CreateVersion7(),
            EntityType = Core.Common.SyncEntityTypes.ProductPriceVersion,
            EntitySyncId = version.SyncId,
            Operation = SyncOperation.Append,
            PayloadJson = payload,
            AppliedAtUtc = DateTime.UtcNow,
            AppliedByUserId = createdBy
        });
    }
}
