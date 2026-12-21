using System;
using System.Collections.Generic;
using Core.Common;
using Core.DTOs;
using Core.Helpers;
using Core.Logging;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Desktop.Client.Messages;
using Microsoft.AspNetCore.SignalR.Client;
using System.Linq;

namespace Desktop.Client.Services;

/// <summary>
/// Unified service for managing exchange rates. Handles API interaction, 
/// persistence, and real-time SignalR updates.
/// </summary>
public class ExchangeRateService : IExchangeRateService, IDisposable, IAsyncDisposable
{
    private readonly HttpClient _httpClient;
    private readonly IDispatcherInvoker _dispatcherInvoker;
    private readonly UserSession? _userSession;
    private readonly IConnectionManager? _connectionManager;
    private readonly bool _enableRealtime;
    private HubConnection? _hubConnection;
    private Uri? _hubBaseAddress;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    // 8.157 (SEC-07): serializa start/stop del socket por cambio de sesión (mismo enfoque que
    // AuthorizationHubService) para que un cajero nuevo nunca herede el canal del usuario anterior.
    private readonly SemaphoreSlim _connectionSync = new(1, 1);
    private string? _connectedToken;
    private CancellationTokenSource? _startCts;
    private CancellationTokenSource? _reconnectCts;
    private decimal _currentRate;
    private DateTime? _lastUpdated;
    private int _isDisposed;
    private int _signalRStartInProgress;
    private int _forceDisconnectRaised;
    private int _reconnectLoopActive;
    private int _reconnectWakeRequested;
    private int _intentionalStop;

    private const int SignalRMaxAttempts = 5;
    private const int SignalRRetryDelayMs = 5000;

