using System.Globalization;
using System.Text.Json;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;

namespace Backend.API.Services.Sync;

/// <summary>
/// Handoff 02 (D9/S7/S8): upsert LWW de producto con dedupe por SKU normalizado. Nunca replica
/// stock absoluto (los movimientos llegan en el handoff 03) y todo cambio de precio se representa
/// como una versión append-only. Si el SKU ya existe activo con otro SyncId, no inserta: registra
/// alias, emite ProductMerge y responde merged con el SyncId global.
/// </summary>
public sealed class ProductSyncHandler : ISyncEntityHandler
{
    private const int MaxSkuLength = 50;
    private const int MaxNameLength = 100;
    private const decimal MaxAmount = 1_000_000m;

    public string EntityType => SyncEntityTypes.Product;

    public async Task<SyncEntityApplyResult> ApplyAsync(
        SyncApplyContext context,
        SyncPushItem item,
        SyncOperation operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(item);

        if (context.UserRole is not (UserRole.Admin or UserRole.Manager))
        {
            return SyncEntityApplyResult.Rejected("Solo un administrador o gerente puede replicar catálogo.");
        }

        if (operation is not (SyncOperation.Upsert or SyncOperation.Delete))
        {
            return SyncEntityApplyResult.Rejected("Product solo admite Upsert o Delete.");
        }

        if (!CatalogSyncPayload.TryGetObject(item.Payload, out var payload))
        {
            return SyncEntityApplyResult.Rejected("El payload de Product debe ser un objeto.");
        }

        var sku = SkuNormalizer.Normalize(CatalogSyncPayload.GetString(payload, "sku"));
        if (sku.Length == 0 || sku.Length > MaxSkuLength)
        {
            return SyncEntityApplyResult.Rejected($"El SKU es obligatorio y no puede exceder {MaxSkuLength} caracteres.");
        }

        var localId = CatalogSyncPayload.GetInt(payload, "localId");
        var product = await context.Context.Products
            .Include(candidate => candidate.ActivePriceVersion)
            .FirstOrDefaultAsync(candidate => candidate.SyncId == item.EntitySyncId, cancellationToken);

        if (product is null)
        {
            var bySku = await FindByNormalizedSkuAsync(context.Context, sku, includeDeleted: false, cancellationToken);
            if (bySku is not null)
            {
                return await MergeAsync(context, item, payload, bySku, sku, localId, cancellationToken);
            }

            var deleted = await FindByNormalizedSkuAsync(context.Context, sku, includeDeleted: true, cancellationToken);
            if (deleted is not null)
            {
                return SyncEntityApplyResult.Rejected(
                    $"duplicate_sku_deleted: el SKU '{sku}' pertenece a un producto eliminado; no se reactiva automáticamente.");
            }
        }

        if (operation == SyncOperation.Delete)
        {
            return await ApplyDeleteAsync(context, item, payload, product, sku, localId, cancellationToken);
        }

        return await ApplyUpsertAsync(context, item, payload, product, sku, localId, cancellationToken);
    }

    private async Task<SyncEntityApplyResult> ApplyUpsertAsync(
        SyncApplyContext context,
        SyncPushItem item,
        JsonElement payload,
        Product? product,
        string sku,
        int? localId,
        CancellationToken cancellationToken)
    {
        var name = CatalogSyncPayload.GetString(payload, "name")?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength)
        {
            return SyncEntityApplyResult.Rejected($"El nombre es obligatorio y no puede exceder {MaxNameLength} caracteres.");
        }

        var incomingUpdatedAt = CatalogSyncPayload.GetDateTimeUtc(payload, "updatedAtUtc") ?? context.NowUtc;
        if (product is not null && IsStale(incomingUpdatedAt, product))
        {
            return StaleResult(product);
        }

