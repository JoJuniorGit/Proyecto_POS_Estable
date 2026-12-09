using Core.DTOs;
using Desktop.Client.Sync;

namespace Desktop.Client.Services;

/// <summary>
/// Fachada offline-first del catálogo (handoff 04-A/04-C). El modo online queda intacto: solo ante
/// una falla de transporte y con un snapshot local completo se usa SQLite. Las altas/ediciones
/// offline encolan outbox; las operaciones sensibles (hard delete, precios masivos) siguen online.
/// </summary>
public sealed class LocalFirstProductService : IProductService
{
    private const int SuggestionLimit = 25;

    private readonly IProductService _inner;
    private readonly ILocalStore _store;

    public LocalFirstProductService(IProductService inner, ILocalStore store)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(store);
        _inner = inner;
        _store = store;
    }

    public Task<ProductDto?> GetByIdAsync(int id)
        => WithFallbackAsync(
            () => _inner.GetByIdAsync(id),
            () => _store.GetProductByLocalIdAsync(id),
            "GetById",
            CancellationToken.None);

    public async Task<ProductDto> CreateAsync(CreateProductDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        try
        {
            return await _inner.CreateAsync(dto).ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception))
        {
            await RequireSnapshotAsync(exception, CancellationToken.None).ConfigureAwait(false);
            var data = await ToOfflineProductDataAsync(dto, CancellationToken.None).ConfigureAwait(false);
            return await _store.CreateLocalProductAsync(data, dto.CategoryIds, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task UpdateAsync(UpdateProductDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        try
        {
            await _inner.UpdateAsync(dto).ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception))
        {
            await RequireSnapshotAsync(exception, CancellationToken.None).ConfigureAwait(false);
            var localId = await ResolveLocalIdAsync(dto.Id, dto.SKU, exception, CancellationToken.None).ConfigureAwait(false);
            var data = await ToOfflineProductDataAsync(dto, CancellationToken.None).ConfigureAwait(false);
            await _store.UpdateLocalProductAsync(localId, data, dto.CategoryIds, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task SetStatusAsync(int id, bool isActive, bool isDeleted)
    {
        try
        {
            await _inner.SetStatusAsync(id, isActive, isDeleted).ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception))
        {
            await RequireSnapshotAsync(exception, CancellationToken.None).ConfigureAwait(false);
            var localId = await ResolveLocalIdAsync(id, sku: null, exception, CancellationToken.None).ConfigureAwait(false);
            await _store.SetLocalProductStatusAsync(localId, isActive, isDeleted, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<string> DeleteAsync(int id, bool hardDelete = false)
    {
        if (hardDelete)
        {
            // S4: el borrado físico queda reservado al flujo online (política del hub).
            return await _inner.DeleteAsync(id, hardDelete: true).ConfigureAwait(false);
        }

        try
        {
            return await _inner.DeleteAsync(id, hardDelete: false).ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception))
        {
            await RequireSnapshotAsync(exception, CancellationToken.None).ConfigureAwait(false);
            var localId = await ResolveLocalIdAsync(id, sku: null, exception, CancellationToken.None).ConfigureAwait(false);
            await _store.SetLocalProductStatusAsync(localId, isActive: false, isDeleted: true, CancellationToken.None).ConfigureAwait(false);
            return "archived";
        }
    }

    public async Task RestoreAsync(int id)
    {
        try
        {
            await _inner.RestoreAsync(id).ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception))
        {
            await RequireSnapshotAsync(exception, CancellationToken.None).ConfigureAwait(false);
            var localId = await ResolveLocalIdAsync(id, sku: null, exception, CancellationToken.None).ConfigureAwait(false);
            await _store.SetLocalProductStatusAsync(localId, isActive: true, isDeleted: false, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public Task AdjustStockAsync(
        int productId,
        decimal quantityChange,
        string reason,
        Core.Entities.StockMovementReason? reasonCode = null,
        string? observation = null)
        => _inner.AdjustStockAsync(productId, quantityChange, reason, reasonCode, observation);

    public Task<ProductQuickInfoDto?> GetQuickInfoAsync(string sku)
        => WithFallbackAsync(
            () => _inner.GetQuickInfoAsync(sku),
            () => _store.GetQuickInfoBySkuAsync(sku),
            "GetQuickInfo",
            CancellationToken.None);

    public Task<List<ProductQuickInfoDto>> GetSuggestionsAsync(string filter, bool activeOnly, CancellationToken token)
        => WithFallbackAsync(
            () => _inner.GetSuggestionsAsync(filter, activeOnly, token),
            () => _store.SearchProductsAsync(filter, SuggestionLimit, token),
            "GetSuggestions",
            token);

    public Task<PagedResultDto<ProductDto>> GetPagedAsync(
        string? filter,
        int page,
        int pageSize,
        string? statusFilter = null,
        string? sortBy = null,
        bool isDescending = false,
        CancellationToken token = default,
        int? categoryId = null)
        => WithFallbackAsync(
            () => _inner.GetPagedAsync(filter, page, pageSize, statusFilter, sortBy, isDescending, token, categoryId),
            () => _store.GetProductsPagedAsync(filter, page, pageSize, statusFilter, sortBy, isDescending, categoryId, token),
            "GetPaged",
            token);

    public Task<List<ProductDto>> GetVariantsAsync(int parentProductId)
        => WithFallbackAsync(
            () => _inner.GetVariantsAsync(parentProductId),
            () => _store.GetVariantsAsync(parentProductId),
            "GetVariants",
            CancellationToken.None);

    public Task<List<ProductDto>> GetParentsAsync()
        => WithFallbackAsync(
            () => _inner.GetParentsAsync(),
            () => _store.GetParentsAsync(),
            "GetParents",
            CancellationToken.None);

    public Task<PagedResultDto<ProductDto>> GetCandidateVariantsPagedAsync(
        int parentId,
        string? filter,
        int page,
        int pageSize,
        CancellationToken token = default)
        => _inner.GetCandidateVariantsPagedAsync(parentId, filter, page, pageSize, token);

    public Task<List<ProductDto>> LinkVariantsBatchAsync(int parentId, List<int> productIds, CancellationToken token = default)
        => _inner.LinkVariantsBatchAsync(parentId, productIds, token);

    public Task<ProductDto> UnlinkVariantAsync(int parentId, int variantId, CancellationToken token = default)
        => _inner.UnlinkVariantAsync(parentId, variantId, token);

    public Task<BulkPriceUpdateResultDto> PreviewBulkPricesAsync(BulkPriceUpdateRequestDto request, CancellationToken token = default)
        => _inner.PreviewBulkPricesAsync(request, token);

    public Task<BulkPriceUpdateResultDto> ApplyBulkPricesAsync(BulkPriceUpdateRequestDto request, CancellationToken token = default)
        => _inner.ApplyBulkPricesAsync(request, token);

    public async Task<List<LocalPriceVersionInfo>> GetPriceHistoryAsync(int productId, string? sku = null)
    {
        // Los ids locales y los del hub pueden coincidir num�ricamente sin ser el mismo producto:
        // el historial solo se muestra si el SKU del producto local coincide.
        var local = await _store.GetProductByLocalIdAsync(productId, CancellationToken.None).ConfigureAwait(false);
        if (local is null
            || (!string.IsNullOrWhiteSpace(sku)
                && !string.Equals(Core.Common.SkuNormalizer.Normalize(local.SKU), Core.Common.SkuNormalizer.Normalize(sku), StringComparison.Ordinal)))
        {
            return new List<LocalPriceVersionInfo>();
        }

        return await _store.GetLocalPriceHistoryAsync(productId, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<OfflineProductData> ToOfflineProductDataAsync(CreateProductDto dto, CancellationToken cancellationToken)
        => new()
        {
            Name = dto.Name,
            Sku = dto.SKU ?? string.Empty,
            Description = dto.Description ?? string.Empty,
            IsActive = dto.IsActive,
            IsFractional = dto.IsFractional,
            UnitOfMeasure = dto.UnitOfMeasure,
            MinWholesaleQuantity = dto.MinWholesaleQuantity,
            HasWholesale = dto.HasWholesale,
            LowStockThreshold = dto.LowStockThreshold,
            StockQuantity = dto.StockQuantity,
            IsCashAdvance = dto.IsCashAdvance,
            IsGroupHeader = dto.IsGroupHeader,
            IsStockShared = dto.IsStockShared,
            HasIndependentPricing = dto.HasIndependentPricing,
            ConversionFactor = dto.ConversionFactor,
            GroupKey = dto.GroupKey,
            ParentProductSyncId = dto.ParentProductId is { } parentId
                ? await _store.GetProductSyncIdAsync(parentId, cancellationToken).ConfigureAwait(false)
                : null,
            CostPriceUsd = dto.CostPriceUSD,
            PriceRetailUsd = dto.PriceRetailUSD > 0m ? dto.PriceRetailUSD : dto.PriceUSD,
            PriceWholesaleUsd = dto.HasWholesale ? dto.PriceWholesaleUSD : (dto.PriceRetailUSD > 0m ? dto.PriceRetailUSD : dto.PriceUSD),
            ProfitMarginRetail = dto.ProfitMarginRetail,
            ProfitMarginWholesale = dto.HasWholesale ? dto.ProfitMarginWholesale : dto.ProfitMarginRetail,
            RoundingRuleUsd = dto.RoundingRuleUsd,
            RoundingRuleCashBs = dto.RoundingRuleCashBs
        };

    private async Task<OfflineProductData> ToOfflineProductDataAsync(UpdateProductDto dto, CancellationToken cancellationToken)
        => new()
        {
            Name = dto.Name,
            Sku = dto.SKU ?? string.Empty,
            Description = dto.Description ?? string.Empty,
            IsActive = dto.IsActive,
            IsFractional = dto.IsFractional,
            UnitOfMeasure = dto.UnitOfMeasure,
            MinWholesaleQuantity = dto.MinWholesaleQuantity,
            HasWholesale = dto.HasWholesale,
            LowStockThreshold = dto.LowStockThreshold,
            IsCashAdvance = dto.IsCashAdvance,
            IsGroupHeader = dto.IsGroupHeader,
            IsStockShared = dto.IsStockShared,
            HasIndependentPricing = dto.HasIndependentPricing,
            ConversionFactor = dto.ConversionFactor,
            GroupKey = dto.GroupKey,
            ParentProductSyncId = dto.ParentProductId is { } parentId
                ? await _store.GetProductSyncIdAsync(parentId, cancellationToken).ConfigureAwait(false)
                : null,
            CostPriceUsd = dto.CostPriceUSD,
            PriceRetailUsd = dto.PriceRetailUSD > 0m ? dto.PriceRetailUSD : dto.PriceUSD,
            PriceWholesaleUsd = dto.HasWholesale ? dto.PriceWholesaleUSD : (dto.PriceRetailUSD > 0m ? dto.PriceRetailUSD : dto.PriceUSD),
            ProfitMarginRetail = dto.ProfitMarginRetail,
            ProfitMarginWholesale = dto.HasWholesale ? dto.ProfitMarginWholesale : dto.ProfitMarginRetail,
            RoundingRuleUsd = dto.RoundingRuleUsd,
            RoundingRuleCashBs = dto.RoundingRuleCashBs
        };

    private async Task<int> ResolveLocalIdAsync(int id, string? sku, Exception original, CancellationToken cancellationToken)
    {
        var product = await _store.GetProductByLocalIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (product is not null)
        {
            return id;
        }

        if (!string.IsNullOrWhiteSpace(sku))
        {
            var quick = await _store.GetQuickInfoBySkuAsync(sku, cancellationToken).ConfigureAwait(false);
            if (quick is not null)
            {
                return quick.Id;
            }
        }

        throw original;
    }

    private async Task RequireSnapshotAsync(Exception original, CancellationToken cancellationToken)
    {
        var state = await _store.GetSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
        if (!state.HasSnapshot)
        {
            throw original;
        }
    }

    private async Task<T> WithFallbackAsync<T>(
        Func<Task<T>> online,
        Func<Task<T>> offline,
        string operation,
        CancellationToken cancellationToken)
    {
        try
        {
            return await online().ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception, cancellationToken))
        {
            var state = await _store.GetSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
            if (!state.HasSnapshot)
            {
                throw;
            }

            Core.Logging.ClientStateLogger.LogWarning(
                $"[OFFLINE] {operation}: el hub no responde ({exception.Message}); se usa el catálogo local.",
                nameof(LocalFirstProductService));
            return await offline().ConfigureAwait(false);
        }
    }
}
