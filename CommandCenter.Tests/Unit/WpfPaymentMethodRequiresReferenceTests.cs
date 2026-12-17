using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

[Collection(CurrencyDisplayStateCollection.Name)]
public class WpfPaymentMethodRequiresReferenceTests
{
    private static PaymentMethodDto Method(
        int id,
        string name,
        bool isCash,
        bool requiresReference,
        bool allowsRefundPayout = false,
        string currency = "Bs.S") => new()
    {
        Id = id,
        Name = name,
        IsCash = isCash,
        RequiresReference = requiresReference,
        AllowsRefundPayout = allowsRefundPayout,
        Currency = currency,
        IsActive = true,
        DisplayOrder = id
    };

    [Theory]
    [InlineData("Pago Móvil", false, false)]
    [InlineData("Transferencia", false, false)]
    [InlineData("Punto de Venta", false, false)]
    [InlineData("Tarjeta (Punto de Venta)", true, true)]
    [InlineData("Efectivo", true, true)]
    [InlineData("", true, true)]
    [InlineData("", false, false)]
    public void CreditPaymentReferencePolicy_FollowsRequiresReferenceFlagOnly(
        string name,
        bool requiresReference,
        bool expected)
    {
        var method = new PaymentMethodDto { Name = name, RequiresReference = requiresReference };

        Assert.Equal(expected, CreditPaymentReferencePolicy.RequiresReference(method));
    }

    [Fact]
    public void CreditPaymentReferencePolicy_NullMethod_DoesNotRequireReference()
    {
        Assert.False(CreditPaymentReferencePolicy.RequiresReference(null));
        Assert.Null(CreditPaymentReferencePolicy.ValidationMessage(null, "12345"));
    }

    [Fact]
    public void Checkout_RequiredReference_BlocksBlankAndShort_AndSubmitsTrimmedReference()
    {
        var dialog = new Mock<IDialogService>();
        var required = Method(2, "Pago Móvil", isCash: false, requiresReference: true);
        var vm = CreateCheckout(new[] { required }, dialog: dialog);
        vm.SelectedMethod = required;
        vm.AmountBsSText = "1000";

        Assert.False(vm.AddPaymentCommand.CanExecute(null));
        Assert.Contains("Pago Móvil", vm.ReferenceValidationMessage);
        Assert.Contains("referencia", vm.ReferenceValidationMessage);

        vm.AddPaymentCommand.Execute(null);
        Assert.Empty(vm.Payments);
        dialog.Verify(
            d => d.ShowWarning(
                "Referencia Requerida",
                It.Is<string>(message => message.Contains("Pago Móvil") && message.Contains("requiere un número de referencia"))),
            Times.Once);

        vm.CurrentReference = "1234";
        Assert.False(vm.AddPaymentCommand.CanExecute(null));
        Assert.Contains("5", vm.ReferenceValidationMessage);

        vm.AddPaymentCommand.Execute(null);
        Assert.Empty(vm.Payments);
        dialog.Verify(
            d => d.ShowWarning(
                "Referencia Requerida",
                It.Is<string>(message => message.Contains("5"))),
            Times.Once);

        vm.CurrentReference = "  REF-123  ";
        Assert.True(vm.AddPaymentCommand.CanExecute(null));
        Assert.Null(vm.ReferenceValidationMessage);

        vm.AddPaymentCommand.Execute(null);

        var payment = Assert.Single(vm.Payments);
        Assert.Equal("REF-123", payment.Dto.ReferenceNumber);
        Assert.Equal(string.Empty, vm.CurrentReference);
    }

    [Fact]
    public void Checkout_OptionalElectronicMethod_AllowsBlank_AndPreservesTrimmedOptionalReference()
    {
        var required = Method(2, "Pago Móvil", isCash: false, requiresReference: false);
        var vm = CreateCheckout(new[] { required });
        vm.SelectedMethod = required;
        vm.AmountBsSText = "1000";

        Assert.True(vm.AddPaymentCommand.CanExecute(null));
        Assert.Null(vm.ReferenceValidationMessage);
        vm.AddPaymentCommand.Execute(null);
        Assert.Null(Assert.Single(vm.Payments).Dto.ReferenceNumber);

        vm.AmountBsSText = "1000";
        vm.CurrentReference = "  REF-9  ";
        vm.AddPaymentCommand.Execute(null);

        Assert.Equal(2, vm.Payments.Count);
        Assert.Equal("REF-9", vm.Payments[1].Dto.ReferenceNumber);
    }

    [Fact]
    public void Checkout_CashMethodWithRequiresReferenceTrue_BlocksBlankReference()
    {
        var dialog = new Mock<IDialogService>();
        var cash = Method(1, "Efectivo", isCash: true, requiresReference: true);
        var vm = CreateCheckout(new[] { cash }, dialog: dialog);
        vm.SelectedMethod = cash;
        vm.AmountBsSText = "1000";

        Assert.False(vm.AddPaymentCommand.CanExecute(null));
        Assert.Contains("Efectivo", vm.ReferenceValidationMessage);

        vm.AddPaymentCommand.Execute(null);
        Assert.Empty(vm.Payments);
        dialog.Verify(
            d => d.ShowWarning(
                "Referencia Requerida",
                It.Is<string>(message => message.Contains("Efectivo") && message.Contains("referencia"))),
            Times.Once);

        vm.CurrentReference = "12345";
        Assert.True(vm.AddPaymentCommand.CanExecute(null));
        vm.AddPaymentCommand.Execute(null);
        Assert.Single(vm.Payments);
    }

    [Fact]
    public void Checkout_MethodSwitch_ClearsStaleReferenceAndReevaluatesCommandState()
    {
        var required = Method(2, "Transferencia", isCash: false, requiresReference: true);
        var optional = Method(3, "Pago Móvil", isCash: false, requiresReference: false);
        var vm = CreateCheckout(new[] { required, optional });
        vm.SelectedMethod = required;
        vm.AmountBsSText = "1000";
        vm.CurrentReference = "REF-123";
        Assert.True(vm.AddPaymentCommand.CanExecute(null));

        vm.SelectedMethod = optional;
        Assert.Equal(string.Empty, vm.CurrentReference);
        Assert.Null(vm.ReferenceValidationMessage);
        Assert.True(vm.AddPaymentCommand.CanExecute(null));

        vm.CurrentReference = "OPT-1";
        vm.SelectedMethod = required;
        Assert.Equal(string.Empty, vm.CurrentReference);
        Assert.False(vm.AddPaymentCommand.CanExecute(null));
        Assert.Contains("Transferencia", vm.ReferenceValidationMessage);
    }

