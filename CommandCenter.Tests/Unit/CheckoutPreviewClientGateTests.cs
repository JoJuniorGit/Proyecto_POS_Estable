using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using ISalesService = Desktop.Client.Services.ISalesService;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 8.156 (CLEAN-05 / REQ-WCP-02): espejo del gate del web (`CheckoutPreviewGate.test.js`).
/// El checkout WPF solo puede finalizar con un preview FRESCO del servidor: firma vigente,
/// sin fallo y con el estado de liquidación devuelto por /checkout-preview.
/// </summary>
public class CheckoutPreviewClientGateTests
{
    private const string CanonicalPreviewFailureMessage =
        "No se pudo validar el cobro con el servidor. Verifique la conexión e intente nuevamente (la transacción no puede cerrarse sin la validación canónica).";

    private static readonly PaymentMethodDto CashMethod = new()
    {
        Id = 1,
        Name = "Efectivo USD",
        IsCash = true,
        RequiresReference = false,
        IsActive = true
    };

    private static CheckoutViewModel CreateViewModel(Mock<ISalesService> salesService, SaleDto sale, SaleDto? overrideSale = null)
    {
        var vm = new CheckoutViewModel(
            sale: sale,
            availableMethods: new ObservableCollection<PaymentMethodDto> { CashMethod },
            salesService: salesService.Object,
            currentExchangeRate: 50m,
            overrideSale: overrideSale);

        // Aislamiento del bus global compartido entre pruebas.
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        return vm;
    }

    private static void AddCashPayment(CheckoutViewModel vm, string amountBsSText)
    {
        vm.SelectedMethod = CashMethod;
        vm.AmountBsSText = amountBsSText;
        vm.AddPaymentCommand.Execute(null);
    }

    /// <summary>Espejo mínimo del preview del servidor: deriva el estado del request real
    /// (siempre responde sobre los pagos vigentes, como /checkout-preview).</summary>
    private static CheckoutPreviewClientDto BuildPreview(decimal totalUsd, decimal rate, IEnumerable<SalePaymentDto> payments)
    {
        var list = payments.ToList();
        decimal totalBsS = System.Math.Round(totalUsd * rate, 2, MidpointRounding.AwayFromZero);
        decimal paidUsd = 0m;
        decimal paidBsS = 0m;
        foreach (var p in list)
        {
            decimal pUsd = p.Amount;
            decimal pBsS = p.AmountBsS > 0m ? p.AmountBsS : p.AmountLocal;
            if (pUsd <= 0m && pBsS > 0m && rate > 0m)
            {
                pUsd = System.Math.Round(pBsS / rate, 2, MidpointRounding.AwayFromZero);
            }
            else if (pBsS <= 0m && pUsd > 0m && rate > 0m)
            {
                pBsS = System.Math.Round(pUsd * rate, 2, MidpointRounding.AwayFromZero);
            }

            paidUsd += System.Math.Round(pUsd, 2, MidpointRounding.AwayFromZero);
            paidBsS += System.Math.Round(pBsS, 2, MidpointRounding.AwayFromZero);
        }
        const decimal minorRoundingToleranceBsS = 0.01m;
        decimal remainingUsd = System.Math.Max(0m, totalUsd - paidUsd);
        decimal remainingBsS = System.Math.Max(0m, totalBsS - paidBsS);
        bool isFullyPaid = remainingUsd <= 0m && remainingBsS <= minorRoundingToleranceBsS;

        return new CheckoutPreviewClientDto
        {
            TotalUSD = totalUsd,
            TotalBsS = totalBsS,
            TotalPaidUSD = paidUsd,
            TotalPaidBsS = paidBsS,
            RemainingBalanceUSD = remainingUsd,
            RemainingBalanceBsS = remainingBsS,
            RoundingAdjustment = isFullyPaid ? 0.35m : 0m,
            IsFullyPaid = isFullyPaid
        };
    }

