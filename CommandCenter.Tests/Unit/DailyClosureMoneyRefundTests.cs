using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>Wave 2 Money Refund (WPF): "Devoluciones electrónicas" audit surface in Daily Closure.</summary>
public class DailyClosureMoneyRefundTests
{
    private static ElectronicRefundClientDto SampleRefund() => new()
    {
        ReturnNumber = "DEV-00077",
        InvoiceNumber = 123,
        CreatedAtUtc = new DateTime(2026, 12, 13, 14, 30, 0, DateTimeKind.Utc),
        PaymentMethodName = "Transferencia / Pago Móvil",
        ReferenceNumber = "REF-9",
        Amount = 1234.56m,
        CurrencyCode = "Bs.S",
        CashierName = "Cajero Uno",
        AuthorizedByUserName = "Supervisor Dos"
    };

    [Fact]
    public void ElectronicRefunds_EmptyOrAbsent_HidesSectionWithoutPhantomRows()
    {
        using var vm = new DailyClosureViewModel(
            new Mock<IDailyClosureClientService>().Object,
            new Mock<IDialogService>().Object);

        vm.SetElectronicRefunds(null);

        Assert.False(vm.HasElectronicRefunds);
        Assert.Empty(vm.ElectronicRefunds);
    }

    [Fact]
    public void ElectronicRefunds_WithRecords_ExposeAuditRows()
    {
        using var vm = new DailyClosureViewModel(
            new Mock<IDailyClosureClientService>().Object,
            new Mock<IDialogService>().Object);

        vm.SetElectronicRefunds(new[] { SampleRefund() });

        Assert.True(vm.HasElectronicRefunds);
        var row = Assert.Single(vm.ElectronicRefunds);
        Assert.Equal("DEV-00077", row.ReturnNumber);
        Assert.Contains("123", row.InvoiceDisplay, StringComparison.Ordinal);
        Assert.Contains("Transferencia / Pago Móvil", row.PaymentMethodName, StringComparison.Ordinal);
        Assert.Contains("REF-9", row.ReferenceDisplay, StringComparison.Ordinal);
        Assert.Contains("Cajero Uno", row.CashierName, StringComparison.Ordinal);
        Assert.Contains("Supervisor Dos", row.AuthorizerDisplay, StringComparison.Ordinal);
        Assert.Contains("1.234,56", row.AmountDisplay, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateClosure_MapsElectronicRefundsFromClosureResponse()
    {
        var handler = new SingleResponseHandler(
            "{\"id\":5,\"closureDate\":\"2026-12-13T00:00:00Z\",\"electronicRefunds\":[{\"returnNumber\":\"DEV-00077\",\"invoiceNumber\":123,\"createdAtUtc\":\"2026-12-13T14:30:00Z\",\"paymentMethodName\":\"Transferencia / Pago Móvil\",\"referenceNumber\":\"REF-9\",\"amount\":1234.56,\"currencyCode\":\"Bs.S\",\"cashierName\":\"Cajero Uno\",\"authorizedByUserName\":\"Supervisor Dos\"}]}");
        var service = new DailyClosureClientService(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        var closure = await service.CreateClosureAsync(new CreateClosureRequest { Details = new List<CreateClosureDetailRequest>() });

        var refund = Assert.Single(closure.ElectronicRefunds);
        Assert.Equal("DEV-00077", refund.ReturnNumber);
        Assert.Equal(123, refund.InvoiceNumber);
        Assert.Equal("REF-9", refund.ReferenceNumber);
        Assert.Equal(1234.56m, refund.Amount);
        Assert.Equal("Supervisor Dos", refund.AuthorizedByUserName);
    }

    private sealed class SingleResponseHandler : HttpMessageHandler
    {
        private readonly string _json;

        public SingleResponseHandler(string json) => _json = json;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json")
            });
    }
}
