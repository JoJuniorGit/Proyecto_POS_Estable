using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Client.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Wave 3 #9: changing the server IP at runtime (no WPF restart) must re-target
/// HTTP requests, health polling, the circuit breaker and both SignalR hubs.
/// </summary>
public class RuntimeServerAddressSwitchTests
{
    private const string OldAddress = "https://192.168.1.10:5001/";
    private const string NewAddress = "https://192.168.1.20:5001/";

    private sealed class FakeConnectionManager : IConnectionManager
    {
        public ConnectionStatus Status { get; set; } = ConnectionStatus.Connected;
        public string CurrentServerAddress { get; set; } = OldAddress;
        public string? CurrentMachineName { get; set; } = "POS-SERVER";

        public event EventHandler<ConnectionStatusEventArgs>? ConnectionStatusChanged;

        public void RaiseStatusChanged(string address)
        {
            CurrentServerAddress = address;
            Status = ConnectionStatus.Connected;
            ConnectionStatusChanged?.Invoke(this, new ConnectionStatusEventArgs
            {
                Status = ConnectionStatus.Connected,
                ServerAddress = address,
                MachineName = CurrentMachineName
            });
        }

        public Task<bool> InitializeAsync() => Task.FromResult(true);
        public Task<bool> TestAndSetServerAddressAsync(string newAddress, bool savePermanent = true, string? expectedThumbprint = null)
        {
            CurrentServerAddress = newAddress;
            return Task.FromResult(true);
        }
        public Task<bool> AutoRecoverAsync(CancellationToken ct = default) => Task.FromResult(true);
        public void NotifyConnectionFailed(string? error = null) => Status = ConnectionStatus.Disconnected;
        public void NotifyConnectionRestored() => Status = ConnectionStatus.Connected;
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<Uri?> _uris = new();

        public Uri? LastUri { get { lock (_gate) return _uris.Count > 0 ? _uris[^1] : null; } }
        public int Count { get { lock (_gate) return _uris.Count; } }
        public Func<Uri?, HttpStatusCode>? StatusFor { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_gate) _uris.Add(request.RequestUri);
            var status = StatusFor?.Invoke(request.RequestUri) ?? HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    private sealed class FakeSettingsStore : IClientSettingsStore
    {
        private ClientAppSettings _settings = new() { ServerBaseAddress = OldAddress };
        public ClientAppSettings LoadSettings() => _settings;
        public void SaveSettings(ClientAppSettings settings) => _settings = settings;
        public void UpdateServerAddress(string newAddress, string? machineName = null)
            => _settings.ServerBaseAddress = newAddress;
    }

    private sealed class FakeScannerService : ISubnetScannerService
    {
        public Task<DiscoveredServer?> ProbeSingleHostAsync(string hostOrIp, int port = 5001, int timeoutMs = 600, CancellationToken ct = default)
        {
            var baseUrl = hostOrIp.EndsWith("/", StringComparison.Ordinal) ? hostOrIp : hostOrIp + "/";
            return Task.FromResult<DiscoveredServer?>(new DiscoveredServer
            {
                BaseUrl = baseUrl,
                MachineName = "POS-SERVER",
                IsHealthy = true
            });
        }

        public Task<List<DiscoveredServer>> ScanSubnetAsync(IProgress<int>? progress = null, bool force = false, CancellationToken ct = default)
            => Task.FromResult(new List<DiscoveredServer>());

        public Task<DiscoveredServer?> QuickDiscoverAsync(string? preferredHostOrIp = null, CancellationToken ct = default)
            => ProbeSingleHostAsync(preferredHostOrIp ?? NewAddress);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.True(condition(), because);
    }