        var isGroupHeader = CatalogSyncPayload.GetBool(payload, "isGroupHeader");
        var hasIndependentPricing = CatalogSyncPayload.GetBool(payload, "hasIndependentPricing");
        var isCashAdvance = CatalogSyncPayload.GetBool(payload, "isCashAdvance");
        var hasWholesale = CatalogSyncPayload.GetBool(payload, "hasWholesale");
        var isFractional = CatalogSyncPayload.GetBool(payload, "isFractional");
        var isActive = CatalogSyncPayload.GetBool(payload, "isActive", fallback: true);
        var isStockShared = CatalogSyncPayload.GetBool(payload, "isStockShared");
        var lowStockThreshold = CatalogSyncPayload.GetDecimal(payload, "lowStockThreshold") ?? 0m;
        var minWholesaleQuantity = CatalogSyncPayload.GetDecimal(payload, "minWholesaleQuantity") ?? 6m;
        var conversionFactor = CatalogSyncPayload.GetDecimal(payload, "conversionFactor") ?? 1m;

        if (lowStockThreshold is < 0m or > MaxAmount
            || minWholesaleQuantity is < 0m or > MaxAmount
            || conversionFactor is <= 0m or > 1_000_000m)
        {
            return SyncEntityApplyResult.Rejected("Cantidades o factor de conversión fuera de rango.");
        }

        if (isCashAdvance && (isGroupHeader || CatalogSyncPayload.GetGuid(payload, "parentProductSyncId") is not null))
        {
            return SyncEntityApplyResult.Rejected("Un servicio de adelanto de efectivo no puede ser grupo ni variante.");
        }

        UnitOfMeasureType unit;
        var unitText = CatalogSyncPayload.GetString(payload, "unitOfMeasure");
        if (string.IsNullOrWhiteSpace(unitText))
        {
            unit = UnitOfMeasureType.Und;
        }
        else if (!Enum.TryParse(unitText, ignoreCase: true, out unit) || !Enum.IsDefined(unit))
        {
            return SyncEntityApplyResult.Rejected("unitOfMeasure no es una unidad válida.");
        }

        Product? parent = null;
        var parentSyncId = CatalogSyncPayload.GetGuid(payload, "parentProductSyncId");
        if (parentSyncId is { } parentId)
        {
            parent = await context.Context.Products
                .FirstOrDefaultAsync(candidate => candidate.SyncId == parentId && !candidate.IsDeleted, cancellationToken);
            if (parent is null)
            {
                return SyncEntityApplyResult.Rejected("parentProductSyncId no corresponde a un producto existente.");
            }
        }

        var categorySyncIds = CatalogSyncPayload.GetGuidList(payload, "categorySyncIds");
        List<int>? categoryIds = null;
        if (categorySyncIds is not null)
        {
            categoryIds = await context.Context.Categories
                .Where(category => categorySyncIds.Contains(category.SyncId))
                .Select(category => category.Id)
                .ToListAsync(cancellationToken);
            if (categoryIds.Count != categorySyncIds.Distinct().Count())
            {
                return SyncEntityApplyResult.Rejected("categorySyncIds contiene categorías desconocidas.");
            }
        }

        ProductPriceValues? prices = null;
        if (CatalogSyncPayload.TryGetProperty(payload, "prices", out var pricesElement)
            && pricesElement.ValueKind is not JsonValueKind.Null)
        {
            if (pricesElement.ValueKind != JsonValueKind.Object)
            {
                return SyncEntityApplyResult.Rejected("prices debe ser un objeto.");
            }

            if (!CatalogSyncPayload.TryReadPriceValues(pricesElement, context.NowUtc, out var parsedPrices, out var priceError))
            {
                return SyncEntityApplyResult.Rejected(priceError);
            }

            prices = parsedPrices;
        }

        var isNew = product is null;
        if (isNew)
        {
            product = new Product { SyncId = item.EntitySyncId };
            context.Context.Products.Add(product);
        }

