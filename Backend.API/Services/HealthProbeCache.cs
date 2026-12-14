namespace Backend.API.Services;

/// <summary>
/// Round 5 #4: caché singleton server-side solo para respuestas Healthy de /health y /api/health.
/// Evita martillar SELECT 1 contra PostgreSQL en ráfagas LAN sin ocultar estados Starting ni Unhealthy.
/// </summary>
public interface IHealthProbeCache
{
    bool IsHealthyCached();
    void RecordHealthy();
    void Invalidate();
}

public sealed class HealthProbeCache : IHealthProbeCache
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _ttl;
    private readonly object _lock = new();
    private bool _hasHealthy;
    private long _recordedTimestamp;

    public HealthProbeCache(TimeProvider? timeProvider = null, TimeSpan? ttl = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ttl = ttl ?? DefaultTtl;
        if (_ttl < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), ttl, "Health probe cache TTL cannot be negative.");
        }
    }

    public bool IsHealthyCached()
    {
        lock (_lock)
        {
            if (!_hasHealthy)
            {
                return false;
            }

            var elapsed = _timeProvider.GetElapsedTime(_recordedTimestamp);
            if (elapsed >= TimeSpan.Zero && elapsed < _ttl)
            {
                return true;
            }

            _hasHealthy = false;
            return false;
        }
    }

    public void RecordHealthy()
    {
        lock (_lock)
        {
            _recordedTimestamp = _timeProvider.GetTimestamp();
            _hasHealthy = true;
        }
    }

    public void Invalidate()
    {
        lock (_lock)
        {
            _hasHealthy = false;
        }
    }
}
