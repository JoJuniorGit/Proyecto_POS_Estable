using System;

namespace Backend.API.Services;

public sealed record BcvSyncStatusSnapshot(
    int ConsecutiveSpikeRejections,
    decimal? LastSpikeRejectedRate,
    DateTime? LastSpikeRejectedAtUtc);

public interface IBcvSyncStatusTracker
{
    void RecordSpikeRejection(decimal rejectedRate, DateTime rejectedAtUtc);
    void Reset();
    BcvSyncStatusSnapshot GetSnapshot();
}

/// <summary>
/// Estado en memoria thread-safe de rechazos consecutivos por pico (>25%) en la sincronización BCV.
/// Se expone en <c>/api/health/details</c> y se reinicia tras una persistencia válida o confirmación manual.
/// </summary>
public sealed class BcvSyncStatusTracker : IBcvSyncStatusTracker
{
    private readonly object _lock = new();
    private int _consecutiveSpikeRejections;
    private decimal? _lastSpikeRejectedRate;
    private DateTime? _lastSpikeRejectedAtUtc;

    public void RecordSpikeRejection(decimal rejectedRate, DateTime rejectedAtUtc)
    {
        lock (_lock)
        {
            _consecutiveSpikeRejections++;
            _lastSpikeRejectedRate = rejectedRate;
            _lastSpikeRejectedAtUtc = rejectedAtUtc;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _consecutiveSpikeRejections = 0;
            _lastSpikeRejectedRate = null;
            _lastSpikeRejectedAtUtc = null;
        }
    }

    public BcvSyncStatusSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            return new BcvSyncStatusSnapshot(
                _consecutiveSpikeRejections,
                _lastSpikeRejectedRate,
                _lastSpikeRejectedAtUtc);
        }
    }
}
