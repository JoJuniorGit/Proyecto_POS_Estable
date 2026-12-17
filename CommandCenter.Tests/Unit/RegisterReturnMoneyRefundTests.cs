using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Wave 2 Money Refund (WPF): upfront-paid sales offer "Devolución de dinero", credit sales with
/// pending debt hide it, payout methods filter strictly by AllowsRefundPayout, reference is
/// required client-side, and the 403 supervisor retry preserves payout fields + idempotency key.
/// </summary>
public class RegisterReturnMoneyRefundTests
{
    private static ReturnableSaleDto Sale(decimal openDebtUsd) => new()
    {
        SaleId = 11,
        InvoiceNumber = 21,
        CustomerId = 7,
        CustomerName = "Ana Pérez",
        CustomerCedula = "V-12345678",
        IsGeneralCustomer = false,
        HasOpenReceivable = openDebtUsd > 0m,
        HadCreditReceivable = openDebtUsd > 0m,
        CanRefundMoney = openDebtUsd <= 0m,
        OpenDebtUsd = openDebtUsd,
        OriginalExchangeRate = 40m,
        IsDual = true,
        LocalCurrencySymbol = "Bs.S",
        IsWithinReturnWindow = true,
        IsEligible = true,
        Items = new List<ReturnableSaleItemDto>
        {
            new()
            {
                OriginalOrderItemId = 901,
                ProductId = 1,
                ProductName = "Producto A",
                OriginalQuantity = 3m,
                AvailableDeliveredQuantity = 3m,
                TotalAvailableToReturnQuantity = 3m,
                OriginalUnitPriceBsS = 2000m,
                OriginalUnitPriceUsd = 50m
            }
        }
    };

    private static Mock<ISalesReturnClientService> ReturnsFor(ReturnableSaleDto sale)
    {
        var returns = new Mock<ISalesReturnClientService>();
        returns.Setup(r => r.GetReturnableSaleAsync(11, It.IsAny<CancellationToken>())).ReturnsAsync(sale);
        returns.Setup(r => r.PreviewReturnAsync(11, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, PreviewSalesReturnRequest req, CancellationToken _) => new SalesReturnPreviewDto
            {
                OriginalSaleId = 11,
                OriginalExchangeRate = 40m,
                TotalReturnedBsS = 4000m,
                TotalReturnedUsd = 100m,
                AvailableCreditBsS = 4000m,
                AvailableCreditUsd = 100m,
                EligibleCashRefundUsd = req.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund ? 100m : 0m,
                EligibleCashRefundBsS = req.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund ? 4000m : 0m
            });
        return returns;
    }

