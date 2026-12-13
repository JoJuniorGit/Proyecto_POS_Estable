namespace Inventory.Module.Services.Ocr;

/// <summary>
/// Audit Round 2 (#6): process-wide fail-fast gate for whole-document OCR extractions.
/// Registered as a DI singleton so every scoped extraction service contends on the same
/// semaphore; tests inject isolated instances through the service constructor.
/// </summary>
public interface IOcrExtractionGate
{
    /// <summary>
    /// Acquires the gate without queueing (or after the configured seam timeout).
    /// Throws <see cref="OcrBusyException"/> when another extraction is already running.
    /// </summary>
    Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="IOcrExtractionGate"/>
public sealed class OcrExtractionGate : IOcrExtractionGate, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _acquireTimeout;

    public OcrExtractionGate()
        : this(TimeSpan.Zero)
    {
    }

    public OcrExtractionGate(TimeSpan acquireTimeout)
    {
        if (acquireTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(acquireTimeout), "Acquire timeout cannot be negative.");
        }

        _acquireTimeout = acquireTimeout;
    }

    public async Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
    {
        bool acquired = await _gate.WaitAsync(_acquireTimeout, cancellationToken).ConfigureAwait(false);
        if (!acquired)
        {
            throw new OcrBusyException();
        }

        return new GateLease(_gate);
    }

    public void Dispose() => _gate.Dispose();

    private sealed class GateLease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}