    [Fact]
    public async Task DynamicBaseAddressHandler_AfterIpSwitch_RewritesRequestsToCurrentServerAddress()
    {
        var connectionManager = new FakeConnectionManager();
        var inner = new CapturingHandler();
        var handler = new DynamicBaseAddressHandler(connectionManager) { InnerHandler = inner };
        // Real pipeline shape: HttpClient absolutizes relative requests against the
        // startup seed BaseAddress before handlers run (it throws otherwise), so the
        // handler re-anchors stale seed hosts onto the current server address.
        using var client = new HttpClient(handler) { BaseAddress = new Uri(OldAddress) };

        using (await client.GetAsync("api/products"))
        {
        }
        Assert.Equal(OldAddress + "api/products", inner.LastUri?.ToString());

        connectionManager.CurrentServerAddress = NewAddress;
        using (await client.GetAsync("api/products"))
        {
        }

        Assert.Equal("192.168.1.20", inner.LastUri?.Host);
        Assert.Equal("/api/products", inner.LastUri?.AbsolutePath);
    }

    [Fact]
    public async Task HealthPollingService_AfterIpSwitch_PollsHealthOnNewServerAddress()
    {
        var connectionManager = new FakeConnectionManager();
        var clientState = new ClientStateService();
        clientState.TryActivateFatalError();
        var handler = new CapturingHandler
        {
            StatusFor = uri => uri?.Host == "192.168.1.20" ? HttpStatusCode.OK : HttpStatusCode.InternalServerError
        };
        using var client = new HttpClient(handler);
        using var service = new HealthPollingService(
            client, clientState, connectionManager, TimeSpan.FromMilliseconds(50));

        bool recovered = false;
        service.OnHealthRecovered += (_, _) => recovered = true;

        service.StartPolling();
        await WaitUntilAsync(() => handler.Count >= 1, "health polling never targeted the old host");
        Assert.Equal("192.168.1.10", handler.LastUri?.Host);

        connectionManager.CurrentServerAddress = NewAddress;

        await WaitUntilAsync(() => recovered, "health polling never recovered on the new host");
        Assert.Equal("192.168.1.20", handler.LastUri?.Host);
        Assert.False(clientState.IsFatalErrorActive);
    }

    [Fact]
    public async Task ConnectionManager_SuccessfulTestAndSet_ResetsOpenCircuitBreaker()
    {
        var clientState = new ClientStateService();
        using var manager = new ConnectionManager(new FakeSettingsStore(), new FakeScannerService(), clientState);
        clientState.TryActivateFatalError();
        Assert.True(clientState.IsFatalErrorActive);

        var success = await manager.TestAndSetServerAddressAsync(NewAddress, savePermanent: true);

        Assert.True(success);
        Assert.Equal(NewAddress, manager.CurrentServerAddress);
        Assert.False(clientState.IsFatalErrorActive);
    }

    [Fact]
    public async Task ExchangeRateService_AfterServerAddressChange_RebuildsHubAgainstNewAddress()
    {
        var connectionManager = new FakeConnectionManager();
        using var httpClient = new HttpClient(new CapturingHandler()) { BaseAddress = new Uri(OldAddress) };
        await using var service = new ExchangeRateService(
            httpClient,
            userSession: new UserSession(),
            enableRealtime: true,
            connectionManager: connectionManager);

        Assert.Equal("192.168.1.10", service.CurrentHubBaseAddress?.Host);

        connectionManager.RaiseStatusChanged(NewAddress);

        await WaitUntilAsync(
            () => service.CurrentHubBaseAddress?.Host == "192.168.1.20",
            "exchange-rate hub was not rebuilt against the new server address");
    }

    [Fact]
    public async Task AuthorizationHubService_AfterServerAddressChange_RebuildsHubAgainstNewAddress()
    {
        var connectionManager = new FakeConnectionManager();
        using var httpClient = new HttpClient(new CapturingHandler()) { BaseAddress = new Uri(OldAddress) };
        await using var service = new AuthorizationHubService(
            httpClient,
            new UserSession(),
            enableRealtime: true,
            connectionManager: connectionManager);

        Assert.Equal("192.168.1.10", service.CurrentHubBaseAddress?.Host);

        connectionManager.RaiseStatusChanged(NewAddress);

        await WaitUntilAsync(
            () => service.CurrentHubBaseAddress?.Host == "192.168.1.20",
            "authorization hub was not rebuilt against the new server address");
    }
}
