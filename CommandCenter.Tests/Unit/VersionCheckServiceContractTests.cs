using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Client.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S9 (15B): el 426 del middleware de version trae minimumClientVersion y updateServerUrl; el
/// chequeo de arranque debe exponerlos sin romper cuando el cuerpo falta o esta malformado.
/// </summary>
public class VersionCheckServiceContractTests
{
    private const string UpgradePayload = """
        {
          "error": "ClientVersionObsolete",
          "message": "Su versión de cliente (1.0.0) es obsoleta. Se requiere la versión 2.0.0 o superior.",
          "minimumClientVersion": "2.0.0",
          "clientVersionReceived": "1.0.0",
          "updateServerUrl": "https://updates.example.com/pos/client"
        }
        """;

    private const string CompatiblePayload = """
        {
          "isClientCompatible": true,
          "minimumClientVersion": "1.0.0",
          "serverVersion": "1.0.0",
          "updateServerUrl": ""
        }
        """;

    [Fact]
    public async Task CheckVersionAsync_UpgradeRequired_PopulatesMandatoryUpdateFields()
    {
        var result = await CheckAsync(HttpStatusCode.UpgradeRequired, UpgradePayload);

        Assert.False(result.IsCompatible);
        Assert.Equal("2.0.0", result.MinimumClientVersion);
        Assert.Equal("https://updates.example.com/pos/client", result.UpdateServerUrl);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public async Task CheckVersionAsync_Compatible_ReturnsGreenResult()
    {
        var result = await CheckAsync(HttpStatusCode.OK, CompatiblePayload);

        Assert.True(result.IsCompatible);
        Assert.Equal("1.0.0", result.MinimumClientVersion);
        Assert.Equal("1.0.0", result.ServerVersion);
        Assert.Empty(result.UpdateServerUrl);
    }

    [Fact]
    public async Task CheckVersionAsync_UpgradeRequiredWithMalformedBody_DoesNotThrow()
    {
        var result = await CheckAsync(HttpStatusCode.UpgradeRequired, "{not-json");

        Assert.False(result.IsCompatible);
        Assert.Equal("1.0.0", result.MinimumClientVersion);
        Assert.Empty(result.UpdateServerUrl);
    }

    [Fact]
    public async Task CheckVersionAsync_UpgradeRequiredWithoutBody_DoesNotThrow()
    {
        var result = await CheckAsync(HttpStatusCode.UpgradeRequired, body: null);

        Assert.False(result.IsCompatible);
        Assert.Equal("1.0.0", result.MinimumClientVersion);
        Assert.Empty(result.UpdateServerUrl);
    }

    private static async Task<VersionCheckResult> CheckAsync(HttpStatusCode statusCode, string? body)
    {
        var handler = new StaticResponseHandler(statusCode, body);
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost/")
        };

        return await new VersionCheckService(client).CheckVersionAsync();
    }

    private sealed class StaticResponseHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly string? _body;

        public StaticResponseHandler(HttpStatusCode statusCode, string? body)
        {
            _statusCode = statusCode;
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(_statusCode);
            if (_body is not null)
            {
                response.Content = new StringContent(_body, Encoding.UTF8, "application/json");
            }

            return Task.FromResult(response);
        }
    }
}
