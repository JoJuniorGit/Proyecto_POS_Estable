using System.Text.Json;
using Core.Common;
using Core.Entities;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Module.Services;

/// <summary>
/// Handoff 02: los cambios locales del hub también se publican en el journal para que el resto
/// de dispositivos los reciba por pull. Los eventos de precio los emite el writer de versiones;
/// este helper publica los cambios de maestro (producto/categoría).
/// </summary>
public static class CatalogSyncJournal
{
    public static void EnqueueProduct(
        InventoryDbContext context,
        Product product,
        SyncOperation operation,
        int? userId,
        IReadOnlyCollection<Guid>? categorySyncIds = null,
        ProductPriceVersion? priceVersion = null,
        Guid? parentProductSyncId = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(product);

        var now = DateTime.UtcNow;
        var payload = JsonSerializer.Serialize(new
        {
            sku = product.SKU,
            name = product.Name,
            description = product.Description,
            isActive = product.IsActive,
            isDeleted = product.IsDeleted,
            isFractional = product.IsFractional,
            unitOfMeasure = product.UnitOfMeasure.ToString(),
            hasWholesale = product.HasWholesale,
            minWholesaleQuantity = product.MinWholesaleQuantity,
            isGroupHeader = product.IsGroupHeader,
            isStockShared = product.IsStockShared,
            hasIndependentPricing = product.HasIndependentPricing,
            parentProductSyncId = parentProductSyncId ?? product.ParentProduct?.SyncId,
            conversionFactor = product.ConversionFactor,
            groupKey = product.GroupKey,
            lowStockThreshold = product.LowStockThreshold,
            categorySyncIds,
            updatedAtUtc = product.UpdatedAt ?? now,
            prices = priceVersion is null
                ? null
                : new
                {
                    versionSyncId = priceVersion.SyncId,
                    priceUsd = priceVersion.PriceUsd,
                    priceRetailUsd = priceVersion.PriceRetailUsd,
                    priceWholesaleUsd = priceVersion.PriceWholesaleUsd,
                    profitMarginRetail = priceVersion.ProfitMarginRetail,
                    profitMarginWholesale = priceVersion.ProfitMarginWholesale,
                    roundingRuleUsd = (int?)priceVersion.RoundingRuleUsd,
                    roundingRuleCashBs = (int?)priceVersion.RoundingRuleCashBs,
                    source = priceVersion.Source.ToString(),
                    sourceRefSyncId = priceVersion.SourceRefSyncId,
                    batchSyncId = priceVersion.BatchSyncId,
                    effectiveAtUtc = priceVersion.EffectiveAtUtc,
                    createdAtUtc = priceVersion.CreatedAtUtc
                }
        });

        context.SyncChanges.Add(new SyncChange
        {
            DeviceId = Guid.Empty,
            ClientChangeId = Guid.CreateVersion7(),
            EntityType = SyncEntityTypes.Product,
            EntitySyncId = product.SyncId,
            Operation = operation,
            PayloadJson = payload,
            AppliedAtUtc = now,
            AppliedByUserId = userId
        });
    }

    public static async Task EnqueueProductAsync(
        InventoryDbContext context,
        Product product,
        SyncOperation operation,
        int? userId,
        IReadOnlyCollection<Guid>? categorySyncIds = null,
        ProductPriceVersion? priceVersion = null,
        CancellationToken cancellationToken = default)
    {
        Guid? parentSyncId = product.ParentProduct?.SyncId;
        if (parentSyncId is null && product.ParentProductId is int parentId)
        {
            parentSyncId = await context.Products
                .Where(candidate => candidate.Id == parentId)
                .Select(candidate => (Guid?)candidate.SyncId)
                .FirstOrDefaultAsync(cancellationToken);
        }

        EnqueueProduct(context, product, operation, userId, categorySyncIds, priceVersion, parentSyncId);
    }

    public static void EnqueueCategory(
        InventoryDbContext context,
        Category category,
        int? userId,
        Guid? parentCategorySyncId = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(category);

        var payload = JsonSerializer.Serialize(new
        {
            name = category.Name,
            parentCategorySyncId = parentCategorySyncId ?? category.ParentCategory?.SyncId
        });

        context.SyncChanges.Add(new SyncChange
        {
            DeviceId = Guid.Empty,
            ClientChangeId = Guid.CreateVersion7(),
            EntityType = SyncEntityTypes.Category,
            EntitySyncId = category.SyncId,
            Operation = SyncOperation.Upsert,
            PayloadJson = payload,
            AppliedAtUtc = DateTime.UtcNow,
            AppliedByUserId = userId
        });
    }
}
