using System;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Backend.API.Middleware;
using Core.Configuration;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 14B/S5 + Lote 20: solo el navegador servido por el mismo backend (Sec-Fetch-Site:
/// same-origin, cabecera que un script no puede falsificar) queda exento de la puerta 426.
/// X-Client-Platform es falsificable y ya no otorga exención.
/// </summary>
public class Lote14BVersionCheckMiddlewareTests
{
    private const string ApiPath = "/api/sales";

    [Theory]
    [InlineData("Web", "1.0.0", (int)HttpStatusCode.UpgradeRequired)]
    [InlineData("Web", null, (int)HttpStatusCode.BadRequest)]
    [InlineData("web", "0.9.0", (int)HttpStatusCode.UpgradeRequired)]
    public async Task VersionCheckMiddleware_ForgeableWebPlatformHeader_DoesNotBypassVersionGate(
        string platform,
        string? version,
        int expectedStatusCode)
    {
        var (nextCalled, context) = await InvokeAsync(request =>
        {
            request.Headers["X-Client-Platform"] = platform;
            if (version is not null)
            {
                request.Headers["X-Client-Version"] = version;
            }
        });

        Assert.False(nextCalled);
        Assert.Equal(expectedStatusCode, context.Response.StatusCode);
    }

    [Fact]
    public async Task VersionCheckMiddleware_SameOriginFetch_IsExemptFrom426EvenWithObsoleteVersion()
    {
        var (nextCalled, context) = await InvokeAsync(request =>
        {
            request.Headers["Sec-Fetch-Site"] = "same-origin";
            request.Headers["X-Client-Version"] = "1.0.0";
        });

        Assert.True(nextCalled);
        Assert.NotEqual((int)HttpStatusCode.UpgradeRequired, context.Response.StatusCode);
    }

    [Fact]
    public async Task VersionCheckMiddleware_OutdatedDesktopWithoutWebMarkers_StillGets426()
    {
        var (nextCalled, context) = await InvokeAsync(request =>
            request.Headers["X-Client-Version"] = "1.0.0");

        Assert.False(nextCalled);
        Assert.Equal((int)HttpStatusCode.UpgradeRequired, context.Response.StatusCode);

        var payload = await ReadJsonAsync(context);
        Assert.Equal("ClientVersionObsolete", payload.RootElement.GetProperty("error").GetString());
        Assert.Equal("1.2.0", payload.RootElement.GetProperty("minimumClientVersion").GetString());
        Assert.Equal("1.0.0", payload.RootElement.GetProperty("clientVersionReceived").GetString());
    }

    [Fact]
    public async Task VersionCheckMiddleware_CurrentDesktopVersion_Passes()
    {
        var (nextCalled, context) = await InvokeAsync(request =>
            request.Headers["X-Client-Version"] = "1.2.0");

        Assert.True(nextCalled);
        Assert.NotEqual((int)HttpStatusCode.UpgradeRequired, context.Response.StatusCode);
    }

    [Fact]
    public async Task VersionCheckMiddleware_MissingHeader_OnProtectedDesktopRoute_Returns400ProblemDetails()
    {
        var (nextCalled, context) = await InvokeAsync(_ => { });

        Assert.False(nextCalled);
        Assert.Equal((int)HttpStatusCode.BadRequest, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);

        var payload = await ReadJsonAsync(context);
        Assert.Equal(400, payload.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(
            "El header X-Client-Version es obligatorio para esta ruta.",
            payload.RootElement.GetProperty("detail").GetString());
        Assert.False(string.IsNullOrWhiteSpace(payload.RootElement.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task VersionCheckMiddleware_MissingHeader_OnAuthRoute_Returns400ProblemDetails()
    {
        var (nextCalled, context) = await InvokeAsync(_ => { }, path: "/api/auth/login");

        Assert.False(nextCalled);
        Assert.Equal((int)HttpStatusCode.BadRequest, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);
    }

    [Theory]
    [InlineData("/api/pairing/claim")]
    [InlineData("/health")]
    [InlineData("/api/health")]
    [InlineData("/api/system/version-check")]
    [InlineData("/hubs/exchange-rate")]
    [InlineData("/swagger/index.html")]
    [InlineData("/openapi/v1.json")]
    [InlineData("/index.html")]
    public async Task VersionCheckMiddleware_MissingHeader_OnExemptRoute_IsAllowed(string path)
    {
        var (nextCalled, context) = await InvokeAsync(_ => { }, path: path);

        Assert.True(nextCalled);
        Assert.NotEqual((int)HttpStatusCode.BadRequest, context.Response.StatusCode);
    }

    [Fact]
    public async Task VersionCheckMiddleware_MissingHeader_OnOptionsRequest_IsAllowed()
    {
        var (nextCalled, _) = await InvokeAsync(
            request => request.Method = "OPTIONS",
            path: "/api/sales");

        Assert.True(nextCalled);
    }

    [Theory]
    [InlineData("1.2.3-rc.1", "1.2.3-rc.1", true, (int)HttpStatusCode.OK)]
    [InlineData("1.2.3-rc.1", "1.2.2", true, (int)HttpStatusCode.OK)]
    [InlineData("1.2.3.0", "1.2.3", true, (int)HttpStatusCode.OK)]
    [InlineData("1.2.3-rc.1", "1.2.3", false, (int)HttpStatusCode.UpgradeRequired)]
    [InlineData("not-a-version", "1.2.3", false, (int)HttpStatusCode.UpgradeRequired)]
    public async Task VersionCheckMiddleware_SemVerAndLegacyVersions_EnforcesPrecedenceAndFailClosed(
        string clientVersion,
        string minimumClientVersion,
        bool expectedAllowed,
        int expectedStatusCode)
    {
        var (nextCalled, context) = await InvokeAsync(
            request => request.Headers["X-Client-Version"] = clientVersion,
            minimumClientVersion: minimumClientVersion);

        Assert.Equal(expectedAllowed, nextCalled);
        Assert.Equal(expectedStatusCode, context.Response.StatusCode);
    }

    private static async Task<(bool NextCalled, DefaultHttpContext Context)> InvokeAsync(
        Action<HttpRequest> configureRequest,
        string minimumClientVersion = "1.2.0",
        string path = ApiPath)
    {
        var settings = new SystemSettingsOptions
        {
            MinimumClientVersion = minimumClientVersion,
            ServerVersion = minimumClientVersion,
        };
        var optionsMonitor = new MockOptionsMonitor<SystemSettingsOptions>(settings);

        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Method = "GET";
        context.Response.Body = new MemoryStream();
        configureRequest(context.Request);

        var nextCalled = false;
        var middleware = new VersionCheckMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context, optionsMonitor);
        return (nextCalled, context);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpContext context)
    {
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(context.Response.Body);
        return JsonDocument.Parse(await reader.ReadToEndAsync());
    }
}
