using Desktop.Client.Sync;

namespace Desktop.Client.Services;

/// <summary>
/// Tasa offline-first (handoff 04-A). La lectura cae a la última tasa del snapshot/pull cuando el
/// hub no responde; guardar la tasa o sincronizar BCV sigue exigiendo hub (operación sensible D14).
/// </summary>
public sealed class LocalFirstExchangeRateService : IExchangeRateService
{
    private readonly IExchangeRateService _inner;
    private readonly ILocalStore _store;

    public LocalFirstExchangeRateService(IExchangeRateService inner, ILocalStore store)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(store);
        _inner = inner;
        _store = store;
    }

    public decimal CurrentRate
    {
        get => _inner.CurrentRate;
        set => _inner.CurrentRate = value;
    }

    public DateTime? LastUpdated => _inner.LastUpdated;

    public bool IsRateOutdated => _inner.IsRateOutdated;

    public async Task<(decimal Rate, DateTime? LastUpdated)> GetCurrentRateAsync()
    {
        var remote = await _inner.GetCurrentRateAsync().ConfigureAwait(false);
        if (remote.Rate > 0m)
        {
            return remote;
        }

        var localRate = await TryGetLocalRateAsync().ConfigureAwait(false);
        if (localRate is null)
        {
            return remote;
        }

        _inner.CurrentRate = localRate.Value;
        var updatedAt = await _store.GetCurrentRateUpdatedAtUtcAsync().ConfigureAwait(false);
        Core.Logging.ClientStateLogger.LogWarning(
            "[OFFLINE] GetCurrentRate: el hub no responde; se usa la última tasa local.",
            nameof(LocalFirstExchangeRateService));
        return (localRate.Value, updatedAt);
    }

    public async Task SaveRateAsync(decimal rate)
    {
        try
        {
            await _inner.SaveRateAsync(rate).ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.IsTransportFailure(exception))
        {
            throw new InvalidOperationException(
                "La tasa de cambio es una operación sensible: requiere conexión con el hub.",
                exception);
        }
    }

    public async Task<List<ExchangeRateHistoryDto>> GetHistoryAsync()
    {
        var remote = await _inner.GetHistoryAsync().ConfigureAwait(false);
        if (remote.Count > 0)
        {
            return remote;
        }

        var state = await _store.GetSnapshotStateAsync().ConfigureAwait(false);
        return state.HasSnapshot
            ? await _store.GetRateHistoryAsync(100).ConfigureAwait(false)
            : remote;
    }

    public async Task<(decimal Rate, DateTime? LastUpdated)> SyncBcvAsync()
    {
        try
        {
            return await _inner.SyncBcvAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.IsTransportFailure(exception))
        {
            throw new InvalidOperationException(
                "La sincronización BCV es una operación sensible: requiere conexión con el hub.",
                exception);
        }
    }

    private async Task<decimal?> TryGetLocalRateAsync()
    {
        var state = await _store.GetSnapshotStateAsync().ConfigureAwait(false);
        if (!state.HasSnapshot)
        {
            return null;
        }

        var rate = await _store.GetCurrentRateAsync().ConfigureAwait(false);
        return rate is > 0m ? rate : null;
    }

    public async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync().ConfigureAwait(false);
    }
}
