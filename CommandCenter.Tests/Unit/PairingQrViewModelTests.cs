using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Client.ViewModels;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class PairingQrViewModelTests
{
    private static HttpClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> responder)
        => new(new StubHttpMessageHandler(responder))
        {
            BaseAddress = new Uri("https://pos.local:5001/")
        };

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }

    private const string PairingInfoJson = """
        {
          "serverName": "POS-HUB",
          "machineName": "POS-HUB",
          "primaryIpAddress": "192.168.1.10",
          "httpPort": 5000,
          "httpsPort": 5001,
          "isHttpsEnabled": true,
          "qrPayload": "https://pos.example.com/?paired=true&pair=TOKEN123",
          "pairingCode": "ABCD-EFGH",
          "pairingCodeExpiresAtUtc": "2026-12-09T14:00:00Z",
          "remoteEndpoint": "https://pos.example.com",
          "networkInterfaces": [
            { "name": "Wi-Fi", "description": "Intel", "ipAddress": "192.168.1.10", "interfaceType": "Wi-Fi", "isPrimary": true }
          ]
        }
        """;

    [Fact]
    public async Task InitializeAsync_ParsesPairingCodeRemoteEndpointAndDevices()
    {
        var devicesJson = """
            [
              {
                "id": "01930000-0000-7000-8000-000000000001",
                "name": "Caja 2",
                "platform": "Windows",
                "fingerprint": "fp",
                "status": "Active",
                "userId": 7,
                "createdAtUtc": "2026-12-09T10:00:00Z",
                "lastSeenAtUtc": "2026-12-09T12:00:00Z"
              }
            ]
            """;

        using var client = CreateClient(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/pairing/info" => Json(HttpStatusCode.OK, PairingInfoJson),
            "/api/sync/devices" => Json(HttpStatusCode.OK, devicesJson),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        using var vm = new PairingQrViewModel(client);

        await vm.InitializeAsync();

        Assert.Equal("ABCD-EFGH", vm.PairingCode);
        Assert.True(vm.HasPairingCode);
        Assert.Contains("vence a las", vm.PairingCodeStatusText);
        Assert.Equal("https://pos.example.com", vm.RemoteEndpoint);
        Assert.True(vm.HasRemoteEndpoint);
        Assert.True(vm.CanManageDevices);
        var device = Assert.Single(vm.Devices);
        Assert.Equal("Caja 2", device.Name);
        Assert.Equal("Activo", device.StatusText);
        Assert.True(device.IsRevocable);
        Assert.Contains("dispositivo(s) vinculado(s)", vm.DevicesStatusMessage);
    }

    [Fact]
    public async Task InitializeAsync_WhenDevicesEndpointIsForbidden_HidesAdminSection()
    {
        using var client = CreateClient(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/pairing/info" => Json(HttpStatusCode.OK, PairingInfoJson),
            "/api/sync/devices" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        using var vm = new PairingQrViewModel(client);

        await vm.InitializeAsync();

        Assert.False(vm.CanManageDevices);
        Assert.Empty(vm.Devices);
    }

    [Fact]
    public async Task RevokeDeviceAsync_PostsRevokeAndReloadsDevices()
    {
        string? revokePath = null;
        using var client = CreateClient(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                revokePath = request.RequestUri!.AbsolutePath;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return Json(HttpStatusCode.OK, "[]");
        });
        using var vm = new PairingQrViewModel(client);
        var device = new SyncDeviceItem { Id = Guid.NewGuid(), Name = "Caja 2", Status = "Active" };

        await vm.RevokeDeviceAsync(device);

        Assert.Equal($"/api/sync/devices/{device.Id}/revoke", revokePath);
        Assert.Empty(vm.Devices);
        Assert.Contains("revocado", vm.DevicesStatusMessage);
    }

    [Fact]
    public void CopyCodeCommand_CopiesPairingCode()
    {
        using var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var vm = new PairingQrViewModel(client) { PairingCode = "ABCD-EFGH" };
        string? copied = null;
        vm.RequestClipboardCopy += text => copied = text;

        vm.CopyCodeCommand.Execute(null);

        Assert.Equal("ABCD-EFGH", copied);
        Assert.True(vm.IsCodeCopied);
    }

    [Fact]
    public void CopyEndpointCommand_CopiesRemoteEndpoint()
    {
        using var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var vm = new PairingQrViewModel(client) { RemoteEndpoint = "https://pos.example.com" };
        string? copied = null;
        vm.RequestClipboardCopy += text => copied = text;

        vm.CopyEndpointCommand.Execute(null);

        Assert.Equal("https://pos.example.com", copied);
        Assert.True(vm.IsEndpointCopied);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    [Fact]
    public void Constructor_WhenHttpClientNull_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new PairingQrViewModel(null!));
    }

    [Fact]
    public void Constructor_WithValidHttpClient_InitializesDefaultValues()
    {
        using var client = new HttpClient();
        using var vm = new PairingQrViewModel(client);

        Assert.Equal("127.0.0.1", vm.IpAddress);
        Assert.True(vm.UseHttps);
        Assert.Equal(5001, vm.ActivePort);
        Assert.Equal("https://127.0.0.1:5001", vm.FullUrl);
        Assert.Equal("https://127.0.0.1:5001/?paired=true", vm.QrPayload);
        Assert.Equal("HTTPS activo · Canal cifrado (puerto 5001)", vm.HttpsStatusText);
        Assert.False(vm.IsIpCopied);
        Assert.False(vm.IsUrlCopied);
    }

    [Fact]
    public void UseHttps_WhenUnavailable_DisablesRemoteQrInsteadOfAdvertisingHttp()
    {
        using var client = new HttpClient();
        using var vm = new PairingQrViewModel(client);

        vm.UseHttps = false;

        Assert.Equal(5000, vm.ActivePort);
        Assert.Equal(string.Empty, vm.FullUrl);
        Assert.Equal(string.Empty, vm.QrPayload);
        Assert.Equal("HTTPS no disponible · QR remoto deshabilitado", vm.HttpsStatusText);
    }

    [Fact]
    public void SelectedInterface_WhenChanged_UpdatesIpAndUrls()
    {
        using var client = new HttpClient();
        using var vm = new PairingQrViewModel(client);

        var iface = new NetworkInterfaceItem
        {
            Name = "Wi-Fi",
            IpAddress = "192.168.1.100",
            InterfaceType = "Wireless80211",
            IsPrimary = true
        };

        vm.SelectedInterface = iface;

        Assert.Equal("192.168.1.100", vm.IpAddress);
        Assert.Equal("https://192.168.1.100:5001", vm.FullUrl);
        Assert.Equal("https://192.168.1.100:5001/?paired=true", vm.QrPayload);
    }

    [Fact]
    public async Task CopyIpCommand_WhenExecuted_TriggersClipboardEventAndTransientState()
    {
        using var client = new HttpClient();
        using var vm = new PairingQrViewModel(client);
        string? copiedText = null;
        vm.RequestClipboardCopy += text => copiedText = text;

        var task = vm.CopyIpCommand.ExecuteAsync(null);

        Assert.True(vm.IsIpCopied);
        Assert.Equal(vm.IpAddress, copiedText);

        vm.Dispose();
        await task;
    }

    [Fact]
    public async Task CopyUrlCommand_WhenExecuted_TriggersClipboardEventAndTransientState()
    {
        using var client = new HttpClient();
        using var vm = new PairingQrViewModel(client);
        string? copiedText = null;
        vm.RequestClipboardCopy += text => copiedText = text;

        var task = vm.CopyUrlCommand.ExecuteAsync(null);

        Assert.True(vm.IsUrlCopied);
        Assert.Equal(vm.FullUrl, copiedText);

        vm.Dispose();
        await task;
    }

    [Fact]
    public async Task CopyCommands_WhenTriggeredSequentially_MaintainIndependentTokens()
    {
        using var client = new HttpClient();
        using var vm = new PairingQrViewModel(client);

        var ipTask = vm.CopyIpCommand.ExecuteAsync(null);
        Assert.True(vm.IsIpCopied);

        var urlTask = vm.CopyUrlCommand.ExecuteAsync(null);
        Assert.True(vm.IsUrlCopied);
        Assert.True(vm.IsIpCopied);

        vm.Dispose();
        await Task.WhenAll(ipTask, urlTask);
    }
}