        // Un SKU nuevo no puede pisar el de otro producto activo con distinto SyncId.
        if (!isNew && !string.Equals(SkuNormalizer.Normalize(product!.SKU), sku, StringComparison.Ordinal))
        {
            var owner = await FindByNormalizedSkuAsync(context.Context, sku, includeDeleted: false, cancellationToken);
            if (owner is not null && owner.Id != product.Id)
            {
                return SyncEntityApplyResult.Rejected(
                    $"duplicate_sku: el SKU '{sku}' ya pertenece al producto global {owner.SyncId}.");
            }
        }

        ApplyMasterFields(
            product!,
            sku,
            name,
            payload,
            parent,
            isGroupHeader,
            hasIndependentPricing,
            isCashAdvance,
            hasWholesale,
            isFractional,
            isActive,
            isStockShared,
            lowStockThreshold,
            minWholesaleQuantity,
            conversionFactor,
            unit,
            incomingUpdatedAt);

        if (!isNew)
        {
            // La variante no independiente hereda precios del padre, igual que el flujo local.
            if (parent is not null && !parent.HasIndependentPricing)
            {
                ProductPriceVersionWriter.CopyPricingFields(parent, product!);
            }
        }

        var priceChanged = false;
        var activeVersion = product!.ActivePriceVersion;
        var shouldVersion = isNew || activeVersion is null;
        if (prices is { } priceValues && !(product.IsGroupHeader && product.HasIndependentPricing))
        {
            var before = ProductPriceVersionWriter.CapturePriceState(product);
            var differsFromActive = activeVersion is null || !PriceValuesEqual(priceValues, activeVersion);
            var activate = activeVersion is null || IsNewer(priceValues, activeVersion);
            if (activate)
            {
                ApplyPriceValues(product, priceValues);
                priceChanged = ProductPriceVersionWriter.HasPriceChanged(before, product);
            }

            shouldVersion = isNew || activeVersion is null || differsFromActive || priceChanged;
        }

        if (categoryIds is not null)
        {
            await ReplaceCategoriesAsync(context.Context, product, categoryIds, cancellationToken);
        }

        if (isNew)
        {
            // El producto necesita Id real antes de crear la versión (FK circular Product<->Version).
            await context.Context.SaveChangesAsync(cancellationToken);
        }

        if (shouldVersion)
        {
            var effectivePrices = prices ?? new ProductPriceValues(
                product.PriceUSD,
                product.PriceRetailUSD,
                product.PriceWholesaleUSD,
                product.ProfitMarginRetail,
                product.ProfitMarginWholesale,
                product.RoundingRuleUsd,
                product.RoundingRuleCashBs,
                ProductPriceVersionSource.Manual,
                null,
                null,
                context.NowUtc,
                context.NowUtc);

            var activate = isNew
                || product.ActivePriceVersion is null
                || IsNewer(effectivePrices, product.ActivePriceVersion);

            var version = await ProductPriceVersionWriter.AppendVersionAsync(
                context.Context,
                product,
                effectivePrices.VersionSyncId ?? Guid.CreateVersion7(),
                effectivePrices.PriceUsd,
                effectivePrices.PriceRetailUsd,
                effectivePrices.PriceWholesaleUsd,
                effectivePrices.ProfitMarginRetail,
                effectivePrices.ProfitMarginWholesale,
                effectivePrices.RoundingRuleUsd,
                effectivePrices.RoundingRuleCashBs,
                effectivePrices.Source,
                effectivePrices.SourceRefSyncId,
                effectivePrices.BatchSyncId,
                effectivePrices.EffectiveAtUtc,
                effectivePrices.CreatedAtUtc,
                context.UserId,
                activate,
                cancellationToken: cancellationToken);

            if (ReferenceEquals(product.ActivePriceVersion, version))
            {
                await RefreshPriceBsSAsync(context.Context, product, cancellationToken);
            }
        }

