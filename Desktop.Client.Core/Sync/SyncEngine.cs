using System.Globalization;
using System.Text.Json;
using Core.Common;
using Core.DTOs;

namespace Desktop.Client.Sync;

public sealed record SyncEngineResult(
    bool SnapshotCompleted,
    int PulledChanges,
    int AppliedChanges,
    long Cursor,
    bool HasSnapshot,
    int PushedChanges = 0);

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
    internal const int PushBatchSize = 200;
    internal const int MaxPushBatches = 50;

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

        // 04-B: el outbox se envía antes del pull para que el cursor de este ciclo ya incluya los
        // cambios propios aplicados por el hub (el pull los salta por ClientChangeId).
        var pushed = await PushOutboxAsync(deviceId, cancellationToken).ConfigureAwait(false);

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
        return new SyncEngineResult(snapshotCompleted, pulled, applied, cursor, HasSnapshot: true, pushed);
    }

    /// <summary>
    /// 04-B: push idempotente del outbox. Un replay del mismo ClientChangeId devuelve el resultado
    /// almacenado del hub; un conflicto deja la venta en cuarentena local sin borrarla.
    /// </summary>
    private async Task<int> PushOutboxAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        // 04-C: los productos se envían primero. Un merge por SKU devuelve el SyncId global y
        // reescribe las versiones/ventas pendientes antes de que se envíen en la segunda fase.
        var pushed = await PushOutboxPhaseAsync(deviceId, SyncEntityTypes.Product, cancellationToken).ConfigureAwait(false);
        pushed += await PushOutboxPhaseAsync(deviceId, entityType: null, cancellationToken).ConfigureAwait(false);
        return pushed;
    }

    private async Task<int> PushOutboxPhaseAsync(
        Guid deviceId,
        string? entityType,
        CancellationToken cancellationToken)
    {
        var pushed = 0;

        for (var batch = 0; batch < MaxPushBatches; batch++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var due = entityType is null
                ? await _store.GetDueOutboxAsync(_utcNow(), PushBatchSize, cancellationToken).ConfigureAwait(false)
                : await _store.GetDueOutboxForEntityTypeAsync(_utcNow(), PushBatchSize, entityType, cancellationToken).ConfigureAwait(false);
            if (entityType is null)
            {
                // La fase 2 nunca arrastra un Product recién encolado: su merge debe resolverse antes.
                due = due.Where(item => !string.Equals(item.EntityType, SyncEntityTypes.Product, StringComparison.Ordinal)).ToList();
            }

            if (due.Count == 0)
            {
                break;
            }

            var request = new SyncPushRequest
            {
                DeviceId = deviceId,
                Changes = due.Select(ToPushItem).ToList()
            };

            var response = await _api.PushAsync(request, cancellationToken).ConfigureAwait(false);
            var results = response.Items
                .GroupBy(item => item.ClientChangeId)
                .ToDictionary(group => group.Key, group => group.First());

            foreach (var item in due)
            {
                if (!results.TryGetValue(item.ClientChangeId, out var result))
                {
                    // Un hub que omite el ítem no puede dejarlo "due" para siempre: backoff corto.
                    await _store.MarkOutboxAttemptAsync(
                        item.ClientChangeId,
                        LocalOutboxStatus.Pending,
                        "El hub no devolvió resultado para el cambio; se reintentará.",
                        _utcNow().AddMinutes(5),
                        acknowledgedAtUtc: null,
                        cancellationToken).ConfigureAwait(false);
                    continue;
                }

                pushed++;
                await ApplyPushResultAsync(item, result, cancellationToken).ConfigureAwait(false);
            }

            if (due.Count < PushBatchSize)
            {
                break;
            }
        }

        return pushed;
    }

    private static SyncPushItem ToPushItem(LocalOutboxItem item)
    {
        JsonElement? payload = null;
        if (!string.IsNullOrWhiteSpace(item.PayloadJson))
        {
            using var document = JsonDocument.Parse(item.PayloadJson);
            payload = document.RootElement.Clone();
        }

        return new SyncPushItem
        {
            ClientChangeId = item.ClientChangeId,
            EntityType = item.EntityType,
            EntitySyncId = item.EntitySyncId,
            Operation = item.Operation,
            Payload = payload,
            BaseSequence = item.BaseSequence
        };
    }

    private async Task ApplyPushResultAsync(
        LocalOutboxItem item,
        SyncPushItemResult result,
        CancellationToken cancellationToken)
    {
        var now = _utcNow();
        switch (result.Status)
        {
            case SyncPushStatuses.Applied:
            case SyncPushStatuses.Duplicate:
            {
                if (string.Equals(item.EntityType, SyncEntityTypes.Product, StringComparison.Ordinal))
                {
                    await ApplyProductPushResultAsync(item, result, cancellationToken).ConfigureAwait(false);
                }

                if (string.Equals(item.EntityType, SyncEntityTypes.Sale, StringComparison.Ordinal))
                {
                    var outcome = ReadSaleResult(result.Result);
                    await _store.MarkLocalSaleSyncResultAsync(
                        item.EntitySyncId,
                        LocalSaleStatus.Confirmed,
                        outcome.HubSaleId,
                        outcome.InvoiceNumber,
                        outcome.BusinessDay,
                        conflictReason: null,
                        confirmedAtUtc: now,
                        cancellationToken).ConfigureAwait(false);

                    if (outcome.BusinessDay is { } businessDay)
                    {
                        await _store.SetLastKnownBusinessDayAsync(businessDay, cancellationToken).ConfigureAwait(false);
                    }
                }

                await _store.MarkOutboxAttemptAsync(
                    item.ClientChangeId,
                    result.Status,
                    result.Error,
                    nextAttemptAtUtc: null,
                    acknowledgedAtUtc: now,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            case SyncPushStatuses.Conflict:
            case SyncPushStatuses.Rejected:
            {
                var reason = string.IsNullOrWhiteSpace(result.Error)
                    ? (result.Status == SyncPushStatuses.Conflict
                        ? "El hub dejó la venta en cuarentena."
                        : "El hub rechazó la venta; requiere revisión manual.")
                    : result.Error!;

                if (string.Equals(item.EntityType, SyncEntityTypes.Sale, StringComparison.Ordinal))
                {
                    await _store.MarkLocalSaleSyncResultAsync(
                        item.EntitySyncId,
                        LocalSaleStatus.Quarantined,
                        hubSaleId: null,
                        invoiceNumber: null,
                        businessDay: null,
                        conflictReason: reason,
                        confirmedAtUtc: null,
                        cancellationToken).ConfigureAwait(false);
                }

                await _store.MarkOutboxAttemptAsync(
                    item.ClientChangeId,
                    result.Status,
                    reason,
                    nextAttemptAtUtc: null,
                    acknowledgedAtUtc: null,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            default:
                await _store.MarkOutboxAttemptAsync(
                    item.ClientChangeId,
                    LocalOutboxStatus.Pending,
                    $"Estado de push desconocido: {result.Status}.",
                    now.AddMinutes(5),
                    acknowledgedAtUtc: null,
                    cancellationToken).ConfigureAwait(false);
                return;
        }
    }

    /// <summary>
    /// 04-C: un merge por SKU devuelve el SyncId global; se retargetea el producto local y se
    /// reescriben versiones/ventas pendientes. Un resultado stale pide un snapshot fresco porque el
    /// hub conservó su versión (LWW) y el pull salta el cambio propio.
    /// </summary>
    private async Task ApplyProductPushResultAsync(
        LocalOutboxItem item,
        SyncPushItemResult result,
        CancellationToken cancellationToken)
    {
        if (result.Result is not { ValueKind: JsonValueKind.Object } element)
        {
            return;
        }

        if (LocalJson.GetBool(element, "merged")
            && LocalJson.GetGuid(element, "globalSyncId") is { } globalSyncId)
        {
            await _store.MergeLocalProductAsync(item.EntitySyncId, globalSyncId, cancellationToken).ConfigureAwait(false);
        }

        if (LocalJson.GetBool(element, "stale"))
        {
            await _store.RequestSnapshotRefreshAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static SalePushOutcome ReadSaleResult(JsonElement? result)
    {
        if (result is not { ValueKind: JsonValueKind.Object } element)
        {
            return new SalePushOutcome(null, null, null);
        }

        return new SalePushOutcome(
            LocalJson.GetInt(element, "saleId"),
            LocalJson.GetInt(element, "invoiceNumber"),
            TryReadBusinessDay(element));
    }

    private static DateOnly? TryReadBusinessDay(JsonElement element)
    {
        var raw = LocalJson.GetString(element, "businessDay");
        return DateOnly.TryParseExact(
            raw,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var businessDay)
            ? businessDay
            : null;
    }

    private sealed record SalePushOutcome(int? HubSaleId, int? InvoiceNumber, DateOnly? BusinessDay);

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