    private static async Task WaitForPreviewAsync(RegisterReturnViewModel vm)
    {
        for (int i = 0; i < 60 && vm.Preview == null; i++)
        {
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task MoneyRefund_OnUpfrontPaidSale_IsOffered()
    {
        using var vm = new RegisterReturnViewModel(11, ReturnsFor(Sale(0m)).Object, new Mock<IDialogService>().Object);
        await vm.InitializeAsync();

        var option = vm.ResolutionOptions.SingleOrDefault(
            o => o.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund);
        Assert.NotNull(option);
        Assert.Equal("Devolución de dinero", option!.Label);
        Assert.True(vm.CanRefundMoney);
        Assert.False(vm.ShowMoneyRefundDebtNote);
    }

    [Fact]
    public async Task MoneyRefund_OnCreditSaleWithOpenDebt_IsHiddenWithHelperNote()
    {
        using var vm = new RegisterReturnViewModel(11, ReturnsFor(Sale(40m)).Object, new Mock<IDialogService>().Object);
        await vm.InitializeAsync();

        Assert.Null(vm.ResolutionOptions.SingleOrDefault(
            o => o.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund));
        Assert.False(vm.CanRefundMoney);
        Assert.True(vm.ShowMoneyRefundDebtNote);
        Assert.Contains("deuda pendiente", vm.MoneyRefundDebtNoteDisplay, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RefundPayoutMethods_FilterExcludesMethodsWithoutAllowsRefundPayout()
    {
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync()).ReturnsAsync(new List<PaymentMethodDto>
        {
            new() { Id = 1, Name = "Efectivo", IsCash = true, IsActive = true, AllowsRefundPayout = true, Currency = "Bs.S" },
            new() { Id = 3, Name = "Transferencia / Pago Móvil", IsCash = false, IsActive = true, RequiresReference = true, AllowsRefundPayout = true, Currency = "Bs.S" },
            new() { Id = 2, Name = "Tarjeta (Punto de Venta)", IsCash = false, IsActive = true, RequiresReference = true, AllowsRefundPayout = false, Currency = "Bs.S" }
        });

        using var vm = new RegisterReturnViewModel(11, ReturnsFor(Sale(0m)).Object, new Mock<IDialogService>().Object, paymentService: payments.Object);
        await vm.InitializeAsync();

        Assert.Equal(new[] { 1, 3 }, vm.RefundPayoutMethods.Select(m => m.Id).ToArray());
        Assert.DoesNotContain(vm.RefundPayoutMethods, m => m.Name.Contains("Tarjeta", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MoneyRefund_RequiresReference_BlocksConfirmUntilReferenceIsEntered()
    {
        var payments = new Mock<IPaymentService>();
        var transfer = new PaymentMethodDto { Id = 3, Name = "Transferencia / Pago Móvil", IsCash = false, IsActive = true, RequiresReference = true, AllowsRefundPayout = true, Currency = "Bs.S" };
        var cash = new PaymentMethodDto { Id = 1, Name = "Efectivo", IsCash = true, IsActive = true, RequiresReference = false, AllowsRefundPayout = true, Currency = "Bs.S" };
        payments.Setup(p => p.GetActiveMethodsAsync()).ReturnsAsync(new List<PaymentMethodDto> { transfer, cash });

        using var vm = new RegisterReturnViewModel(11, ReturnsFor(Sale(0m)).Object, new Mock<IDialogService>().Object, paymentService: payments.Object);
        await vm.InitializeAsync();
        vm.Lines.Single().GoodConditionQtyText = "2";
        vm.SelectedResolution = vm.ResolutionOptions.Single(
            o => o.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund);
        vm.SelectedPayoutMethod = transfer;
        await WaitForPreviewAsync(vm);

        Assert.True(vm.ShowRefundReferenceInput);
        Assert.False(vm.CanConfirm);
        Assert.Contains("número de referencia", vm.ValidationMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Transferencia / Pago Móvil", vm.ValidationMessage);

        vm.RefundReferenceNumber = "REF-123";
        await WaitForPreviewAsync(vm);
        Assert.True(vm.CanConfirm);

        vm.SelectedPayoutMethod = cash;
        Assert.False(vm.ShowRefundReferenceInput);
        Assert.Equal(string.Empty, vm.RefundReferenceNumber);
        Assert.True(vm.CanConfirm);

        vm.SelectedPayoutMethod = transfer;
        Assert.Equal(string.Empty, vm.RefundReferenceNumber);
        vm.RefundReferenceNumber = "1234";
        Assert.False(vm.CanConfirm);
        Assert.Contains("5", vm.ValidationMessage);
        Assert.Contains("Transferencia / Pago Móvil", vm.ValidationMessage);

        vm.RefundReferenceNumber = "12345";
        Assert.True(vm.CanConfirm);
        Assert.Equal(3, vm.RefundPayoutMethodId);
        Assert.Equal("Bs.S", vm.RefundCurrencyCode);
        Assert.Equal("12345", vm.RefundReferenceNumber);
    }

    [Fact]
    public async Task MoneyRefund_Resolution3WithoutPayoutMethod_BlocksConfirmAndSendsNoExecute()
    {
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync()).ReturnsAsync(new List<PaymentMethodDto>());
        var returns = ReturnsFor(Sale(0m));

        using var vm = new RegisterReturnViewModel(11, returns.Object, new Mock<IDialogService>().Object, paymentService: payments.Object);
        await vm.InitializeAsync();
        vm.Lines.Single().GoodConditionQtyText = "2";
        vm.SelectedResolution = vm.ResolutionOptions.Single(
            o => o.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund);
        await WaitForPreviewAsync(vm);

        Assert.Empty(vm.RefundPayoutMethods);
        Assert.Null(vm.SelectedPayoutMethod);
        Assert.Equal("Seleccione un método de devolución válido antes de confirmar.", vm.ValidationMessage);
        Assert.False(vm.CanConfirm);

        await vm.ConfirmCommand.ExecuteAsync(null);

        returns.Verify(r => r.ExecuteReturnAsync(
            It.IsAny<int>(), It.IsAny<CreateSalesReturnRequest>(), It.IsAny<string?>(),
            It.IsAny<SalesReturnClaimClientContext?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteReturn_Supervisor403Retry_PreservesPayoutFieldsAndIdempotencyKey()
    {
        var handler = new StubHandler(
            new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent(
                    "{\"authorizationRequired\":true,\"authorizationAction\":\"SalesReturn\",\"detail\":\"Supervisor\",\"authorizationContext\":{\"saleId\":11,\"returnResolutionType\":3,\"returnTotalBsS\":4000,\"customerId\":7,\"refundPayoutMethodId\":3,\"refundCurrencyCode\":\"Bs.S\",\"refundReferenceNumber\":\"REF-9\"}}",
                    Encoding.UTF8, "application/json")
            },
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":77,\"returnNumber\":\"DEV-00077\",\"originalOrderId\":11,\"resolutionType\":3,\"totalReturnedBsS\":4000}",
                    Encoding.UTF8, "application/json")
            });
        var service = new SalesReturnClientService(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });
        var request = new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            RefundPayoutMethodId = 3,
            RefundReferenceNumber = "REF-9",
            IdempotencyKey = "fixed-key-1",
            Items = new List<SalesReturnLineRequest> { new() { OriginalOrderItemId = 901, GoodConditionQty = 2m } }
        };

        await Assert.ThrowsAsync<SalesReturnAuthorizationException>(
            () => service.ExecuteReturnAsync(11, request));
        var result = await service.ExecuteReturnAsync(11, request, "SUPERVISOR-TOKEN");

        Assert.Equal(77, result.Id);
        Assert.Equal(2, handler.Captured.Count);
        foreach (var (body, _) in handler.Captured)
        {
            Assert.Contains("\"refundPayoutMethodId\":3", body, StringComparison.Ordinal);
            Assert.Contains("\"refundReferenceNumber\":\"REF-9\"", body, StringComparison.Ordinal);
            // No JSON-node merge: the request DTO has no currency field; the server derives it from the method.
            Assert.DoesNotContain("refundCurrencyCode", body, StringComparison.Ordinal);
        }
        Assert.Equal("fixed-key-1", handler.Captured[0].IdempotencyKey);
        Assert.Equal(handler.Captured[0].IdempotencyKey, handler.Captured[1].IdempotencyKey);
        Assert.Equal("fixed-key-1", request.IdempotencyKey);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses;

        public StubHandler(params HttpResponseMessage[] responses) => _responses = new Queue<HttpResponseMessage>(responses);

        public List<(string Body, string? IdempotencyKey)> Captured { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            string? key = request.Headers.TryGetValues("Idempotency-Key", out var values) ? values.FirstOrDefault() : null;
            Captured.Add((body, key));
            return _responses.Dequeue();
        }
    }
}
