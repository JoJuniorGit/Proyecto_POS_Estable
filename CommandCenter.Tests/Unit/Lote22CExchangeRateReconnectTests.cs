using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Client.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 22C-S2: after SignalR auto-reconnect is exhausted the rate socket retries on a bounded
/// backoff (5s → 15s → 30s → 60s max), cancelable on logout/dispose, and refreshes the rate
/// over HTTP once reconnected.
/// </summary>
public class Lote22CExchangeRateReconnectTests
{
    [Theory]
    [InlineData(0, 5)]
    [InlineData(1, 15)]
    [InlineData(2, 30)]
    [InlineData(3, 60)]
    [InlineData(4, 60)]
    [InlineData(99, 60)]
    public void ReconnectBackoff_IsBoundedToFiveFifteenThirtySixty(int attempt, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), ExchangeRateService.GetReconnectDelay(attempt));
    }

    [Fact]
    public async Task RunReconnectLoopAsync_WalksBackoffAndRefreshesRateOnSuccess()
    {
        var delays = new List<TimeSpan>();
        int connects = 0;
        int refreshes = 0;

        await ExchangeRateService.RunReconnectLoopAsync(
            ExchangeRateService.GetReconnectDelay,
            (delay, _) => { delays.Add(delay); return Task.CompletedTask; },
            _ => Task.FromResult(++connects >= 3),
            _ => { refreshes++; return Task.CompletedTask; },
            () => true,
            CancellationToken.None);

        Assert.Equal(
            new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30) },
            delays);
        Assert.Equal(3, connects);
        Assert.Equal(1, refreshes);
    }

    [Fact]
    public async Task RunReconnectLoopAsync_ImmediateAttemptSkipsFirstDelay()
    {
        var delays = new List<TimeSpan>();
        int refreshes = 0;

        await ExchangeRateService.RunReconnectLoopAsync(
            ExchangeRateService.GetReconnectDelay,
            (delay, _) => { delays.Add(delay); return Task.CompletedTask; },
            _ => Task.FromResult(true),
            _ => { refreshes++; return Task.CompletedTask; },
            () => true,
            CancellationToken.None,
            attemptImmediately: true);

        Assert.Empty(delays);
        Assert.Equal(1, refreshes);
    }

    [Fact]
    public async Task RunReconnectLoopAsync_CancellationDuringDelayStopsWithoutConnecting()
    {
        using var cts = new CancellationTokenSource();
        int connections = 0;
        int refreshes = 0;

        await ExchangeRateService.RunReconnectLoopAsync(
            ExchangeRateService.GetReconnectDelay,
            (_, _) => { cts.Cancel(); return Task.CompletedTask; },
            _ => { connections++; return Task.FromResult(true); },
            _ => { refreshes++; return Task.CompletedTask; },
            () => true,
            cts.Token);

        Assert.Equal(0, connections);
        Assert.Equal(0, refreshes);
    }

    [Fact]
    public async Task RunReconnectLoopAsync_StopsAsSoonAsSessionBecomesInactive()
    {
        bool active = true;
        int connections = 0;

        await ExchangeRateService.RunReconnectLoopAsync(
            ExchangeRateService.GetReconnectDelay,
            (_, _) => { active = false; return Task.CompletedTask; },
            _ => { connections++; return Task.FromResult(true); },
            _ => Task.CompletedTask,
            () => active,
            CancellationToken.None);

        Assert.Equal(0, connections);
    }

    [Fact]
    public async Task RefreshRateAfterReconnectAsync_PullsCurrentRateOverHttp()
    {
        var handler = new RateHandler("{\"value\":42.5,\"updatedAt\":\"2026-12-09T10:00:00Z\"}");
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await using var service = new ExchangeRateService(httpClient, enableRealtime: false);

        await service.RefreshRateAfterReconnectAsync();

        Assert.Equal(42.5m, service.CurrentRate);
        Assert.Single(handler.Requests);
        Assert.Equal("/api/exchange-rate/today", handler.Requests[0]);
    }

    [Fact]
    public async Task RequestReconnect_WithoutAnActiveSession_DoesNotStartLoop()
    {
        using var httpClient = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:1/") };
        var session = new UserSession();
        await using var service = new ExchangeRateService(httpClient, userSession: session, enableRealtime: false);

        service.RequestReconnect();

        Assert.False(service.IsReconnectLoopActive);
    }

    [Fact]
    public async Task HandleHubClosed_WithRealtimeChannel_SchedulesReconnectLoop()
    {
        using var httpClient = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:1/") };
        await using var service = new ExchangeRateService(httpClient, enableRealtime: true);

        Assert.False(service.IsReconnectLoopActive);

        // Auto-reconnect exhausted: the socket must not stay dead while the session is active.
        service.HandleHubClosed(new InvalidOperationException("reconnect exhausted"));

        Assert.True(service.IsReconnectLoopActive);
    }

    [Fact]
    public async Task HandleHubClosed_AfterRevocation_DoesNotResurrectTheSocket()
    {
        using var httpClient = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:1/") };
        await using var service = new ExchangeRateService(httpClient, enableRealtime: true);
        await service.StopAfterForceDisconnectAsync();

        service.HandleHubClosed(null);

        Assert.False(service.IsReconnectLoopActive);
    }

    private sealed class RateHandler : HttpMessageHandler
    {
        private readonly string _json;

        public RateHandler(string json) => _json = json;

        public List<string> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri?.PathAndQuery ?? string.Empty);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json")
            });
        }
    }
}
