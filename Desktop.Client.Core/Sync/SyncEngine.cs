using Core.Common;
using Core.DTOs;

namespace Desktop.Client.Sync;

public sealed record SyncEngineResult(
    bool SnapshotCompleted,
    int PulledChanges,
    int AppliedChanges,
    long Cursor,
    bool HasSnapshot);

public interface ISyncEngine
{
    /// <summary>
    /// Garantiza snapshot completo (si falta) y aplica los deltas posteriores al cursor. Es
    /// idempotente: reintentar no duplica catálogo ni versiones.
    /// </summary>
    Task<SyncEngineResult> SyncAsync(Guid deviceId, CancellationToken cancellationToken = default);
}

public sealed class SyncEngine : ISyncEngine
{
    internal const int SnapshotPageSize = 500;
    internal const int PullPageSize = 200;
    internal const int MaxPullPages = 1_000;
    internal const int MaxSnapshotPages = 10_000;

    private readonly ILocalStore _store;
    private readonly ISyncApiClient _api;
    private readonly Func<DateTime> _utcNow;

    public SyncEngine(ILocalStore store, ISyncApiClient api, Func<DateTime>? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(api);
        _store = store;
        _api = api;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public async Task<SyncEngineResult> SyncAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        if (deviceId == Guid.Empty)
        {
            throw new ArgumentException("El dispositivo no está vinculado.", nameof(deviceId));
        }

        var state = await _store.GetSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
        var snapshotCompleted = false;

        if (!state.HasSnapshot)
        {
            var snapshot = await FetchSnapshotAsync(deviceId, cancellationToken).ConfigureAwait(false);
            var computedChecksum = SyncSnapshotChecksum.Compute(snapshot.Products, snapshot.Categories);
            if (!string.Equals(computedChecksum, snapshot.Checksum, StringComparison.OrdinalIgnoreCase))
            {
                throw new SyncSnapshotIntegrityException(
                    "El checksum del snapshot no coincide con el catálogo reconstruido; no se aplicó nada.");
            }

            await _store.ApplySnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
            state = await _store.GetSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
            snapshotCompleted = true;
        }

        var cursor = state.LastPulledSequence;
        var pulled = 0;
        var applied = 0;

        for (var page = 0; page < MaxPullPages; page++)
        {
            var response = await _api.PullAsync(deviceId, cursor, PullPageSize, cancellationToken).ConfigureAwait(false);
            if (response.Changes.Count == 0)
            {
                break;
            }

            foreach (var change in response.Changes)
            {
                await _store.ApplyChangeAsync(change, deviceId, cancellationToken).ConfigureAwait(false);
                applied++;
            }

            pulled += response.Changes.Count;
            cursor = response.NextSequence;
            await _store.SetPullCursorAsync(cursor, _utcNow(), cancellationToken).ConfigureAwait(false);

            if (!response.HasMore)
            {
                break;
            }
        }

        await _store.SetSyncErrorAsync(null, cancellationToken).ConfigureAwait(false);
        return new SyncEngineResult(snapshotCompleted, pulled, applied, cursor, HasSnapshot: true);
    }

    private async Task<LocalSnapshotData> FetchSnapshotAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var products = new List<SyncSnapshotProductDto>();
        var categories = new List<SyncSnapshotCategoryDto>();
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        SyncSnapshotExchangeRateDto? exchangeRate = null;
        var serverSequence = 0L;
        var snapshotVersion = string.Empty;
        var checksum = string.Empty;

        for (var page = 1; page <= MaxSnapshotPages; page++)
        {
            var dto = await _api.GetSnapshotPageAsync(deviceId, page, SnapshotPageSize, cancellationToken).ConfigureAwait(false);

            if (page == 1)
            {
                settings = new Dictionary<string, string>(dto.Settings, StringComparer.Ordinal);
                exchangeRate = dto.ExchangeRate;
                categories.AddRange(dto.Categories);
            }

            products.AddRange(dto.Products);
            serverSequence = dto.ServerSequence;
            snapshotVersion = dto.SnapshotVersion;
            checksum = dto.Checksum;

            if (!dto.HasMore)
            {
                break;
            }
        }

        return new LocalSnapshotData(products, categories, settings, exchangeRate, serverSequence, snapshotVersion, checksum);
    }
}
