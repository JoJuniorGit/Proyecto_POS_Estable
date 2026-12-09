using Core.Interfaces;
using Core.DTOs;
using Desktop.Client.Services;

namespace Desktop.Client.Sync;

/// <summary>
/// Estado de la sincronización del dispositivo. <see cref="Unlinked"/> significa que no hay
/// <c>SyncDeviceId</c> configurado: el registro del dispositivo pertenece al handoff 05.
/// </summary>
public enum SyncRunState
{
    Unlinked,
    Idle,
    Syncing,
    Synced,
    Offline,
    Error
}

public sealed record LocalSnapshotState(
    bool HasSnapshot,
    long LastPulledSequence,
    string? SnapshotVersion,
    string? Checksum,
    DateTime? LastSyncedAtUtc,
    string? LastError);

public sealed record LocalSnapshotData(
    IReadOnlyList<SyncSnapshotProductDto> Products,
    IReadOnlyList<SyncSnapshotCategoryDto> Categories,
    IReadOnlyDictionary<string, string> Settings,
    SyncSnapshotExchangeRateDto? ExchangeRate,
    long ServerSequence,
    string SnapshotVersion,
    string Checksum);

public sealed record LocalOutboxItem(
    Guid ClientChangeId,
    string EntityType,
    Guid EntitySyncId,
    string Operation,
    string PayloadJson,
    long? BaseSequence,
    DateTime CreatedAtUtc,
    string Status,
    int Attempts,
    string? LastError,
    DateTime? NextAttemptAtUtc);

public static class LocalOutboxStatus
{
    public const string Pending = "pending";
    public const string Applied = "applied";
    public const string Duplicate = "duplicate";
    public const string Conflict = "conflict";
    public const string Rejected = "rejected";
}

/// <summary>
/// Store local SQLite del modo offline (handoff 04-A). Es la copia de lectura del catálogo,
/// settings y tasa; la fuente canónica sigue siendo el hub.
/// </summary>
public interface ILocalStore
{
    string DatabasePath { get; }

    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<LocalSnapshotState> GetSnapshotStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Reemplaza el catálogo completo en una sola transacción. Llamar solo tras verificar el checksum.</summary>
    Task ApplySnapshotAsync(LocalSnapshotData snapshot, CancellationToken cancellationToken = default);

    /// <summary>Aplica un delta del pull. Los eventos de tipos no soportados se ignoran sin abortar el lote.</summary>
    Task ApplyChangeAsync(SyncChangeDto change, Guid ownDeviceId, CancellationToken cancellationToken = default);

    Task SetPullCursorAsync(long sequence, DateTime syncedAtUtc, CancellationToken cancellationToken = default);

    Task SetSyncErrorAsync(string? error, CancellationToken cancellationToken = default);

    Task<decimal?> GetCurrentRateAsync(CancellationToken cancellationToken = default);

    Task<DateTime?> GetCurrentRateUpdatedAtUtcAsync(CancellationToken cancellationToken = default);

