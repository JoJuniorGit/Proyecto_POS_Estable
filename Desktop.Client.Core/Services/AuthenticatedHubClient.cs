using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Core.Logging;
using Microsoft.AspNetCore.SignalR.Client;

namespace Desktop.Client.Services;

/// <summary>
/// S4 (#19): genuinely identical SignalR plumbing shared by ExchangeRateService and
/// AuthorizationHubService. Behavioral differences stay in each service via its own
/// Closed/Reconnected handlers, ctor gating and dispose shape — not unified here.
/// </summary>
internal static class AuthenticatedHubClient
{
    public static HubConnection BuildHubConnection(Uri hubUri, UserSession? userSession, string fallbackHost, string sourceName)
    {
        ArgumentNullException.ThrowIfNull(hubUri);

        return new HubConnectionBuilder()
            .WithUrl(hubUri, options =>
            {
                options.AccessTokenProvider = CreateAccessTokenProvider(hubUri, userSession, sourceName);
                options.HttpMessageHandlerFactory = handler =>
                {
                    // TOFU pinning: valid certs pass; private/local self-signed certs pin on first use, later mismatches are rejected.
                    if (handler is HttpClientHandler clientHandler)
                    {
                        clientHandler.ServerCertificateCustomValidationCallback = (message, cert, chain, errors) =>
                            CertificatePinning.IsTrusted(message.RequestUri?.Host ?? fallbackHost, cert, errors);
                    }
                    return handler;
                };
            })
            .WithAutomaticReconnect()
            .Build();
    }

    public static Func<Task<string?>> CreateAccessTokenProvider(Uri hubUri, UserSession? userSession, string sourceName)
    {
        ArgumentNullException.ThrowIfNull(hubUri);

        return () =>
        {
            if (hubUri.Scheme == "http" && !hubUri.IsLoopback)
            {
                ClientStateLogger.LogWarning("[SECURITY] Intentando enviar token SignalR sobre HTTP no loopback. Bloqueado.", sourceName);
                return Task.FromResult<string?>(null);
            }

            return Task.FromResult(userSession?.Token);
        };
    }

    public static void CancelInFlightStart(CancellationTokenSource? startCts)
    {
        if (startCts is null)
        {
            return;
        }

        try
        {
            startCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal static async Task<string?> SyncHubConnectionForSessionAsync(
        HubConnectionState state,
        string? connectedToken,
        string? currentSessionToken,
        Func<Task> stopAsync,
        Func<Task<bool>> startAsync)
    {
        ArgumentNullException.ThrowIfNull(stopAsync);
        ArgumentNullException.ThrowIfNull(startAsync);

        if (string.IsNullOrWhiteSpace(currentSessionToken))
        {
            if (state != HubConnectionState.Disconnected)
            {
                await stopAsync().ConfigureAwait(false);
            }

            return null;
        }

        if (state != HubConnectionState.Disconnected
            && !string.Equals(connectedToken, currentSessionToken, StringComparison.Ordinal))
        {
            await stopAsync().ConfigureAwait(false);
            state = HubConnectionState.Disconnected;
            connectedToken = null;
        }

        if (state == HubConnectionState.Disconnected)
        {
            var started = await startAsync().ConfigureAwait(false);
            return started ? currentSessionToken : null;
        }

        return connectedToken;
    }

    internal static async Task<Exception?> TryStopHubForRevocationAsync(HubConnectionState state, Func<Task> stopAsync)
    {
        ArgumentNullException.ThrowIfNull(stopAsync);

        if (state == HubConnectionState.Disconnected)
        {
            return null;
        }

        try
        {
            await stopAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    internal static void RaiseForceDisconnectedOnce(ref int raisedFlag, int isDisposed, object sender, EventHandler? handler, string sourceName)
    {
        if (isDisposed != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref raisedFlag, 1, 0) != 0)
        {
            return;
        }

        try
        {
            handler?.Invoke(sender, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"[SIGNALR] Un suscriptor de ForceDisconnected fallo: {ex.Message}", sourceName);
        }
    }
}
