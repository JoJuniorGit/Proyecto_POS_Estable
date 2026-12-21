using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Client.Services;
using Xunit;

namespace CommandCenter.Tests;

public class ExchangeRateServiceHistoryContractTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Uri? LastRequestUri { get; private set; }
        public HttpMethod? LastMethod { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastMethod = request.Method;
            LastRequestUri = request.RequestUri;

            const string payload = """
                [
                  {
                    "date": "2026-12-20",
                    "rate": 36.51,
                    "updatedAt": "2026-12-20T12:00:00Z"
                  }
                ]
                """;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task GetHistoryAsync_RequestsLimit90AndReturnsParsedHistory()
    {
        var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/") };
        var service = new ExchangeRateService(httpClient);
        try
        {
            var history = await service.GetHistoryAsync();

            Assert.Equal(HttpMethod.Get, handler.LastMethod);
            Assert.NotNull(handler.LastRequestUri);
            Assert.Equal("/api/exchange-rate/history?limit=90", handler.LastRequestUri!.PathAndQuery);
            var item = Assert.Single(history);
            Assert.Equal(new DateOnly(2026, 12, 20), item.Date);
            Assert.Equal(36.51m, item.Rate);
        }
        finally
        {
            service.Dispose();
        }
    }
}
