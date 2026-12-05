using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Core.Entities;

namespace Core.Interfaces;

public interface IInventoryService
{
    Task<decimal> GetTodayExchangeRateAsync(System.Threading.CancellationToken cancellationToken = default);
    void InvalidateTodayExchangeRateCache();
    Task<IReadOnlyList<Core.DTOs.SaleProductInfoDto>> GetSaleProductsByIdsAsync(IEnumerable<int> productIds, System.Threading.CancellationToken cancellationToken = default);
    Task<Core.DTOs.SaleProductInfoDto?> GetSaleProductByIdAsync(int id, System.Threading.CancellationToken cancellationToken = default);
    Task<Core.DTOs.SaleProductInfoDto?> GetCashAdvanceProductAsync(System.Threading.CancellationToken cancellationToken = default);
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    Task<Core.DTOs.ProductQuickInfoDto?> GetProductQuickInfoAsync(string sku, bool useCache = true, System.Threading.CancellationToken cancellationToken = default);
    void InvalidateProductSkuCache(string sku);
    void InvalidateAllProductCaches();
    Task<int> CreateSystemProductAsync(Core.DTOs.CreateSystemProductRequest request, System.Threading.CancellationToken cancellationToken = default);
    Task SetProductStatusAsync(int id, bool isActive, bool isDeleted, System.Threading.CancellationToken cancellationToken = default);
    Task<string> DeleteProductAsync(int id, bool forceHardDelete = false, System.Threading.CancellationToken cancellationToken = default);
    Task RestoreProductAsync(int id, System.Threading.CancellationToken cancellationToken = default);
    Task UpdateStockAsync(int productId, decimal quantityChange, string reason, string? userId = null, bool allowNegativeStock = false, System.Threading.CancellationToken cancellationToken = default);
    Task UpdateStockBatchAsync(IEnumerable<StockDeductionRequest> items, string? userId = null, bool allowNegativeStock = false, System.Threading.CancellationToken cancellationToken = default);
    Task AdjustStockAsync(int productId, decimal quantityChange, string reason, string? userId = null, StockMovementReason? reasonCode = null, string? observation = null, string? authorizedByUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<int> ReserveStockAsync(int productId, decimal quantity, TimeSpan duration, string? referenceId = null, System.Threading.CancellationToken cancellationToken = default);
    Task ConfirmReservationAsync(int reservationId, string reason, System.Threading.CancellationToken cancellationToken = default);
    Task CancelReservationAsync(int reservationId, System.Threading.CancellationToken cancellationToken = default);
    Task<List<Core.DTOs.ProductQuickInfoDto>> GetSuggestionsAsync(string filter, bool activeOnly, System.Threading.CancellationToken token, int? categoryId = null);
    // 8.179-T1 (S4): categoryId va AL FINAL para no romper llamadas posicionales existentes
    // (WPF/Web y tests); filtra por el subárbol completo de la categoría.
    Task<Core.DTOs.PagedResultDto<Core.DTOs.ProductDto>> GetProductsPagedAsync(string? filter, int page, int pageSize, string? statusFilter = null, string? sortBy = null, bool isDescending = false, System.Threading.CancellationToken token = default, int? categoryId = null);
    Task<List<Core.DTOs.ProductDto>> GetVariantOptionsAsync(int parentProductId, System.Threading.CancellationToken cancellationToken = default);
    Task<List<Core.DTOs.ProductDto>> GetParentProductsAsync(System.Threading.CancellationToken cancellationToken = default);
    Task<Core.DTOs.PagedResultDto<Core.DTOs.ProductDto>> GetCandidateVariantsPagedAsync(int parentId, string? filter, int page, int pageSize, System.Threading.CancellationToken token = default);
    Task<List<Core.DTOs.ProductDto>> LinkVariantsBatchAsync(int parentId, List<int> productIds, System.Threading.CancellationToken token = default);
    Task<Core.DTOs.ProductDto> UnlinkVariantAsync(int parentId, int variantId, System.Threading.CancellationToken token = default);

    Task<(int added, int updated)> BulkImportProductsAsync(
        IEnumerable<Core.DTOs.ProductImportDto> products,
        bool overwriteMerge,
        System.Threading.CancellationToken cancellationToken = default,
        Core.DTOs.BulkImportIdempotency? idempotency = null);
    // 8.181-T1 (S1-S4): edición masiva de precios. Preview sin escrituras; apply en UNA transacción
    // all-or-nothing. Ambas comparten el mismo motor de cálculo (S4).
    Task<Core.DTOs.BulkPriceUpdateResultDto> PreviewBulkPriceUpdateAsync(Core.DTOs.BulkPriceUpdateRequestDto request, System.Threading.CancellationToken cancellationToken = default);
    Task<Core.DTOs.BulkPriceUpdateResultDto> BulkUpdatePricesAsync(
        Core.DTOs.BulkPriceUpdateRequestDto request,
        System.Threading.CancellationToken cancellationToken = default,
        Core.DTOs.BulkPriceIdempotency? idempotency = null);
    Task<byte[]> ExportProductsAsync(string format, bool activeOnly, string? filter = null, System.Threading.CancellationToken cancellationToken = default);
    Task<byte[]> GenerateTemplateAsync(string format, System.Threading.CancellationToken cancellationToken = default);

    // Paso 14 (F2-WU4, F2-S4): catálogo mínimo para resolver el filtro por categoría (incluyendo
    // subárbol) y para nombrar productos/categorías en los desgloses de rentabilidad.
    Task<IReadOnlyList<int>> GetProductIdsByCategoryAsync(
        IReadOnlyCollection<int> categoryIds,
        bool includeSubtree,
        System.Threading.CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<int, Core.DTOs.ProfitabilityProductInfoDto>> GetProductCategoryInfoAsync(
        IReadOnlyCollection<int> productIds,
        System.Threading.CancellationToken cancellationToken = default);

    /// <summary>
    /// Paso 15 (S1-S3): snapshot de catalogo para el reporte de rotacion. <paramref name="productIds"/>
    /// nulo significa todo el universo; una coleccion vacia devuelve vacio. Excluye productos
    /// borrados, avances de efectivo y cabeceras de grupo sin stock compartido; conserva las
    /// cabeceras con stock compartido (donde viven el stock y el costo de sus variantes) y excluye
    /// esas variantes. Los filtros por Id o texto resuelven la familia: un Id de variante o un
    /// nombre/SKU de variante hace coincidir a su cabecera compartida. Incluye inactivos para no
    /// ocultar capital retenido. El nombre de categoria es la primera asignacion por CategoryId,
    /// igual que <see cref="GetProductCategoryInfoAsync"/>.
    /// </summary>
    Task<IReadOnlyList<Core.DTOs.InventoryRotationProductSnapshotDto>> GetInventoryRotationProductsAsync(
        IReadOnlyCollection<int>? productIds,
        string? searchText,
        System.Threading.CancellationToken cancellationToken = default);

    Task EnrollInTransactionAsync(System.Data.Common.DbTransaction transaction, System.Threading.CancellationToken cancellationToken = default);
    /// <summary>Restaura la conexión propia del scope tras una transacción compartida (8.7-B7).</summary>
    Task DetachFromTransactionAsync(System.Threading.CancellationToken cancellationToken = default);

    /// <summary>
    /// Fase 2 (Devoluciones): registra movimientos atómicos de reingreso vendible y asiento doble de
    /// merma enlazados a un SalesReturnId, preservando el costo unitario histórico de la venta y
    /// devolviendo los IDs generados en Kardex dentro de la transacción activa.
    /// </summary>
    Task<IReadOnlyList<ReturnStockMovementItemResult>> ApplyReturnStockMovementsAsync(
        IReadOnlyList<ReturnStockMovementItemRequest> items,
        string? userId = null,
        System.Threading.CancellationToken cancellationToken = default);
}

public sealed record ReturnStockMovementItemRequest(
    int OriginalOrderItemId,
    int ProductId,
    decimal GoodConditionQty,
    decimal DamagedMermaQty,
    decimal CustodyReleasedQty,
    int SaleId,
    int SalesReturnId,
    string ReturnNumber,
    int? InvoiceNumber,
    decimal? HistoricalUnitCostUsd,
    string? ReasonSummary = null,
    string? AuthorizedByUserId = null);

public sealed record ReturnStockMovementItemResult(
    int OriginalOrderItemId,
    int? KardexReturnMovementId,
    int? KardexMermaMovementId);

// 8.177-T1 (S1): campos de auditoría opcionales para los movimientos del Kardex. Nullable para no
// clasificar movimientos históricos/legados; los defaults centrales (venta → Sistema/Venta +
// snapshot de costo) viven en UpdateStockBatchAsync.
// 8.180-T1 (S1): StockCountSessionId va AL FINAL para no romper llamadas posicionales existentes
// (WPF/Web y tests); vincula el movimiento con la sesión de conteo físico que lo originó.
public record StockDeductionRequest(
    int ProductId,
    decimal QuantityChange,
    string Reason,
    int? SaleId = null,
    StockMovementOriginType? OriginType = null,
    StockMovementReason? ReasonCode = null,
    string? AuthorizedByUserId = null,
    int? SupplierInvoiceId = null,
    string? Observation = null,
    int? StockCountSessionId = null);
