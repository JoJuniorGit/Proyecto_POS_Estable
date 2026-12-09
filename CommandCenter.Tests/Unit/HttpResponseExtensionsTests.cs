using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Client.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class HttpResponseExtensionsTests
{
    [Fact]
    public async Task EnsureSuccessWithApiErrorAsync_WhenResponseIsNull_ThrowsArgumentNullException()
    {
        HttpResponseMessage? response = null;

        await Assert.ThrowsAsync<ArgumentNullException>(() => response!.EnsureSuccessWithApiErrorAsync());
    }

    [Fact]
    public async Task EnsureSuccessWithApiErrorAsync_WhenStatusIsSuccess_DoesNotConsumeBody()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ThrowIfReadHttpContent()
        };

        await response.EnsureSuccessWithApiErrorAsync();
    }

    [Fact]
    public async Task EnsureSuccessWithApiErrorAsync_WhenErrorHasProblemDetails_ThrowsExceptionWithParsedMessage()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                """{"title":"Bad Request","status":400,"detail":"Stock insuficiente para SKU-1"}""",
                Encoding.UTF8,
                "application/json")
        };

        var ex = await Assert.ThrowsAsync<Exception>(() => response.EnsureSuccessWithApiErrorAsync());

        Assert.Equal(typeof(Exception), ex.GetType());
        Assert.Equal("Stock insuficiente para SKU-1", ex.Message);
    }

    [Fact]
    public async Task EnsureSuccessWithApiErrorAsync_WhenErrorBodyIsEmpty_UsesDefaultAndCustomFallbacks()
    {
        using var defaultResponse = new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(string.Empty)
        };
        var defaultEx = await Assert.ThrowsAsync<Exception>(() => defaultResponse.EnsureSuccessWithApiErrorAsync());
        Assert.Equal("Error HTTP 500", defaultEx.Message);

        using var customResponse = new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("   ")
        };
        var customEx = await Assert.ThrowsAsync<Exception>(
            () => customResponse.EnsureSuccessWithApiErrorAsync("Error personalizado al conectar"));
        Assert.Equal("Error personalizado al conectar", customEx.Message);
    }

    [Fact]
    public async Task EnsureSuccessWithApiErrorAsync_WhenCancellationRequested_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        using var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new CancellationAwareHttpContent()
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => response.EnsureSuccessWithApiErrorAsync(cts.Token));
    }

    private sealed class ThrowIfReadHttpContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("2xx response content should not be consumed.");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class CancellationAwareHttpContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.CompletedTask;

        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