    Task<List<ExchangeRateHistoryDto>> GetRateHistoryAsync(int max, CancellationToken cancellationToken = default);

    Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default);

    Task<ProductQuickInfoDto?> GetQuickInfoBySkuAsync(string sku, CancellationToken cancellationToken = default);

    Task<List<ProductQuickInfoDto>> SearchProductsAsync(string filter, int limit, CancellationToken cancellationToken = default);

    Task<ProductDto?> GetProductByLocalIdAsync(int localId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 06-B (A): producto + versión de precio activa en una sola lectura; la venta offline envía
    /// esa versión al hub para validar la autenticidad del precio.
    /// </summary>
    Task<LocalSaleProductSnapshot?> GetProductSaleSnapshotAsync(int localId, CancellationToken cancellationToken = default);

    Task<PagedResultDto<ProductDto>> GetProductsPagedAsync(
        string? filter,
        int page,
        int pageSize,
        string? statusFilter,
        string? sortBy,
        bool isDescending,
        int? categoryLocalId,
        CancellationToken cancellationToken = default);

    Task<List<ProductDto>> GetVariantsAsync(int parentLocalId, CancellationToken cancellationToken = default);

    Task<List<ProductDto>> GetParentsAsync(CancellationToken cancellationToken = default);

    Task<List<CategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken = default);

    Task<Guid?> GetProductSyncIdAsync(int localId, CancellationToken cancellationToken = default);

    Task<Guid?> ResolveAliasAsync(Guid deviceId, string entityType, int localId, CancellationToken cancellationToken = default);

    Task<int> GetPendingOutboxCountAsync(CancellationToken cancellationToken = default);

    Task<int> GetOutboxCountAsync(CancellationToken cancellationToken = default);

    Task EnqueueOutboxAsync(LocalOutboxItem item, CancellationToken cancellationToken = default);

    Task<List<LocalOutboxItem>> GetDueOutboxAsync(DateTime nowUtc, int limit, CancellationToken cancellationToken = default);

    /// <summary>04-C: fase 1 del push; los productos se aplican antes que versiones y ventas.</summary>
    Task<List<LocalOutboxItem>> GetDueOutboxForEntityTypeAsync(
        DateTime nowUtc,
        int limit,
        string entityType,
        CancellationToken cancellationToken = default);

    Task MarkOutboxAttemptAsync(
        Guid clientChangeId,
        string status,
        string? error,
        DateTime? nextAttemptAtUtc,
        DateTime? acknowledgedAtUtc,
        CancellationToken cancellationToken = default);

    Task<int> PurgeAcknowledgedOutboxAsync(DateTime olderThanUtc, CancellationToken cancellationToken = default);

    // ── 04-B: ventas offline, outbox real y caché de métodos de pago ─────────────────────────

    /// <summary>Último día de negocio conocido (resultado del hub); null si nunca se sincronizó una venta.</summary>
    Task<DateOnly?> GetLastKnownBusinessDayAsync(CancellationToken cancellationToken = default);

    Task SetLastKnownBusinessDayAsync(DateOnly businessDay, CancellationToken cancellationToken = default);

    /// <summary>Métodos de pago activos persistidos por la última lectura online.</summary>
    Task<List<PaymentMethodDto>> GetCachedPaymentMethodsAsync(CancellationToken cancellationToken = default);

    Task SavePaymentMethodsAsync(IReadOnlyList<PaymentMethodDto> methods, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persiste la venta confirmada (ítems, pagos y movimientos), descuenta el stock local para la UI
    /// e inserta el cambio de outbox en una única transacción. Devuelve el id local de la venta.
    /// </summary>
    Task<int> SaveOfflineSaleAsync(OfflineSaleRecord sale, CancellationToken cancellationToken = default);

    Task<List<LocalSaleSummary>> GetLocalSalesAsync(
        DateTime? startDate,
        DateTime? endDate,
        string? search,
        int limit,
        CancellationToken cancellationToken = default);

    Task<LocalSaleDetail?> GetLocalSaleByLocalIdAsync(int localId, CancellationToken cancellationToken = default);

    Task<LocalSaleDetail?> GetLocalSaleBySyncIdAsync(Guid saleSyncId, CancellationToken cancellationToken = default);

    Task MarkLocalSaleSyncResultAsync(
        Guid saleSyncId,
        string status,
        int? hubSaleId,
        int? invoiceNumber,
        DateOnly? businessDay,
        string? conflictReason,
        DateTime? confirmedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Corrección de día de negocio emitida por el hub (<c>SaleBusinessDayCorrected</c>).</summary>
    Task ApplySaleBusinessDayCorrectionAsync(Guid saleSyncId, DateOnly businessDay, CancellationToken cancellationToken = default);

    /// <summary>Vuelve a poner en cola el mismo outbox de una venta en cuarentena, sin crear otra venta.</summary>
    Task<bool> RetryLocalSaleAsync(Guid saleSyncId, DateTime nowUtc, CancellationToken cancellationToken = default);

    Task<int> GetQuarantinedSaleCountAsync(CancellationToken cancellationToken = default);

    // ── 04-C: catálogo editable offline (producto + versiones de precio) ─────────────────────

    /// <summary>Alta local con SyncId nuevo; inserta la versión 1 y encola el Product upsert.</summary>
    Task<ProductDto> CreateLocalProductAsync(
        OfflineProductData product,
        IReadOnlyList<int>? categoryLocalIds,
        CancellationToken cancellationToken = default);

    /// <summary>Edición local; si cambió el precio/margen/redondeo agrega una versión nueva.</summary>
    Task<ProductDto> UpdateLocalProductAsync(
        int localId,
        OfflineProductData product,
        IReadOnlyList<int>? categoryLocalIds,
        CancellationToken cancellationToken = default);

    /// <summary>Pausa/restaura/archiva localmente (soft); el hub recibe un Product upsert.</summary>
    Task SetLocalProductStatusAsync(
        int localId,
        bool isActive,
        bool isDeleted,
        CancellationToken cancellationToken = default);

    Task<List<LocalPriceVersionInfo>> GetLocalPriceHistoryAsync(
        int productLocalId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Aplica un ProductMerge (push o pull): retarget del producto local al SyncId global, con
    /// reescritura de versiones, ventas y outbox pendientes. Idempotente.
    /// </summary>
    Task MergeLocalProductAsync(
        Guid localSyncId,
        Guid globalSyncId,
        CancellationToken cancellationToken = default);

    /// <summary>Marca el próximo sync para reconstruir el snapshot (resultado stale del hub).</summary>
    Task RequestSnapshotRefreshAsync(CancellationToken cancellationToken = default);

    Task<List<LocalMergeNotice>> GetMergeNoticesAsync(
        bool includeAcknowledged,
        CancellationToken cancellationToken = default);

    Task AcknowledgeMergeNoticesAsync(CancellationToken cancellationToken = default);

    Task<ProductForInvoiceMatch?> FindLocalProductForInvoiceAsync(
        string barcode,
        CancellationToken cancellationToken = default);

    // ── 04-C: facturas de proveedor offline (captura local + confirm diferido) ───────────────

    Task<SupplierInvoiceDetailDto> StageLocalSupplierInvoiceAsync(
        LocalSupplierInvoiceDraft draft,
        CancellationToken cancellationToken = default);

    /// <summary>Espeja una factura staged online para permitir confirmarla si se cae la red.</summary>
    Task SaveSupplierInvoiceMirrorAsync(
        SupplierInvoiceDetailDto invoice,
        CancellationToken cancellationToken = default);

    Task<SupplierInvoiceDetailDto?> GetLocalSupplierInvoiceAsync(
        int localId,
        CancellationToken cancellationToken = default);

    Task<SupplierInvoiceDetailDto?> GetLocalSupplierInvoiceByHubIdAsync(
        int hubInvoiceId,
        CancellationToken cancellationToken = default);

    Task<SupplierInvoiceDetailDto> ConfirmLocalSupplierInvoiceAsync(
        int localId,
        ConfirmSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken = default);

    Task<List<LocalPendingSupplierInvoice>> GetPendingSupplierInvoicesAsync(
        CancellationToken cancellationToken = default);

    Task<int> GetPendingSupplierInvoiceCountAsync(CancellationToken cancellationToken = default);

    Task MarkSupplierInvoiceHubAsync(
        int localId,
        int hubInvoiceId,
        IReadOnlyList<HubLineMapping> lineMappings,
        CancellationToken cancellationToken = default);

    Task MarkSupplierInvoiceConfirmedAsync(int localId, CancellationToken cancellationToken = default);

    Task MarkSupplierInvoiceFailedAsync(
        int localId,
        string error,
        CancellationToken cancellationToken = default);

    Task<List<SupplierSummaryDto>> GetCachedSuppliersAsync(CancellationToken cancellationToken = default);

    Task SaveSuppliersAsync(
        IReadOnlyList<SupplierSummaryDto> suppliers,
        CancellationToken cancellationToken = default);

    Task<SupplierInvoiceDetailDto> LinkLocalInvoiceLineAsync(
        int localInvoiceId,
        int localLineId,
        int productLocalId,
        decimal? marginRetail,
        decimal? marginWholesale,
        RoundingRuleType? roundingRule,
        CancellationToken cancellationToken = default);

    /// <summary>Crea el producto local desde una línea [NUEVO] y la enlaza. Devuelve el id local.</summary>
    Task<int> CreateLocalProductFromInvoiceLineAsync(
        int localInvoiceId,
        int localLineId,
        string barcode,
        string name,
        CancellationToken cancellationToken = default);
}
