using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S5 (#7): exchange reconciliation must only accept a return created for the timed-out
/// attempt (>= attempt start minus clock-skew margin), never an older same-amount exchange.
/// </summary>
public sealed class WpfExchangeReconciliationTimeGuardTests
{
    private const decimal Rate = 50m;

    private static SaleDto NewSale() => new()
    {
        Id = 77,
        TotalUSD = 10m,
        TotalBsS = 500m,
        AppliedRate = Rate,
        CustomerId = 42,
        CustomerName = "María Rojas",
        Items = new List<SaleItemDto>
        {
            new()
            {
                Id = 5,
                ProductId = 99,
                ProductName = "Nuevo Item",
                Quantity = 1m,
                UnitPrice = 10m,
                UnitPriceBsS = 500m
            }
        }
    };

    private static PendingExchangeContext ExchangeContext() => new()
    {
        OriginalSaleId = 10,
        OriginalInvoiceNumber = 50,
        CustomerId = 42,
        CustomerName = "María Rojas",
        IsGeneralCustomer = false,
        ReassignCustomerId = 42,
        ReasonCategory = SalesReturnReasonCategory.ProductExchange,
        ReturnItems = new List<SalesReturnLineRequest>
        {
            new() { OriginalOrderItemId = 200, GoodConditionQty = 1m }
        },
        AvailableCreditBsS = 500m,
        OriginalExchangeRate = Rate,
        TotalReturnedBsS = 500m
    };

    private static UserSession AdminSession()
    {
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Role = UserRole.Admin, Name = "Admin" });
        return session;
    }

    private static Mock<ISalesService> SalesServiceMock()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetCheckoutPreviewAsync(
                It.IsAny<int>(),
                It.IsAny<decimal>(),
                It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync(new CheckoutPreviewClientDto
            {
                TotalUSD = 10m,
                TotalBsS = 500m,
                RemainingBalanceBsS = 0m,
                IsFullyPaid = true
            });
        return sales;
    }

    private static CheckoutViewModel CreateViewModel(
        ISalesService salesService,
        ISalesReturnClientService returnsService,
        IDialogService dialogService)
        => new(
            NewSale(),
            new ObservableCollection<PaymentMethodDto>(),
            salesService,
            currentExchangeRate: Rate,
            userSession: AdminSession(),
            dialogService: dialogService,
            exchangeContext: ExchangeContext(),
            salesReturnService: returnsService);

    [Fact]
    public async Task FinalizeExchange_OlderReturnWithSameAmount_IsIgnoredDuringReconciliation()
    {
        var sales = SalesServiceMock();
        var returns = new Mock<ISalesReturnClientService>();
        CreateSalesReturnRequest? capturedRequest = null;

        returns.Setup(r => r.ExecuteReturnAsync(
                10,
                It.IsAny<CreateSalesReturnRequest>(),
                null,
                It.IsAny<SalesReturnClaimClientContext?>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, CreateSalesReturnRequest, string?, SalesReturnClaimClientContext?, CancellationToken>(
                (_, request, _, _, _) => capturedRequest = request)
            .ThrowsAsync(new System.Net.Http.HttpRequestException("Simulated timeout"));
        returns.Setup(r => r.GetReturnsForSaleAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SalesReturnSummaryDto>
            {
                new()
                {
                    Id = 501,
                    ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
                    TotalReturnedBsS = 500m,
                    CreatedAtUtc = DateTime.UtcNow.AddMinutes(-5)
                }
            });

        var dialog = new Mock<IDialogService>();
        using var vm = CreateViewModel(sales.Object, returns.Object, dialog.Object);
        await (vm.PendingPreview ?? Task.CompletedTask);
        Assert.True(vm.CanFinalize);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.NotNull(capturedRequest);
        Assert.False(string.IsNullOrWhiteSpace(capturedRequest!.IdempotencyKey));
        Assert.Null(vm.ExchangeResult);
        returns.Verify(r => r.GetReturnByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        dialog.Verify(d => d.CloseCurrentModal(It.IsAny<object?>()), Times.Never);
        dialog.Verify(d => d.ShowWarning("Cobro Interrumpido", It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task FinalizeExchange_ReturnCreatedDuringAttempt_MatchesReconciliation()
    {
        var sales = SalesServiceMock();
        var returns = new Mock<ISalesReturnClientService>();
        var expectedResult = new SalesReturnResultDto
        {
            Id = 777,
            ReturnNumber = "DEV-00777",
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            TotalReturnedBsS = 500m,
            ExchangeOrderId = 77,
            ExchangeInvoiceNumber = 120
        };

        returns.Setup(r => r.ExecuteReturnAsync(
                10,
                It.IsAny<CreateSalesReturnRequest>(),
                null,
                It.IsAny<SalesReturnClaimClientContext?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.Net.Http.HttpRequestException("Simulated timeout"));
        returns.Setup(r => r.GetReturnsForSaleAsync(10, It.IsAny<CancellationToken>()))
            .Returns<int, CancellationToken>((_, _) => Task.FromResult<IReadOnlyList<SalesReturnSummaryDto>>(
                new List<SalesReturnSummaryDto>
                {
                    new()
                    {
                        Id = 777,
                        ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
                        TotalReturnedBsS = 500m,
                        CreatedAtUtc = DateTime.UtcNow
                    }
                }));
        returns.Setup(r => r.GetReturnByIdAsync(777, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedResult);

        var dialog = new Mock<IDialogService>();
        using var vm = CreateViewModel(sales.Object, returns.Object, dialog.Object);
        await (vm.PendingPreview ?? Task.CompletedTask);
        Assert.True(vm.CanFinalize);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.Same(expectedResult, vm.ExchangeResult);
        returns.Verify(r => r.GetReturnByIdAsync(777, It.IsAny<CancellationToken>()), Times.Once);
        dialog.Verify(d => d.CloseCurrentModal(expectedResult), Times.Once);
        dialog.Verify(d => d.ShowWarning(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        dialog.Verify(d => d.ShowError(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }
}
