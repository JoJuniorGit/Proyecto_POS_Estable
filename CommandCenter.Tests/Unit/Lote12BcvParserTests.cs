using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>Lote 12 (S5/S10): parser venezolano del BCV y fecha efectiva.</summary>
public class Lote12BcvParserTests
{
    [Theory]
    [InlineData("911,6243", 911.6243)]
    [InlineData("1.050,45", 1050.45)]
    [InlineData("1,050", 1050)]
    [InlineData("1.050", 1050)]
    [InlineData("9,1234", 9.1234)]
    [InlineData("0,050", 0.050)]
    [InlineData("1.234.567,89", 1234567.89)]
    [InlineData("1,234.56", 1234.56)]
    [InlineData("  813.7400  ", 813.7400)]
    public void ParseVenezuelanRate_InterpretsThousandsAndDecimalSeparators(string raw, decimal expected)
    {
        decimal? parsed = BcvScraperService.ParseVenezuelanRate(raw);

        Assert.NotNull(parsed);
        Assert.Equal(expected, parsed.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("invalid")]
    public void ParseVenezuelanRate_RejectsNonNumericInput(string? raw)
    {
        Assert.Null(BcvScraperService.ParseVenezuelanRate(raw));
    }

    [Theory]
    [InlineData("Fecha Valor: 05/12/2026", 2026, 12, 5)]
    [InlineData("Fecha Valor: Lunes, 07 de diciembre de 2026", 2026, 12, 7)]
    [InlineData("FECHA VALOR 2026-12-09", 2026, 12, 9)]
    public void ParseBcvEffectiveDate_ReadsNumericAndSpanishLongDates(string text, int year, int month, int day)
    {
        DateOnly? parsed = BcvScraperService.ParseBcvEffectiveDate(text);

        Assert.NotNull(parsed);
        Assert.Equal(new DateOnly(year, month, day), parsed.Value);
    }

    [Fact]
    public async Task GetOfficialUsdQuoteAsync_CarriesFechaValorFromBcvHtml()
    {
        var handler = new StubHandler(_ => Html(
            "<html><body><div id=\"dolar\"><strong>911,6243</strong></div>" +
            "<div class=\"dinamic_divs\"><span>Fecha Valor: 05/12/2026</span></div></body></html>"));

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BcvSettings:TimeoutSeconds"] = "2"
            })
            .Build();

        var service = new BcvScraperService(new HttpClient(handler), NullLogger<BcvScraperService>.Instance, configuration);

        var quote = await service.GetOfficialUsdQuoteAsync();

        Assert.NotNull(quote);
        Assert.Equal(911.63m, quote!.Rate);
        Assert.Equal(new DateOnly(2026, 12, 5), quote.EffectiveDate);
    }

    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(html, Encoding.UTF8, "text/html")
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_handler(request));
    }
}
