using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Core.Common;
using Core.Entities;
using Core.Helpers;
using Core.Logging;
using Microsoft.AspNetCore.SignalR.Client;

// 8.157 (SEC-07): exposicion minima de los seams internos de ForceDisconnect al ensamblado de
// pruebas (mismo patron del ANEXO 8.75 en SecurityStampValidator, Backend.API).
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CommandCenter.Tests")]

namespace Desktop.Client.Services;

/// <summary>
/// 8.150 (T9, design D7): cliente WPF del hub /hubs/authorization con access_token (patron
/// ExchangeRateService), auto-reconnect y par REST del controlador para cuando el socket esta
/// caido. Los eventos AuthorizationRequested/Resolved/Expired replican al notificador del backend.
/// </summary>
public class AuthorizationHubService : IAuthorizationHubService, IAsyncDisposable, IDisposable
{
    public const string HubPath = "hubs/authorization";
    public const string RequestAuthorizationMethod = "RequestAuthorization";
    public const string ResolveAuthorizationMethod = "ResolveAuthorization";
    public const string RequestedEvent = "AuthorizationRequested";
    public const string ResolvedEvent = "AuthorizationResolved";
    public const string ExpiredEvent = "AuthorizationExpired";

    /// <summary>8.157 (SEC-07): push de revocacion de sesion; el evento llega sin payload (T1).</summary>
    public const string ForceDisconnectEvent = "ForceDisconnect";

    private const int SignalRMaxAttempts = 5;
    private const int SignalRRetryDelayMs = 5000;

    private readonly HttpClient _httpClient;
    private readonly UserSession? _userSession;
    private readonly IConnectionManager? _connectionManager;
    private readonly bool _enableRealtime;
    private HubConnection? _hubConnection;
    private Uri? _hubBaseAddress;
    private readonly SemaphoreSlim _connectionSync = new(1, 1);
    private readonly TaskCompletionSource _disposeCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _connectedToken;
    private CancellationTokenSource? _startCts;
    private int _isDisposed;
    private int _signalRStartInProgress;
    private int _hasConnectedBefore;
    private int _forceDisconnectRaised;

    public AuthorizationHubService(HttpClient httpClient, UserSession? userSession = null, bool enableRealtime = true, IConnectionManager? connectionManager = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);

        _httpClient = httpClient;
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