    [Fact]
    public async Task CreditPaymentDialog_RequiredReference_BlocksBlankAndShort_AndTrimsSubmittedReference()
    {
        var sales = new Mock<ISalesService>();
        CreditPaymentRequestClientDto? captured = null;
        sales.Setup(s => s.RegisterCreditPaymentAsync(It.IsAny<CreditPaymentRequestClientDto>(), It.IsAny<CancellationToken>()))
            .Callback<CreditPaymentRequestClientDto, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(new CreditPaymentResultClientDto { PaymentId = 1, CustomerId = 7, AmountUSD = 20m });

        var transfer = Method(2, "Transferencia", isCash: false, requiresReference: true);
        var vm = CreateCreditPayment(sales, new Mock<IDialogService>(), transfer);
        vm.SelectedMethod = transfer;
        vm.AmountText = "800";

        Assert.False(vm.CanConfirm);
        Assert.False(vm.ConfirmCommand.CanExecute(null));
        Assert.Contains("Transferencia", vm.ValidationMessage);
        Assert.Contains("referencia", vm.ValidationMessage);

        vm.Reference = "1234";
        Assert.False(vm.CanConfirm);
        Assert.Contains("5", vm.ValidationMessage);

        vm.Reference = "  REF-123  ";
        Assert.True(vm.CanConfirm);
        Assert.True(vm.ConfirmCommand.CanExecute(null));

        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal("REF-123", captured!.ReferenceNumber);
    }

    [Fact]
    public async Task CreditPaymentDialog_OptionalElectronicMethod_AllowsBlankReference()
    {
        var sales = new Mock<ISalesService>();
        CreditPaymentRequestClientDto? captured = null;
        sales.Setup(s => s.RegisterCreditPaymentAsync(It.IsAny<CreditPaymentRequestClientDto>(), It.IsAny<CancellationToken>()))
            .Callback<CreditPaymentRequestClientDto, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(new CreditPaymentResultClientDto { PaymentId = 2, CustomerId = 7, AmountUSD = 20m });

        var mobile = Method(3, "Pago Móvil", isCash: false, requiresReference: false);
        var vm = CreateCreditPayment(sales, new Mock<IDialogService>(), mobile);
        vm.SelectedMethod = mobile;
        vm.AmountText = "800";

        Assert.True(vm.CanConfirm);
        Assert.Null(vm.ValidationMessage);
        Assert.Contains("opcional", vm.ReferencePlaceholder);
        Assert.True(vm.CanAddCurrentMethodLine);

        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Null(captured!.ReferenceNumber);
    }

    [Fact]
    public void CreditPaymentDialog_CashMethodWithRequiresReferenceTrue_BlocksBlankReference()
    {
        var cash = Method(1, "Efectivo", isCash: true, requiresReference: true);
        var vm = CreateCreditPayment(new Mock<ISalesService>(), new Mock<IDialogService>(), cash);
        vm.SelectedMethod = cash;
        vm.AmountText = "800";

        Assert.False(vm.CanConfirm);
        Assert.False(vm.ConfirmCommand.CanExecute(null));
        Assert.Contains("Efectivo", vm.ValidationMessage);
        Assert.Contains("referencia", vm.ValidationMessage);

        vm.Reference = "12345";
        Assert.True(vm.CanConfirm);
    }

    [Fact]
    public void CreditPaymentDialog_MethodSwitch_ClearsReferenceAndUpdatesRequirementState()
    {
        var required = Method(2, "Transferencia", isCash: false, requiresReference: true);
        var optional = Method(3, "Pago Móvil", isCash: false, requiresReference: false);
        var vm = CreateCreditPayment(new Mock<ISalesService>(), new Mock<IDialogService>(), required, optional);
        vm.AmountText = "800";
        vm.SelectedMethod = required;
        vm.Reference = "REF-123";
        Assert.True(vm.CanConfirm);
        Assert.Contains("obligatorio", vm.ReferencePlaceholder);

        vm.SelectedMethod = optional;
        Assert.Equal(string.Empty, vm.Reference);
        Assert.True(vm.CanConfirm);
        Assert.Contains("opcional", vm.ReferencePlaceholder);
        Assert.Null(vm.ValidationMessage);

        vm.Reference = "OPT-1";
        vm.SelectedMethod = required;
        Assert.Equal(string.Empty, vm.Reference);
        Assert.False(vm.CanConfirm);
        Assert.Contains("obligatorio", vm.ReferencePlaceholder);
        Assert.Contains("Transferencia", vm.ValidationMessage);
    }

    [Fact]
    public async Task RegisterReturn_PayoutMethodSwitch_ClearsReferenceAndFlagDrivesRequirement()
    {
        var cashOptional = Method(1, "Efectivo", isCash: true, requiresReference: false, allowsRefundPayout: true);
        var transferRequired = Method(2, "Transferencia", isCash: false, requiresReference: true, allowsRefundPayout: true);
        var cashRequired = Method(3, "Efectivo con referencia", isCash: true, requiresReference: true, allowsRefundPayout: true);

        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync())
            .ReturnsAsync(new List<PaymentMethodDto> { cashOptional, transferRequired, cashRequired });

        using var vm = CreateReturn(payments);
        await vm.InitializeAsync();
        vm.Lines.Single().GoodConditionQtyText = "2";
        vm.SelectedResolution = vm.ResolutionOptions.Single(
            o => o.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund);
        await WaitForPreviewAsync(vm);

        Assert.Same(cashOptional, vm.SelectedPayoutMethod);
        Assert.False(vm.ShowRefundReferenceInput);
        Assert.True(vm.CanConfirm);

        vm.RefundReferenceNumber = "REF-123";
        vm.SelectedPayoutMethod = transferRequired;

        Assert.Equal(string.Empty, vm.RefundReferenceNumber);
        Assert.True(vm.ShowRefundReferenceInput);
        Assert.False(vm.CanConfirm);
        Assert.Contains("Transferencia", vm.ValidationMessage);
        Assert.Contains("referencia", vm.ValidationMessage);

