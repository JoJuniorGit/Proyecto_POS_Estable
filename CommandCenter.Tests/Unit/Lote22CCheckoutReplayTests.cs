using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 22C-S1: an override partial batch is never marked successful from TotalPaidUSD (another
/// terminal can raise it). The original Idempotency-Key survives uncertain outcomes and the
/// retry re-POSTs the same batch so the server replays the stored result.
/// </summary>
public class Lote22CCheckoutReplayTests
{
    private const decimal Rate = 50m;

    private static UserSession Session()
    {
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Name = "Cajera", Role = UserRole.Cashier }, "token");
        return session;
    }

    private static SaleDto HoldSale() => new()
    {
        Id = 10,
        Status = "OnHold",
        TotalUSD = 10m,
        TotalBsS = 500m,
        AppliedRate = Rate,
        CustomerId = 7,
        CustomerName = "Ana Pérez",
        RemainingBalanceUSD = 10m,
        Items = new List<SaleItemDto>
        {
            new() { Id = 1, ProductId = 42, ProductName = "Harina", Quantity = 1m, UnitPrice = 10m, Subtotal = 10m }
        }
    };

    private static CheckoutViewModel CreateCheckout(Mock<ISalesService> sales, SaleDto sale, Mock<IDialogService> dialog)
    {
        sales.Setup(s => s.GetCheckoutPreviewAsync(sale.Id, Rate, It.IsAny<IEnumerable<SalePaymentDto>>()))
            .Returns<int, decimal, IEnumerable<SalePaymentDto>>((_, _, payments) =>
            {
                decimal paidBsS = payments.Sum(p => p.AmountBsS);
                decimal remainingBsS = Math.Max(0m, sale.TotalBsS - paidBsS);
                return Task.FromResult(new CheckoutPreviewClientDto
                {
                    TotalUSD = sale.TotalUSD,
                    TotalBsS = sale.TotalBsS,
                    RemainingBalanceUSD = Math.Round(remainingBsS / Rate, 2, MidpointRounding.AwayFromZero),
                    RemainingBalanceBsS = remainingBsS,
                    IsFullyPaid = remainingBsS <= 0.05m
                });
            });

        return new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto>
            {
                new() { Id = 2, Name = "Efectivo Bs.S", Currency = "VES", IsCash = true }
            },
            sales.Object,
            Rate,
            Session(),
            overrideSale: sale,
            dialogService: dialog.Object);
    }

    private static void AddPayingPayment(CheckoutViewModel vm, decimal amountBsS)
    {
        vm.SelectedMethod = vm.AvailableMethods.First();
        vm.AmountBsSText = amountBsS.ToString(System.Globalization.CultureInfo.InvariantCulture);
        vm.AddPaymentCommand.Execute(null);
    }

    [Fact]
    public async Task OverridePartialTimeout_DoesNotCloseOnConcurrentTotalPaid_AndRetriesWithSameKey()
    {
        var sale = HoldSale();
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var keys = new List<string?>();
        int saleFetches = 0;

        // Another terminal settled the remaining balance while this batch was timing out.
        sales.Setup(s => s.GetSaleAsync(sale.Id))
            .Callback(() => saleFetches++)
            .ReturnsAsync(new SaleDto
            {
                Id = sale.Id,
                Status = "OnHold",
                TotalUSD = sale.TotalUSD,
                TotalBsS = sale.TotalBsS,
                TotalPaidUSD = sale.TotalUSD,
                RemainingBalanceUSD = 0m
            });

        sales.Setup(s => s.AddPaymentsBatchToHoldSaleAsync(
                sale.Id,
                It.IsAny<IReadOnlyList<AddPaymentRequestDto>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns<int, IReadOnlyList<AddPaymentRequestDto>, string?, CancellationToken>((_, _, key, _) =>
            {
                keys.Add(key);
                if (keys.Count == 1)
                {
                    throw new TaskCanceledException("El servidor no respondió.");
                }

                return Task.FromResult(sale);
            });

        using var vm = CreateCheckout(sales, sale, dialog);
        await (vm.PendingPreview ?? Task.CompletedTask);
        AddPayingPayment(vm, 250m);
        await (vm.PendingPreview ?? Task.CompletedTask);
        Assert.True(vm.CanFinalize);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.Single(keys);
        Assert.False(string.IsNullOrWhiteSpace(keys[0]));
        Assert.Equal(0, saleFetches);
        dialog.Verify(d => d.CloseCurrentModal(It.IsAny<object?>()), Times.Never);
        dialog.Verify(d => d.ShowWarning("Cobro Interrumpido", RecoverableOperationMessage.ConnectionInterrupted), Times.Once);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.Equal(2, keys.Count);
        Assert.Equal(keys[0], keys[1]);
        dialog.Verify(d => d.CloseCurrentModal(-1), Times.Once);
        dialog.Verify(d => d.ShowWarning("Cobro Interrumpido", It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task OverridePartialValidationFailure_RotatesKeyAfterConfirmedRejection()
    {
        var sale = HoldSale();
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var keys = new List<string?>();

        sales.Setup(s => s.AddPaymentsBatchToHoldSaleAsync(
                sale.Id,
                It.IsAny<IReadOnlyList<AddPaymentRequestDto>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns<int, IReadOnlyList<AddPaymentRequestDto>, string?, CancellationToken>((_, _, key, _) =>
            {
                keys.Add(key);
                if (keys.Count == 1)
                {
                    throw new SaleCheckoutUnprocessableException("El monto del abono excede el total pendiente.");
                }

                return Task.FromResult(sale);
            });

        using var vm = CreateCheckout(sales, sale, dialog);
        await (vm.PendingPreview ?? Task.CompletedTask);
        AddPayingPayment(vm, 250m);
        await (vm.PendingPreview ?? Task.CompletedTask);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.Single(keys);
        dialog.Verify(d => d.CloseCurrentModal(It.IsAny<object?>()), Times.Never);
        dialog.Verify(d => d.ShowError("Error al Procesar Cobro", It.IsAny<string>()), Times.Once);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.Equal(2, keys.Count);
        Assert.NotEqual(keys[0], keys[1]);
        dialog.Verify(d => d.CloseCurrentModal(-1), Times.Once);
    }

    [Fact]
    public async Task OverridePartialOperatorCancellation_KeepsKeySoRetryReplays()
    {
        var sale = HoldSale();
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var keys = new List<string?>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        sales.Setup(s => s.AddPaymentsBatchToHoldSaleAsync(
                sale.Id,
                It.IsAny<IReadOnlyList<AddPaymentRequestDto>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns<int, IReadOnlyList<AddPaymentRequestDto>, string?, CancellationToken>(async (_, _, key, cancellationToken) =>
            {
                keys.Add(key);
                if (keys.Count == 1)
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                return sale;
            });

        using var vm = CreateCheckout(sales, sale, dialog);
        await (vm.PendingPreview ?? Task.CompletedTask);
        AddPayingPayment(vm, 250m);
        await (vm.PendingPreview ?? Task.CompletedTask);

        Task finalize = vm.FinalizeSaleCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.CancelCheckoutCommand.Execute(null);
        await finalize;

        dialog.Verify(d => d.ShowWarning("Cobro Cancelado", It.IsAny<string>()), Times.Once);
        dialog.Verify(d => d.CloseCurrentModal(It.IsAny<object?>()), Times.Never);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.Equal(2, keys.Count);
        Assert.Equal(keys[0], keys[1]);
        dialog.Verify(d => d.CloseCurrentModal(-1), Times.Once);
    }
}
