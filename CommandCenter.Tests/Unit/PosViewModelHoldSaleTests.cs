using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// El comando de hold del POS ya no guarda ni asigna clientes por sí solo: abre el modal de
/// confirmación WPF y solo continúa cuando el operador confirma un cliente real.
/// </summary>
public class PosViewModelHoldSaleTests
{
    private const int SaleId = 11;

    private static CustomerDto RealCustomer(int id, string name = "Cliente Real") => new()
    {
        Id = id,
        Name = name,
        CedulaOrRif = $"V-12345{id:00}",
        IsActive = true
    };

    private static SaleDto PendingSale(CustomerDto? customer) => new()
    {
        Id = SaleId,
        Status = "Pending",
        CustomerId = customer?.Id,
        Customer = customer,
        CustomerName = customer?.Name,
        CustomerCedula = customer?.CedulaOrRif,
        TotalUSD = 10m,
        TotalBsS = 500m,
        AppliedRate = 50m,
        Items = new List<SaleItemDto>
        {
            new() { Id = 7, ProductId = 42, ProductName = "Harina", Quantity = 1m, UnitPrice = 10m }
        }
    };

    private static (PosViewModel Vm, Mock<ISalesService> Sales, Mock<IDialogService> Dialog) Create(
        CustomerDto? currentCustomer)
    {
        var sales = new Mock<ISalesService>();
        var products = new Mock<IProductService>();
        var payments = new Mock<IPaymentService>();
        var rate = new Mock<IExchangeRateService>();
        rate.Setup(r => r.CurrentRate).Returns(50m);
        var dialog = new Mock<IDialogService>();
        var cart = new CartViewModel(sales.Object, rate.Object);
        cart.CurrentSale = PendingSale(currentCustomer);

        var vm = new PosViewModel(
            sales.Object,
            products.Object,
            payments.Object,
            rate.Object,
            cart,
            new UserSession(),
            dialog.Object);

        WeakReferenceMessenger.Default.UnregisterAll(vm);
        WeakReferenceMessenger.Default.UnregisterAll(cart);
        return (vm, sales, dialog);
    }

    [Fact]
    public async Task HoldOrder_WhenConfirmationIsCancelled_DoesNotTouchTheSale()
    {
        var current = RealCustomer(1);
        var (vm, sales, dialog) = Create(current);
        dialog.Setup(d => d.ShowHoldSaleDialogAsync(current, 500m, 10m))
            .ReturnsAsync((CustomerDto?)null);

        await vm.HoldOrderCommand.ExecuteAsync(null);

        sales.Verify(s => s.HoldSaleAsync(It.IsAny<int>(), It.IsAny<HoldSaleRequestDto>()), Times.Never);
        sales.Verify(s => s.UpdateSaleCustomerAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
        Assert.Equal(SaleId, vm.Cart.CurrentSale!.Id);
        Assert.False(vm.IsProcessing);
    }

    [Fact]
    public async Task HoldOrder_WhenConfirmedWithAnotherCustomer_UpdatesCustomerThenHolds()
    {
        var current = RealCustomer(1, "Cliente Actual");
        var selected = RealCustomer(2, "Cliente Nuevo");
        var (vm, sales, dialog) = Create(current);
        dialog.Setup(d => d.ShowHoldSaleDialogAsync(current, 500m, 10m))
            .ReturnsAsync(selected);
        sales.Setup(s => s.UpdateSaleCustomerAsync(SaleId, selected.Id))
            .ReturnsAsync(PendingSale(selected));
        sales.Setup(s => s.HoldSaleAsync(SaleId, It.IsAny<HoldSaleRequestDto>()))
            .ReturnsAsync(new SaleDto { Id = SaleId, CustomerName = selected.Name });

        await vm.HoldOrderCommand.ExecuteAsync(null);

        sales.Verify(s => s.UpdateSaleCustomerAsync(SaleId, selected.Id), Times.Once);
        sales.Verify(s => s.HoldSaleAsync(
            SaleId,
            It.Is<HoldSaleRequestDto>(request =>
                request.CustomerId == selected.Id
                && request.ExchangeRate == 50m
                && request.InitialPayments == null)), Times.Once);
        dialog.Verify(d => d.ShowSuccessDialog(It.IsAny<string>()), Times.Once);
        Assert.False(vm.IsProcessing);
    }

    [Fact]
    public async Task HoldOrder_WhenConfirmedWithTheSameCustomer_SkipsTheCustomerUpdate()
    {
        var current = RealCustomer(1);
        var (vm, sales, dialog) = Create(current);
        dialog.Setup(d => d.ShowHoldSaleDialogAsync(current, 500m, 10m))
            .ReturnsAsync(current);
        sales.Setup(s => s.HoldSaleAsync(SaleId, It.IsAny<HoldSaleRequestDto>()))
            .ReturnsAsync(new SaleDto { Id = SaleId, CustomerName = current.Name });

        await vm.HoldOrderCommand.ExecuteAsync(null);

        sales.Verify(s => s.UpdateSaleCustomerAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
        sales.Verify(s => s.HoldSaleAsync(SaleId, It.IsAny<HoldSaleRequestDto>()), Times.Once);
    }

    [Fact]
    public async Task HoldOrder_WhenDialogReturnsConsumidorFinal_DoesNotHold()
    {
        var current = RealCustomer(1);
        var (vm, sales, dialog) = Create(current);
        dialog.Setup(d => d.ShowHoldSaleDialogAsync(current, 500m, 10m))
            .ReturnsAsync(new CustomerDto
            {
                Id = 99,
                Name = "Consumidor Final",
                CedulaOrRif = "V-00000000",
                IsDefault = true
            });

        await vm.HoldOrderCommand.ExecuteAsync(null);

        sales.Verify(s => s.HoldSaleAsync(It.IsAny<int>(), It.IsAny<HoldSaleRequestDto>()), Times.Never);
        dialog.Verify(d => d.ShowWarning("Cliente Inválido", It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task HoldOrder_WhenCartIsEmpty_NeverOpensTheConfirmation()
    {
        var current = RealCustomer(1);
        var (vm, sales, dialog) = Create(current);
        vm.Cart.CurrentSale = new SaleDto
        {
            Id = SaleId,
            Status = "Pending",
            CustomerId = current.Id,
            Customer = current
        };

        await vm.HoldOrderCommand.ExecuteAsync(null);

        dialog.Verify(d => d.ShowHoldSaleDialogAsync(
            It.IsAny<CustomerDto?>(),
            It.IsAny<decimal>(),
            It.IsAny<decimal>()), Times.Never);
        sales.Verify(s => s.HoldSaleAsync(It.IsAny<int>(), It.IsAny<HoldSaleRequestDto>()), Times.Never);
    }
}
