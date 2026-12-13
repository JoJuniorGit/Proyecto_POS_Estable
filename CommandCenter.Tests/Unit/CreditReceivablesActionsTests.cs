using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Step 2 Wave 2 (S1/S3): la devolución CxC unificada vive en RegisterReturnViewModel. Estos casos
/// cubren la resolución de reembolso en efectivo del excedente (Wave 1): opción + preview del
/// servidor, lease de reclamo de CxC, autorización de supervisor y errores de caja sin perder lo
/// digitado. El antiguo diálogo legacy de devolución a crédito ya no existe.
/// </summary>
public class CreditReceivablesActionsTests
{
    private static readonly Guid ClaimToken = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static ReturnableSaleDto OpenReceivableSale(decimal openDebtUsd = 40m) => new()
    {
        SaleId = 11,
        InvoiceNumber = 21,
        CustomerId = 7,
        CustomerName = "Ana Pérez",
        CustomerCedula = "V-12345678",
        IsGeneralCustomer = false,
        HasOpenReceivable = true,
        HadCreditReceivable = true,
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

    private static UserSession Session(UserRole role)
    {
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 9, Name = "Operador", Role = role }, "token");
        return session;
    }

    private static Mock<ISalesReturnClientService> ReturnsService(
        Func<PreviewSalesReturnRequest, SalesReturnPreviewDto> preview)
    {
        var returns = new Mock<ISalesReturnClientService>();
        returns.Setup(r => r.GetReturnableSaleAsync(11, It.IsAny<CancellationToken>()))
            .ReturnsAsync(OpenReceivableSale());
        returns.Setup(r => r.PreviewReturnAsync(11, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, PreviewSalesReturnRequest req, CancellationToken _) => preview(req));
        return returns;
    }

    private static SalesReturnPreviewDto PreviewFor(PreviewSalesReturnRequest req) => new()
    {
        OriginalSaleId = 11,
        OriginalExchangeRate = 40m,
        TotalReturnedBsS = 4000m,
        TotalReturnedUsd = 100m,
        OpenDebtBeforeUsd = 40m,
        CxcDebtReducedUsd = 40m,
        OpenDebtAfterUsd = 0m,
        ReceivableSettled = true,
        AvailableCreditBsS = 2400m,
        AvailableCreditUsd = 60m,
        EligibleCashRefundUsd = req.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund ? 60m : 0m,
        EligibleCashRefundBsS = req.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund ? 2400m : 0m
    };

    private static async Task WaitForPreviewAsync(RegisterReturnViewModel vm)
    {
        for (int i = 0; i < 50 && vm.Preview == null; i++)
        {
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task CashRefundSelection_WithOpenReceivable_OffersOptionPreviewsEligibleAndConfirmsWithClaimLease()
    {
        var returns = ReturnsService(PreviewFor);
        CreateSalesReturnRequest? capturedRequest = null;
        SalesReturnClaimClientContext? capturedClaim = null;
        returns.Setup(r => r.ExecuteReturnAsync(
                11,
                It.IsAny<CreateSalesReturnRequest>(),
                It.IsAny<string?>(),
                It.IsAny<SalesReturnClaimClientContext?>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, CreateSalesReturnRequest, string?, SalesReturnClaimClientContext?, CancellationToken>(
                (_, req, _, claim, _) => { capturedRequest = req; capturedClaim = claim; })
            .ReturnsAsync(new SalesReturnResultDto
            {
                Id = 55,
                ReturnNumber = "DEV-00055",
                OriginalOrderId = 11,
                ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
                TotalReturnedBsS = 4000m,
                TotalReturnedUsd = 100m,
                CxcDebtReducedUsd = 40m,
                CashRefundedUsd = 60m,
                CashRefundedBsS = 2400m,
                CashRefundRate = 40m,
                CashTransactionId = 77
            });

        var dialogs = new Mock<IDialogService>();
        var claimContext = new SalesReturnClaimClientContext(ClaimToken, RequireActiveClaim: true);
        using var vm = new RegisterReturnViewModel(11, returns.Object, dialogs.Object, Session(UserRole.Manager), claimContext);
        await vm.InitializeAsync();

        var cashOption = vm.ResolutionOptions.SingleOrDefault(
            o => o.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund);
        Assert.NotNull(cashOption);

        vm.Lines.Single().GoodConditionQtyText = "2";
        vm.SelectedResolution = cashOption;
        await WaitForPreviewAsync(vm);

        // El preview del servidor manda: deuda reducida + reembolso elegible, con símbolo dinámico.
        Assert.True(vm.IsCashRefundResolutionSelected);
        Assert.Equal(60m, vm.LocalEligibleCashRefundUsd);
        Assert.Equal(2400m, vm.LocalEligibleCashRefundBsS);
        Assert.Contains("Bs.S", vm.CashRefundSummaryDisplay, StringComparison.Ordinal);
        Assert.Contains("2.400", vm.CashRefundSummaryDisplay.Replace(",", "."), StringComparison.Ordinal);
        Assert.Equal(40m, vm.LocalCxcReducedUsd);
        Assert.True(vm.CanConfirm);

        bool closed = false;
        vm.RequestClose += (_, ok) => closed = ok;
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(capturedRequest);
        Assert.Equal(SalesReturnResolutionType.CxCDebtReductionWithCashRefund, capturedRequest!.ResolutionType);
        Assert.NotNull(capturedClaim);
        Assert.Equal(ClaimToken, capturedClaim!.ClaimToken);
        Assert.True(capturedClaim.RequireActiveClaim);
        Assert.NotNull(vm.DialogResult?.CompletedReturn);
        Assert.Equal(60m, vm.DialogResult!.CompletedReturn!.CashRefundedUsd);
        Assert.True(closed);
    }

    [Fact]
    public async Task CashRefund_WhenDrawerCannotCover_ExecuteErrorKeepsLinesInputAndDialogOpen()
    {
        var returns = ReturnsService(PreviewFor);
        returns.Setup(r => r.ExecuteReturnAsync(
                11,
                It.IsAny<CreateSalesReturnRequest>(),
                It.IsAny<string?>(),
                It.IsAny<SalesReturnClaimClientContext?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(
                "No existe una sesión de caja abierta para asentar el reembolso en efectivo de la devolución."));

        var dialogs = new Mock<IDialogService>();
        var claimContext = new SalesReturnClaimClientContext(ClaimToken, RequireActiveClaim: true);
        using var vm = new RegisterReturnViewModel(11, returns.Object, dialogs.Object, Session(UserRole.Manager), claimContext);
        await vm.InitializeAsync();

        vm.Lines.Single().GoodConditionQtyText = "2";
        vm.SelectedResolution = vm.ResolutionOptions.Single(
            o => o.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund);
        await WaitForPreviewAsync(vm);

        bool closed = false;
        vm.RequestClose += (_, ok) => closed = ok;
        await vm.ConfirmCommand.ExecuteAsync(null);

        // El diálogo sigue abierto con lo digitado intacto y el error de caja visible.
        Assert.False(closed);
        Assert.Null(vm.DialogResult);
        Assert.Contains("caja abierta", vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("2", vm.Lines.Single().GoodConditionQtyText);
        Assert.True(vm.CanConfirm);
    }

    [Fact]
    public async Task CashRefund_WhenCashier_RequiresSupervisorAuthorizationAndRetriesWithToken()
    {
        var returns = ReturnsService(PreviewFor);
        string? tokenOnRetry = null;
        returns.Setup(r => r.ExecuteReturnAsync(
                11,
                It.IsAny<CreateSalesReturnRequest>(),
                null,
                It.IsAny<SalesReturnClaimClientContext?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SalesReturnAuthorizationException(
                "El reembolso en efectivo requiere autorización.", 11,
                (int)SalesReturnResolutionType.CxCDebtReductionWithCashRefund, 4000m, 7));
        returns.Setup(r => r.ExecuteReturnAsync(
                11,
                It.IsAny<CreateSalesReturnRequest>(),
                "SUPERVISOR-TOKEN",
                It.IsAny<SalesReturnClaimClientContext?>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, CreateSalesReturnRequest, string?, SalesReturnClaimClientContext?, CancellationToken>(
                (_, _, token, _, _) => tokenOnRetry = token)
            .ReturnsAsync(new SalesReturnResultDto
            {
                Id = 56,
                ReturnNumber = "DEV-00056",
                OriginalOrderId = 11,
                ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
                TotalReturnedBsS = 4000m,
                CashRefundedUsd = 60m,
                CashRefundedBsS = 2400m
            });

        var dialogs = new Mock<IDialogService>();
        SalesReturnAuthorizationRequestContext? authCtx = null;
        dialogs.Setup(d => d.ShowAuthorizationWaitAsync(It.IsAny<IAuthorizationRequestContext>(), It.IsAny<Func<string, Task>>()))
            .Callback<IAuthorizationRequestContext, Func<string, Task>>((ctx, _) => authCtx = ctx as SalesReturnAuthorizationRequestContext)
            .Returns<IAuthorizationRequestContext, Func<string, Task>>(async (_, retry) =>
            {
                await retry("SUPERVISOR-TOKEN");
                return new AuthorizationWaitResult(AuthorizationWaitOutcome.Granted);
            });

        var claimContext = new SalesReturnClaimClientContext(ClaimToken, RequireActiveClaim: true);
        using var vm = new RegisterReturnViewModel(11, returns.Object, dialogs.Object, Session(UserRole.Cashier), claimContext);
        await vm.InitializeAsync();

        vm.Lines.Single().GoodConditionQtyText = "2";
        vm.SelectedResolution = vm.ResolutionOptions.Single(
            o => o.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund);
        await WaitForPreviewAsync(vm);
        Assert.True(vm.RequiresSupervisorForCashRefund);

        bool closed = false;
        vm.RequestClose += (_, ok) => closed = ok;
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(authCtx);
        Assert.Equal((int)SalesReturnResolutionType.CxCDebtReductionWithCashRefund, authCtx!.ResolutionType);
        Assert.Equal("SUPERVISOR-TOKEN", tokenOnRetry);
        Assert.NotNull(vm.DialogResult?.CompletedReturn);
        Assert.True(closed);
    }

    [Fact]
    public async Task CashRefundSelection_WithoutEligibleExcess_BlocksConfirmWithSpanishValidation()
    {
        var returns = new Mock<ISalesReturnClientService>();
        var sale = OpenReceivableSale(openDebtUsd: 100m);
        returns.Setup(r => r.GetReturnableSaleAsync(11, It.IsAny<CancellationToken>())).ReturnsAsync(sale);

        using var vm = new RegisterReturnViewModel(
            11, returns.Object, new Mock<IDialogService>().Object, Session(UserRole.Manager),
            new SalesReturnClaimClientContext(ClaimToken, RequireActiveClaim: true));
        await vm.InitializeAsync();

        vm.Lines.Single().GoodConditionQtyText = "2";
        var cashOption = vm.ResolutionOptions.SingleOrDefault(
            o => o.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund);
        Assert.NotNull(cashOption);

        vm.SelectedResolution = cashOption;

        Assert.False(vm.CanConfirm);
        Assert.Contains("reembolso en efectivo", vm.ValidationMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CashRefundSelection_SupervisorNoticeOnlyForNonElevatedRoles()
    {
        var returns = ReturnsService(PreviewFor);

        using var cashierVm = new RegisterReturnViewModel(11, returns.Object, new Mock<IDialogService>().Object, Session(UserRole.Cashier));
        await cashierVm.InitializeAsync();
        cashierVm.Lines.Single().GoodConditionQtyText = "2";
        cashierVm.SelectedResolution = cashierVm.ResolutionOptions.Single(
            o => o.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund);
        Assert.True(cashierVm.RequiresSupervisorForCashRefund);

        using var managerVm = new RegisterReturnViewModel(11, returns.Object, new Mock<IDialogService>().Object, Session(UserRole.Manager));
        await managerVm.InitializeAsync();
        managerVm.Lines.Single().GoodConditionQtyText = "2";
        managerVm.SelectedResolution = managerVm.ResolutionOptions.Single(
            o => o.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund);
        Assert.False(managerVm.RequiresSupervisorForCashRefund);
    }

    [Fact]
    public void StatementDialog_ExposesDualBalanceAndCloses()
    {
        var dialog = new Mock<IDialogService>();
        var statement = new CreditStatementClientDto
        {
            Profile = new CreditProfileClientDto { CustomerId = 7, CustomerName = "Ana Pérez", CurrentDebtUSD = 400m },
            TodayRate = 40m,
            CurrentDebtTodayBsS = 16000m,
            Receivables = new List<CreditStatementReceivableClientDto>
            {
                new() { ReceivableId = 3, BalanceUSD = 400m, BalanceTodayBsS = 16000m, Status = "Vigente" }
            },
            Payments = new List<CreditStatementPaymentClientDto>
            {
                new() { PaymentId = 55, AmountUSD = 20m, AmountBsS = 800m, PaymentRate = 40m }
            }
        };
        var vm = new CreditStatementDialogViewModel(statement, dialog.Object);

        Assert.Equal("Ana Pérez", vm.CustomerName);
        Assert.Equal(16000m, vm.CurrentDebtBsS);
        Assert.Single(vm.Receivables);
        Assert.Single(vm.Payments);
        Assert.Equal(40m, vm.TodayRate);

        vm.CloseCommand.Execute(null);
        dialog.Verify(d => d.CloseCurrentModal(null), Times.Once);
    }
}
