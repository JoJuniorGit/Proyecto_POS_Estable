using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Microsoft.AspNetCore.SignalR.Client;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 14B/S6: la revocación eleva ForceDisconnected una sola vez y el cambio de sesión detiene y
/// reinicia (o deja desconectado) el socket de tasa con la identidad vigente.
/// </summary>
public class Lote14BForceDisconnectedTests
{
    [Fact]
    public async Task StopAfterForceDisconnectAsync_RaisesForceDisconnectedOncePerRevocation_AndRearmsAfterNewLogin()
    {
        using var httpClient = new HttpClient { BaseAddress = new Uri("http://localhost:5000/") };
        var session = new UserSession { Token = "admin-jwt" };
        await using var service = new ExchangeRateService(httpClient, userSession: session, enableRealtime: false);

        var raised = 0;
        service.ForceDisconnected += (_, _) => raised++;

        await service.StopAfterForceDisconnectAsync();
        await service.StopAfterForceDisconnectAsync();

        Assert.Equal(1, raised);

        session.SetUser(
            new UserDto { Id = 9, Name = "cajero", Cedula = "V-9", Role = UserRole.Cashier, IsActive = true },
            "cashier-jwt");

        await service.StopAfterForceDisconnectAsync();

        Assert.Equal(2, raised);
    }

    [Fact]
    public async Task SyncHubConnectionForSessionAsync_OnUserSwitch_StopsAndReconnectsWithNewToken()
    {
        var sequence = new List<string>();

        var resultingToken = await ExchangeRateService.SyncHubConnectionForSessionAsync(
            HubConnectionState.Connected,
            connectedToken: "admin-jwt",
            currentSessionToken: "cashier-jwt",
            stopAsync: () => { sequence.Add("stop"); return Task.CompletedTask; },
            startAsync: () => { sequence.Add("start"); return Task.FromResult(true); });

        Assert.Equal(new[] { "stop", "start" }, sequence);
        Assert.Equal("cashier-jwt", resultingToken);
    }

    [Fact]
    public async Task SyncHubConnectionForSessionAsync_OnLogout_StopsAndStaysDisconnected()
    {
        var stopCalls = 0;
        var startCalls = 0;

        var resultingToken = await ExchangeRateService.SyncHubConnectionForSessionAsync(
            HubConnectionState.Connected,
            connectedToken: "admin-jwt",
            currentSessionToken: null,
            stopAsync: () => { stopCalls++; return Task.CompletedTask; },
            startAsync: () => { startCalls++; return Task.FromResult(true); });

        Assert.Equal(1, stopCalls);
        Assert.Equal(0, startCalls);
        Assert.Null(resultingToken);
    }

    [Fact]
    public async Task SyncHubConnectionForSessionAsync_OnAlreadyDisconnectedLogout_DoesNotStopOrStart()
    {
        var stopCalls = 0;
        var startCalls = 0;

        var resultingToken = await ExchangeRateService.SyncHubConnectionForSessionAsync(
            HubConnectionState.Disconnected,
            connectedToken: null,
            currentSessionToken: string.Empty,
            stopAsync: () => { stopCalls++; return Task.CompletedTask; },
            startAsync: () => { startCalls++; return Task.FromResult(true); });

        Assert.Equal(0, stopCalls);
        Assert.Equal(0, startCalls);
        Assert.Null(resultingToken);
    }

    [Fact]
    public async Task SyncHubConnectionForSessionAsync_DisconnectedWithNewUser_StartsWithNewToken()
    {
        var stopCalls = 0;
        var startCalls = 0;

        var resultingToken = await ExchangeRateService.SyncHubConnectionForSessionAsync(
            HubConnectionState.Disconnected,
            connectedToken: null,
            currentSessionToken: "cashier-jwt",
            stopAsync: () => { stopCalls++; return Task.CompletedTask; },
            startAsync: () => { startCalls++; return Task.FromResult(true); });

        Assert.Equal(0, stopCalls);
        Assert.Equal(1, startCalls);
        Assert.Equal("cashier-jwt", resultingToken);
    }

    [Fact]
    public async Task SyncHubConnectionForSessionAsync_SameUserConnected_KeepsConnection()
    {
        var stopCalls = 0;
        var startCalls = 0;

        var resultingToken = await ExchangeRateService.SyncHubConnectionForSessionAsync(
            HubConnectionState.Connected,
            connectedToken: "same-jwt",
            currentSessionToken: "same-jwt",
            stopAsync: () => { stopCalls++; return Task.CompletedTask; },
            startAsync: () => { startCalls++; return Task.FromResult(true); });

        Assert.Equal(0, stopCalls);
        Assert.Equal(0, startCalls);
        Assert.Equal("same-jwt", resultingToken);
    }

    [Fact]
    public async Task SyncHubConnectionForSessionAsync_StartFails_ReturnsNullToken()
    {
        var resultingToken = await ExchangeRateService.SyncHubConnectionForSessionAsync(
            HubConnectionState.Disconnected,
            connectedToken: null,
            currentSessionToken: "cashier-jwt",
            stopAsync: () => Task.CompletedTask,
            startAsync: () => Task.FromResult(false));

        Assert.Null(resultingToken);
    }

    [Fact]
    public async Task StopAfterForceDisconnectAsync_ConcurrentWithSessionLogout_DoesNotThrowAndLeavesCleanState()
    {
        using var httpClient = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:1/") };
        var session = new UserSession { Token = "admin-jwt" };
        await using var service = new ExchangeRateService(httpClient, userSession: session, enableRealtime: false);

        var raised = 0;
        service.ForceDisconnected += (_, _) => Interlocked.Increment(ref raised);

        await Task.WhenAll(
            service.StopAfterForceDisconnectAsync(),
            Task.Run(() => session.Logout()),
            service.StopAfterForceDisconnectAsync());

        Assert.Equal(1, raised);
        Assert.False(service.IsStartInProgress);
    }

    [Fact]
    public async Task StartSignalRWithRetryAsync_CancelledDuringRetryDelay_AbortsPromptlyWithoutStaleState()
    {
        using var httpClient = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:1/") };
        var session = new UserSession { Token = "admin-jwt" };
        await using var service = new ExchangeRateService(httpClient, userSession: session, enableRealtime: false);

        var enteredRetryDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;

        var startTask = service.StartSignalRWithRetryAsync(
            ct =>
            {
                attempts++;
                enteredRetryDelay.TrySetResult();
                return Task.FromException(new HttpRequestException("offline"));
            },
            () => HubConnectionState.Disconnected,
            retryDelayMs: 30_000);

        await enteredRetryDelay.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);

        session.Logout();

        var started = await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(started);
        Assert.Equal(1, attempts);
        Assert.False(service.IsStartInProgress);

        // Verificar que un nuevo intento tras cancelar no queda bloqueado por _signalRStartInProgress.
        session.Token = "cashier-jwt";
        var secondStarted = await service.StartSignalRWithRetryAsync(
            _ => Task.CompletedTask,
            () => HubConnectionState.Disconnected,
            retryDelayMs: 10);

        Assert.True(secondStarted);
        Assert.False(service.IsStartInProgress);
    }
}
