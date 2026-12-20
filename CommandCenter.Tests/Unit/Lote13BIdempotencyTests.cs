using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Helpers;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 13B (S17-S20): one idempotency key per logical attempt, stable across network errors and
/// supervisor replays, rotating only when the payload changes or the operation is confirmed.
/// </summary>
public class Lote13BIdempotencyTests
{
    private const decimal Rate = 50m;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static UserSession Session()
    {
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Name = "Cajera", Role = UserRole.Cashier }, "token");
        return session;
    }

    private static SaleDto Sale(int id = 10, decimal totalUsd = 10m) => new()
    {
        Id = id,
        Status = "Draft",
        TotalUSD = totalUsd,
        TotalBsS = totalUsd * Rate,
        AppliedRate = Rate,
        CustomerId = 7,
        CustomerName = "Ana Pérez",
        Items = new List<SaleItemDto>
        {
            new() { Id = 1, ProductId = 42, ProductName = "Harina", Quantity = 1m, UnitPrice = totalUsd, Subtotal = totalUsd }
        }
    };

    private static CheckoutViewModel CreateCheckout(
        Mock<ISalesService> sales,
        SaleDto sale,
        Mock<IDialogService>? dialog = null,
        SaleDto? overrideSale = null)
    {
        sales.Setup(s => s.GetCheckoutPreviewAsync(
                sale.Id,
                It.IsAny<decimal>(),
                It.IsAny<IEnumerable<SalePaymentDto>>()))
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
            overrideSale: overrideSale,
            dialogService: (dialog ?? new Mock<IDialogService>()).Object);
    }

    private static void AddPayingPayment(CheckoutViewModel vm, decimal amountBsS = 500m)
    {
        vm.SelectedMethod = vm.AvailableMethods.First();
        vm.AmountBsSText = amountBsS.ToString(System.Globalization.CultureInfo.InvariantCulture);
        vm.AddPaymentCommand.Execute(null);
    }

    [Fact]
    public void IdempotentAttemptKey_ReusesSameSignatureAndRotatesOnPayloadChange()
    {
        var key = new IdempotentAttemptKey();

        string first = key.GetOrCreate("payload-a");
        string retry = key.GetOrCreate("payload-a");
        string rotated = key.GetOrCreate("payload-b");

        Assert.Equal(first, retry);
        Assert.NotEqual(first, rotated);
        Assert.Equal(rotated, key.CurrentKey);

        key.Reset();
        Assert.Null(key.CurrentKey);
        Assert.NotEqual(first, key.GetOrCreate("payload-a"));
    }

    [Fact]
    public async Task Checkout_CashNetworkTimeoutRetriesWithSameKeyAndShowsSafeRetryMessage()
    {
        var sale = Sale();
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var keys = new List<string?>();

        sales.Setup(s => s.CompleteSaleAsync(
                sale.Id, Rate, It.IsAny<IEnumerable<SalePaymentDto>>(), It.IsAny<decimal>(),
                It.IsAny<int?>(), false, It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
            .Returns<int, decimal, IEnumerable<SalePaymentDto>, decimal, int?, bool, string?, CancellationToken, IReadOnlyList<ChangeLegRequestDto>?>(
                (_, _, _, _, _, _, key, _, _) =>
                {
                    keys.Add(key);
                    if (keys.Count == 1)
                    {
                        throw new TaskCanceledException("El servidor no respondió.");
                    }

                    return Task.FromResult(321);
                });

        using var vm = CreateCheckout(sales, sale, dialog);
        AddPayingPayment(vm);
        await (vm.PendingPreview ?? Task.CompletedTask);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.Single(keys);
        Assert.False(string.IsNullOrWhiteSpace(keys[0]));
        dialog.Verify(d => d.ShowWarning("Cobro Interrumpido", RecoverableOperationMessage.ConnectionInterrupted), Times.Once);
        dialog.Verify(d => d.CloseCurrentModal(It.IsAny<object?>()), Times.Never);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.Equal(2, keys.Count);
        Assert.Equal(keys[0], keys[1]);
        dialog.Verify(d => d.CloseCurrentModal(321), Times.Once);
    }

    [Fact]
    public async Task Checkout_UserCancellationShowsCobroCanceladoWhileTimeoutShowsConnectionMessage()
    {
        var sale = Sale();
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var started = new TaskCompletionSource();

        sales.Setup(s => s.CompleteSaleAsync(
                sale.Id, Rate, It.IsAny<IEnumerable<SalePaymentDto>>(), It.IsAny<decimal>(),
                It.IsAny<int?>(), false, It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
            .Returns<int, decimal, IEnumerable<SalePaymentDto>, decimal, int?, bool, string?, CancellationToken, IReadOnlyList<ChangeLegRequestDto>?>(
                async (_, _, _, _, _, _, _, cancellationToken, _) =>
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    return 0;
                });

        using var vm = CreateCheckout(sales, sale, dialog);
        AddPayingPayment(vm);
        await (vm.PendingPreview ?? Task.CompletedTask);

        Task finalize = vm.FinalizeSaleCommand.ExecuteAsync(null);
        await started.Task;
        vm.CancelCheckoutCommand.Execute(null);
        await finalize;

        dialog.Verify(d => d.ShowWarning("Cobro Cancelado", It.IsAny<string>()), Times.Once);
        dialog.Verify(d => d.ShowWarning("Cobro Interrumpido", It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Checkout_EditingPaymentsAfterFailureRotatesTheKey()
    {
        var sale = Sale();
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var keys = new List<string?>();

        sales.Setup(s => s.CompleteSaleAsync(
                sale.Id, Rate, It.IsAny<IEnumerable<SalePaymentDto>>(), It.IsAny<decimal>(),
                It.IsAny<int?>(), false, It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
            .Returns<int, decimal, IEnumerable<SalePaymentDto>, decimal, int?, bool, string?, CancellationToken, IReadOnlyList<ChangeLegRequestDto>?>(
                (_, _, _, _, _, _, key, _, _) =>
                {
                    keys.Add(key);
                    if (keys.Count == 1)
                    {
                        throw new HttpRequestException("socket reset");
                    }

                    return Task.FromResult(322);
                });

        using var vm = CreateCheckout(sales, sale, dialog);
        AddPayingPayment(vm);
        await (vm.PendingPreview ?? Task.CompletedTask);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        var paid = vm.Payments.Single();
        vm.RemovePaymentCommand.Execute(paid);
        AddPayingPayment(vm, 300m);
        AddPayingPayment(vm, 200m);
        await (vm.PendingPreview ?? Task.CompletedTask);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.Equal(2, keys.Count);
        Assert.NotEqual(keys[0], keys[1]);
    }

    [Fact]
    public async Task Checkout_OverridePartialLiquidationSendsOneBatchWithOneKey()
    {
        var sale = Sale();
        sale.Status = "OnHold";
        sale.RemainingBalanceUSD = 10m;
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        string? capturedKey = null;
        IReadOnlyList<AddPaymentRequestDto>? capturedPayments = null;

        sales.Setup(s => s.GetCheckoutPreviewAsync(
                sale.Id, Rate, It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync(new CheckoutPreviewClientDto
            {
                TotalUSD = 10m,
                TotalBsS = 500m,
                RemainingBalanceUSD = 5m,
                RemainingBalanceBsS = 250m,
                IsFullyPaid = false
            });
        sales.Setup(s => s.AddPaymentsBatchToHoldSaleAsync(
                sale.Id,
                It.IsAny<IReadOnlyList<AddPaymentRequestDto>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, IReadOnlyList<AddPaymentRequestDto>, string?, CancellationToken>(
                (_, payments, key, _) =>
                {
                    capturedPayments = payments;
                    capturedKey = key;
                })
            .ReturnsAsync(sale);

        using var vm = new CheckoutViewModel(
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

        await (vm.PendingPreview ?? Task.CompletedTask);
        AddPayingPayment(vm, 250m);
        await (vm.PendingPreview ?? Task.CompletedTask);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.NotNull(capturedPayments);
        Assert.Single(capturedPayments!);
        Assert.False(string.IsNullOrWhiteSpace(capturedKey));
        dialog.Verify(d => d.CloseCurrentModal(-1), Times.Once);
    }

    [Fact]
    public async Task Checkout_ReconcilesCommittedSaleAfterTimeoutAndFinishesSuccessFlow()
    {
        var sale = Sale();
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var sink = new SaleNotificationSink();
        WeakReferenceMessenger.Default.Register<SaleCompletedNotificationMessage>(sink);
        try
        {
            sales.Setup(s => s.CompleteSaleAsync(
                    sale.Id, Rate, It.IsAny<IEnumerable<SalePaymentDto>>(), It.IsAny<decimal>(),
                    It.IsAny<int?>(), false, It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
                .ThrowsAsync(new TaskCanceledException("timeout"));
            sales.Setup(s => s.GetSaleAsync(sale.Id))
                .ReturnsAsync(new SaleDto
                {
                    Id = sale.Id,
                    Status = "Completed",
                    InvoiceNumber = 77,
                    TotalUSD = sale.TotalUSD
                });

            using var vm = CreateCheckout(sales, sale, dialog);
            AddPayingPayment(vm);
            await (vm.PendingPreview ?? Task.CompletedTask);

            await vm.FinalizeSaleCommand.ExecuteAsync(null);

            dialog.Verify(d => d.CloseCurrentModal(77), Times.Once);
            Assert.Contains(77, sink.Invoices);
            dialog.Verify(d => d.ShowWarning("Cobro Interrumpido", It.IsAny<string>()), Times.Never);
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<SaleCompletedNotificationMessage>(sink);
        }
    }

    [Fact]
    public async Task SalesService_CompleteSaleWithCacheHitStillEmitsCompletedNotification()
    {
        var handler = new ScriptedHttpHandler(
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("77"),
                Headers = { { "X-Cache-Lookup", "HIT" } }
            }));
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new SalesService(client);
        var sink = new SaleNotificationSink();
        WeakReferenceMessenger.Default.Register<SaleCompletedNotificationMessage>(sink);
        try
        {
            int invoice = await service.CompleteSaleAsync(
                saleId: 10,
                exchangeRate: Rate,
                payments: Array.Empty<SalePaymentDto>(),
                idempotencyKey: "hit-key");

            Assert.Equal(77, invoice);
            Assert.Contains(77, sink.Invoices);
            Assert.Equal("hit-key", handler.Requests.Single().IdempotencyKey);
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<SaleCompletedNotificationMessage>(sink);
        }
    }

    [Fact]
    public async Task DailyClosure_RetryKeepsKeyAndFrozenDateAndRotatesWhenAmountsChange()
    {
        var closureService = new Mock<IDailyClosureClientService>();
        var dialog = new Mock<IDialogService>();
        var keys = new List<string?>();
        var dates = new List<DateTime>();

        closureService.Setup(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()))
            .ReturnsAsync(new List<ExpectedTotalDto>
            {
                new() { PaymentMethodId = 1, PaymentMethodName = "Efectivo", ExpectedAmountBsS = 500m }
            });
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        closureService.Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .Returns<CreateClosureRequest, string?>((request, key) =>
            {
                keys.Add(key);
                dates.Add(request.ClosureDate);
                if (keys.Count == 1)
                {
                    throw new HttpRequestException("socket reset");
                }

                return Task.FromResult(new DailyClosureDto
                {
                    Id = 5,
                    ClosureDate = request.ClosureDate,
                    TotalExpectedBsS = 500m,
                    TotalActualBsS = 500m
                });
            });

        using var vm = new DailyClosureViewModel(closureService.Object, dialog.Object);
        await vm.LoadExpectedTotalsAsync();
        vm.DetailRows[0].ActualAmountBsS = 500m;

        await vm.ConfirmClosureCommand.ExecuteAsync(null);
        dialog.Verify(d => d.ShowWarning("Cierre Interrumpido", RecoverableOperationMessage.ConnectionInterrupted), Times.Once);

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.Equal(2, keys.Count);
        Assert.False(string.IsNullOrWhiteSpace(keys[0]));
        Assert.Equal(keys[0], keys[1]);
        Assert.Equal(dates[0], dates[1]);

        await Task.Delay(20);
        vm.DetailRows[0].ActualAmountBsS = 510m;
        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.Equal(3, keys.Count);
        Assert.NotEqual(keys[1], keys[2]);
        Assert.NotEqual(dates[1], dates[2]);
    }

    [Fact]
    public async Task DailyClosure_ConflictHydratesResultPublishesShiftClosedAndReloads()
    {
        var closureService = new Mock<IDailyClosureClientService>();
        var dialog = new Mock<IDialogService>();
        var filePicker = new Mock<IFilePickerDialog>();
        var sink = new ShiftClosedSink();
        WeakReferenceMessenger.Default.Register<ShiftClosedMessage>(sink);
        var exportPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"closure-conflict-{Guid.NewGuid():N}.txt");
        try
        {
            closureService.SetupSequence(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()))
                .ReturnsAsync(new List<ExpectedTotalDto>
                {
                    new() { PaymentMethodId = 1, PaymentMethodName = "Efectivo", ExpectedAmountBsS = 500m }
                })
                .ReturnsAsync(new List<ExpectedTotalDto>());
            closureService.Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
                .ThrowsAsync(new DailyClosureConflictException("El cierre ya está registrado."));
            closureService.Setup(s => s.GetClosureByDateAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DailyClosureDto
                {
                    Id = 99,
                    ClosureDate = new DateTime(2026, 9, 19, 22, 0, 0, DateTimeKind.Utc),
                    UserId = "7",
                    CashierName = "Ana Cajera",
                    CashierCedula = "V-12345678",
                    Observation = "Cierre oficial del servidor",
                    TotalExpectedBsS = 650m,
                    TotalActualBsS = 640m,
                    TotalDifferenceBsS = -10m,
                    ExpectedClosingBalanceUsd = 20m,
                    ActualClosingBalanceUsd = 18m,
                    DifferenceUsd = -2m,
                    Details =
                    {
                        new ClosureDetailDto
                        {
                            PaymentMethodId = 1,
                            PaymentMethodName = "Efectivo Bs.S",
                            ExpectedAmountBsS = 650m,
                            ActualAmountBsS = 640m,
                            DifferenceBsS = -10m
                        }
                    }
                });
            dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
            filePicker
                .Setup(p => p.PickSaveFilePath(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(exportPath);

            using var vm = new DailyClosureViewModel(closureService.Object, dialog.Object, filePicker: filePicker.Object);
            await vm.LoadExpectedTotalsAsync();
            vm.DetailRows[0].ActualAmountBsS = 500m;

            await vm.ConfirmClosureCommand.ExecuteAsync(null);

            Assert.True(sink.Received);
            Assert.NotNull(vm.LastCreatedClosure);
            Assert.Equal(99, vm.LastCreatedClosure!.Id);
            Assert.Equal(650m, vm.LastCreatedClosure.TotalExpectedBsS);
            Assert.Equal(640m, vm.LastCreatedClosure.TotalActualBsS);
            Assert.Equal(-10m, vm.LastCreatedClosure.TotalDifferenceBsS);
            Assert.Equal("Ana Cajera", vm.LastCreatedClosure.CashierName);
            Assert.True(vm.IsSaved);
            Assert.False(vm.HasConflictRecoveryFailure);
            Assert.True(vm.CanExportClosureReceipt);
            Assert.True(vm.ExportClosureReceiptCommand.CanExecute(null));
            Assert.Empty(vm.DetailRows);
            closureService.Verify(s => s.GetClosureByDateAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
            closureService.Verify(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()), Times.Exactly(2));
            dialog.Verify(d => d.ShowInfo("Cierre ya registrado", It.IsAny<string>()), Times.Once);
            dialog.Verify(d => d.ShowError(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

            await vm.ExportClosureReceiptCommand.ExecuteAsync(null);

            Assert.True(System.IO.File.Exists(exportPath));
            var exported = await System.IO.File.ReadAllTextAsync(exportPath);
            Assert.Contains("#99", exported);
            Assert.Contains("Ana Cajera", exported);
            Assert.Contains("V-12345678", exported);
            Assert.Contains("Cierre oficial del servidor", exported);
            Assert.Contains(CurrencyDisplay.FormatSecondary(640m), exported);
            Assert.Contains(CurrencyDisplay.FormatSecondary(650m), exported);
        }
        finally
        {
            if (System.IO.File.Exists(exportPath)) System.IO.File.Delete(exportPath);
            WeakReferenceMessenger.Default.Unregister<ShiftClosedMessage>(sink);
        }
    }

    [Fact]
    public async Task DailyClosure_ConflictWhenServerFetchReturnsNull_BlocksExportAndShowsWarning()
    {
        var closureService = new Mock<IDailyClosureClientService>();
        var dialog = new Mock<IDialogService>();
        var filePicker = new Mock<IFilePickerDialog>();
        var sink = new ShiftClosedSink();
        WeakReferenceMessenger.Default.Register<ShiftClosedMessage>(sink);
        try
        {
            closureService.Setup(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()))
                .ReturnsAsync(new List<ExpectedTotalDto>
                {
                    new() { PaymentMethodId = 1, PaymentMethodName = "Efectivo", ExpectedAmountBsS = 500m }
                });
            closureService.Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
                .ThrowsAsync(new DailyClosureConflictException("El cierre ya está registrado."));
            closureService.Setup(s => s.GetClosureByDateAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((DailyClosureDto?)null);
            dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);

            using var vm = new DailyClosureViewModel(closureService.Object, dialog.Object, filePicker: filePicker.Object);
            await vm.LoadExpectedTotalsAsync();
            vm.DetailRows[0].ActualAmountBsS = 500m;

            await vm.ConfirmClosureCommand.ExecuteAsync(null);

            Assert.Null(vm.LastCreatedClosure);
            Assert.False(vm.IsSaved);
            Assert.True(vm.HasConflictRecoveryFailure);
            Assert.False(vm.CanExportClosureReceipt);
            Assert.False(vm.ExportClosureReceiptCommand.CanExecute(null));
            Assert.False(sink.Received);
            dialog.Verify(d => d.ShowWarning("Cierre ya registrado", It.IsAny<string>()), Times.Once);
            dialog.Verify(d => d.ShowError(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

            await vm.ExportClosureReceiptCommand.ExecuteAsync(null);
            filePicker.Verify(p => p.PickSaveFilePath(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<ShiftClosedMessage>(sink);
        }
    }

    [Fact]
    public async Task DailyClosure_ConflictWhenServerFetchThrows_BlocksExportAndShowsWarning()
    {
        var closureService = new Mock<IDailyClosureClientService>();
        var dialog = new Mock<IDialogService>();
        var filePicker = new Mock<IFilePickerDialog>();

        closureService.Setup(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()))
            .ReturnsAsync(new List<ExpectedTotalDto>
            {
                new() { PaymentMethodId = 1, PaymentMethodName = "Efectivo", ExpectedAmountBsS = 500m }
            });
        closureService.Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ThrowsAsync(new DailyClosureConflictException("El cierre ya está registrado."));
        closureService.Setup(s => s.GetClosureByDateAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network timeout"));
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);

        using var vm = new DailyClosureViewModel(closureService.Object, dialog.Object, filePicker: filePicker.Object);
        await vm.LoadExpectedTotalsAsync();
        vm.DetailRows[0].ActualAmountBsS = 500m;

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.Null(vm.LastCreatedClosure);
        Assert.False(vm.IsSaved);
        Assert.True(vm.HasConflictRecoveryFailure);
        Assert.False(vm.CanExportClosureReceipt);
        Assert.False(vm.ExportClosureReceiptCommand.CanExecute(null));
        dialog.Verify(d => d.ShowWarning("Cierre ya registrado", It.IsAny<string>()), Times.Once);
        dialog.Verify(d => d.ShowError(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

        await vm.ExportClosureReceiptCommand.ExecuteAsync(null);
        filePicker.Verify(p => p.PickSaveFilePath(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task DailyClosure_CanConfirmIsDisabledWhileLoadingAndAfterSave()
    {
        var totalsGate = new TaskCompletionSource<List<ExpectedTotalDto>>();
        var closureService = new Mock<IDailyClosureClientService>();
        var dialog = new Mock<IDialogService>();
        closureService.SetupSequence(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()))
            .Returns(totalsGate.Task)
            .ReturnsAsync(new List<ExpectedTotalDto>());
        closureService.Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(new DailyClosureDto { Id = 8 });
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);

        using var vm = new DailyClosureViewModel(closureService.Object, dialog.Object);
        Task load = vm.LoadExpectedTotalsAsync();

        Assert.False(vm.CanConfirmClosure);
        Assert.False(vm.ConfirmClosureCommand.CanExecute(null));

        totalsGate.SetResult(new List<ExpectedTotalDto>
        {
            new() { PaymentMethodId = 1, PaymentMethodName = "Efectivo", ExpectedAmountBsS = 100m }
        });
        await load;

        Assert.True(vm.CanConfirmClosure);
        Assert.True(vm.ConfirmClosureCommand.CanExecute(null));

        vm.DetailRows[0].ActualAmountBsS = 100m;
        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.True(vm.IsSaved);
        Assert.False(vm.CanConfirmClosure);
        Assert.False(vm.ConfirmClosureCommand.CanExecute(null));
    }

    [Fact]
    public async Task RegisterReturn_NetworkErrorKeepsKeyAndRetriesSameAttempt()
    {
        var returns = new Mock<ISalesReturnClientService>();
        var dialog = new Mock<IDialogService>();
        var keys = new List<string?>();

        returns.Setup(r => r.GetReturnableSaleAsync(15, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ReturnableSale());
        returns.Setup(r => r.PreviewReturnAsync(15, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesReturnPreviewDto
            {
                OriginalSaleId = 15,
                TotalReturnedBsS = 500m,
                TotalReturnedUsd = 10m,
                AvailableCreditBsS = 500m,
                AvailableCreditUsd = 10m
            });
        returns.Setup(r => r.ExecuteReturnAsync(
                15, It.IsAny<CreateSalesReturnRequest>(), null,
                It.IsAny<SalesReturnClaimClientContext?>(), It.IsAny<CancellationToken>()))
            .Returns<int, CreateSalesReturnRequest, string?, SalesReturnClaimClientContext?, CancellationToken>(
                (_, request, _, _, _) =>
                {
                    keys.Add(request.IdempotencyKey);
                    if (keys.Count == 1)
                    {
                        throw new HttpRequestException("socket reset");
                    }

                    return Task.FromResult(ReturnResult());
                });

        using var vm = new RegisterReturnViewModel(15, returns.Object, dialog.Object);
        await vm.InitializeAsync();
        vm.Lines.Single().GoodConditionQtyText = "1";

        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal(RecoverableOperationMessage.ConnectionInterrupted, vm.ErrorMessage);
        Assert.Null(vm.DialogResult);

        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.Equal(2, keys.Count);
        Assert.False(string.IsNullOrWhiteSpace(keys[0]));
        Assert.Equal(keys[0], keys[1]);
        Assert.Equal("DEV-00015", vm.DialogResult?.CompletedReturn?.ReturnNumber);
    }

    [Fact]
    public async Task RegisterReturn_EditingNotesRotatesKey()
    {
        var returns = new Mock<ISalesReturnClientService>();
        var dialog = new Mock<IDialogService>();
        var keys = new List<string?>();

        returns.Setup(r => r.GetReturnableSaleAsync(15, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ReturnableSale());
        returns.Setup(r => r.PreviewReturnAsync(15, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesReturnPreviewDto { OriginalSaleId = 15, TotalReturnedBsS = 500m });
        returns.Setup(r => r.ExecuteReturnAsync(
                15, It.IsAny<CreateSalesReturnRequest>(), null,
                It.IsAny<SalesReturnClaimClientContext?>(), It.IsAny<CancellationToken>()))
            .Returns<int, CreateSalesReturnRequest, string?, SalesReturnClaimClientContext?, CancellationToken>(
                (_, request, _, _, _) =>
                {
                    keys.Add(request.IdempotencyKey);
                    if (keys.Count == 1)
                    {
                        throw new HttpRequestException("socket reset");
                    }

                    return Task.FromResult(ReturnResult());
                });

        using var vm = new RegisterReturnViewModel(15, returns.Object, dialog.Object);
        await vm.InitializeAsync();
        vm.Lines.Single().GoodConditionQtyText = "1";

        await vm.ConfirmCommand.ExecuteAsync(null);
        vm.Notes = "Observación distinta";
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.Equal(2, keys.Count);
        Assert.NotEqual(keys[0], keys[1]);
    }

    [Fact]
    public async Task CreditPayment_NetworkErrorKeepsKeyAndRotatesWhenAmountChanges()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var keys = new List<string?>();

        sales.Setup(s => s.RegisterCreditPaymentAsync(It.IsAny<CreditPaymentRequestClientDto>(), It.IsAny<CancellationToken>()))
            .Returns<CreditPaymentRequestClientDto, CancellationToken>((request, _) =>
            {
                keys.Add(request.IdempotencyKey);
                if (keys.Count == 1)
                {
                    throw new HttpRequestException("socket reset");
                }

                return Task.FromResult(new CreditPaymentResultClientDto { PaymentId = 77 });
            });

        using var vm = new CreditPaymentDialogViewModel(
            sales.Object,
            dialog.Object,
            customerId: 7,
            customerName: "Ana Pérez",
            openReceivables: new[] { Receivable() },
            methods: new[] { new PaymentMethodDto { Id = 2, Name = "Efectivo", Currency = "VES", IsActive = true } },
            todayRate: Rate);

        vm.SelectedMethod = vm.AvailableMethods.Single();
        vm.AmountText = "10";

        await vm.ConfirmCommand.ExecuteAsync(null);
        dialog.Verify(d => d.ShowError("Abono CxC", RecoverableOperationMessage.ConnectionInterrupted), Times.Once);

        vm.AmountText = "20";
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.Equal(2, keys.Count);
        Assert.NotEqual(keys[0], keys[1]);
        Assert.True(vm.DialogResult);
    }

    [Fact]
    public async Task CashDrawer_ManualTransactionTimeoutReusesKeyAndRotatesOnEdit()
    {
        var responses = new Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>>();
        responses.Enqueue((_, _) => throw new HttpRequestException("socket reset"));
        responses.Enqueue((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":1,\"description\":\"Ingreso\",\"amountLocal\":100}", Encoding.UTF8, "application/json")
        }));
        responses.Enqueue((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":2,\"description\":\"Otro\",\"amountLocal\":100}", Encoding.UTF8, "application/json")
        }));

        var handler = new ScriptedHttpHandler((request, token) => responses.Dequeue()(request, token));
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new CashDrawerService(client);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.AddTransactionAsync(5, 100m, CashTransactionType.Income, CashTransactionSource.ManualAdjustment, "Ingreso", Rate));
        await service.AddTransactionAsync(5, 100m, CashTransactionType.Income, CashTransactionSource.ManualAdjustment, "Ingreso", Rate);
        await service.AddTransactionAsync(5, 100m, CashTransactionType.Income, CashTransactionSource.ManualAdjustment, "Otro", Rate);

        Assert.Equal(3, handler.Requests.Count);
        Assert.False(string.IsNullOrWhiteSpace(handler.Requests[0].IdempotencyKey));
        Assert.Equal(handler.Requests[0].IdempotencyKey, handler.Requests[1].IdempotencyKey);
        Assert.NotEqual(handler.Requests[1].IdempotencyKey, handler.Requests[2].IdempotencyKey);
    }

    [Fact]
    public async Task Checkout_CreditOverLimitRetryReusesOriginalKey()
    {
        var sale = Sale();
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        string? firstKey = null;
        string? retryKey = null;

        sales.Setup(s => s.GetCheckoutPreviewAsync(sale.Id, Rate, It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync(new CheckoutPreviewClientDto
            {
                TotalUSD = sale.TotalUSD,
                TotalBsS = sale.TotalBsS,
                RemainingBalanceUSD = sale.TotalUSD,
                RemainingBalanceBsS = sale.TotalBsS,
                IsFullyPaid = false
            });
        sales.Setup(s => s.GetCreditProfileAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreditProfileClientDto
            {
                CustomerId = 7,
                CustomerName = "Ana Pérez",
                IsActive = true,
                IsCreditEnabled = true,
                Status = CreditStatus.Active,
                CreditLimitUSD = 1000m,
                CurrentDebtUSD = 200m,
                AvailableCreditUSD = 50m,
                PaymentTermDays = 30
            });

        var context = new CreditOverLimitAuthorizationRequestContext
        {
            SaleId = sale.Id,
            CustomerId = 7,
            FinancedUSD = sale.TotalUSD,
            AvailableCreditUSD = 50m
        };
        sales.Setup(s => s.CompleteCreditSaleAsync(
                sale.Id, Rate, It.IsAny<IEnumerable<SalePaymentDto>>(), It.IsAny<int?>(), null,
                It.Is<string?>(key => !string.IsNullOrWhiteSpace(key)), It.IsAny<CancellationToken>()))
            .Callback<int, decimal, IEnumerable<SalePaymentDto>, int?, string?, string?, CancellationToken>(
                (_, _, _, _, _, key, _) => firstKey = key)
            .ThrowsAsync(new CreditOverLimitAuthorizationException("Autorización requerida", context));
        sales.Setup(s => s.CompleteCreditSaleAsync(
                sale.Id, Rate, It.IsAny<IEnumerable<SalePaymentDto>>(), It.IsAny<int?>(), "tok-credit",
                It.Is<string?>(key => !string.IsNullOrWhiteSpace(key) && key == firstKey),
                It.IsAny<CancellationToken>()))
            .Callback<int, decimal, IEnumerable<SalePaymentDto>, int?, string?, string?, CancellationToken>(
                (_, _, _, _, _, key, _) => retryKey = key)
            .ReturnsAsync(400);
        dialog.Setup(d => d.ShowAuthorizationWaitAsync(It.IsAny<IAuthorizationRequestContext>(), It.IsAny<Func<string, Task>>()))
            .Returns<IAuthorizationRequestContext, Func<string, Task>>(async (_, retry) =>
            {
                await retry("tok-credit");
                return new AuthorizationWaitResult(AuthorizationWaitOutcome.Granted);
            });

        using var vm = new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto>(),
            sales.Object,
            Rate,
            Session(),
            dialogService: dialog.Object);
        await (vm.PendingPreview ?? Task.CompletedTask);
        vm.IsCreditMode = true;
        await (vm.PendingCreditProfile ?? Task.CompletedTask);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.False(string.IsNullOrWhiteSpace(firstKey));
        Assert.Equal(firstKey, retryKey);
        dialog.Verify(d => d.CloseCurrentModal(400), Times.Once);
    }

    [Fact]
    public async Task Checkout_CashWithChangeClosesAndExposesTheServerChange()
    {
        var sale = Sale();
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();

        sales.Setup(s => s.GetCheckoutPreviewAsync(sale.Id, Rate, It.IsAny<IEnumerable<SalePaymentDto>>()))
            .Returns<int, decimal, IEnumerable<SalePaymentDto>>((_, _, payments) =>
            {
                decimal paid = payments.Sum(p => p.AmountBsS);
                return Task.FromResult(new CheckoutPreviewClientDto
                {
                    TotalUSD = sale.TotalUSD,
                    TotalBsS = sale.TotalBsS,
                    RemainingBalanceUSD = Math.Max(0m, (sale.TotalBsS - paid) / Rate),
                    RemainingBalanceBsS = Math.Max(0m, sale.TotalBsS - paid),
                    ChangeDueBsS = paid >= sale.TotalBsS ? 100m : 0m,
                    ChangeDueUSD = paid >= sale.TotalBsS ? 2m : 0m,
                    IsFullyPaid = paid >= sale.TotalBsS
                });
            });
        dialog.Setup(d => d.ShowChangeDistributionDialogAsync(It.IsAny<ChangeDistributionViewModel>()))
            .ReturnsAsync(new[] { new ChangeLegRequestDto { PaymentMethodId = 2, Amount = 100m } });
        sales.Setup(s => s.CompleteSaleAsync(
                sale.Id, Rate, It.IsAny<IEnumerable<SalePaymentDto>>(), It.IsAny<decimal>(),
                It.IsAny<int?>(), false, It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
            .ReturnsAsync(401);

        using var vm = new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto>
            {
                new() { Id = 2, Name = "Efectivo Bs.S", Currency = "VES", IsCash = true }
            },
            sales.Object,
            Rate,
            Session(),
            dialogService: dialog.Object);
        AddPayingPayment(vm, 500m);
        await (vm.PendingPreview ?? Task.CompletedTask);

        Assert.True(vm.HasChange);
        Assert.Equal(100m, vm.ChangeDueLocal);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);
        dialog.Verify(d => d.CloseCurrentModal(401), Times.Once);
    }

    private static ReturnableSaleDto ReturnableSale() => new()
    {
        SaleId = 15,
        InvoiceNumber = 105,
        CustomerId = 7,
        CustomerName = "Ana Pérez",
        CustomerCedula = "V-12345678",
        IsGeneralCustomer = false,
        OriginalExchangeRate = Rate,
        IsDual = true,
        IsWithinReturnWindow = true,
        IsEligible = true,
        Items =
        {
            new ReturnableSaleItemDto
            {
                OriginalOrderItemId = 901,
                ProductId = 42,
                ProductName = "Harina",
                OriginalQuantity = 2m,
                DeliveredQuantity = 2m,
                AvailableDeliveredQuantity = 2m,
                TotalAvailableToReturnQuantity = 2m,
                OriginalUnitPriceBsS = 500m,
                OriginalUnitPriceUsd = 10m
            }
        }
    };

    private static SalesReturnResultDto ReturnResult() => new()
    {
        Id = 15,
        ReturnNumber = "DEV-00015",
        OriginalOrderId = 15,
        OriginalInvoiceNumber = 105,
        ResolutionType = SalesReturnResolutionType.StoreCredit,
        TotalReturnedBsS = 500m,
        CreditNoteGeneratedBsS = 500m
    };

    private static CreditReceivableClientItemDto Receivable() => new()
    {
        ReceivableId = 3,
        CustomerId = 7,
        CustomerName = "Ana Pérez",
        SaleId = 11,
        InvoiceNumber = 21,
        OriginalUSD = 100m,
        BalanceUSD = 40m,
        BalanceTodayBsS = 2000m,
        Status = "Parcial"
    };

    public sealed class SaleNotificationSink : IRecipient<SaleCompletedNotificationMessage>
    {
        public List<int> Invoices { get; } = new();
        public void Receive(SaleCompletedNotificationMessage message) => Invoices.Add(message.Value);
    }

    public sealed class ShiftClosedSink : IRecipient<ShiftClosedMessage>
    {
        public bool Received { get; private set; }
        public void Receive(ShiftClosedMessage message) => Received = true;
    }

    private sealed class ScriptedHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public ScriptedHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        public List<CapturedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content == null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            string? key = request.Headers.TryGetValues("Idempotency-Key", out var values)
                ? values.FirstOrDefault()
                : null;
            Requests.Add(new CapturedRequest(request.Method.Method, request.RequestUri?.ToString() ?? string.Empty, key, body));
            return await _handler(request, cancellationToken);
        }
    }

    private sealed record CapturedRequest(string Method, string Uri, string? IdempotencyKey, string? Body);
}