    // 22C-S2: reintento sostenido (5s → 15s → 30s → 60s máx) cuando el auto-reconnect de SignalR
    // se agota pero la sesión sigue activa.
    private static readonly TimeSpan[] ReconnectBackoff =
    {
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60)
    };

    /// <summary>8.157 (SEC-07): push de revocacion de sesion; el evento llega sin payload (T1).</summary>
    public const string ForceDisconnectEvent = "ForceDisconnect";

    public DateTime? LastUpdated => _lastUpdated;
    public bool IsRateOutdated => _lastUpdated == null || (DateTime.UtcNow - _lastUpdated.Value.ToUniversalTime()) > TimeSpan.FromHours(24);

    /// <summary>8.157 (SEC-07): el servidor revoco la sesion; el socket quedo detenido y la UI debe cerrar sesion.</summary>
    public event EventHandler? ForceDisconnected;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    // 8.143-fix: enableRealtime=false en el modo E2E (--e2e): la app no debe intentar conectarse
    // al hub SignalR real (reintentos en background y riesgo de recibir tasas reales, rompiendo
    // el mock determinista). En producción el parámetro queda en true (comportamiento intacto).
    public ExchangeRateService(HttpClient httpClient, IDispatcherInvoker? dispatcherInvoker = null, UserSession? userSession = null, bool enableRealtime = true, IConnectionManager? connectionManager = null)
    {
        _httpClient = httpClient;
        _dispatcherInvoker = dispatcherInvoker ?? new InlineDispatcherInvoker();
        _userSession = userSession;
        _connectionManager = connectionManager;
        _enableRealtime = enableRealtime;

        if (enableRealtime)
        {
            _hubConnection = BuildHubConnection(ResolveHubBaseAddress());
        }

        if (_userSession != null)
        {
            _userSession.SessionChanged += OnSessionChanged;
        }

        // Wave 3 #9: follow runtime server-address switches (no split-brain hubs).
        if (enableRealtime && _connectionManager is not null)
        {
            _connectionManager.ConnectionStatusChanged += OnServerConnectionStatusChanged;
        }

        // Sin sesion no hay motivo para pedir tasa ni abrir SignalR antes del Login. La carga
        // inicial la dispara el ViewModel que la necesita al entrar a su vista (POS/Pickups).
        if (_userSession?.IsLoggedIn == true)
        {
            InitializeAsync().SafeFireAndForget("ExchangeRateService.Initialize");
        }
    }

    /// <summary>Wave 3 #9: base URI the live exchange-rate hub was built against (test seam).</summary>
    internal Uri? CurrentHubBaseAddress => Volatile.Read(ref _hubBaseAddress);

    private Uri ResolveHubBaseAddress() =>
        DynamicBaseAddressHandler.ResolveBaseAddress(_connectionManager?.CurrentServerAddress, _httpClient.BaseAddress);

    private HubConnection BuildHubConnection(Uri baseAddress)
    {
        var hubUri = new Uri(baseAddress, "hubs/exchange-rate");

        // S4: builder + TOFU pinning + JWT provider are the identical segment; Closed/Reconnected below stay service-specific.
        var connection = AuthenticatedHubClient.BuildHubConnection(hubUri, _userSession, baseAddress.Host, nameof(ExchangeRateService));

        connection.Closed += error =>
        {
            HandleHubClosed(error);
            return Task.CompletedTask;
        };

        connection.Reconnected += async _ =>
        {
            ClientStateLogger.LogInfo("[SIGNALR] Conexión en tiempo real restablecida.", nameof(ExchangeRateService));
            await RefreshRateAfterReconnectAsync().ConfigureAwait(false);
        };

        connection.On<decimal>("ReceiveRateUpdate", async (newRate) =>
        {
            await UpdateRateLocallyAsync(newRate);
        });

        connection.On("OnHoldSalesUpdated", () =>
        {
            _dispatcherInvoker.Invoke(() =>
            {
                WeakReferenceMessenger.Default.Send(new OnHoldSalesRefreshMessage());
            });
        });

        connection.On("PendingPickupsUpdated", () =>
        {
            _dispatcherInvoker.Invoke(() =>
            {
                WeakReferenceMessenger.Default.Send(new PendingPickupsRefreshMessage());
            });
        });

        connection.On("CreditReceivablesUpdated", () =>
        {
            _dispatcherInvoker.Invoke(() =>
            {
                WeakReferenceMessenger.Default.Send(new CreditReceivablesRefreshMessage());
            });
        });

        connection.On("OnPaymentMethodsUpdated", () =>
        {
            _dispatcherInvoker.Invoke(() =>
            {
                WeakReferenceMessenger.Default.Send(new Desktop.Client.ViewModels.PaymentMethodsChangedMessage());
            });
        });

        // 8.143: el ajuste de formato de moneda cambió en el server; el WPF lo aplica en caliente
        // y re-notifica las vistas abiertas por el mismo canal de mensajería que la tasa.
        connection.On<string>("OnCurrencyFormatUpdated", (format) =>
        {
            _dispatcherInvoker.Invoke(() =>
            {
                CurrencyDisplay.SetFromSetting(format);
                WeakReferenceMessenger.Default.Send(new CurrencyFormatChangedMessage());
            });
        });

        // 8.157 (SEC-07): push de revocacion; el stop explicito corta el auto-reconnect y
        // ForceDisconnected notifica una unica vez a la UI.
        connection.On(ForceDisconnectEvent, () =>
        {
            ClientStateLogger.LogWarning("[SIGNALR] Sesión revocada por el servidor; cerrando conexión de tasa en tiempo real.", nameof(ExchangeRateService));
            StopAfterForceDisconnectAsync().SafeFireAndForget("ExchangeRateService.ForceDisconnect");
        });

        // S9/S10: los bloqueos operativos del turno cambian desde Cierre; el bus los propaga a
        // Cierre, Caja, POS y Checkout sin sondeo.
        connection.On<int, bool, bool>("ShiftOperationalLocksChanged", (sessionId, isCashOperationsLocked, isSalesLocked) =>
        {
            _dispatcherInvoker.Invoke(() =>
            {
                WeakReferenceMessenger.Default.Send(new ShiftOperationalLocksChangedMessage(
                    sessionId,
                    isCashOperationsLocked,
                    isSalesLocked));
            });
        });

        Volatile.Write(ref _hubBaseAddress, DynamicBaseAddressHandler.EnsureTrailingSlash(baseAddress));
        return connection;
    }

    private void OnServerConnectionStatusChanged(object? sender, ConnectionStatusEventArgs e)
    {
        if (!_enableRealtime || _hubConnection is null || Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        var newBaseAddress = DynamicBaseAddressHandler.ResolveBaseAddress(
            !string.IsNullOrWhiteSpace(e.ServerAddress) ? e.ServerAddress : _connectionManager?.CurrentServerAddress,
            _httpClient.BaseAddress);
        if (_hubBaseAddress is not null && DynamicBaseAddressHandler.IsSameAuthority(_hubBaseAddress, newBaseAddress))
        {
            return;
        }

        RebuildHubConnectionAsync(newBaseAddress).SafeFireAndForget("ExchangeRateService.ServerAddressChanged");
    }

    /// <summary>
    /// Wave 3 #9: stop + dispose the hub bound to the old host and rebuild it against
    /// the new base URI, then re-sync with the active session. Serialized on the same
    /// <see cref="_connectionSync"/> semaphore as session-driven start/stop.
    /// </summary>
    internal async Task RebuildHubConnectionAsync(Uri newBaseAddress)
    {
        if (!_enableRealtime || _hubConnection is null || Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        var targetBase = DynamicBaseAddressHandler.EnsureTrailingSlash(newBaseAddress);
        if (_hubBaseAddress is not null && DynamicBaseAddressHandler.IsSameAuthority(_hubBaseAddress, targetBase))
        {
            return;
        }

        try
        {
            await _connectionSync.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (Volatile.Read(ref _isDisposed) != 0)
            {
                return;
            }

            CancelInFlightStart();
            CancelReconnectLoop();
            Interlocked.Exchange(ref _intentionalStop, 1);
            var oldConnection = _hubConnection;
            try
            {
                if (oldConnection is not null)
                {
                    try { await oldConnection.StopAsync().ConfigureAwait(false); }
                    catch (Exception ex) { ClientStateLogger.LogWarning($"[SIGNALR] Aviso al detener el hub anterior por cambio de servidor: {ex.Message}", nameof(ExchangeRateService)); }
                    try { await oldConnection.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex) { ClientStateLogger.LogWarning($"[SIGNALR] Aviso al disponer el hub anterior por cambio de servidor: {ex.Message}", nameof(ExchangeRateService)); }
                }

                Volatile.Write(ref _connectedToken, null);
                _hubConnection = BuildHubConnection(targetBase);
            }
            finally
            {
                Interlocked.Exchange(ref _intentionalStop, 0);
            }
        }
        finally
        {
            _connectionSync.Release();
        }

        await SyncConnectionWithSessionAsync().ConfigureAwait(false);
    }

    public static Func<Task<string?>> CreateAccessTokenProvider(Uri hubUri, UserSession? userSession) =>
        AuthenticatedHubClient.CreateAccessTokenProvider(hubUri, userSession, nameof(ExchangeRateService));

    private void OnSessionChanged()
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        // 8.157 (SEC-07): tras una revocación, un login nuevo vuelve a habilitar la notificación.
        if (!string.IsNullOrWhiteSpace(_userSession?.Token))
        {
            Interlocked.Exchange(ref _forceDisconnectRaised, 0);
        }

        CancelInFlightStart();
        // 22C-S2: a session change owns the next connection decision; the backoff loop must not
        // race the restart (logout cancels it and a new login starts a fresh channel).
        CancelReconnectLoop();
        SyncConnectionWithSessionAsync().SafeFireAndForget("ExchangeRateService.SessionChangedSync");
    }

    internal bool IsStartInProgress => Volatile.Read(ref _signalRStartInProgress) != 0;

    internal bool IsReconnectLoopActive => Volatile.Read(ref _reconnectLoopActive) != 0;

    /// <summary>
    /// 22C-S2: health-recovery hook. Starts the bounded reconnect loop, or nudges an active loop
    /// to attempt immediately. No-op without an active session, an active socket or after disposal.
    /// </summary>
    public void RequestReconnect()
    {
        ScheduleReconnect(attemptImmediately: true);
    }

    internal static TimeSpan GetReconnectDelay(int attempt)
    {
        int index = System.Math.Min(System.Math.Max(attempt, 0), ReconnectBackoff.Length - 1);
        return ReconnectBackoff[index];
    }

    /// <summary>
    /// 22C-S2: el auto-reconnect de SignalR se agotó. Si la sesión sigue activa se agenda el
    /// backoff acotado; un stop intencional (logout/dispose/revocación) nunca reconecta.
    /// </summary>
    internal void HandleHubClosed(Exception? error)
    {
        Volatile.Write(ref _connectedToken, null);

        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        ClientStateLogger.LogWarning($"[SIGNALR] Conexión en tiempo real cerrada: {error?.Message ?? "sin detalle"}", nameof(ExchangeRateService));

        if (Volatile.Read(ref _intentionalStop) != 0 || Volatile.Read(ref _forceDisconnectRaised) != 0)
        {
            return;
        }

        ScheduleReconnect(attemptImmediately: false);
    }

    private bool HasActiveSession =>
        _userSession is null || (_userSession.IsLoggedIn && !string.IsNullOrWhiteSpace(_userSession.Token));

    private void ScheduleReconnect(bool attemptImmediately)
    {
        if (_hubConnection is null
            || Volatile.Read(ref _isDisposed) != 0
            || Volatile.Read(ref _forceDisconnectRaised) != 0
            || !HasActiveSession)
        {
            return;
        }

        // Un solo loop: si ya está activo, el trigger de salud solo adelanta el próximo intento.
        if (Interlocked.CompareExchange(ref _reconnectLoopActive, 1, 0) != 0)
        {
            if (attemptImmediately)
            {
                Interlocked.Exchange(ref _reconnectWakeRequested, 1);
            }
            return;
        }

        var cts = new CancellationTokenSource();
        Volatile.Write(ref _reconnectCts, cts);
        ReconnectLoopAsync(cts, attemptImmediately).SafeFireAndForget("ExchangeRateService.ReconnectLoop");
    }

    private async Task ReconnectLoopAsync(CancellationTokenSource origin, bool attemptImmediately)
    {
        try
        {
            await RunReconnectLoopAsync(
                GetReconnectDelay,
                WaitReconnectDelayAsync,
                TryStartHubAsync,
                _ => RefreshRateAfterReconnectAsync(),
                () => Volatile.Read(ref _isDisposed) == 0
                    && Volatile.Read(ref _forceDisconnectRaised) == 0
                    && HasActiveSession,
                origin.Token,
                attemptImmediately).ConfigureAwait(false);
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _reconnectCts, null, origin) == origin)
            {
                origin.Dispose();
            }
            Interlocked.Exchange(ref _reconnectLoopActive, 0);
        }
    }

    /// <summary>
    /// 22C-S2: loop acotado y testeable — espera el backoff, intenta conectar y, si lo logra,
    /// refresca la tasa por HTTP. Expuesto internal con delegados para pruebas deterministas.
    /// </summary>
    internal static async Task RunReconnectLoopAsync(
        Func<int, TimeSpan> getDelay,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        Func<CancellationToken, Task<bool>> connectAsync,
        Func<CancellationToken, Task> refreshRateAsync,
        Func<bool> isActive,
        CancellationToken cancellationToken,
        bool attemptImmediately = false)
    {
        ArgumentNullException.ThrowIfNull(getDelay);
        ArgumentNullException.ThrowIfNull(delayAsync);
        ArgumentNullException.ThrowIfNull(connectAsync);
        ArgumentNullException.ThrowIfNull(refreshRateAsync);
        ArgumentNullException.ThrowIfNull(isActive);

        for (int attempt = 0; !cancellationToken.IsCancellationRequested && isActive(); attempt++)
        {
            if (!(attemptImmediately && attempt == 0))
            {
                try
                {
                    await delayAsync(getDelay(attempt), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            if (cancellationToken.IsCancellationRequested || !isActive())
            {
                return;
            }

            bool connected;
            try
            {
                connected = await connectAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                connected = false;
            }

            if (!connected)
            {
                continue;
            }

            try
            {
                await refreshRateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // El refresh de tasa es best-effort: el socket ya quedó conectado.
            }

            return;
        }
    }

    private async Task WaitReconnectDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        // El trigger de salud puede pedir un intento inmediato mientras el loop espera.
        var remaining = delay;
        while (remaining > TimeSpan.Zero)
        {
            if (Interlocked.Exchange(ref _reconnectWakeRequested, 0) != 0)
            {
                return;
            }

            var slice = remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1);
            await Task.Delay(slice, cancellationToken).ConfigureAwait(false);
            remaining -= slice;
        }
    }

    private async Task<bool> TryStartHubAsync(CancellationToken cancellationToken)
    {
        var connection = _hubConnection;
        if (connection is null)
        {
            return false;
        }

        await _connectionSync.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _isDisposed) != 0
                || Volatile.Read(ref _forceDisconnectRaised) != 0
                || !HasActiveSession)
            {
                return false;
            }

            if (connection.State == HubConnectionState.Connected)
            {
                return true;
            }

            if (connection.State != HubConnectionState.Disconnected)
            {
                return false;
            }

            await connection.StartAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _connectedToken, _userSession?.Token);
            ClientStateLogger.LogInfo("[SIGNALR] Conexión en tiempo real restablecida tras reintento.", nameof(ExchangeRateService));
            return connection.State == HubConnectionState.Connected;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"[SIGNALR] Reintento de conexión en tiempo real falló: {ex.Message}", nameof(ExchangeRateService));
            return false;
        }
        finally
        {
            _connectionSync.Release();
        }
    }

    /// <summary>22C-S2: tras reconectar, la tasa vigente se re-sincroniza por HTTP.</summary>
    internal Task RefreshRateAfterReconnectAsync() => GetCurrentRateAsync();

    private void CancelReconnectLoop()
    {
        Interlocked.Exchange(ref _reconnectWakeRequested, 0);
        var cts = Volatile.Read(ref _reconnectCts);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal void CancelInFlightStart() =>
        AuthenticatedHubClient.CancelInFlightStart(Volatile.Read(ref _startCts));

    /// <summary>
    /// 8.157 (SEC-07): mantiene la identidad del socket de tasa sincronizada con la sesión activa.
    /// Al cerrar sesión detiene el canal; al cambiar de usuario lo reinicia con el JWT nuevo para no
    /// heredar la identidad del Admin/Cajero anterior (mismo enfoque que AuthorizationHubService).
    /// </summary>
    private async Task SyncConnectionWithSessionAsync()
    {
        if (_hubConnection is null || Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        await _connectionSync.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _isDisposed) != 0)
            {
                return;
            }

            // Sin UserSession inyectado (tests/composiciones sin sesión) solo conectamos.
            if (_userSession is null)
            {
                await StartSignalRAsync().ConfigureAwait(false);
                return;
            }

            var updatedToken = await SyncHubConnectionForSessionAsync(
                _hubConnection.State,
                Volatile.Read(ref _connectedToken),
                _userSession.Token,
                StopHubForSessionChangeAsync,
                StartSignalRAsync).ConfigureAwait(false);

            Volatile.Write(ref _connectedToken, updatedToken);
        }
        finally
        {
            _connectionSync.Release();
        }
    }

    /// <summary>8.157 (SEC-07): lógica pura de sincronización por token; expuesta internal para pruebas.</summary>
    internal static Task<string?> SyncHubConnectionForSessionAsync(
        HubConnectionState state,
        string? connectedToken,
        string? currentSessionToken,
        Func<Task> stopAsync,
        Func<Task<bool>> startAsync) =>
        AuthenticatedHubClient.SyncHubConnectionForSessionAsync(state, connectedToken, currentSessionToken, stopAsync, startAsync);

    private async Task StopHubForSessionChangeAsync()
    {
        if (_hubConnection is null)
        {
            return;
        }

        CancelReconnectLoop();
        Interlocked.Exchange(ref _intentionalStop, 1);
        Volatile.Write(ref _connectedToken, null);
        try
        {
            await _hubConnection.StopAsync().ConfigureAwait(false);
            ClientStateLogger.LogInfo("[SIGNALR] Conexión de tasa desconectada por cambio de sesión.", nameof(ExchangeRateService));
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"[SIGNALR] Aviso al detener conexión de tasa por cambio de sesión: {ex.Message}", nameof(ExchangeRateService));
        }
        finally
        {
            Interlocked.Exchange(ref _intentionalStop, 0);
        }
    }

    private async Task InitializeAsync()
    {
        // Initial sync from API — if this fails, the app starts with rate = 0
        // which is safe (PricingCalculator returns 0 for rate <= 0)
        try
        {
            await GetCurrentRateAsync();
        }
        catch (Exception ex)
        {
            // Rate stays at 0; user will see "0.00" and can set it manually
            ClientStateLogger.LogWarning($"Aviso al sincronizar tasa inicial: {ex.Message}", nameof(ExchangeRateService));
        }

        // Sincroniza el socket con la sesión vigente en segundo plano — nunca bloquea la UI
        // (omitido en modo E2E sin tiempo real).
        if (_hubConnection != null)
        {
            SyncConnectionWithSessionAsync().SafeFireAndForget("ExchangeRateService.StartSignalR");
        }
    }

    public decimal CurrentRate
    {
        get => _currentRate;
        set => SetCurrentRateSynchronously(value);
    }

    /// <summary>
    /// 8.9-L7: incorporación síncrona de tasa desde el setter. El estado queda consistente al
    /// retornar; no se delega a fire-and-forget (evita tareas huérfanas y estado reversionado
    /// ante fallos). Inseguro de marcar/deadlocarse porque los hilos de fondo ya no retienen el
    /// semáforo mientras esperan al dispatcher (ver BroadcastRateChange).
    /// </summary>
    // S5: BCV/VES pair ceilings to 2dp; a non-VES Dual quote (e.g. USD/EUR 0.9185) keeps its precision.
    // No profile loaded yet defaults in CurrencyDisplay to Dual USD/VES, so it ceilings too.
    private static decimal NormalizeRateForActiveProfile(decimal rate) =>
        CurrencyDisplay.Mode == MonetaryMode.Dual
        && string.Equals(CurrencyDisplay.LocalCurrencyCode, "VES", StringComparison.OrdinalIgnoreCase)
            ? PricingCalculator.RoundExchangeRateCeiling(rate)
            : rate;

    public void SetCurrentRateSynchronously(decimal newRate)
    {
        _semaphore.Wait();
        try
        {
            newRate = NormalizeRateForActiveProfile(newRate);
            if (_currentRate != newRate)
            {
                _currentRate = newRate;
                BroadcastRateChange(_currentRate);
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task UpdateRateLocallyAsync(decimal newRate)
    {
        await _semaphore.WaitAsync();
        try
        {
            newRate = NormalizeRateForActiveProfile(newRate);
            if (_currentRate != newRate)
            {
                _currentRate = newRate;
                BroadcastRateChange(_currentRate);
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private void BroadcastRateChange(decimal newRate)
    {
        // 8.9-L7: InvokeAsync (no bloqueante): el hilo de fondo suelta el semáforo sin
        // esperar al dispatcher, por lo que un setter síncrono desde la UI (Wait) jamás
        // puede quedar atrapado esperando un dispatcher bloqueado por sí mismo.
        _dispatcherInvoker.InvokeAsync(() =>
        {
            WeakReferenceMessenger.Default.Send(new ExchangeRateChangedMessage(newRate));
        });
    }

    private Task<bool> StartSignalRAsync()
    {
        if (_hubConnection == null)
        {
            return Task.FromResult(false);
        }

        return StartSignalRWithRetryAsync(
            ct => _hubConnection.StartAsync(ct),
            () => _hubConnection.State,
            SignalRRetryDelayMs);
    }

    internal async Task<bool> StartSignalRWithRetryAsync(
        Func<CancellationToken, Task> connectAsync,
        Func<HubConnectionState> getState,
        int retryDelayMs = SignalRRetryDelayMs)
    {
        ArgumentNullException.ThrowIfNull(connectAsync);
        ArgumentNullException.ThrowIfNull(getState);

        if (Interlocked.CompareExchange(ref _signalRStartInProgress, 1, 0) != 0)
        {
            return false;
        }

        var startCts = new CancellationTokenSource();
        var ct = startCts.Token;
        var previousCts = Interlocked.Exchange(ref _startCts, startCts);
        if (previousCts is not null)
        {
            try
            {
                previousCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            previousCts.Dispose();
        }

        try
        {
            for (int attempt = 1; attempt <= SignalRMaxAttempts; attempt++)
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref _isDisposed) != 0)
                {
                    return false;
                }

                if (_userSession is not null && string.IsNullOrWhiteSpace(_userSession.Token))
                {
                    return false;
                }

                try
                {
                    var state = getState();
                    if (state != HubConnectionState.Disconnected)
                    {
                        return state == HubConnectionState.Connected;
                    }

                    var tokenAtStart = _userSession?.Token;
                    await connectAsync(ct).ConfigureAwait(false);
                    Volatile.Write(ref _connectedToken, tokenAtStart);
                    ClientStateLogger.LogInfo("[SIGNALR] Conexión en tiempo real establecida.", nameof(ExchangeRateService));
                    return true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || Volatile.Read(ref _isDisposed) != 0)
                {
                    return false;
                }
                catch (ObjectDisposedException) when (Volatile.Read(ref _isDisposed) != 0)
                {
                    return false;
                }
                catch (Exception ex)
                {
                    ClientStateLogger.LogWarning($"[SIGNALR] Fallo al conectar en tiempo real (intento {attempt}/{SignalRMaxAttempts}): {ex.Message}", nameof(ExchangeRateService));

                    if (attempt == SignalRMaxAttempts)
                    {
                        ClientStateLogger.LogWarning($"[SIGNALR] Tiempo real no disponible tras {SignalRMaxAttempts} intentos. Degradado a actualización manual.", nameof(ExchangeRateService));
                        return false;
                    }

                    if (ct.IsCancellationRequested || Volatile.Read(ref _isDisposed) != 0)
                    {
                        return false;
                    }

                    try
                    {
                        await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return false;
                    }
                    catch (ObjectDisposedException) when (Volatile.Read(ref _isDisposed) != 0)
                    {
                        return false;
                    }
                }
            }

            return false;
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _startCts, null, startCts) == startCts)
            {
                startCts.Dispose();
            }
            Interlocked.Exchange(ref _signalRStartInProgress, 0);
        }
    }

    /// <summary>
    /// 8.157 (SEC-07): reaccion al push de revocacion. Detiene la conexion si sigue viva (StopAsync
    /// corta el auto-reconnect: el socket no revive solo) y eleva ForceDisconnected una vez.
    /// Expuesto internal para pruebas (InternalsVisibleTo).
    /// </summary>
    internal async Task StopAfterForceDisconnectAsync(CancellationToken cancellationToken = default)
    {
        CancelInFlightStart();
        // 22C-S2: a revoked session must never be resurrected by the backoff loop.
        CancelReconnectLoop();
        Interlocked.Exchange(ref _intentionalStop, 1);

        try
        {
            await _connectionSync.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _isDisposed) == 0 && _hubConnection is { } connection)
                {
                    var stopError = await TryStopHubForRevocationAsync(connection.State, () => connection.StopAsync(cancellationToken)).ConfigureAwait(false);
                    if (stopError is not null)
                    {
                        ClientStateLogger.LogWarning($"[SIGNALR] Fallo al detener la conexión de tasa en tiempo real tras la revocación: {stopError.Message}", nameof(ExchangeRateService));
                    }
                }

                Volatile.Write(ref _connectedToken, null);
            }
            finally
            {
                _connectionSync.Release();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _intentionalStop, 0);
        }

        RaiseForceDisconnected();
    }

    /// <summary>
    /// 8.157 (SEC-07): detiene la conexion si no esta ya desconectada; devuelve la excepcion de stop
    /// o null (fail-soft: un stop fallido no impide la notificacion). Expuesto internal para pruebas.
    /// </summary>
    internal static Task<Exception?> TryStopHubForRevocationAsync(HubConnectionState state, Func<Task> stopAsync) =>
        AuthenticatedHubClient.TryStopHubForRevocationAsync(state, stopAsync);

    private void RaiseForceDisconnected() =>
        AuthenticatedHubClient.RaiseForceDisconnectedOnce(ref _forceDisconnectRaised, Volatile.Read(ref _isDisposed), this, ForceDisconnected, nameof(ExchangeRateService));

    public async Task<(decimal Rate, DateTime? LastUpdated)> GetCurrentRateAsync()
    {
        try
        {
            var response = await _httpClient.GetAsync("api/exchange-rate/today");
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadFromJsonAsync<ExchangeRateResponse>(_jsonOptions);
            decimal rate = json?.Value ?? 0m;
            if (json?.UpdatedAt != null)
            {
                _lastUpdated = json.UpdatedAt;
            }
            if (rate > 0)
            {
                await UpdateRateLocallyAsync(rate);
            }
            return (rate, _lastUpdated);
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"Aviso al consultar tasa actual: {ex.Message}", nameof(ExchangeRateService));
            return (0m, null);
        }
    }

    public async Task SaveRateAsync(decimal rate)
    {
        var response = await _httpClient.PostAsJsonAsync("api/exchange-rate", new { Value = rate });
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<ExchangeRateResponse>(_jsonOptions);
        decimal effectiveRate = json?.Value ?? rate;
        effectiveRate = NormalizeRateForActiveProfile(effectiveRate);

        _lastUpdated = json?.UpdatedAt ?? DateTime.UtcNow;
        await UpdateRateLocallyAsync(effectiveRate);
    }

    public async Task<List<ExchangeRateHistoryDto>> GetHistoryAsync()
    {
        try
        {
            var response = await _httpClient.GetAsync("api/exchange-rate/history?limit=90");
            response.EnsureSuccessStatusCode();

            var history = await response.Content.ReadFromJsonAsync<List<ExchangeRateHistoryDto>>(_jsonOptions);
            return history ?? new List<ExchangeRateHistoryDto>();
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"Aviso al consultar historial de tasas: {ex.Message}", nameof(ExchangeRateService));
            return new List<ExchangeRateHistoryDto>();
        }
    }

    public async Task<(decimal Rate, DateTime? LastUpdated)> SyncBcvAsync()
    {
        var response = await _httpClient.PostAsync("api/exchange-rate/sync-bcv", null);
        if (!response.IsSuccessStatusCode)
        {
            string? errorMessage = null;
            try
            {
                var errorDoc = await response.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>(_jsonOptions);
                errorMessage = errorDoc?["message"]?.ToString();
            }
            catch (Exception ex)
            {
                ClientStateLogger.LogWarning($"Aviso al parsear respuesta de error BCV: {ex.Message}", nameof(ExchangeRateService));
            }
            throw new HttpRequestException(errorMessage ?? $"Error {(int)response.StatusCode}: {response.ReasonPhrase}");
        }

        var json = await response.Content.ReadFromJsonAsync<ExchangeRateResponse>(_jsonOptions);
        decimal rate = json?.Value ?? 0m;
        _lastUpdated = json?.UpdatedAt ?? DateTime.UtcNow;
        if (rate > 0)
        {
            await UpdateRateLocallyAsync(rate);
        }
        return (rate, _lastUpdated);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0) return;

        if (_userSession != null)
        {
            _userSession.SessionChanged -= OnSessionChanged;
        }

        if (_connectionManager is not null)
        {
            _connectionManager.ConnectionStatusChanged -= OnServerConnectionStatusChanged;
        }

        CancelReconnectLoop();

        var startCts = Interlocked.Exchange(ref _startCts, null);
        if (startCts is not null)
        {
            try
            {
                startCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            startCts.Dispose();
        }

        if (_hubConnection != null)
        {
            try
            {
                await _hubConnection.StopAsync();
            }
            catch (Exception ex)
            {
                ClientStateLogger.LogWarning($"Aviso al detener hub de tasa: {ex.Message}", nameof(ExchangeRateService));
            }

            try
            {
                await _hubConnection.DisposeAsync();
            }
            catch (Exception ex)
            {
                ClientStateLogger.LogWarning($"Aviso al disponer hub de tasa: {ex.Message}", nameof(ExchangeRateService));
            }
        }

        try
        {
            _semaphore.Dispose();
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"Aviso al disponer semaforo: {ex.Message}", nameof(ExchangeRateService));
        }

        GC.SuppressFinalize(this);
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _isDisposed) != 0) return;

        // 8.6-B5: NO bloquear el hilo caller (UI o contenedor DI) con Wait/GetResult (sync-over-async).
        // El apagado asíncrono real lo ejecuta App.StopServicesAsync vía DisposeAsync(); este camino
        // es solo best-effort defensivo que se despacha al pool de subprocesos sin esperarlo.
        try
        {
            _ = Task.Run(async () => await DisposeAsync().ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"Aviso al despachar DisposeAsync de tasa: {ex.Message}", nameof(ExchangeRateService));
        }
    }

    private class ExchangeRateResponse
    {
        public decimal Value { get; set; }
        public DateTime? UpdatedAt { get; set; }
    }
}