        if (_userSession is null || !string.IsNullOrWhiteSpace(_userSession.Token))
        {
            SyncConnectionWithSessionAsync().SafeFireAndForget("AuthorizationHubService.StartSignalR");
        }
    }

    /// <summary>Wave 3 #9: base URI the live authorization hub was built against (test seam).</summary>
    internal Uri? CurrentHubBaseAddress => Volatile.Read(ref _hubBaseAddress);

    private Uri ResolveHubBaseAddress() =>
        DynamicBaseAddressHandler.ResolveBaseAddress(_connectionManager?.CurrentServerAddress, _httpClient.BaseAddress);

    private HubConnection BuildHubConnection(Uri baseAddress)
    {
        var hubUri = new Uri(baseAddress, HubPath);

        // S4: builder + TOFU pinning + JWT provider are the identical segment; Closed/Reconnected below stay service-specific.
        var connection = AuthenticatedHubClient.BuildHubConnection(hubUri, _userSession, baseAddress.Host, nameof(AuthorizationHubService));

        connection.Closed += error =>
        {
            Volatile.Write(ref _connectedToken, null);
            if (Volatile.Read(ref _isDisposed) == 0)
            {
                ClientStateLogger.LogWarning($"[SIGNALR] Hub de autorizaciones cerrado: {error?.Message ?? "sin detalle"}", nameof(AuthorizationHubService));
            }
            return Task.CompletedTask;
        };

        connection.Reconnected += _ =>
        {
            ClientStateLogger.LogInfo("[SIGNALR] Hub de autorizaciones restablecido.", nameof(AuthorizationHubService));
            RaiseReconnected();
            return Task.CompletedTask;
        };

        connection.On<AuthorizationRequestedPayload>(RequestedEvent, payload => RaiseEvent(AuthorizationRequested, payload));
        connection.On<AuthorizationResolvedPayload>(ResolvedEvent, payload => RaiseEvent(AuthorizationResolved, payload));
        connection.On<AuthorizationExpiredPayload>(ExpiredEvent, payload => RaiseEvent(AuthorizationExpired, payload));

        // 8.157 (SEC-07): push de revocacion; el stop explicito corta el auto-reconnect y
        // ForceDisconnected notifica una unica vez a la UI.
        connection.On(ForceDisconnectEvent, () =>
        {
            ClientStateLogger.LogWarning("[SIGNALR] Sesión revocada por el servidor; cerrando hub de autorizaciones.", nameof(AuthorizationHubService));
            StopAfterForceDisconnectAsync().SafeFireAndForget("AuthorizationHubService.ForceDisconnect");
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

        RebuildHubConnectionAsync(newBaseAddress).SafeFireAndForget("AuthorizationHubService.ServerAddressChanged");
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

        bool lockTaken = false;
        try
        {
            await _connectionSync.WaitAsync().ConfigureAwait(false);
            lockTaken = true;

            if (Volatile.Read(ref _isDisposed) != 0)
            {
                return;
            }

            CancelInFlightStart();
            var oldConnection = _hubConnection;
            if (oldConnection is not null)
            {
                try { await oldConnection.StopAsync().ConfigureAwait(false); }
                catch (Exception ex) { ClientStateLogger.LogWarning($"[SIGNALR] Aviso al detener el hub anterior por cambio de servidor: {ex.Message}", nameof(AuthorizationHubService)); }
                try { await oldConnection.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { ClientStateLogger.LogWarning($"[SIGNALR] Aviso al disponer el hub anterior por cambio de servidor: {ex.Message}", nameof(AuthorizationHubService)); }
            }

            Volatile.Write(ref _connectedToken, null);
            _hubConnection = BuildHubConnection(targetBase);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }
        finally
        {
            if (lockTaken)
            {
                try { _connectionSync.Release(); } catch (ObjectDisposedException) { }
            }
        }

        await SyncConnectionWithSessionAsync().ConfigureAwait(false);
    }

    public event EventHandler<AuthorizationRequestedPayload>? AuthorizationRequested;
    public event EventHandler<AuthorizationResolvedPayload>? AuthorizationResolved;
    public event EventHandler<AuthorizationExpiredPayload>? AuthorizationExpired;
    public event EventHandler? Reconnected;

    /// <summary>8.157 (SEC-07): el servidor revoco la sesion; el socket quedo detenido y la UI debe cerrar sesion.</summary>
    public event EventHandler? ForceDisconnected;

    /// <summary>8.150 (T9): misma politica TOFU que ExchangeRateService para el token del hub.</summary>
    public static Func<Task<string?>> CreateAccessTokenProvider(Uri hubUri, UserSession? userSession) =>
        AuthenticatedHubClient.CreateAccessTokenProvider(hubUri, userSession, nameof(AuthorizationHubService));

    /// <summary>
    /// 8.150 (T9) / T4-prep (S4): claves exactas del contrato de RequestAuthorization. El override
    /// manual conserva exactamente las siete claves historicas (sin actionType); el sobregiro de
    /// credito envia actionType numerico + contexto de cliente/montos y ninguna clave de producto.
    /// </summary>
    public static Dictionary<string, object?> BuildRequestPayload(IAuthorizationRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context is CreditOverLimitAuthorizationRequestContext creditOverLimit)
        {
            return new Dictionary<string, object?>
            {
                ["saleId"] = creditOverLimit.SaleId,
                ["actionType"] = (int)AuthorizationActionType.CreditOverLimit,
                ["customerId"] = creditOverLimit.CustomerId,
                ["customerName"] = creditOverLimit.CustomerName,
                ["financedUSD"] = creditOverLimit.FinancedUSD,
                ["availableCreditUSD"] = creditOverLimit.AvailableCreditUSD,
                ["terminal"] = creditOverLimit.Terminal
            };
        }

        // T4 (Paso 13 / 8.188, S4): el gasto de caja chica no tiene venta. Se envían solo las
        // claves del contrato PettyCashExpense que el coordinador canonaliza (mismos valores que
        // el 403 del backend) para que el token quede ligado al mismo hash.
        if (context is PettyCashExpenseAuthorizationRequestContext pettyCash)
        {
            var dict = new Dictionary<string, object?>
            {
                ["actionType"] = (int)AuthorizationActionType.PettyCashExpense,
                ["pettyCashSessionId"] = pettyCash.SessionId,
                ["pettyCashCurrency"] = (int)pettyCash.Currency,
                ["pettyCashAmountBsS"] = pettyCash.AmountBsS,
                ["pettyCashAmountUsd"] = pettyCash.AmountUsd,
                ["pettyCashCategory"] = (int)pettyCash.Category,
                ["pettyCashExpenseId"] = pettyCash.ExpenseId,
                ["pettyCashBeneficiary"] = pettyCash.Beneficiary,
                ["pettyCashConcept"] = pettyCash.Concept,
                ["terminal"] = pettyCash.Terminal
            };
            if (pettyCash.IsCancellation)
            {
                dict["pettyCashIsCancellation"] = true;
            }
            return dict;
        }

        if (context is CustomerAdvanceRefundAuthorizationRequestContext refund)
        {
            return new Dictionary<string, object?>
            {
                ["actionType"] = (int)AuthorizationActionType.CustomerAdvanceRefund,
                ["customerId"] = refund.CustomerId,
                ["customerName"] = refund.CustomerName,
                ["customerCreditCurrency"] = refund.Currency,
                ["customerCreditAmount"] = refund.Amount,
                ["terminal"] = refund.Terminal
            };
        }

        if (context is SalesReturnAuthorizationRequestContext salesReturn)
        {
            return new Dictionary<string, object?>
            {
                ["actionType"] = (int)AuthorizationActionType.SalesReturn,
                ["saleId"] = salesReturn.SaleId,
                ["returnResolutionType"] = salesReturn.ResolutionType,
                ["returnTotalBsS"] = salesReturn.TotalReturnedBsS,
                ["customerId"] = salesReturn.CustomerId,
                ["customerName"] = salesReturn.CustomerName,
                ["returnLines"] = salesReturn.ReturnLines,
                ["exchangePriceListType"] = salesReturn.ExchangePriceListType,
                ["exchangeCustomPrices"] = salesReturn.ExchangeCustomPrices,
                ["terminal"] = salesReturn.Terminal
            };
        }

        if (context is not AuthorizationRequestContext manualPriceOverride)
        {
            throw new ArgumentException("El contexto de autorización informado no está soportado.", nameof(context));
        }

        return new Dictionary<string, object?>
        {
            ["saleId"] = manualPriceOverride.SaleId,
            ["productId"] = manualPriceOverride.ProductId,
            ["productName"] = manualPriceOverride.ProductName,
            ["quantity"] = manualPriceOverride.Quantity,
            ["customUnitPriceUsd"] = manualPriceOverride.CustomUnitPriceUsd,
            ["customUnitPriceLocal"] = manualPriceOverride.CustomUnitPriceLocal,
            ["terminal"] = manualPriceOverride.Terminal
        };
    }

    public async Task<AuthorizationRequestInfo> RequestAuthorizationAsync(IAuthorizationRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        EnsureNotDisposed();

        var payload = BuildRequestPayload(context);
        var hubResult = await TryInvokeHubAsync<CreateAuthorizationResponse>(RequestAuthorizationMethod, payload);
        if (hubResult is not null)
        {
            if (!hubResult.Success || hubResult.RequestId is null)
            {
                throw new AuthorizationHubException(hubResult.Message ?? "No se pudo crear la solicitud de autorización.", 400);
            }

            return ToRequestInfo(hubResult);
        }

        using var response = await _httpClient.PostAsJsonAsync("api/authorizations", payload).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateRestExceptionAsync(response).ConfigureAwait(false);
        }

        var restResult = await response.Content.ReadFromJsonAsync<CreateAuthorizationResponse>().ConfigureAwait(false)
            ?? throw new AuthorizationHubException("No se pudo crear la solicitud de autorización.", 400);

        if (restResult.RequestId is null)
        {
            throw new AuthorizationHubException(restResult.Message ?? "No se pudo crear la solicitud de autorización.", 400);
        }

        return ToRequestInfo(restResult);
    }

    public async Task<AuthorizationResolveInfo> ResolveAuthorizationAsync(int requestId, bool approved, string? reason = null)
    {
        EnsureNotDisposed();

        var hubResult = await TryInvokeHubAsync<ResolveAuthorizationResponse>(ResolveAuthorizationMethod, requestId, approved, reason);
        if (hubResult is not null)
        {
            if (!hubResult.Success)
            {
                throw new AuthorizationHubException(hubResult.Message ?? "No se pudo resolver la solicitud de autorización.", 409);
            }

            return new AuthorizationResolveInfo(hubResult.Status, hubResult.ResolvedByName, hubResult.Reason);
        }

        var payload = new Dictionary<string, object?>
        {
            ["approved"] = approved,
            ["reason"] = reason
        };

        using var response = await _httpClient.PostAsJsonAsync($"api/authorizations/{requestId}/resolve", payload).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateRestExceptionAsync(response).ConfigureAwait(false);
        }

        var restResult = await response.Content.ReadFromJsonAsync<ResolveAuthorizationResponse>().ConfigureAwait(false)
            ?? new ResolveAuthorizationResponse();

        return new AuthorizationResolveInfo(restResult.Status, restResult.ResolvedByName, restResult.Reason);
    }

    public async Task CancelRequestAsync(int requestId)
    {
        EnsureNotDisposed();

        // 8.151 (W3, R4-client): el hub no expone cancelacion; el retiro va por el REST del W1
        // (200/409/404/403) y los llamadores best-effort ignoran el rechazo.
        using var response = await _httpClient.PostAsync($"api/authorizations/{requestId}/cancel", content: null).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateRestExceptionAsync(response).ConfigureAwait(false);
        }
    }

    public async Task<AuthorizationStatusInfo?> GetStatusAsync(int requestId)
    {
        EnsureNotDisposed();

        using var response = await _httpClient.GetAsync($"api/authorizations/{requestId}").ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateRestExceptionAsync(response).ConfigureAwait(false);
        }

        var status = await response.Content.ReadFromJsonAsync<AuthorizationStatusInfo>().ConfigureAwait(false);
        if (status is null)
        {
            return null;
        }

        return status;
    }

    public async Task<LocalResolveInfo> LocalResolveAsync(int requestId, string username, string password, string? reason = null)
    {
        EnsureNotDisposed();

        var payload = new Dictionary<string, object?>
        {
            ["username"] = username,
            ["password"] = password,
            ["reason"] = reason
        };

        using var response = await _httpClient.PostAsJsonAsync($"api/authorizations/{requestId}/local-resolve", payload).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateRestExceptionAsync(response).ConfigureAwait(false);
        }

        var result = await response.Content.ReadFromJsonAsync<LocalResolveResponse>().ConfigureAwait(false)
            ?? new LocalResolveResponse();

        return new LocalResolveInfo(result.Token, result.SupervisorUserId, result.SupervisorName, result.Status);
    }

    private void OnSessionChanged()
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(_userSession?.Token))
        {
            Interlocked.Exchange(ref _forceDisconnectRaised, 0);
        }

        CancelInFlightStart();
        SyncConnectionWithSessionAsync().SafeFireAndForget("AuthorizationHubService.SessionChangedSync");
    }

    internal bool IsStartInProgress => Volatile.Read(ref _signalRStartInProgress) != 0;

    internal string? ConnectedToken => Volatile.Read(ref _connectedToken);

    internal SemaphoreSlim ConnectionSyncSemaphore => _connectionSync;

    internal void CancelInFlightStart() =>
        AuthenticatedHubClient.CancelInFlightStart(Volatile.Read(ref _startCts));

    /// <summary>
    /// Mantiene la identidad del socket SignalR sincronizada con la sesión activa: desconecta al
    /// cerrar sesión y reconecta con el nuevo JWT al cambiar de usuario (evita heredar la identidad
    /// de un Admin previo cuando inicia sesión un Cajero en la misma instancia WPF).
    /// </summary>
    private async Task SyncConnectionWithSessionAsync()
    {
        if (_hubConnection is null || Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        bool lockTaken = false;
        try
        {
            await _connectionSync.WaitAsync().ConfigureAwait(false);
            lockTaken = true;

            if (Volatile.Read(ref _isDisposed) != 0)
            {
                return;
            }

            // Cuando no hay UserSession inyectado (tests/composiciones sin sesión), solo conectamos.
            if (_userSession is null)
            {
                await StartSignalRCoreAsync().ConfigureAwait(false);
                return;
            }

            var updatedToken = await SyncHubConnectionForSessionAsync(
                _hubConnection.State,
                Volatile.Read(ref _connectedToken),
                _userSession.Token,
                StopHubForSessionChangeAsync,
                StartSignalRCoreAsync).ConfigureAwait(false);

            Volatile.Write(ref _connectedToken, updatedToken);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }
        finally
        {
            if (lockTaken)
            {
                try
                {
                    _connectionSync.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    internal static bool ShouldUseHubForSession(
        HubConnectionState state,
        string? connectedToken,
        string? currentSessionToken,
        bool hasSession)
    {
        if (state != HubConnectionState.Connected)
        {
            return false;
        }

        if (!hasSession)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(currentSessionToken)
            && string.Equals(connectedToken, currentSessionToken, StringComparison.Ordinal);
    }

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

        Volatile.Write(ref _connectedToken, null);
        try
        {
            await _hubConnection.StopAsync().ConfigureAwait(false);
            ClientStateLogger.LogInfo("[SIGNALR] Hub de autorizaciones desconectado por cambio de sesión.", nameof(AuthorizationHubService));
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"[SIGNALR] Aviso al detener hub por cambio de sesión: {ex.Message}", nameof(AuthorizationHubService));
        }
    }

    private Task<bool> StartSignalRCoreAsync()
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

        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return false;
        }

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
            for (var attempt = 1; attempt <= SignalRMaxAttempts; attempt++)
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
                    ClientStateLogger.LogInfo("[SIGNALR] Hub de autorizaciones conectado.", nameof(AuthorizationHubService));

                    // 8.151 (W3, R6/design D4a): un arranque manual exitoso tras una conexion previa
                    // (p. ej. SessionChanged) tambien es una reconexion y debe reconciliar la cola.
                    if (Interlocked.Exchange(ref _hasConnectedBefore, 1) == 1)
                    {
                        RaiseReconnected();
                    }

                    return true;
                }
                catch (OperationCanceledException) when (Volatile.Read(ref _isDisposed) != 0 || ct.IsCancellationRequested)
                {
                    return false;
                }
                catch (ObjectDisposedException) when (Volatile.Read(ref _isDisposed) != 0)
                {
                    return false;
                }
                catch (Exception ex)
                {
                    ClientStateLogger.LogWarning($"[SIGNALR] Fallo al conectar el hub de autorizaciones (intento {attempt}/{SignalRMaxAttempts}): {ex.Message}", nameof(AuthorizationHubService));

                    if (attempt == SignalRMaxAttempts)
                    {
                        ClientStateLogger.LogWarning($"[SIGNALR] Hub de autorizaciones no disponible tras {SignalRMaxAttempts} intentos; el flujo usa el par REST.", nameof(AuthorizationHubService));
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

    private async Task<T?> TryInvokeHubAsync<T>(string methodName, params object?[] args) where T : class
    {
        if (_hubConnection is null
            || !ShouldUseHubForSession(
                _hubConnection.State,
                Volatile.Read(ref _connectedToken),
                _userSession?.Token,
                _userSession is not null))
        {
            return null;
        }

        try
        {
            return await _hubConnection.InvokeCoreAsync<T>(methodName, args).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ClientStateLogger.LogWarning($"[SIGNALR] {methodName} fallo por socket; se usa el par REST: {ex.Message}", nameof(AuthorizationHubService));
            return null;
        }
    }

    private void RaiseEvent<T>(EventHandler<T>? handler, T payload)
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        try
        {
            handler?.Invoke(this, payload);
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"[SIGNALR] Un suscriptor de {typeof(T).Name} fallo: {ex.Message}", nameof(AuthorizationHubService));
        }
    }

    private void RaiseReconnected()
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        try
        {
            Reconnected?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"[SIGNALR] Un suscriptor de Reconnected fallo: {ex.Message}", nameof(AuthorizationHubService));
        }
    }

    /// <summary>
    /// 8.157 (SEC-07): reaccion al push de revocacion. Detiene el socket si sigue vivo (StopAsync
    /// corta el auto-reconnect: el hub no se reabre solo) y eleva ForceDisconnected una vez.
    /// Expuesto internal para pruebas (InternalsVisibleTo).
    /// </summary>
    internal async Task StopAfterForceDisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        CancelInFlightStart();

        bool lockTaken = false;
        try
        {
            await _connectionSync.WaitAsync(cancellationToken).ConfigureAwait(false);
            lockTaken = true;

            if (Volatile.Read(ref _isDisposed) == 0 && _hubConnection is { } connection)
            {
                var stopError = await TryStopHubForRevocationAsync(connection.State, () => connection.StopAsync(cancellationToken)).ConfigureAwait(false);
                if (stopError is not null)
                {
                    ClientStateLogger.LogWarning($"[SIGNALR] Fallo al detener el hub de autorizaciones tras la revocación: {stopError.Message}", nameof(AuthorizationHubService));
                }
            }

            Volatile.Write(ref _connectedToken, null);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _isDisposed) != 0)
        {
            Volatile.Write(ref _connectedToken, null);
            return;
        }
        finally
        {
            if (lockTaken)
            {
                try
                {
                    _connectionSync.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        RaiseForceDisconnected();
    }

    /// <summary>
    /// 8.157 (SEC-07): detiene el hub si no esta ya desconectado; devuelve la excepcion de stop o
    /// null (fail-soft: un stop fallido no impide la notificacion). Expuesto internal para pruebas.
    /// </summary>
    internal static Task<Exception?> TryStopHubForRevocationAsync(HubConnectionState state, Func<Task> stopAsync) =>
        AuthenticatedHubClient.TryStopHubForRevocationAsync(state, stopAsync);

    private void RaiseForceDisconnected() =>
        AuthenticatedHubClient.RaiseForceDisconnectedOnce(ref _forceDisconnectRaised, Volatile.Read(ref _isDisposed), this, ForceDisconnected, nameof(AuthorizationHubService));

    private static AuthorizationRequestInfo ToRequestInfo(CreateAuthorizationResponse result)
    {
        var expiresAt = ToUtcOffset(result.ExpiresAt)
            ?? DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, result.RemainingLifetimeSeconds));
        return new AuthorizationRequestInfo(result.RequestId!.Value, expiresAt, result.Deduplicated, result.RemainingLifetimeSeconds);
    }

    private static DateTimeOffset? ToUtcOffset(DateTime? value)
    {
        if (!value.HasValue)
        {
            return null;
        }

        return value.Value.Kind switch
        {
            DateTimeKind.Utc => new DateTimeOffset(value.Value),
            DateTimeKind.Local => new DateTimeOffset(value.Value.ToUniversalTime()),
            _ => new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc))
        };
    }

    private static async Task<AuthorizationHubException> CreateRestExceptionAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        var message = ApiErrorParser.FromBody(body, $"Error del servidor ({(int)response.StatusCode})");
        return new AuthorizationHubException(message, (int)response.StatusCode);
    }

    private void EnsureNotDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _isDisposed) != 0, this);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return new ValueTask(_disposeCompleted.Task);
        }

        return new ValueTask(DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            if (_userSession != null)
            {
                _userSession.SessionChanged -= OnSessionChanged;
            }

            if (_connectionManager is not null)
            {
                _connectionManager.ConnectionStatusChanged -= OnServerConnectionStatusChanged;
            }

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

            bool lockTaken = false;
            try
            {
                await _connectionSync.WaitAsync().ConfigureAwait(false);
                lockTaken = true;

                if (_hubConnection != null)
                {
                    try
                    {
                        await _hubConnection.StopAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        ClientStateLogger.LogWarning($"Aviso al detener conexión SignalR: {ex.Message}", nameof(AuthorizationHubService));
                    }

                    try
                    {
                        await _hubConnection.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        ClientStateLogger.LogWarning($"Aviso al disponer conexión SignalR: {ex.Message}", nameof(AuthorizationHubService));
                    }
                }

                Volatile.Write(ref _connectedToken, null);
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                if (lockTaken)
                {
                    try
                    {
                        _connectionSync.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                try
                {
                    _connectionSync.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
        finally
        {
            _disposeCompleted.TrySetResult();
            GC.SuppressFinalize(this);
        }
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        // 8.6-B5: sin sync-over-async; el apagado asincrono real corre en el pool igual que
        // ExchangeRateService, porque Dispose puede venir del hilo de UI o del contenedor DI.
        try
        {
            _ = Task.Run(async () => await DisposeAsync().ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"Aviso al despachar DisposeAsync: {ex.Message}", nameof(AuthorizationHubService));
        }
    }

    private sealed class CreateAuthorizationResponse
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("requestId")]
        public int? RequestId { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("expiresAt")]
        public DateTime? ExpiresAt { get; set; }

        [JsonPropertyName("remainingLifetimeSeconds")]
        public int RemainingLifetimeSeconds { get; set; }

        [JsonPropertyName("deduplicated")]
        public bool Deduplicated { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }
    }

    private sealed class ResolveAuthorizationResponse
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("resolvedByName")]
        public string? ResolvedByName { get; set; }

        [JsonPropertyName("reason")]
        public string? Reason { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }
    }

    private sealed class LocalResolveResponse
    {
        [JsonPropertyName("token")]
        public string? Token { get; set; }

        [JsonPropertyName("supervisorUserId")]
        public int? SupervisorUserId { get; set; }

        [JsonPropertyName("supervisorName")]
        public string? SupervisorName { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }
    }
}