        return AppliedProduct(product, parent?.SyncId, categorySyncIds, merged: false, stale: false);
    }

    private async Task<SyncEntityApplyResult> ApplyDeleteAsync(
        SyncApplyContext context,
        SyncPushItem item,
        JsonElement payload,
        Product? product,
        string sku,
        int? localId,
        CancellationToken cancellationToken)
    {
        if (product is null)
        {
            // Un delete de un duplicado local se resuelve por SKU sin borrar el producto global.
            var bySku = await FindByNormalizedSkuAsync(context.Context, sku, includeDeleted: false, cancellationToken);
            if (bySku is not null)
            {
                return await MergeAsync(context, item, payload, bySku, sku, localId, cancellationToken, deleteOnly: true);
            }

            return SyncEntityApplyResult.Applied(
                CanonicalDelete(item.EntitySyncId, sku, alreadyMissing: true),
                CanonicalDelete(item.EntitySyncId, sku, alreadyMissing: true),
                item.EntitySyncId);
        }

        var incomingUpdatedAt = CatalogSyncPayload.GetDateTimeUtc(payload, "updatedAtUtc") ?? context.NowUtc;
        if (IsStale(incomingUpdatedAt, product))
        {
            return StaleResult(product);
        }

        product.IsDeleted = true;
        product.IsActive = false;
        product.UpdatedAt = incomingUpdatedAt;
        var journalPayload = BuildProductJournalPayload(product, product.ParentProduct?.SyncId, categorySyncIds: null);
        return SyncEntityApplyResult.Applied(
            journalPayload,
            CanonicalProduct(product, merged: false, stale: false),
            product.SyncId);
    }

    private async Task<SyncEntityApplyResult> MergeAsync(
        SyncApplyContext context,
        SyncPushItem item,
        JsonElement payload,
        Product globalProduct,
        string sku,
        int? localId,
        CancellationToken cancellationToken,
        bool deleteOnly = false)
    {
        if (localId is { } local && local > 0)
        {
            await new SyncAliasService(context.Context).RegisterTrackedAsync(
                context.DeviceId,
                SyncEntityTypes.Product,
                local,
                globalProduct.SyncId,
                cancellationToken);
        }

        // El cambio ProductMerge enseña al resto de dispositivos el alias resuelto por SKU.
        context.Context.SyncChanges.Add(new SyncChange
        {
            DeviceId = context.DeviceId,
            ClientChangeId = Guid.CreateVersion7(),
            EntityType = SyncEntityTypes.ProductMerge,
            EntitySyncId = globalProduct.SyncId,
            Operation = SyncOperation.Upsert,
            PayloadJson = JsonSerializer.Serialize(new
            {
                localSyncId = item.EntitySyncId,
                globalSyncId = globalProduct.SyncId,
                sku,
                localId
            }),
            AppliedAtUtc = context.NowUtc,
            AppliedByUserId = context.UserId
        });

        // Si el duplicado traía un cambio de precio, no se pierde: la versión se agrega al global
        // y solo activa si gana el LWW por EffectiveAtUtc/CreatedAtUtc.
        if (!deleteOnly
            && CatalogSyncPayload.TryGetProperty(payload, "prices", out var pricesElement)
            && pricesElement.ValueKind == JsonValueKind.Object
            && CatalogSyncPayload.TryReadPriceValues(pricesElement, context.NowUtc, out var prices, out _)
            && !(globalProduct.IsGroupHeader && globalProduct.HasIndependentPricing))
        {
            var active = globalProduct.ActivePriceVersion;
            var differsFromActive = active is null || !PriceValuesEqual(prices, active);
            var activate = active is null || IsNewer(prices, active);
            if (activate)
            {
                ApplyPriceValues(globalProduct, prices);
            }

            if (differsFromActive)
            {
                await ProductPriceVersionWriter.AppendVersionAsync(
                    context.Context,
                    globalProduct,
                    prices.VersionSyncId ?? Guid.CreateVersion7(),
                    prices.PriceUsd,
                    prices.PriceRetailUsd,
                    prices.PriceWholesaleUsd,
                    prices.ProfitMarginRetail,
                    prices.ProfitMarginWholesale,
                    prices.RoundingRuleUsd,
                    prices.RoundingRuleCashBs,
                    prices.Source,
                    prices.SourceRefSyncId,
                    prices.BatchSyncId,
                    prices.EffectiveAtUtc,
                    prices.CreatedAtUtc,
                    context.UserId,
                    activate,
                    cancellationToken: cancellationToken);

                if (activate)
                {
                    await RefreshPriceBsSAsync(context.Context, globalProduct, cancellationToken);
                }
            }
        }

        var result = JsonSerializer.SerializeToElement(new
        {
            merged = true,
            globalSyncId = globalProduct.SyncId,
            sku = globalProduct.SKU,
            productSyncId = globalProduct.SyncId
        });

        // El pull del resto de dispositivos debe reconstruir el producto global completo; el
        // merge local se aprende por el evento ProductMerge (arriba). Un payload parcial dejaba
        // precios y flags fuera del journal y el segundo dispositivo no podía aplicarlos.
        var journalPayload = BuildProductJournalPayload(
            globalProduct,
            globalProduct.ParentProduct?.SyncId,
            categorySyncIds: null);
        return SyncEntityApplyResult.Applied(journalPayload, result, globalProduct.SyncId);
    }

    private static void ApplyMasterFields(
        Product product,
        string sku,
        string name,
        JsonElement payload,
        Product? parent,
        bool isGroupHeader,
        bool hasIndependentPricing,
        bool isCashAdvance,
        bool hasWholesale,
        bool isFractional,
        bool isActive,
        bool isStockShared,
        decimal lowStockThreshold,
        decimal minWholesaleQuantity,
        decimal conversionFactor,
        UnitOfMeasureType unit,
        DateTime updatedAt)
    {
        product.SKU = sku;
        product.Name = name;
        product.Description = CatalogSyncPayload.GetString(payload, "description")?.Trim() ?? string.Empty;
        product.IsActive = isActive;
        product.IsDeleted = false;
        product.UpdatedAt = updatedAt;
        product.IsFractional = isFractional;
        product.UnitOfMeasure = unit;
        product.HasWholesale = hasWholesale;
        product.MinWholesaleQuantity = minWholesaleQuantity > 0 ? minWholesaleQuantity : 6m;
        product.LowStockThreshold = lowStockThreshold;
        product.IsCashAdvance = isCashAdvance;

        if (isCashAdvance)
        {
            product.IsGroupHeader = false;
            product.ParentProductId = null;
            product.ParentProduct = null;
            product.IsStockShared = false;
            product.HasIndependentPricing = false;
            product.ConversionFactor = 1m;
            product.IsFractional = false;
            product.UnitOfMeasure = UnitOfMeasureType.Und;
            product.StockQuantity = 0m;
            product.ReservedQuantity = 0m;
            product.LowStockThreshold = 0m;
            return;
        }

        if (isGroupHeader)
        {
            product.IsGroupHeader = true;
            product.ParentProductId = null;
            product.ParentProduct = null;
            product.IsStockShared = isStockShared;
            product.HasIndependentPricing = hasIndependentPricing;
            product.ConversionFactor = 1m;
            product.GroupKey = CatalogSyncPayload.GetString(payload, "groupKey")?.Trim() ?? product.GroupKey ?? name;
            if (!isStockShared)
            {
                product.StockQuantity = 0m;
                product.ReservedQuantity = 0m;
            }

            if (hasIndependentPricing)
            {
                ZeroPrices(product);
            }

            return;
        }

        product.IsGroupHeader = false;
        product.IsStockShared = false;
        product.HasIndependentPricing = false;
        product.ParentProduct = parent;
        product.ParentProductId = parent?.Id;
        product.GroupKey = parent?.GroupKey ?? CatalogSyncPayload.GetString(payload, "groupKey")?.Trim();

        if (parent is { IsStockShared: true })
        {
            product.ConversionFactor = conversionFactor;
            product.StockQuantity = 0m;
            product.ReservedQuantity = 0m;
            product.LowStockThreshold = 0m;
        }
        else
        {
            product.ConversionFactor = 1m;
        }
    }

    private static void ApplyPriceValues(Product product, ProductPriceValues prices)
    {
        product.PriceUSD = prices.PriceUsd;
        product.PriceRetailUSD = prices.PriceRetailUsd;
        product.PriceWholesaleUSD = product.HasWholesale ? prices.PriceWholesaleUsd : prices.PriceRetailUsd;
        product.ProfitMarginRetail = prices.ProfitMarginRetail;
        product.ProfitMarginWholesale = product.HasWholesale ? prices.ProfitMarginWholesale : prices.ProfitMarginRetail;
        product.ProfitPercentage = prices.ProfitMarginRetail;
        product.RoundingRuleUsd = prices.RoundingRuleUsd;
        product.RoundingRuleCashBs = prices.RoundingRuleCashBs;
    }

    private static bool PriceValuesEqual(ProductPriceValues values, ProductPriceVersion version)
        => values.PriceUsd == version.PriceUsd
            && values.PriceRetailUsd == version.PriceRetailUsd
            && values.PriceWholesaleUsd == version.PriceWholesaleUsd
            && values.ProfitMarginRetail == version.ProfitMarginRetail
            && values.ProfitMarginWholesale == version.ProfitMarginWholesale
            && values.RoundingRuleUsd == version.RoundingRuleUsd
            && values.RoundingRuleCashBs == version.RoundingRuleCashBs;

    private static void ZeroPrices(Product product)
    {
        product.PriceUSD = 0m;
        product.PriceRetailUSD = 0m;
        product.PriceWholesaleUSD = 0m;
        product.ProfitMarginRetail = 0m;
        product.ProfitMarginWholesale = 0m;
        product.ProfitPercentage = 0m;
        product.PriceBsS = 0m;
        product.HasWholesale = false;
    }

    private static bool IsNewer(ProductPriceValues versionLike, ProductPriceVersion? active)
    {
        if (active is null)
        {
            return true;
        }

        if (versionLike.EffectiveAtUtc != active.EffectiveAtUtc)
        {
            return versionLike.EffectiveAtUtc > active.EffectiveAtUtc;
        }

        return versionLike.CreatedAtUtc > active.CreatedAtUtc;
    }

    private static bool IsStale(DateTime incomingUpdatedAt, Product product)
        => incomingUpdatedAt < (product.UpdatedAt ?? product.CreatedAt);

    private static async Task<Product?> FindByNormalizedSkuAsync(
        InventoryDbContext context,
        string normalizedSku,
        bool includeDeleted,
        CancellationToken cancellationToken)
    {
        var query = context.Products.AsQueryable();
        if (!includeDeleted)
        {
            query = query.Where(product => !product.IsDeleted);
        }

        var candidates = await query
            .Include(product => product.ActivePriceVersion)
            .Where(product => product.SKU.ToUpper() == normalizedSku || product.SKU.Trim().ToUpper() == normalizedSku)
            .OrderBy(product => product.Id)
            .ToListAsync(cancellationToken);

        return candidates.FirstOrDefault(candidate =>
            string.Equals(SkuNormalizer.Normalize(candidate.SKU), normalizedSku, StringComparison.Ordinal));
    }

    private static async Task ReplaceCategoriesAsync(
        InventoryDbContext context,
        Product product,
        IReadOnlyCollection<int> categoryIds,
        CancellationToken cancellationToken)
    {
        if (product.Id == 0)
        {
            foreach (var categoryId in categoryIds)
            {
                context.ProductCategories.Add(new ProductCategory
                {
                    Product = product,
                    CategoryId = categoryId
                });
            }

            return;
        }

        var current = await context.ProductCategories
            .Where(link => link.ProductId == product.Id)
            .ToListAsync(cancellationToken);
        context.ProductCategories.RemoveRange(current);

        foreach (var categoryId in categoryIds)
        {
            context.ProductCategories.Add(new ProductCategory
            {
                ProductId = product.Id,
                CategoryId = categoryId
            });
        }
    }

    private static async Task RefreshPriceBsSAsync(
        InventoryDbContext context,
        Product product,
        CancellationToken cancellationToken)
    {
        if (product.IsGroupHeader && product.HasIndependentPricing || product.PriceRetailUSD <= 0m)
        {
            return;
        }

        var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
        var rate = await ExchangeRateQueries.ReadEffectiveAsync(context, today, requirePositive: true, cancellationToken);
        if (rate is not null)
        {
            product.PriceBsS = Core.Helpers.PricingCalculator.ToBsSCeiling(product.PriceRetailUSD, rate.Rate);
        }
    }

    private static SyncEntityApplyResult AppliedProduct(
        Product product,
        Guid? parentProductSyncId,
        IReadOnlyCollection<Guid>? categorySyncIds,
        bool merged,
        bool stale)
    {
        var journalPayload = BuildProductJournalPayload(product, parentProductSyncId, categorySyncIds);
        return SyncEntityApplyResult.Applied(
            journalPayload,
            CanonicalProduct(product, merged, stale),
            product.SyncId);
    }

    private static SyncEntityApplyResult StaleResult(Product product)
    {
        var journalPayload = BuildProductJournalPayload(product, product.ParentProduct?.SyncId, categorySyncIds: null);
        return SyncEntityApplyResult.Applied(
            journalPayload,
            CanonicalProduct(product, merged: false, stale: true),
            product.SyncId);
    }

    /// <summary>
    /// Payload aplicable por cualquier dispositivo (handoff 04-A): maestro completo + versión
    /// activa. Reemplaza el resumen canónico que se journalizaba antes y perdía precios/flags.
    /// </summary>
    private static JsonElement BuildProductJournalPayload(
        Product product,
        Guid? parentProductSyncId,
        IReadOnlyCollection<Guid>? categorySyncIds)
    {
        var active = product.ActivePriceVersion;
        return JsonSerializer.SerializeToElement(new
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
            isCashAdvance = product.IsCashAdvance,
            isGroupHeader = product.IsGroupHeader,
            isStockShared = product.IsStockShared,
            hasIndependentPricing = product.HasIndependentPricing,
            parentProductSyncId,
            conversionFactor = product.ConversionFactor,
            groupKey = product.GroupKey,
            lowStockThreshold = product.LowStockThreshold,
            categorySyncIds,
            updatedAtUtc = product.UpdatedAt ?? product.CreatedAt,
            prices = active is null
                ? null
                : new
                {
                    versionSyncId = active.SyncId,
                    versionNumber = active.VersionNumber,
                    priceUsd = active.PriceUsd,
                    priceRetailUsd = active.PriceRetailUsd,
                    priceWholesaleUsd = active.PriceWholesaleUsd,
                    profitMarginRetail = active.ProfitMarginRetail,
                    profitMarginWholesale = active.ProfitMarginWholesale,
                    roundingRuleUsd = (int?)active.RoundingRuleUsd,
                    roundingRuleCashBs = (int?)active.RoundingRuleCashBs,
                    source = active.Source.ToString(),
                    sourceRefSyncId = active.SourceRefSyncId,
                    batchSyncId = active.BatchSyncId,
                    effectiveAtUtc = active.EffectiveAtUtc,
                    createdAtUtc = active.CreatedAtUtc
                }
        });
    }

    private static JsonElement CanonicalProduct(Product product, bool merged, bool stale)
        => JsonSerializer.SerializeToElement(new
        {
            syncId = product.SyncId,
            sku = product.SKU,
            name = product.Name,
            isActive = product.IsActive,
            isDeleted = product.IsDeleted,
            activePriceVersionId = product.ActivePriceVersionId,
            activePriceVersionSyncId = product.ActivePriceVersion?.SyncId,
            updatedAtUtc = product.UpdatedAt,
            merged,
            stale
        });

    private static JsonElement CanonicalDelete(Guid syncId, string sku, bool alreadyMissing)
        => JsonSerializer.SerializeToElement(new
        {
            syncId,
            sku,
            isDeleted = true,
            alreadyMissing
        });
}