        vm.RefundReferenceNumber = "1234";
        Assert.False(vm.CanConfirm);
        Assert.Contains("5", vm.ValidationMessage);

        vm.RefundReferenceNumber = "12345";
        Assert.True(vm.CanConfirm);

        vm.SelectedPayoutMethod = cashRequired;
        Assert.Equal(string.Empty, vm.RefundReferenceNumber);
        Assert.True(vm.ShowRefundReferenceInput);
        Assert.False(vm.CanConfirm);
        Assert.Contains("Efectivo con referencia", vm.ValidationMessage);

        vm.RefundReferenceNumber = "12345";
        Assert.True(vm.CanConfirm);
    }

    [Fact]
    public async Task RegisterReturn_RequiredReference_IsTrimmedOnSubmit()
    {
        var transferRequired = Method(2, "Transferencia", isCash: false, requiresReference: true, allowsRefundPayout: true);
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync())
            .ReturnsAsync(new List<PaymentMethodDto> { transferRequired });

        var returns = CreateReturnService();
        CreateSalesReturnRequest? captured = null;
        returns.Setup(r => r.ExecuteReturnAsync(
                11,
                It.IsAny<CreateSalesReturnRequest>(),
                It.IsAny<string?>(),
                It.IsAny<SalesReturnClaimClientContext?>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, CreateSalesReturnRequest, string?, SalesReturnClaimClientContext?, CancellationToken>(
                (_, request, _, _, _) => captured = request)
            .ReturnsAsync(new SalesReturnResultDto
            {
                Id = 55,
                ReturnNumber = "DEV-00055",
                OriginalOrderId = 11,
                ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
                TotalReturnedBsS = 4000m,
                TotalReturnedUsd = 100m
            });

        using var vm = new RegisterReturnViewModel(
            11,
            returns.Object,
            new Mock<IDialogService>().Object,
            new UserSession(),
            claimContext: null,
            paymentService: payments.Object);
        await vm.InitializeAsync();
        vm.Lines.Single().GoodConditionQtyText = "2";
        vm.SelectedResolution = vm.ResolutionOptions.Single(
            o => o.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund);
        vm.RefundReferenceNumber = "12345";
        await WaitForPreviewAsync(vm);
        vm.RefundReferenceNumber = "  REF-123  ";

        Assert.True(vm.CanConfirm);
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal("REF-123", captured!.RefundReferenceNumber);
    }

    [Fact]
    public async Task RegisterCustomerAdvance_FlagDrivesRequirement_MethodSwitchClearsReference_AndTrimsOnSubmit()
    {
        var sales = new Mock<ISalesService>();
        var required = Method(2, "Transferencia", isCash: false, requiresReference: true);
        var optional = Method(3, "Pago Móvil", isCash: false, requiresReference: false);
        var cashRequired = Method(4, "Efectivo", isCash: true, requiresReference: true);
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync())
            .ReturnsAsync(new List<PaymentMethodDto> { required, optional, cashRequired });

        var credit = new Mock<ICustomerCreditClientService>();
        credit.Setup(c => c.GetCustomerBalancesAsync(8, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerCreditBalancesDto
            {
                CustomerId = 8,
                IsEligible = true,
                IsDual = true,
                BalanceUsd = 10m,
                BalanceLocal = 100m
            });
        RegisterCustomerAdvanceRequest? captured = null;
        credit.Setup(c => c.RegisterAdvanceAsync(It.IsAny<RegisterCustomerAdvanceRequest>(), It.IsAny<CancellationToken>()))
            .Callback<RegisterCustomerAdvanceRequest, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(new RegisterCustomerAdvanceResultDto
            {
                Lot = new CustomerCreditLotDto { Id = 1, ReceiptNumber = "ANT-00001" }
            });

        using var vm = new RegisterCustomerAdvanceViewModel(
            sales.Object,
            payments.Object,
            credit.Object,
            new Mock<IDialogService>().Object,
            new CustomerDto { Id = 8, Name = "Ana", CedulaOrRif = "V-1", IsActive = true });
        await vm.InitializeAsync();
        Assert.Same(required, vm.SelectedMethod);
        vm.AmountText = "25";

        Assert.True(vm.RequiresReference);
        Assert.Equal("Obligatorio", vm.ReferenceRequirementBadge);
        Assert.False(vm.CanConfirm);
        Assert.False(vm.ConfirmCommand.CanExecute(null));
        Assert.Contains("Transferencia", vm.ValidationMessage);
        Assert.Contains("referencia", vm.ValidationMessage);

        vm.PaymentReference = "1234";
        Assert.False(vm.CanConfirm);
        Assert.Contains("5", vm.ValidationMessage);

        vm.PaymentReference = "  REF-25  ";
        Assert.True(vm.CanConfirm);
        Assert.True(vm.ConfirmCommand.CanExecute(null));

        vm.SelectedMethod = optional;
        Assert.Equal(string.Empty, vm.PaymentReference);
        Assert.False(vm.RequiresReference);
        Assert.Equal("Opcional", vm.ReferenceRequirementBadge);
        Assert.Contains("opcional", vm.ReferencePlaceholder);
        Assert.True(vm.CanConfirm);

        vm.PaymentReference = "OPT-1";
        vm.SelectedMethod = cashRequired;
        Assert.Equal(string.Empty, vm.PaymentReference);
        Assert.True(vm.RequiresReference);
        Assert.Equal("Obligatorio", vm.ReferenceRequirementBadge);
        Assert.False(vm.CanConfirm);
        Assert.Contains("Efectivo", vm.ValidationMessage);

        vm.PaymentReference = "EFECT-1";
        Assert.True(vm.CanConfirm);

        vm.SelectedMethod = required;
        Assert.Equal(string.Empty, vm.PaymentReference);
        Assert.True(vm.RequiresReference);
        Assert.Equal("Obligatorio", vm.ReferenceRequirementBadge);
        Assert.False(vm.CanConfirm);

        vm.PaymentReference = "  REF-25  ";
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal("REF-25", captured!.PaymentReference);
    }

    [Fact]
    public async Task CashDrawerService_ProcessCashAdvance_SurfacesSpanishBackendDetail()
    {
        const string detail = "El método de pago 'Transferencia' requiere un número de referencia.";
        var handler = new StubHandler(HttpStatusCode.BadRequest, $"{{\"detail\":\"{detail}\"}}");
        var service = new CashDrawerService(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.ProcessCashAdvanceAsync(5, 100m, 2, "Transferencia", true, 36.5m));

        Assert.Equal(detail, ex.Message);
    }

    [Fact]
    public async Task CashDrawerService_AddTransaction_SurfacesSpanishBackendDetail()
    {
        const string detail = "No se pudo registrar el movimiento: sesión cerrada.";
        var handler = new StubHandler(HttpStatusCode.UnprocessableEntity, $"{{\"message\":\"{detail}\"}}");
        var service = new CashDrawerService(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.AddTransactionAsync(5, 10m, CashTransactionType.Income, CashTransactionSource.CashIn, "Ingreso", 36.5m));

        Assert.Equal(detail, ex.Message);
    }

    [Fact]
    public async Task CashRefundAdvance_FlagDrivesReference_ResetsOnSwitch_AndTrimsSubmittedReference()
    {
        var localOptional = Method(1, "Efectivo", isCash: true, requiresReference: false);
        var localRequired = Method(2, "Efectivo Especial", isCash: true, requiresReference: true);
        var usdOptional = Method(3, "Efectivo USD", isCash: true, requiresReference: false, currency: "USD");
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync())
            .ReturnsAsync(new List<PaymentMethodDto> { localOptional, localRequired, usdOptional });

        var credit = new Mock<ICustomerCreditClientService>();
        RefundCustomerAdvanceRequest? captured = null;
        credit.Setup(c => c.RefundAdvanceCashAsync(
                8,
                It.IsAny<RefundCustomerAdvanceRequest>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, RefundCustomerAdvanceRequest, string?, CancellationToken>((_, request, _, _) => captured = request)
            .ReturnsAsync(new RefundCustomerAdvanceResultDto
            {
                CustomerId = 8,
                Currency = "VES",
                CurrencyDisplay = "Bs.S",
                RefundedAmount = 100m,
                AuthorizedByAdminId = 1,
                AuthorizedByAdminName = "Admin"
            });

        var vm = new CashRefundAdvanceViewModel(
            credit.Object,
            payments.Object,
            new Mock<IDialogService>().Object,
            new UserSession(),
            RefundDetail());
        await vm.InitializeAsync();
        vm.AmountText = "100";
        vm.Reason = "Devolución solicitada";

        Assert.Same(localOptional, vm.SelectedCashMethod);
        Assert.False(vm.RequiresReference);
        Assert.Contains("opcional", vm.ReferenceLabel);
        Assert.True(vm.CanConfirm);

        vm.SelectedCashMethod = localRequired;
        Assert.Equal(string.Empty, vm.Reference);
        Assert.True(vm.RequiresReference);
        Assert.False(vm.CanConfirm);
        Assert.False(vm.ConfirmCommand.CanExecute(null));
        Assert.Contains("Efectivo Especial", vm.ValidationMessage);
        Assert.Contains("Efectivo Especial", vm.ReferenceValidationMessage);

        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.Contains("Efectivo Especial", vm.ErrorMessage);

        vm.Reference = "1234";
        Assert.False(vm.CanConfirm);
        Assert.Contains("5", vm.ValidationMessage);
        Assert.Null(vm.ErrorMessage);

        vm.Reference = "  REF-123  ";
        Assert.True(vm.CanConfirm);
        Assert.True(vm.ConfirmCommand.CanExecute(null));
        Assert.Equal("REF-123", vm.ReferenceNumber);

        var usdChoice = vm.CurrencyOptions.Single(choice => choice.IsPrimaryPocket);
        vm.SelectedCurrency = usdChoice;
        Assert.Equal(string.Empty, vm.Reference);
        Assert.False(vm.RequiresReference);
        Assert.Null(vm.ErrorMessage);

        vm.SelectedCurrency = vm.CurrencyOptions.Single(choice => !choice.IsPrimaryPocket);
        vm.SelectedCashMethod = localRequired;
        vm.Reference = "  REF-123  ";
        Assert.True(vm.CanConfirm);

        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal("REF-123", captured!.ReferenceNumber);
    }

    [Fact]
    public async Task CashRefundAdvance_ReferenceChangesIdempotencySignature_AndOptionalTrimmedReferenceIsPreserved()
    {
        var optional = Method(1, "Efectivo", isCash: true, requiresReference: false);
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync())
            .ReturnsAsync(new List<PaymentMethodDto> { optional });

        var requests = new List<RefundCustomerAdvanceRequest>();
        var credit = new Mock<ICustomerCreditClientService>();
        credit.Setup(c => c.RefundAdvanceCashAsync(
                8,
                It.IsAny<RefundCustomerAdvanceRequest>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns((int customerId, RefundCustomerAdvanceRequest request, string? token, CancellationToken cancellationToken) =>
            {
                requests.Add(request);
                if (requests.Count == 1)
                {
                    throw new HttpRequestException("network");
                }

                return Task.FromResult(new RefundCustomerAdvanceResultDto
                {
                    CustomerId = customerId,
                    Currency = "VES",
                    CurrencyDisplay = "Bs.S",
                    RefundedAmount = request.Amount,
                    AuthorizedByAdminId = 1,
                    AuthorizedByAdminName = "Admin"
                });
            });

        var vm = new CashRefundAdvanceViewModel(
            credit.Object,
            payments.Object,
            new Mock<IDialogService>().Object,
            new UserSession(),
            RefundDetail());
        await vm.InitializeAsync();
        vm.AmountText = "100";
        vm.Reason = "Devolución solicitada";
        vm.Reference = "  REF-A1  ";

        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorMessage);

        vm.Reference = "  REF-B2  ";
        Assert.Null(vm.ErrorMessage);
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.Equal(2, requests.Count);
        Assert.Equal("REF-A1", requests[0].ReferenceNumber);
        Assert.Equal("REF-B2", requests[1].ReferenceNumber);
        Assert.NotEqual(requests[0].IdempotencyKey, requests[1].IdempotencyKey);
    }

    [Fact]
    public async Task CashAdvanceRegister_ReceiverAndDispensedMethodsDriveReference_AndClearOnSwitch()
    {
        var receiverOptional = Method(4, "Pago Móvil", isCash: false, requiresReference: false);
        var receiverRequired = Method(5, "Transferencia", isCash: false, requiresReference: true);
        var dispensedRequired = Method(1, "Caja Especial", isCash: true, requiresReference: true);
        var dispensedOptional = Method(2, "Efectivo", isCash: true, requiresReference: false);
        var drawer = new Mock<ICashDrawerService>();
        drawer.Setup(d => d.GetAdvanceCommissionAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(5m);
        var physicalMethods = new[]
        {
            new PhysicalMethodBalanceClientDto
            {
                PaymentMethodId = 1,
                Name = "Caja Especial",
                CurrencyCode = "VES",
                CurrencySymbol = "Bs.S",
                CurrentBalance = 5000m,
                IsActive = true,
                CanDispense = true
            },
            new PhysicalMethodBalanceClientDto
            {
                PaymentMethodId = 2,
                Name = "Efectivo",
                CurrencyCode = "VES",
                CurrencySymbol = "Bs.S",
                CurrentBalance = 5000m,
                IsActive = true,
                CanDispense = true
            }
        };

        var vm = new CashAdvanceRegisterViewModel(
            new List<PaymentMethodDto> { receiverOptional, receiverRequired, dispensedRequired, dispensedOptional },
            availableCashLocal: 10000m,
            exchangeRate: 50m,
            cashDrawer: drawer.Object,
            physicalCashMethods: physicalMethods);

        Assert.Same(receiverOptional, vm.SelectedPaymentMethod);
        Assert.Same(physicalMethods[0], vm.SelectedDispensedCashMethod);
        Assert.True(vm.RequiresReference);
        Assert.Equal("Caja Especial", vm.ReferenceRequiringMethod?.Name);

        vm.RequestedAmountBsS = 100m;
        await vm.RefreshCommissionAsync();

        Assert.False(vm.CanConfirm);
        Assert.Contains("Caja Especial", vm.ErrorMessage);
        Assert.Contains("Caja Especial", vm.ReferenceValidationMessage);

        vm.Reference = "1234";
        Assert.False(vm.CanConfirm);
        Assert.Contains("5", vm.ErrorMessage);
        Assert.Contains("5", vm.ReferenceValidationMessage);

        vm.Reference = "  REF-123  ";
        Assert.Null(vm.ReferenceValidationMessage);
        Assert.Equal(string.Empty, vm.ErrorMessage);
        Assert.True(vm.CanConfirm);
        Assert.Equal("REF-123", vm.ReferenceNumber);

        vm.SelectedDispensedCashMethod = physicalMethods[1];
        Assert.Equal(string.Empty, vm.Reference);
        Assert.False(vm.RequiresReference);
        Assert.Null(vm.ReferenceValidationMessage);
        Assert.Equal(string.Empty, vm.ErrorMessage);
        Assert.True(vm.CanConfirm);

        vm.SelectedPaymentMethod = receiverRequired;
        Assert.Equal(string.Empty, vm.Reference);
        Assert.True(vm.RequiresReference);
        Assert.Equal("Transferencia", vm.ReferenceRequiringMethod?.Name);
        Assert.False(vm.CanConfirm);
        Assert.Contains("Transferencia", vm.ErrorMessage);
        Assert.Contains("Transferencia", vm.ReferenceValidationMessage);

        vm.Reference = "  REF-9  ";
        Assert.True(vm.CanConfirm);
        vm.ConfirmCommand.Execute(null);
        Assert.True(vm.DialogResult);
        Assert.Equal("REF-9", vm.Reference);
        Assert.Equal("REF-9", vm.ReferenceNumber);
    }

    [Fact]
    public async Task CashDrawerService_ProcessCashAdvance_SendsTrimmedReference_AndIncludesItInIdempotencySignature()
    {
        var handler = new RecordingHandler(HttpStatusCode.InternalServerError, "{}");
        var service = new CashDrawerService(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.ProcessCashAdvanceAsync(5, 100m, 4, "Pago Móvil", true, 36.5m, 1, 100m, 4, "  REF-123  "));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.ProcessCashAdvanceAsync(5, 100m, 4, "Pago Móvil", true, 36.5m, 1, 100m, 4, "  REF-123  "));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.ProcessCashAdvanceAsync(5, 100m, 4, "Pago Móvil", true, 36.5m, 1, 100m, 4, "  REF-456  "));

        Assert.Equal(3, handler.Bodies.Count);
        Assert.Contains("ReferenceNumber", handler.Bodies[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("REF-123", handler.Bodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("  REF-123  ", handler.Bodies[0], StringComparison.Ordinal);
        Assert.Equal(handler.IdempotencyKeys[0], handler.IdempotencyKeys[1]);
        Assert.NotEqual(handler.IdempotencyKeys[1], handler.IdempotencyKeys[2]);
    }

    [Fact]
    public async Task CashDrawerService_AddTransaction_SendsPaymentMethodAndTrimmedReference_AndIncludesThemInSignature()
    {
        var handler = new RecordingHandler(HttpStatusCode.InternalServerError, "{}");
        var service = new CashDrawerService(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.AddTransactionAsync(5, 100m, CashTransactionType.Income, CashTransactionSource.CashIn, "Ingreso", 36.5m, 7, "  REF-123  "));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.AddTransactionAsync(5, 100m, CashTransactionType.Income, CashTransactionSource.CashIn, "Ingreso", 36.5m, 7, "  REF-123  "));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.AddTransactionAsync(5, 100m, CashTransactionType.Income, CashTransactionSource.CashIn, "Ingreso", 36.5m, 7, "  REF-456  "));

        Assert.Equal(3, handler.Bodies.Count);
        Assert.Contains("PaymentMethodId", handler.Bodies[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("7", handler.Bodies[0], StringComparison.Ordinal);
        Assert.Contains("ReferenceNumber", handler.Bodies[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("REF-123", handler.Bodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("  REF-123  ", handler.Bodies[0], StringComparison.Ordinal);
        Assert.Equal(handler.IdempotencyKeys[0], handler.IdempotencyKeys[1]);
        Assert.NotEqual(handler.IdempotencyKeys[1], handler.IdempotencyKeys[2]);
    }

    [Fact]
    public async Task CashDrawer_ProcessCashIn_ResolvesDefaultPhysicalMethod_AndSendsTrimmedReference()
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            EnsureDualVesProfile();
            var paymentMethods = new List<PaymentMethodDto>
            {
                Method(9, "Punto de Venta", isCash: false, requiresReference: true, currency: "VES"),
                Method(1, "Efectivo Especial", isCash: true, requiresReference: true, currency: "VES"),
                Method(2, "Efectivo", isCash: true, requiresReference: false, currency: "VES"),
                Method(3, "Efectivo USD", isCash: true, requiresReference: false, currency: "USD")
            };
            var harness = CreateCashDrawerHarness(paymentMethods);
            string? capturedName = null;
            bool? capturedRequires = null;
            int? capturedMethodId = null;
            harness.Dialog
                .Setup(d => d.ShowCashTransactionDialogAsync(
                    "Cash In (Add Funds)",
                    It.IsAny<string?>(),
                    It.IsAny<bool>(),
                    It.IsAny<int?>()))
                .Callback<string, string?, bool, int?>((_, name, requires, methodId) =>
                {
                    capturedName = name;
                    capturedRequires = requires;
                    capturedMethodId = methodId;
                })
                .ReturnsAsync(new CashTransactionDialogResult(true, 100m, "Reposición", "  REF-123  ", 1));

            int? sentMethodId = null;
            string? sentReference = null;
            harness.Cash
                .Setup(c => c.AddTransactionAsync(
                    1,
                    100m,
                    CashTransactionType.Income,
                    CashTransactionSource.CashIn,
                    It.Is<string>(description => description.StartsWith("Reposición - ", StringComparison.Ordinal)),
                    50m,
                    It.IsAny<int?>(),
                    It.IsAny<string?>()))
                .Callback<int, decimal, CashTransactionType, CashTransactionSource, string, decimal, int?, string?>(
                    (_, _, _, _, _, _, methodId, reference) =>
                    {
                        sentMethodId = methodId;
                        sentReference = reference;
                    })
                .ReturnsAsync(new CashTransactionDto { Id = 1 });

            using var vm = harness.CreateViewModel();
            await vm.LoadSessionAsync();
            await vm.ProcessCashInCommand.ExecuteAsync(null);

            Assert.Equal("Efectivo Especial", capturedName);
            Assert.True(capturedRequires == true);
            Assert.Equal(1, capturedMethodId ?? -1);
            Assert.Equal(1, sentMethodId ?? -1);
            Assert.Equal("REF-123", sentReference);
            harness.Dialog.Verify(d => d.ShowError(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }

    [Fact]
    public async Task CashDrawer_ProcessCashIn_RequiredReferenceBlankFromDialog_IsBlocked()
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            EnsureDualVesProfile();
            var harness = CreateCashDrawerHarness(new List<PaymentMethodDto>
            {
                Method(1, "Efectivo Especial", isCash: true, requiresReference: true, currency: "VES")
            });
            harness.Dialog
                .Setup(d => d.ShowCashTransactionDialogAsync(
                    "Cash In (Add Funds)",
                    It.IsAny<string?>(),
                    It.IsAny<bool>(),
                    It.IsAny<int?>()))
                .ReturnsAsync(new CashTransactionDialogResult(true, 100m, "Reposición", "   ", 1));

            using var vm = harness.CreateViewModel();
            await vm.LoadSessionAsync();
            await vm.ProcessCashInCommand.ExecuteAsync(null);

            harness.Dialog.Verify(
                d => d.ShowWarning(
                    "Referencia Requerida",
                    It.Is<string>(message => message.Contains("Efectivo Especial") && message.Contains("referencia"))),
                Times.Once);
            harness.Cash.Verify(
                c => c.AddTransactionAsync(
                    It.IsAny<int>(),
                    It.IsAny<decimal>(),
                    It.IsAny<CashTransactionType>(),
                    It.IsAny<CashTransactionSource>(),
                    It.IsAny<string>(),
                    It.IsAny<decimal>(),
                    It.IsAny<int?>(),
                    It.IsAny<string?>()),
                Times.Never);
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }

    [Fact]
    public async Task CashDrawer_ProcessCashOut_OptionalDefaultMethod_AllowsBlankReference()
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            EnsureDualVesProfile();
            var harness = CreateCashDrawerHarness(new List<PaymentMethodDto>
            {
                Method(2, "Efectivo", isCash: true, requiresReference: false, currency: "VES")
            });
            harness.Dialog
                .Setup(d => d.ShowCashTransactionDialogAsync(
                    "Cash Out (Withdraw Funds)",
                    It.IsAny<string?>(),
                    It.IsAny<bool>(),
                    It.IsAny<int?>()))
                .ReturnsAsync(new CashTransactionDialogResult(true, 100m, "Retiro", null, 2));

            int? sentMethodId = null;
            string? sentReference = "unset";
            harness.Cash
                .Setup(c => c.AddTransactionAsync(
                    1,
                    100m,
                    CashTransactionType.Expense,
                    CashTransactionSource.CashOut,
                    It.Is<string>(description => description.StartsWith("Retiro - ", StringComparison.Ordinal)),
                    50m,
                    It.IsAny<int?>(),
                    It.IsAny<string?>()))
                .Callback<int, decimal, CashTransactionType, CashTransactionSource, string, decimal, int?, string?>(
                    (_, _, _, _, _, _, methodId, reference) =>
                    {
                        sentMethodId = methodId;
                        sentReference = reference;
                    })
                .ReturnsAsync(new CashTransactionDto { Id = 2 });

            using var vm = harness.CreateViewModel();
            await vm.LoadSessionAsync();
            await vm.ProcessCashOutCommand.ExecuteAsync(null);

            Assert.Equal(2, sentMethodId ?? -1);
            Assert.Null(sentReference);
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }

    [Fact]
    public async Task PettyCash_RequiresReferenceFromDefaultPhysicalMethod_AndTrimsSubmittedReference()
    {
        var localRequired = Method(1, "Efectivo Especial", isCash: true, requiresReference: true, currency: "VES");
        var usdOptional = Method(2, "Efectivo USD", isCash: true, requiresReference: false, currency: "USD");
        var cash = new Mock<ICashDrawerService>();
        PettyCashExpenseClientRequest? captured = null;
        cash.Setup(c => c.RegisterPettyCashExpenseAsync(
                It.IsAny<PettyCashExpenseClientRequest>(),
                null,
                It.IsAny<CancellationToken>()))
            .Callback<PettyCashExpenseClientRequest, string?, CancellationToken>((request, _, _) => captured = request)
            .ReturnsAsync(new PettyCashExpenseClientDto
            {
                Id = 1,
                VoucherNumber = 1,
                SessionId = 3,
                Currency = PettyCashCurrencyClient.BsS,
                Category = PettyCashCategoryClient.MantenimientoReparaciones,
                AmountBsS = 100m,
                AmountUsd = 2m,
                HistoricalRate = 50m,
                Concept = "Compra",
                Beneficiary = "Proveedor",
                ReferenceNumber = "REF-123",
                Status = PettyCashStatusClient.Active
            });

        using var vm = new PettyCashExpenseDialogViewModel(
            cash.Object,
            new Mock<IDialogService>().Object,
            sessionId: 3,
            exchangeRate: 50m,
            activePaymentMethods: new[] { localRequired, usdOptional });
        FillValidPettyCashFields(vm);

        Assert.True(vm.RequiresReference);
        Assert.Equal("Efectivo Especial", vm.ReferencePaymentMethod?.Name);
        Assert.Contains("*", vm.ReferenceLabel);
        Assert.Contains("Efectivo Especial", vm.ReferenceValidationMessage);
        Assert.False(vm.CanConfirm);

        vm.ReferenceNumber = "1234";
        Assert.False(vm.CanConfirm);
        Assert.Contains("5", vm.ReferenceValidationMessage);
        Assert.Contains("Efectivo Especial", vm.ReferenceValidationMessage);

        vm.ReferenceNumber = "  REF-123  ";
        Assert.True(vm.CanConfirm);
        Assert.True(vm.ConfirmCommand.CanExecute(null));
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal("REF-123", captured!.ReferenceNumber);
    }

    [Fact]
    public async Task PettyCash_CurrencySwitch_ClearsReferenceAndAllowsOptionalBlankOrTrimmedReference()
    {
        var localRequired = Method(1, "Efectivo Especial", isCash: true, requiresReference: true, currency: "VES");
        var usdOptional = Method(2, "Efectivo USD", isCash: true, requiresReference: false, currency: "USD");
        var cash = new Mock<ICashDrawerService>();
        PettyCashExpenseClientRequest? captured = null;
        cash.Setup(c => c.RegisterPettyCashExpenseAsync(
                It.IsAny<PettyCashExpenseClientRequest>(),
                null,
                It.IsAny<CancellationToken>()))
            .Callback<PettyCashExpenseClientRequest, string?, CancellationToken>((request, _, _) => captured = request)
            .ReturnsAsync(new PettyCashExpenseClientDto
            {
                Id = 1,
                VoucherNumber = 1,
                SessionId = 3,
                Currency = PettyCashCurrencyClient.Usd,
                Category = PettyCashCategoryClient.MantenimientoReparaciones,
                AmountBsS = 100m,
                AmountUsd = 2m,
                HistoricalRate = 50m,
                Concept = "Compra",
                Beneficiary = "Proveedor",
                ReferenceNumber = "US-1",
                Status = PettyCashStatusClient.Active
            });

        using var vm = new PettyCashExpenseDialogViewModel(
            cash.Object,
            new Mock<IDialogService>().Object,
            sessionId: 3,
            exchangeRate: 50m,
            activePaymentMethods: new[] { localRequired, usdOptional });
        FillValidPettyCashFields(vm);
        vm.ReferenceNumber = "LOCAL-1";
        Assert.True(vm.RequiresReference);

        vm.SelectedCurrency = vm.CurrencyOptions.Single(option => option.Value == PettyCashCurrencyClient.Usd);

        Assert.Equal(string.Empty, vm.ReferenceNumber);
        Assert.False(vm.RequiresReference);
        Assert.Contains("opcional", vm.ReferenceLabel);
        Assert.Null(vm.ReferenceValidationMessage);
        Assert.True(vm.CanConfirm);

        vm.ReferenceNumber = "  US-1  ";
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal("US-1", captured!.ReferenceNumber);
    }

    [Fact]
    public async Task CashDrawer_RegisterPettyCash_PassesActiveMethodsToDialogViewModel()
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            EnsureDualVesProfile();
            var required = Method(1, "Efectivo Especial", isCash: true, requiresReference: true, currency: "VES");
            var harness = CreateCashDrawerHarness(new List<PaymentMethodDto> { required });
            PettyCashExpenseDialogViewModel? capturedVm = null;
            harness.Dialog
                .Setup(d => d.ShowPettyCashExpenseDialogAsync(It.IsAny<PettyCashExpenseDialogViewModel>()))
                .Callback<PettyCashExpenseDialogViewModel>(viewModel => capturedVm = viewModel)
                .ReturnsAsync((PettyCashExpenseClientDto?)null);
            harness.Cash
                .Setup(c => c.GetPettyCashExpensesAsync(1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<PettyCashExpenseClientDto>());
            harness.Cash
                .Setup(c => c.GetPhysicalBalancesAsync(1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PettyCashPhysicalBalancesClientDto());

            using var vm = harness.CreateViewModel();
            await vm.LoadSessionAsync();
            await vm.RegisterPettyCashExpenseCommand.ExecuteAsync(null);

            Assert.NotNull(capturedVm);
            Assert.True(capturedVm!.RequiresReference);
            Assert.Equal("Efectivo Especial", capturedVm.ReferencePaymentMethod?.Name);
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }

    private static CustomerCreditDetailDto RefundDetail() => new()
    {
        CustomerId = 8,
        CustomerName = "Ana Pérez",
        CedulaOrRif = "V-12345678",
        IsDual = true,
        LocalCurrencyCode = "VES",
        LocalCurrencySymbol = "Bs.S",
        PrimaryCurrencyCode = "USD",
        PrimaryCurrencySymbol = "$",
        BalanceLocal = 1000m,
        BalanceUsd = 10m
    };

    private static void FillValidPettyCashFields(PettyCashExpenseDialogViewModel vm)
    {
        vm.AmountText = "2";
        vm.SelectedCategory = vm.CategoryOptions.Single(option => option.Value == PettyCashCategoryClient.MantenimientoReparaciones);
        vm.Concept = "Compra";
        vm.Beneficiary = "Proveedor";
    }

    private static void EnsureDualVesProfile() => CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
    {
        Mode = MonetaryMode.Dual,
        PrimaryCurrencyCode = "USD",
        PrimaryCurrencySymbol = "$",
        SecondaryCurrencyCode = "VES",
        SecondaryCurrencySymbol = "Bs.S",
        IsConfigured = true
    });

    private sealed class CashDrawerHarness
    {
        public Mock<ICashDrawerService> Cash { get; } = new();
        public Mock<IExchangeRateService> Rate { get; } = new();
        public Mock<IDialogService> Dialog { get; } = new();
        public Mock<IPaymentService> Payments { get; } = new();
        public UserSession Session { get; } = new();

        public CashDrawerHarness(List<PaymentMethodDto>? methods = null)
        {
            Cash.Setup(c => c.GetActiveSessionAsync()).ReturnsAsync(new CashDrawerSessionDto
            {
                Id = 1,
                Status = CashDrawerStatus.Open,
                Transactions = new List<CashTransactionDto>()
            });
            Cash.Setup(c => c.GetHistoryAsync(It.IsAny<int>())).ReturnsAsync(new List<CashTransactionDto>());
            Cash.Setup(c => c.GetCurrentBalanceLocalAsync(It.IsAny<int>())).ReturnsAsync(500m);
            Cash.Setup(c => c.GetPhysicalMethodBalancesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<PhysicalMethodBalanceClientDto>());
            Rate.SetupGet(r => r.CurrentRate).Returns(50m);
            Payments.Setup(p => p.GetActiveMethodsAsync())
                .ReturnsAsync(methods ?? new List<PaymentMethodDto>());
            Session.SetUser(new UserDto { Id = 1, Name = "Admin", Cedula = "V-1", Role = UserRole.Admin }, "token");
        }

        public CashDrawerViewModel CreateViewModel()
        {
            var vm = new CashDrawerViewModel(Cash.Object, Rate.Object, Dialog.Object, Payments.Object, Session);
            WeakReferenceMessenger.Default.UnregisterAll(vm);
            return vm;
        }
    }

    private static CashDrawerHarness CreateCashDrawerHarness(List<PaymentMethodDto> paymentMethods)
        => new(paymentMethods);

    private static CheckoutViewModel CreateCheckout(
        PaymentMethodDto[] methods,
        Mock<ISalesService>? sales = null,
        Mock<IDialogService>? dialog = null)
    {
        var sale = new SaleDto
        {
            Id = 1,
            Status = "Pending",
            TotalUSD = 100m,
            TotalBsS = 5000m,
            AppliedRate = 50m,
            CustomerId = 1,
            CustomerName = "Ana Pérez",
            CustomerCedula = "V-12345678"
        };
        sales ??= new Mock<ISalesService>();
        sales.Setup(s => s.GetCheckoutPreviewAsync(
                It.IsAny<int>(),
                It.IsAny<decimal>(),
                It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync(new CheckoutPreviewClientDto
            {
                TotalUSD = 100m,
                TotalBsS = 5000m,
                RemainingBalanceUSD = 100m,
                RemainingBalanceBsS = 5000m,
                IsFullyPaid = false
            });

        var vm = new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto>(methods),
            sales.Object,
            currentExchangeRate: 50m,
            dialogService: dialog?.Object);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        return vm;
    }

    private static CreditReceivableClientItemDto Row(int id, decimal balance) => new()
    {
        ReceivableId = id,
        CustomerId = 7,
        CustomerName = "Ana Pérez",
        CustomerCedulaOrRif = "V-12345678",
        SaleId = 100 + id,
        InvoiceNumber = 200 + id,
        OriginalUSD = balance,
        BalanceUSD = balance,
        BalanceTodayBsS = balance * 40m,
        DueDateUtc = DateTime.UtcNow.AddDays(10),
        Status = "Vigente"
    };

    private static CreditPaymentDialogViewModel CreateCreditPayment(
        Mock<ISalesService> sales,
        Mock<IDialogService> dialog,
        params PaymentMethodDto[] methods) => new(
            sales.Object,
            dialog.Object,
            7,
            "Ana Pérez",
            new[] { Row(1, 100m) },
            methods,
            40m,
            "V-12345678");

    private static ReturnableSaleDto FullyPaidSale() => new()
    {
        SaleId = 11,
        InvoiceNumber = 21,
        CustomerId = 7,
        CustomerName = "Ana Pérez",
        CustomerCedula = "V-12345678",
        IsGeneralCustomer = false,
        HasOpenReceivable = false,
        HadCreditReceivable = false,
        CanRefundMoney = true,
        OpenDebtUsd = 0m,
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

    private static Mock<ISalesReturnClientService> CreateReturnService()
    {
        var returns = new Mock<ISalesReturnClientService>();
        returns.Setup(r => r.GetReturnableSaleAsync(11, It.IsAny<CancellationToken>()))
            .ReturnsAsync(FullyPaidSale());
        returns.Setup(r => r.PreviewReturnAsync(11, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, PreviewSalesReturnRequest request, CancellationToken _) => new SalesReturnPreviewDto
            {
                OriginalSaleId = 11,
                OriginalExchangeRate = 40m,
                TotalReturnedBsS = 4000m,
                TotalReturnedUsd = 100m,
                AvailableCreditBsS = 4000m,
                AvailableCreditUsd = 100m,
                EligibleCashRefundUsd = request.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund ? 100m : 0m,
                EligibleCashRefundBsS = request.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund ? 4000m : 0m
            });
        return returns;
    }

    private static RegisterReturnViewModel CreateReturn(Mock<IPaymentService> payments) => new(
        11,
        CreateReturnService().Object,
        new Mock<IDialogService>().Object,
        new UserSession(),
        claimContext: null,
        paymentService: payments.Object);

    private static async Task WaitForPreviewAsync(RegisterReturnViewModel vm)
    {
        for (int i = 0; i < 60 && vm.Preview == null; i++)
        {
            await Task.Delay(20);
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly string _body;

        public StubHandler(HttpStatusCode statusCode, string body)
        {
            _statusCode = statusCode;
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            });
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly string _body;

        public RecordingHandler(HttpStatusCode statusCode, string body)
        {
            _statusCode = statusCode;
            _body = body;
        }

        public List<string> Bodies { get; } = new();
        public List<string?> IdempotencyKeys { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            IdempotencyKeys.Add(
                request.Headers.TryGetValues("Idempotency-Key", out var values)
                    ? values.FirstOrDefault()
                    : null);
            return new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            };
        }
    }
}
