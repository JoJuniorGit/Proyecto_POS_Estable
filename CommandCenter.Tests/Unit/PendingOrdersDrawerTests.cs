using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Presentation;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views.Shared;
using Moq;
using Xunit;
using ISalesService = Desktop.Client.Services.ISalesService;

namespace CommandCenter.Tests.Unit;

[Collection(CurrencyDisplayStateCollection.Name)]
public class PendingOrdersDrawerTests : IDisposable
{
    private readonly Mock<ISalesService> _salesServiceMock = new();
    private readonly Mock<IExchangeRateService> _exchangeRateServiceMock = new();
    private readonly Mock<IPaymentService> _paymentServiceMock = new();
    private readonly Mock<IDialogService> _dialogServiceMock = new();
    private readonly List<PendingOrdersViewModel> _viewModels = new();

    public PendingOrdersDrawerTests()
    {
        CurrencyDisplay.SetMonetaryProfile(null);
    }

    public void Dispose()
    {
        foreach (var vm in _viewModels)
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task OpenDetail_ProjectsPendingOrderAndNavigatesWithinFilteredList()
    {
        var first = CreateSale(10, new DateTime(2026, 11, 26, 12, 0, 0), "Ana Uno");
        var hidden = CreateSale(20, new DateTime(2026, 11, 26, 11, 0, 0), "Beto");
        var second = CreateSale(30, new DateTime(2026, 11, 26, 10, 0, 0), "Ana Dos");
        var vm = CreateLoadedViewModel(first, hidden, second);

        await vm.EnsureLoadedAsync();

        // S1: the text search runs on the server; the reload returns only the matching page.
        _salesServiceMock
            .Setup(s => s.GetPendingSalesPagedAsync(25, 0, "Ana"))
            .ReturnsAsync((new[] { first, second }, 2));
        vm.SearchQuery = "Ana";
        await vm.SearchRefreshTask;

        Assert.Equal(new[] { 10, 30 }, vm.FilteredPendingSales.Select(s => s.Id));

        vm.OpenDetailCommand.Execute(vm.PendingSales.First(s => s.Id == first.Id));

        Assert.True(vm.IsDetailOpen);
        Assert.NotNull(vm.DetailModel);
        Assert.Equal("Pedido #10", vm.DetailModel!.Title);
        Assert.Equal("En espera", vm.DetailModel.StatusLabel);
        Assert.Equal(OrderDetailStatusTone.Info, vm.DetailModel.StatusTone);
        Assert.Equal("Total estimado", vm.DetailModel.PrimaryTotalLabel);
        Assert.Equal("Tasa vigente", vm.DetailModel.RateLabel);
        Assert.True(vm.CanGoNextDetail);
        Assert.False(vm.CanGoPreviousDetail);

        vm.NextDetailCommand.Execute(null);

        Assert.True(vm.IsDetailOpen);
        Assert.Equal("Pedido #30", vm.DetailModel!.Title);
        Assert.True(vm.CanGoPreviousDetail);
        Assert.False(vm.CanGoNextDetail);

        vm.PreviousDetailCommand.Execute(null);

        Assert.Equal("Pedido #10", vm.DetailModel!.Title);
    }

    [Fact]
    public async Task CloseDetail_ClearsOpenStateAndModel()
    {
        var sale = CreateSale(10, DateTime.UtcNow, "Cliente");
        var vm = CreateLoadedViewModel(sale);
        await vm.EnsureLoadedAsync();
        vm.OpenDetailCommand.Execute(vm.PendingSales[0]);

        vm.CloseDetailCommand.Execute(null);

        Assert.False(vm.IsDetailOpen);
        Assert.Null(vm.DetailModel);
        Assert.Null(vm.DetailSale);
    }

    [Fact]
    public async Task DetailCheckoutCommand_ClosesDrawerOnlyAfterTheOrderLeavesThePendingList()
    {
        var sale = CreateSale(10, DateTime.UtcNow, "Cliente");
        var vm = CreateLoadedViewModel(sale);
        _salesServiceMock
            .SetupSequence(s => s.GetPendingSalesPagedAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>()))
            .ReturnsAsync((new[] { sale }, 1))
            .ReturnsAsync((Array.Empty<SaleDto>(), 0));
        await vm.EnsureLoadedAsync();
        vm.OpenDetailCommand.Execute(vm.PendingSales[0]);

        _salesServiceMock
            .Setup(s => s.ClaimSaleAsync(10, "Checkout", It.IsAny<CancellationToken>()))
            .ReturnsAsync(sale);
        _salesServiceMock
            .Setup(s => s.ReleaseSaleAsync(10, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sale);
        _dialogServiceMock
            .Setup(d => d.ShowModalAsync(It.IsAny<object>(), It.IsAny<string?>()))
            .ReturnsAsync((object?)99);

        await vm.DetailCheckoutCommand.ExecuteAsync(null);

        Assert.False(vm.IsDetailOpen);
        Assert.Null(vm.DetailModel);
        Assert.False(vm.IsDetailBusy);
        _salesServiceMock.Verify(s => s.ClaimSaleAsync(10, "Checkout", It.IsAny<CancellationToken>()), Times.Once);
        _dialogServiceMock.Verify(d => d.ShowModalAsync(It.IsAny<object>(), "RootDialog"), Times.Once);
        Assert.Contains("Factura N° 00099", vm.SuccessMessage);
    }

    [Fact]
    public async Task DetailCheckoutCommand_WhenCheckoutIsCancelled_KeepsTheDrawerOpen()
    {
        var sale = CreateSale(10, DateTime.UtcNow, "Cliente");
        var vm = CreateLoadedViewModel(sale);
        await vm.EnsureLoadedAsync();
        vm.OpenDetailCommand.Execute(vm.PendingSales[0]);

        _salesServiceMock
            .Setup(s => s.ClaimSaleAsync(10, "Checkout", It.IsAny<CancellationToken>()))
            .ReturnsAsync(sale);
        _salesServiceMock
            .Setup(s => s.ReleaseSaleAsync(10, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sale);
        _dialogServiceMock
            .Setup(d => d.ShowModalAsync(It.IsAny<object>(), It.IsAny<string?>()))
            .ReturnsAsync((object?)null);

        await vm.DetailCheckoutCommand.ExecuteAsync(null);

        Assert.True(vm.IsDetailOpen);
        Assert.NotNull(vm.DetailModel);
        Assert.False(vm.IsDetailBusy);
        _salesServiceMock.Verify(s => s.ReleaseSaleAsync(10, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DetailEditCommand_KeepsTheDrawerOpenAndRefreshesTheProjectedItems()
    {
        var sale = CreateSale(10, DateTime.UtcNow, "Cliente");
        var updated = CreateSale(10, DateTime.UtcNow, "Cliente");
        updated.Items[0].ProductName = "Producto actualizado";
        updated.Items[0].SubtotalBsS = 750m;
        updated.TotalBsS = 750m;
        var vm = CreateLoadedViewModel(sale);
        _salesServiceMock
            .SetupSequence(s => s.GetPendingSalesPagedAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>()))
            .ReturnsAsync((new[] { sale }, 1))
            .ReturnsAsync((new[] { updated }, 1));
        await vm.EnsureLoadedAsync();
        vm.OpenDetailCommand.Execute(vm.PendingSales[0]);

        _salesServiceMock
            .Setup(s => s.ClaimSaleAsync(10, "Editing", It.IsAny<CancellationToken>()))
            .ReturnsAsync(sale);
        _salesServiceMock
            .Setup(s => s.ReleaseSaleAsync(10, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sale);
        _salesServiceMock
            .Setup(s => s.UpdateSaleItemsAsync(10, It.IsAny<IEnumerable<UpdateSaleItemDto>>(), It.IsAny<decimal>()))
            .Returns(Task.CompletedTask);
        _dialogServiceMock
            .Setup(d => d.ShowEditSaleDialogAsync(sale, It.IsAny<decimal>()))
            .ReturnsAsync((true, new[] { new UpdateSaleItemDto { ProductId = 1, Quantity = 1m, UnitPrice = 10m } }));

        await vm.DetailEditCommand.ExecuteAsync(null);

        Assert.True(vm.IsDetailOpen);
        Assert.NotNull(vm.DetailModel);
        Assert.False(vm.IsDetailBusy);
        Assert.Contains(vm.DetailModel!.Items, item => item.ProductName == "Producto actualizado");
        Assert.Contains("actualizado", vm.SuccessMessage);
    }

    [Fact]
    public async Task DetailCancelCommand_WhenConfirmed_ClosesDrawerAndCancelsOrder()
    {
        var sale = CreateSale(10, DateTime.UtcNow, "Cliente");
        var vm = CreateLoadedViewModel(CreateSession(3, UserRole.Manager), sale);
        await vm.EnsureLoadedAsync();
        vm.OpenDetailCommand.Execute(vm.PendingSales[0]);

        _dialogServiceMock
            .Setup(d => d.ShowConfirm("Anular pedido", It.IsAny<string>()))
            .Returns(true);
        _salesServiceMock
            .Setup(s => s.ClaimSaleAsync(10, "Editing", It.IsAny<CancellationToken>()))
            .ReturnsAsync(sale);
        _salesServiceMock
            .Setup(s => s.CancelSaleAsync(10, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await vm.DetailCancelCommand.ExecuteAsync(null);

        Assert.False(vm.IsDetailOpen);
        Assert.Null(vm.DetailModel);
        _salesServiceMock.Verify(s => s.ClaimSaleAsync(10, "Editing", It.IsAny<CancellationToken>()), Times.Once);
        _salesServiceMock.Verify(s => s.CancelSaleAsync(10, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("anulado", vm.SuccessMessage);
    }

    [Fact]
    public async Task DetailCancelCommand_WhenConfirmationDeclined_KeepsDrawerOpen()
    {
        var sale = CreateSale(10, DateTime.UtcNow, "Cliente");
        var vm = CreateLoadedViewModel(CreateSession(3, UserRole.Manager), sale);
        await vm.EnsureLoadedAsync();
        vm.OpenDetailCommand.Execute(vm.PendingSales[0]);

        _dialogServiceMock
            .Setup(d => d.ShowConfirm("Anular pedido", It.IsAny<string>()))
            .Returns(false);

        await vm.DetailCancelCommand.ExecuteAsync(null);

        Assert.True(vm.IsDetailOpen);
        Assert.NotNull(vm.DetailModel);
        _salesServiceMock.Verify(s => s.ClaimSaleAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _salesServiceMock.Verify(s => s.CancelSaleAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DetailCancelCommand_WithExistingPayments_IsDisabledWithClearTooltip()
    {
        var sale = CreateSale(10, DateTime.UtcNow, "Cliente");
        sale.Payments.Add(new Core.DTOs.SalePaymentDto
        {
            Id = 1,
            PaymentMethodId = 1,
            PaymentMethodName = "Efectivo",
            Amount = 2m,
            AmountBsS = 100m
        });
        var vm = CreateLoadedViewModel(CreateSession(3, UserRole.Manager), sale);
        await vm.EnsureLoadedAsync();
        vm.OpenDetailCommand.Execute(vm.PendingSales[0]);

        Assert.False(vm.CanCancelDetail);
        Assert.False(vm.DetailCancelCommand.CanExecute(null));
        Assert.Contains("abonos", vm.DetailCancelToolTip, StringComparison.OrdinalIgnoreCase);

        await vm.DetailCancelCommand.ExecuteAsync(null);

        _dialogServiceMock.Verify(d => d.ShowConfirm("Anular pedido", It.IsAny<string>()), Times.Never);
        _salesServiceMock.Verify(s => s.CancelSaleAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DetailBusy_DisablesCloseAndFooterActionsForDoubleSubmitProtection()
    {
        var sale = CreateSale(10, DateTime.UtcNow, "Cliente");
        var vm = CreateLoadedViewModel(CreateSession(3, UserRole.Manager), sale);
        await vm.EnsureLoadedAsync();
        vm.OpenDetailCommand.Execute(vm.PendingSales[0]);

        vm.IsDetailBusy = true;

        Assert.False(vm.CanCloseDetail);
        Assert.False(vm.CloseDetailCommand.CanExecute(null));
        Assert.False(vm.DetailCheckoutCommand.CanExecute(null));
        Assert.False(vm.DetailEditCommand.CanExecute(null));
        Assert.False(vm.DetailCancelCommand.CanExecute(null));

        vm.IsDetailBusy = false;

        Assert.True(vm.CanCloseDetail);
        Assert.True(vm.DetailCheckoutCommand.CanExecute(null));
        Assert.True(vm.DetailEditCommand.CanExecute(null));
        Assert.True(vm.DetailCancelCommand.CanExecute(null));
    }

    [Fact]
    public void Escape_WhenDrawerIsOpen_ExecutesCloseCommand()
    {
        var closed = false;
        var closeCommand = new RelayCommand(() => closed = true);

        var handled = OrderDetailSlideOverInteraction.TryCloseOnEscape(Key.Escape, true, closeCommand);

        Assert.True(handled);
        Assert.True(closed);
    }

    [Fact]
    public void Escape_WhenDrawerIsClosed_DoesNothing()
    {
        var closed = false;
        var closeCommand = new RelayCommand(() => closed = true);

        var handled = OrderDetailSlideOverInteraction.TryCloseOnEscape(Key.Escape, false, closeCommand);

        Assert.False(handled);
        Assert.False(closed);
    }

    [Fact]
    public void Backdrop_WhenDrawerIsOpen_ExecutesCloseCommand()
    {
        var closed = false;
        var closeCommand = new RelayCommand(() => closed = true);

        var handled = OrderDetailSlideOverInteraction.TryCloseFromBackdrop(true, closeCommand);

        Assert.True(handled);
        Assert.True(closed);
    }

    private PendingOrdersViewModel CreateLoadedViewModel(params SaleDto[] sales) =>
        CreateLoadedViewModel(null, sales);

    private PendingOrdersViewModel CreateLoadedViewModel(UserSession? session, params SaleDto[] sales)
    {
        _exchangeRateServiceMock
            .Setup(s => s.GetCurrentRateAsync())
            .ReturnsAsync((50m, (DateTime?)null));
        _salesServiceMock
            .Setup(s => s.GetPendingSalesPagedAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>()))
            .ReturnsAsync((sales, sales.Length));
        _paymentServiceMock
            .Setup(s => s.GetActiveMethodsAsync())
            .ReturnsAsync(new List<PaymentMethodDto>
            {
                new() { Id = 1, Name = "Efectivo USD", IsCash = true, IsActive = true }
            });

        var vm = new PendingOrdersViewModel(
            _salesServiceMock.Object,
            _exchangeRateServiceMock.Object,
            _paymentServiceMock.Object,
            _dialogServiceMock.Object,
            session);
        _viewModels.Add(vm);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        return vm;
    }

    private static UserSession CreateSession(int userId, UserRole role)
    {
        var session = new UserSession();
        session.SetUser(new UserDto { Id = userId, Name = "Cajero Test", Cedula = "V-1", Role = role });
        return session;
    }

    private static SaleDto CreateSale(int id, DateTime date, string customerName) => new()
    {
        Id = id,
        Date = date,
        Status = "OnHold",
        TotalUSD = 10m,
        EffectiveTotalUSD = 10m,
        TotalBsS = 500m,
        AppliedRate = 50m,
        RemainingBalanceUSD = 10m,
        CustomerId = 1,
        CustomerName = customerName,
        CustomerCedula = "V-123",
        CashierName = "Luis Cajero",
        ClaimedByUserId = null,
        Items =
        {
            new SaleItemDto
            {
                Id = id,
                ProductName = $"Producto {id}",
                Quantity = 1m,
                UnitPriceBsS = 500m,
                SubtotalBsS = 500m
            }
        }
    };
}
