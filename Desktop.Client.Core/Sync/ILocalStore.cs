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

    Task MarkOutboxAttemptAsync(
        Guid clientChangeId,
        string status,
        string? error,
        DateTime? nextAttemptAtUtc,
        DateTime? acknowledgedAtUtc,
        CancellationToken cancellationToken = default);

    Task<int> PurgeAcknowledgedOutboxAsync(DateTime olderThanUtc, CancellationToken cancellationToken = default);
}