    private static void SetupPreview(Mock<ISalesService> salesService, decimal totalUsd = 100m)
    {
        salesService
            .Setup(s => s.GetCheckoutPreviewAsync(It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync((int _, decimal rate, IEnumerable<SalePaymentDto> payments) => BuildPreview(totalUsd, rate, payments));
    }

    /// <summary>Seam determinista (REQ-WCP-02): espera la última validación canónica disparada.</summary>
    private static async Task AwaitPreviewAsync(CheckoutViewModel vm)
    {
        var pending = vm.PendingPreview;
        if (pending != null) await pending;
    }

    [Fact]
    public async Task Gate_FreshFullPreview_AllowsFinalize_WithServerRoundingAdjustment()
    {
        var salesService = new Mock<ISalesService>();
        SetupPreview(salesService);

        var sale = new SaleDto { Id = 1, TotalUSD = 100m, AppliedRate = 50m, CustomerId = 1, CustomerName = "Maria Perez" };
        var vm = CreateViewModel(salesService, sale);
        AddCashPayment(vm, "5000.00");
        await AwaitPreviewAsync(vm);

        Assert.True(vm.IsFullLiquidation);
        Assert.True(vm.CanFinalize);
        Assert.Equal(0.35m, vm.RoundingAdjustment);
        Assert.Null(vm.ValidationHelperMessage);
    }

    [Fact]
    public async Task Gate_StaleSignature_BlocksFinalizeUntilFreshResponse()
    {
        var salesService = new Mock<ISalesService>();
        SetupPreview(salesService);

        var sale = new SaleDto { Id = 1, TotalUSD = 100m, AppliedRate = 50m, CustomerId = 1, CustomerName = "Maria Perez" };
        var vm = CreateViewModel(salesService, sale);
        AddCashPayment(vm, "5000.00");
        await AwaitPreviewAsync(vm);
        Assert.True(vm.CanFinalize);

        // El pago muta sin comando (sin respuesta nueva): la firma vigente deja de coincidir
        // con la del preview aplicado y el gate debe cerrarse.
        vm.Payments.Add(new CheckoutPaymentItem(new SalePaymentDto(1, 5m, 250m, null), "Efectivo USD", 250m, true));

        Assert.False(vm.CanFinalize);
        Assert.Equal(0m, vm.RoundingAdjustment);
    }

    [Fact]
    public async Task Gate_PreviewFailure_BlocksFinalize_WithCanonicalMessage()
    {
        var salesService = new Mock<ISalesService>();
        salesService
            .Setup(s => s.GetCheckoutPreviewAsync(It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ThrowsAsync(new System.Net.Http.HttpRequestException("sin conexión"));

        var sale = new SaleDto { Id = 1, TotalUSD = 100m, AppliedRate = 50m, CustomerId = 1, CustomerName = "Maria Perez" };
        var vm = CreateViewModel(salesService, sale);
        AddCashPayment(vm, "5000.00");
        await AwaitPreviewAsync(vm);

        Assert.False(vm.CanFinalize);
        Assert.False(vm.IsFullLiquidation);
        Assert.Equal(CanonicalPreviewFailureMessage, vm.ValidationHelperMessage);
    }

    [Fact]
    public async Task Gate_OverridePartialPreview_AllowsAdvance_WithRegistrarAbonoLabel()
    {
        var salesService = new Mock<ISalesService>();
        SetupPreview(salesService);

        var onHoldSale = new SaleDto
        {
            Id = 5,
            TotalUSD = 100m,
            TotalPaidUSD = 0m,
            RemainingBalanceUSD = 100m,
            CustomerId = 2,
            CustomerName = "Carlos Gomez"
        };

        var vm = CreateViewModel(salesService, onHoldSale, overrideSale: onHoldSale);
        AddCashPayment(vm, "1500.00");
        await AwaitPreviewAsync(vm);

        Assert.False(vm.IsFullLiquidation);
        Assert.True(vm.CanFinalize);
        Assert.Equal("Registrar abono", vm.FinalizeSaleButtonLabel);
    }

    [Fact]
    public async Task Gate_FreshNotFullyPaid_NormalSale_BlocksFinalize_WithRemainingMessage()
    {
        var salesService = new Mock<ISalesService>();
        SetupPreview(salesService);

        var sale = new SaleDto { Id = 1, TotalUSD = 100m, AppliedRate = 50m, CustomerId = 1, CustomerName = "Maria Perez" };
        var vm = CreateViewModel(salesService, sale);
        AddCashPayment(vm, "2500.00");
        await AwaitPreviewAsync(vm);

        Assert.False(vm.IsFullLiquidation);
        Assert.False(vm.CanFinalize);
        Assert.Equal("El monto acumulado aún no cubre el 100% del total de la venta.", vm.ValidationHelperMessage);
    }

    [Fact]
    public async Task FinalizeSale_SendsServerRoundingAdjustment_ToCompleteSale()
    {
        // 8.156 (REQ-WCP-03, escenario Cobro normal): el call-path de finalización debe enviar el
        // RoundingAdjustment del preview canónico (servidor), no el cálculo local.
        var salesService = new Mock<ISalesService>();
        SetupPreview(salesService);
        salesService
            .Setup(s => s.CompleteSaleAsync(
                It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>(),
                It.IsAny<decimal>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<System.Threading.CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
            .ReturnsAsync(77);

        var sale = new SaleDto { Id = 42, TotalUSD = 100m, AppliedRate = 50m, CustomerId = 1, CustomerName = "Maria Perez" };
        var vm = CreateViewModel(salesService, sale);
        AddCashPayment(vm, "5000.00");
        await AwaitPreviewAsync(vm);

        Assert.Equal(0.35m, vm.RoundingAdjustment);
        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        salesService.Verify(s => s.CompleteSaleAsync(
            42, 50m, It.IsAny<IEnumerable<SalePaymentDto>>(), 0.35m, null, false,
            It.IsAny<string?>(), It.IsAny<System.Threading.CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()), Times.Once);
    }

    [Fact]
    public async Task ResolvePreviewRate_WhenCurrentExchangeRateIsZero_UsesSaleAppliedRateAcrossDisplayPreviewPaymentAndFinalize()
    {
        var salesService = new Mock<ISalesService>();
        SetupPreview(salesService, totalUsd: 10m);
        salesService
            .Setup(s => s.CompleteSaleAsync(
                It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>(),
                It.IsAny<decimal>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<System.Threading.CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
            .ReturnsAsync(88);

        var sale = new SaleDto
        {
            Id = 42,
            TotalUSD = 10m,
            Subtotal = 10m,
            AppliedRate = 50m,
            CustomerId = 1,
            CustomerName = "Maria Perez"
        };

        using var vm = new CheckoutViewModel(
            sale: sale,
            availableMethods: new ObservableCollection<PaymentMethodDto> { CashMethod },
            salesService: salesService.Object,
            currentExchangeRate: 0m);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        await AwaitPreviewAsync(vm);

        Assert.Equal(500m, vm.TotalAmountLocal);
        Assert.Equal(500m, vm.SubtotalLocal);
        Assert.Equal(10m, vm.TotalUsdEffective);
        Assert.Equal(10m, vm.RemainingUsdEffective);
        Assert.Matches(@"= 50[,.]00\b", vm.ExchangeRateContextDisplay);
        Assert.Equal(10m, vm.AmountUsdPreview);

        vm.SelectedMethod = CashMethod;
        vm.AmountBsSText = "500.00";
        Assert.Equal(10m, vm.AmountUsdPreview);
        vm.AddPaymentCommand.Execute(null);
        await AwaitPreviewAsync(vm);

        var payment = Assert.Single(vm.Payments);
        Assert.Equal(500m, payment.AmountBsS);
        Assert.Equal(10m, payment.AmountUsd);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        salesService.Verify(s => s.GetCheckoutPreviewAsync(42, 50m, It.IsAny<IEnumerable<SalePaymentDto>>()), Times.AtLeastOnce);
        salesService.Verify(s => s.CompleteSaleAsync(
            42, 50m, It.IsAny<IEnumerable<SalePaymentDto>>(), 0.35m, null, false,
            It.IsAny<string?>(), It.IsAny<System.Threading.CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()), Times.Once);
    }

    [Fact]
    public async Task ResolvePreviewRate_WhenOverrideSaleCurrentRateIsZero_UsesOverrideAppliedRateForTotalAndBatchPayment()
    {
        var salesService = new Mock<ISalesService>();
        SetupPreview(salesService, totalUsd: 20m);

        IReadOnlyList<AddPaymentRequestDto>? capturedBatch = null;
        salesService
            .Setup(s => s.AddPaymentsBatchToHoldSaleAsync(
                55, It.IsAny<IReadOnlyList<AddPaymentRequestDto>>(), It.IsAny<string?>(), It.IsAny<System.Threading.CancellationToken>()))
            .Callback<int, IReadOnlyList<AddPaymentRequestDto>, string?, System.Threading.CancellationToken>((_, batch, _, _) => capturedBatch = batch)
            .ReturnsAsync(new SaleDto { Id = 55 });

        var onHoldSale = new SaleDto
        {
            Id = 55,
            TotalUSD = 20m,
            TotalPaidUSD = 5m,
            RemainingBalanceUSD = 15m,
            TotalBsS = 800m,
            AppliedRate = 40m,
            CustomerId = 2,
            CustomerName = "Carlos Gomez",
            Payments = new List<Core.DTOs.SalePaymentDto>
            {
                new() { PaymentMethodId = 1, Amount = 5m, ExchangeRate = 0m, AmountBsS = 0m }
            }
        };

        using var vm = new CheckoutViewModel(
            sale: onHoldSale,
            availableMethods: new ObservableCollection<PaymentMethodDto> { CashMethod },
            salesService: salesService.Object,
            currentExchangeRate: 0m,
            overrideSale: onHoldSale);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        await AwaitPreviewAsync(vm);

        Assert.Equal(600m, vm.TotalAmountLocal);
        Assert.Matches(@"= 40[,.]00\b", vm.ExchangeRateContextDisplay);

        vm.SelectedMethod = CashMethod;
        vm.AmountBsSText = "200.00";
        Assert.Equal(5m, vm.AmountUsdPreview);
        vm.AddPaymentCommand.Execute(null);
        await AwaitPreviewAsync(vm);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.NotNull(capturedBatch);
        var submitted = Assert.Single(capturedBatch!);
        Assert.Equal(40m, submitted.ExchangeRate);
        Assert.Equal(200m, submitted.AmountBsS);
        Assert.Equal(0m, submitted.AmountUSD);
        Assert.Equal(5m, Assert.Single(vm.Payments).AmountUsd);
        salesService.Verify(s => s.GetCheckoutPreviewAsync(55, 40m, It.IsAny<IEnumerable<SalePaymentDto>>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task ResolvePreviewRate_InExchangeMode_WhenCurrentExchangeRateIsZero_UsesAppliedRateConsistently()
    {
        var salesService = new Mock<ISalesService>();
        SetupPreview(salesService, totalUsd: 15m);

        var exchangeSale = new SaleDto
        {
            Id = 77,
            TotalUSD = 15m,
            TotalBsS = 600m,
            AppliedRate = 40m,
            CustomerId = 2,
            CustomerName = "Maria Perez"
        };
        var exchangeContext = new PendingExchangeContext
        {
            OriginalSaleId = 10,
            AvailableCreditBsS = 400m,
            OriginalExchangeRate = 25m,
            ReturnItems = new List<SalesReturnLineRequest>()
        };

        using var vm = new CheckoutViewModel(
            sale: exchangeSale,
            availableMethods: new ObservableCollection<PaymentMethodDto> { CashMethod },
            salesService: salesService.Object,
            currentExchangeRate: 0m,
            exchangeContext: exchangeContext);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        await AwaitPreviewAsync(vm);

        Assert.Equal(200m, vm.ExchangeNetDifferenceLocal);
        Assert.Equal(200m, vm.RemainingBalanceLocal);
        Assert.Equal(5m, vm.RemainingBalanceUsd);
        Assert.Equal(5m, vm.RemainingUsdEffective);
        Assert.Equal(5m, vm.AmountUsdPreview);
        Assert.Matches(@"= 40[,.]00\b", vm.ExchangeRateContextDisplay);
    }

    [Fact]
    public async Task AddPayment_SendsNativeLegOnly_ZeroingCounterpartForLocalAndUsdMethods()
    {
        var salesService = new Mock<ISalesService>();
        List<SalePaymentDto>? previewPayments = null;
        salesService
            .Setup(s => s.GetCheckoutPreviewAsync(It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>()))
            .Callback<int, decimal, IEnumerable<SalePaymentDto>>((_, _, payments) => previewPayments = payments.ToList())
            .ReturnsAsync((int _, decimal rate, IEnumerable<SalePaymentDto> payments) => BuildPreview(20m, rate, payments));

        IReadOnlyList<SalePaymentDto>? completedPayments = null;
        salesService
            .Setup(s => s.CompleteSaleAsync(
                It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>(),
                It.IsAny<decimal>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<System.Threading.CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
            .Callback<int, decimal, IEnumerable<SalePaymentDto>, decimal, int?, bool, string?, System.Threading.CancellationToken, IReadOnlyList<ChangeLegRequestDto>?>(
                (_, _, payments, _, _, _, _, _, _) => completedPayments = payments.ToList())
            .ReturnsAsync(99);

        var localMethod = new PaymentMethodDto { Id = 10, Name = "Pago Móvil Bs.S", Currency = "VES", IsCash = false, IsActive = true };
        var usdMethod = new PaymentMethodDto { Id = 11, Name = "Zelle USD", Currency = "USD", IsCash = false, IsActive = true };
        var sale = new SaleDto { Id = 50, TotalUSD = 20m, AppliedRate = 700m, CustomerId = 1, CustomerName = "Maria Perez" };

        using var vm = new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto> { localMethod, usdMethod },
            salesService.Object,
            currentExchangeRate: 700m);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        await AwaitPreviewAsync(vm);

        // Local payment: 7000 Bs.S -> Amount == 0, AmountBsS == 7000, AmountLocal == 7000.
        vm.SelectedMethod = localMethod;
        vm.AmountBsSText = "7000.00";
        vm.AddPaymentCommand.Execute(null);
        await AwaitPreviewAsync(vm);

        // USD payment: $10.00 -> Amount == 10, AmountBsS == 0, AmountLocal == 0.
        vm.SelectedMethod = usdMethod;
        vm.AmountBsSText = "10.00";
        vm.AddPaymentCommand.Execute(null);
        await AwaitPreviewAsync(vm);

        Assert.Equal(2, vm.Payments.Count);
        Assert.Equal(0m, vm.Payments[0].Dto.Amount);
        Assert.Equal(7000m, vm.Payments[0].Dto.AmountBsS);
        Assert.Equal(7000m, vm.Payments[0].Dto.AmountLocal);
        Assert.Equal(10m, vm.Payments[0].AmountUsd);

        Assert.Equal(10m, vm.Payments[1].Dto.Amount);
        Assert.Equal(0m, vm.Payments[1].Dto.AmountBsS);
        Assert.Equal(0m, vm.Payments[1].Dto.AmountLocal);
        Assert.Equal(7000m, vm.Payments[1].AmountBsS);

        Assert.NotNull(previewPayments);
        Assert.Equal(2, previewPayments!.Count);
        Assert.Equal(0m, previewPayments[0].Amount);
        Assert.Equal(7000m, previewPayments[0].AmountBsS);
        Assert.Equal(10m, previewPayments[1].Amount);
        Assert.Equal(0m, previewPayments[1].AmountBsS);

        Assert.True(vm.CanFinalize);
        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.NotNull(completedPayments);
        Assert.Equal(0m, completedPayments![0].Amount);
        Assert.Equal(7000m, completedPayments[0].AmountBsS);
        Assert.Equal(10m, completedPayments[1].Amount);
        Assert.Equal(0m, completedPayments[1].AmountBsS);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"message":"La tasa de cambio 2000 fue rechazada."}""", "La tasa de cambio 2000 fue rechazada.")]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"detail":"Monto de pago inconsistente con la venta."}""", "Monto de pago inconsistente con la venta.")]
    public async Task Gate_PreviewHttp400Or422_ViaSalesService_DisplaysRealServerErrorMessage(
        HttpStatusCode statusCode,
        string responseJson,
        string expectedMessage)
    {
        var handler = new StubPreviewHandler(statusCode, responseJson);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:5000/") };
        var salesService = new SalesService(httpClient);

        var sale = new SaleDto { Id = 88, TotalUSD = 10m, AppliedRate = 700m, CustomerId = 1, CustomerName = "Maria Perez" };
        using var vm = new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto> { CashMethod },
            salesService,
            currentExchangeRate: 700m);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        await AwaitPreviewAsync(vm);

        Assert.False(vm.CanFinalize);
        Assert.False(vm.IsPreviewFresh);
        Assert.Equal(expectedMessage, vm.ValidationHelperMessage);
        Assert.DoesNotContain("Verifique la conexión", vm.ValidationHelperMessage, StringComparison.OrdinalIgnoreCase);

        await Assert.ThrowsAsync<CheckoutPreviewValidationException>(() =>
            salesService.GetCheckoutPreviewAsync(88, 700m, Array.Empty<SalePaymentDto>()));
    }

    private sealed class StubPreviewHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly string _body;

        public StubPreviewHandler(HttpStatusCode statusCode, string body)
        {
            _statusCode = statusCode;
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            });
        }
    }
}
