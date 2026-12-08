using Core.DTOs;
using Desktop.Client.Sync;

namespace Desktop.Client.Services;

/// <summary>
/// Fachada offline-first de lectura del catálogo (handoff 04-A). El modo online queda intacto: solo
/// ante una falla de transporte y con un snapshot local completo se responde desde SQLite. Los
/// errores de negocio del hub se propagan sin tocar el store.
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

    public Task<ProductDto> CreateAsync(CreateProductDto dto) => _inner.CreateAsync(dto);

    public Task UpdateAsync(UpdateProductDto dto) => _inner.UpdateAsync(dto);

    public Task SetStatusAsync(int id, bool isActive, bool isDeleted) => _inner.SetStatusAsync(id, isActive, isDeleted);

    public Task<string> DeleteAsync(int id, bool hardDelete = false) => _inner.DeleteAsync(id, hardDelete);

    public Task RestoreAsync(int id) => _inner.RestoreAsync(id);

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
