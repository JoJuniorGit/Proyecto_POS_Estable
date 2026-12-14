using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.Logging;

namespace Desktop.Client.Services;

public interface IHealthPollingService
{
    bool IsPollingActive { get; }
    event EventHandler? OnHealthRecovered;
    void StartPolling();
    void StopPolling();
}

public class HealthPollingService : IHealthPollingService, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly IClientStateService? _clientStateService;
    private readonly IConnectionManager? _connectionManager;
    private readonly TimeSpan _pollInterval;
    private CancellationTokenSource? _cts;
    private readonly object _lock = new object();
    private bool _isPollingActive;

    public bool IsPollingActive
    {
        get
        {
            lock (_lock) return _isPollingActive;
        }
        private set
        {
            lock (_lock) _isPollingActive = value;
        }
    }

    public event EventHandler? OnHealthRecovered;

    public HealthPollingService(HttpClient httpClient, IClientStateService? clientStateService = null, IConnectionManager? connectionManager = null, TimeSpan? pollInterval = null)
    {
        _httpClient = httpClient;
        _clientStateService = clientStateService;
        _connectionManager = connectionManager;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(3);
    }

    public void StartPolling()
    {
        CancellationTokenSource localCts;
        CancellationToken token;
        lock (_lock)
        {
            if (_isPollingActive) return;
            _isPollingActive = true;
            _cts = new CancellationTokenSource();
            localCts = _cts;
            try
            {
                token = localCts.Token;
            }
            catch (ObjectDisposedException)
            {
                _isPollingActive = false;
                _cts = null;
                return;
            }
        }

        try
        {
            Task.Run(() => PollLoopAsync(localCts, token), token);
        }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) { }
    }

    /// <summary>Wave 3 #9: current health URI per tick (ConnectionManager first, startup BaseAddress as fallback).</summary>
    internal Uri ResolveHealthUri()
    {
        if (_connectionManager is not null
            && DynamicBaseAddressHandler.TryParseBaseAddress(_connectionManager.CurrentServerAddress, out var current))
        {
            return new Uri(current, "health");
        }

        if (_httpClient.BaseAddress is not null)
        {
            return new Uri(_httpClient.BaseAddress, "health");
        }

        return new Uri("health", UriKind.Relative);
    }

    private async Task PollLoopAsync(CancellationTokenSource originCts, CancellationToken cancellationToken)
    {
        ClientStateLogger.LogInfo($"Health polling loop started in background (polling /health every {_pollInterval.TotalSeconds:0.###}s).");
        int consecutiveFailures = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            lock (_lock)
            {
                if (_cts != originCts || !_isPollingActive) break;
            }

            try
            {
                // Wave 3 #9: resolve the CURRENT server address on every tick so an
                // IP switch re-targets polling without restarting the loop or the app.
                using var response = await _httpClient.GetAsync(ResolveHealthUri(), cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    ClientStateLogger.LogHealthRecovery();
                    _clientStateService?.ResetFatalError();
                    _connectionManager?.NotifyConnectionRestored();
                    consecutiveFailures = 0;
                    StopPolling();
                    OnHealthRecovered?.Invoke(this, EventArgs.Empty);
                    break;
                }
                else
                {
                    consecutiveFailures++;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                consecutiveFailures++;
            }

            if (consecutiveFailures == 3)
            {
                _connectionManager?.NotifyConnectionFailed("Sin respuesta del servidor tras múltiples intentos.");
                if (_connectionManager != null)
                {
                    _connectionManager.AutoRecoverAsync(cancellationToken).SafeFireAndForget("HealthPollingService.AutoRecover");
                }
            }

            try
            {
                await Task.Delay(_pollInterval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        lock (_lock)
        {
            if (_cts == originCts)
            {
                _isPollingActive = false;
            }
        }
    }

    public void StopPolling()
    {
        CancellationTokenSource? oldCts;
        lock (_lock)
        {
            if (!_isPollingActive && _cts == null) return;
            _isPollingActive = false;
            oldCts = _cts;
            _cts = null;
        }

        try
        {
            oldCts?.Cancel();
            oldCts?.Dispose();
        }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        StopPolling();
    }
}
