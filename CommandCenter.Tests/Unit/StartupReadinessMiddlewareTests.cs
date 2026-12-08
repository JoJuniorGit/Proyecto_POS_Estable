using System.IO;
using System.Threading.Tasks;
using Backend.API.Middleware;
using Backend.API.Startup;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// StartupReadiness es estado estático del proceso: la colección deshabilita el paralelismo para
/// que ningún otro test observe la app "iniciando" mientras este archivo la marca/restaura.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class StartupReadinessSerialCollection
{
    public const string Name = "StartupReadinessSerial";
}

[Collection(StartupReadinessSerialCollection.Name)]
public class StartupReadinessMiddlewareTests
{
    [Fact]
    public async Task InvokeAsync_WhenNotReady_AllowsVersionCheckThrough()
    {
        StartupReadiness.MarkNotReady();
        try
        {
            var context = CreateContext("/api/system/version-check");
            bool forwarded = false;
            var middleware = new StartupReadinessMiddleware(_ =>
            {
                forwarded = true;
                return Task.CompletedTask;
            });

            await middleware.InvokeAsync(context);

            Assert.True(forwarded, "version-check debe responder mientras la base se inicializa.");
            Assert.NotEqual(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        }
        finally
        {
            StartupReadiness.MarkReady();
        }
    }

    [Theory]
    [InlineData("/api/sales")]
    [InlineData("/api/pairing/claim")]
    public async Task InvokeAsync_WhenNotReady_BlocksBusinessRouteWith503AndRetryAfter(string path)
    {
        StartupReadiness.MarkNotReady();
        try
        {
            var context = CreateContext(path);
            bool forwarded = false;
            var middleware = new StartupReadinessMiddleware(_ =>
            {
                forwarded = true;
                return Task.CompletedTask;
            });

            await middleware.InvokeAsync(context);

            Assert.False(forwarded, "las rutas de negocio no deben ejecutarse antes de estar listo.");
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
            Assert.Equal("2", context.Response.Headers.RetryAfter.ToString());

            context.Response.Body.Position = 0;
            using var reader = new StreamReader(context.Response.Body);
            Assert.Contains("inicializando", await reader.ReadToEndAsync());
        }
        finally
        {
            StartupReadiness.MarkReady();
        }
    }

    [Fact]
    public async Task InvokeAsync_WhenReady_ForwardsBusinessRoutes()
    {
        StartupReadiness.MarkReady();

        var context = CreateContext("/api/sales");
        bool forwarded = false;
        var middleware = new StartupReadinessMiddleware(_ =>
        {
            forwarded = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        Assert.True(forwarded);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    private static DefaultHttpContext CreateContext(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        return context;
    }
}
