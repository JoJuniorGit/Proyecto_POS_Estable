using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

public class CheckoutCustomerChangeTests
{
    private const decimal Rate = 36.50m;
    private const int SaleId = 9;
    private const int DefaultCustomerId = 1;
    private const int RegisteredCustomerId = 42;

    private static UserSession Session()
    {
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 9, Name = "Cajera", Role = UserRole.Cashier }, "token");
        return session;
    }

    private static SaleDto DefaultCustomerSale() => new()
    {
        Id = SaleId,
        Status = "Pending",
        TotalUSD = 200m,
        TotalBsS = 200m * Rate,
        AppliedRate = Rate,
        CustomerId = DefaultCustomerId,
        CustomerName = "CLIENTE GENERAL",
        CustomerCedula = "V-00000000",
        Customer = new CustomerDto
        {
            Id = DefaultCustomerId,
            Name = "CLIENTE GENERAL",
            CedulaOrRif = "V-00000000",
            IsActive = true,
            IsDefault = true
        },
        Items = new List<SaleItemDto>
        {
            new() { Id = 1, ProductId = 1, ProductName = "Producto", Quantity = 1m, UnitPrice = 200m, Subtotal = 200m }
        }
    };

    private static SaleDto RegisteredCustomerSale() => new()
    {
        Id = SaleId,
        Status = "Pending",
        TotalUSD = 200m,
        TotalBsS = 200m * Rate,
        AppliedRate = Rate,
        CustomerId = RegisteredCustomerId,
        CustomerName = "DIOni",
        CustomerCedula = "J-30123456-7",
        Customer = new CustomerDto
        {
            Id = RegisteredCustomerId,
            Name = "DIOni",
            CedulaOrRif = "J-30123456-7",
            IsActive = true,
            IsDefault = false
        },
        Items = new List<SaleItemDto>
        {
            new() { Id = 1, ProductId = 1, ProductName = "Producto", Quantity = 1m, UnitPrice = 200m, Subtotal = 200m }
        }
    };

    private static CustomerDto RegisteredCustomer() => new()
    {
        Id = RegisteredCustomerId,
        Name = "DIOni",
        CedulaOrRif = "J-30123456-7",
        IsActive = true,
        IsDefault = false
    };

    private static CreditProfileClientDto ActiveProfile(
        int customerId = RegisteredCustomerId,
        string customerName = "DIOni",
        decimal available = 800m,
        int paymentTermDays = 45) => new()
    {
        CustomerId = customerId,
        CustomerName = customerName,
        IsActive = true,
        IsCreditEnabled = true,
        Status = CreditStatus.Active,
        CreditLimitUSD = 1000m,
        CurrentDebtUSD = 200m,
        AvailableCreditUSD = available,
        PaymentTermDays = paymentTermDays,
        CreditGraceDays = 3
    };

    private static Mock<ISalesService> PreviewMock(decimal totalUsd = 200m)
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetCheckoutPreviewAsync(
                SaleId,
                It.IsAny<decimal>(),
                It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync((int _, decimal rate, IEnumerable<SalePaymentDto> payments) =>
            {
                decimal paidBs = payments.Sum(p => p.AmountBsS);
                decimal paidUsd = payments.Sum(p => p.Amount);
                decimal totalBs = totalUsd * Rate;
                decimal remainingBs = Math.Max(0m, totalBs - paidBs);
                return new CheckoutPreviewClientDto
                {
                    TotalUSD = totalUsd,
                    TotalBsS = totalBs,
                    TotalPaidUSD = paidUsd,
                    TotalPaidBsS = paidBs,
                    RemainingBalanceUSD = Math.Round(remainingBs / rate, 2, MidpointRounding.AwayFromZero),
                    RemainingBalanceBsS = remainingBs,
                    IsFullyPaid = remainingBs <= 0.05m
                };
            });
        return sales;
    }

    private static CheckoutViewModel CreateVm(
        SaleDto sale,
        Mock<ISalesService> sales,
        Mock<IDialogService> dialog)
    {
        var methods = new ObservableCollection<PaymentMethodDto>
        {
            new() { Id = 1, Name = "Efectivo Bs.S", IsCash = false, Currency = "Bs.S" }
        };
        return new CheckoutViewModel(
            sale,
            methods,
            sales.Object,
            Rate,
            Session(),
            overrideSale: null,
            dialogService: dialog.Object);
    }

    private static async Task AwaitCheckoutLoadsAsync(CheckoutViewModel vm)
    {
        await (vm.PendingPreview ?? Task.CompletedTask);
        await (vm.PendingCreditProfile ?? Task.CompletedTask);
        await (vm.PendingPreview ?? Task.CompletedTask);
    }

    [Fact]
    public async Task SelectCustomer_InCreditMode_FromDefaultCustomer_PersistsSyncsHeaderLoadsProfileAndEnablesCreditSale()
    {
        var sale = DefaultCustomerSale();
        var sales = PreviewMock();
        sales.Setup(s => s.UpdateSaleCustomerAsync(SaleId, RegisteredCustomerId))
            .ReturnsAsync(() => RegisteredCustomerSale());
        sales.Setup(s => s.GetCreditProfileAsync(RegisteredCustomerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ActiveProfile());

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCustomerPickerAsync(It.IsAny<int?>()))
            .ReturnsAsync(RegisteredCustomer());

        using var vm = CreateVm(sale, sales, dialog);
        await (vm.PendingPreview ?? Task.CompletedTask);
        vm.IsCreditMode = true;
        await (vm.PendingCreditProfile ?? Task.CompletedTask);

        Assert.True(vm.IsCreditMode);
        Assert.False(vm.CanCompleteCreditSale);
        Assert.Equal("CLIENTE GENERAL · V-00000000", vm.CustomerContextDisplay);

        await vm.SelectCreditCustomerCommand.ExecuteAsync(null);
        await AwaitCheckoutLoadsAsync(vm);

        sales.Verify(s => s.UpdateSaleCustomerAsync(SaleId, RegisteredCustomerId), Times.Once);
        sales.Verify(s => s.GetCreditProfileAsync(RegisteredCustomerId, It.IsAny<CancellationToken>()), Times.Once);
        sales.Verify(s => s.GetCreditProfileAsync(DefaultCustomerId, It.IsAny<CancellationToken>()), Times.Never);

        Assert.Equal(RegisteredCustomerId, sale.CustomerId);
        Assert.Equal("DIOni", sale.CustomerName);
        Assert.Equal("J-30123456-7", sale.CustomerCedula);
        Assert.Equal("DIOni", vm.CustomerDisplay);
        Assert.Equal("DIOni · J-30123456-7", vm.CustomerContextDisplay);
        Assert.Equal(800m, vm.AvailableCreditUSD);
        Assert.Equal(DateTime.Today.AddDays(45), vm.CreditDueDate);
        Assert.Equal("Activo", vm.CreditStatusDisplay);
        Assert.NotEqual("Sin perfil", vm.CreditStatusDisplay);
        Assert.True(vm.CanFinalize);
        Assert.True(vm.CanCompleteCreditSale);
        Assert.True(vm.FinalizeSaleCommand.CanExecute(null));
    }

    [Fact]
    public async Task SelectCustomer_InCashMode_SyncsHeaderAndProfile_ThenCreditModeIsImmediatelyReady()
    {
        var sale = DefaultCustomerSale();
        var sales = PreviewMock();
        sales.Setup(s => s.UpdateSaleCustomerAsync(SaleId, RegisteredCustomerId))
            .ReturnsAsync(() => RegisteredCustomerSale());
        sales.Setup(s => s.GetCreditProfileAsync(RegisteredCustomerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ActiveProfile());

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCustomerPickerAsync(It.IsAny<int?>()))
            .ReturnsAsync(RegisteredCustomer());

        using var vm = CreateVm(sale, sales, dialog);
        await (vm.PendingPreview ?? Task.CompletedTask);
        Assert.False(vm.IsCreditMode);

        await vm.SelectCreditCustomerCommand.ExecuteAsync(null);
        await AwaitCheckoutLoadsAsync(vm);

        Assert.Equal("DIOni · J-30123456-7", vm.CustomerContextDisplay);
        Assert.NotNull(vm.CreditProfile);
        Assert.Equal(800m, vm.AvailableCreditUSD);
        Assert.Equal(DateTime.Today.AddDays(45), vm.CreditDueDate);
        Assert.Equal("Activo", vm.CreditStatusDisplay);

        vm.IsCreditMode = true;
        await AwaitCheckoutLoadsAsync(vm);

        Assert.Equal("Activo", vm.CreditStatusDisplay);
        Assert.Equal(800m, vm.AvailableCreditUSD);
        Assert.True(vm.CanFinalize);
        Assert.True(vm.CanCompleteCreditSale);
        sales.Verify(s => s.GetCreditProfileAsync(RegisteredCustomerId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SelectCustomer_BackToClienteGeneral_ClearsCreditStateAndDisablesCreditSale()
    {
        var sale = RegisteredCustomerSale();
        var sales = PreviewMock();
        sales.Setup(s => s.GetCreditProfileAsync(RegisteredCustomerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ActiveProfile());
        sales.Setup(s => s.UpdateSaleCustomerAsync(SaleId, DefaultCustomerId))
            .ReturnsAsync(() => DefaultCustomerSale());

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCustomerPickerAsync(It.IsAny<int?>()))
            .ReturnsAsync(new CustomerDto
            {
                Id = DefaultCustomerId,
                Name = "CLIENTE GENERAL",
                CedulaOrRif = "V-00000000",
                IsActive = true,
                IsDefault = true
            });

        using var vm = CreateVm(sale, sales, dialog);
        await (vm.PendingPreview ?? Task.CompletedTask);
        vm.IsCreditMode = true;
        await (vm.PendingCreditProfile ?? Task.CompletedTask);
        Assert.True(vm.CanCompleteCreditSale);
        Assert.Equal(800m, vm.AvailableCreditUSD);

        await vm.SelectCreditCustomerCommand.ExecuteAsync(null);
        await AwaitCheckoutLoadsAsync(vm);

        Assert.Equal(DefaultCustomerId, sale.CustomerId);
        Assert.Equal("CLIENTE GENERAL", sale.CustomerName);
        Assert.Equal("V-00000000", sale.CustomerCedula);
        Assert.True(vm.IsDefaultCustomer);
        Assert.Equal("CLIENTE GENERAL · V-00000000", vm.CustomerContextDisplay);
        Assert.Null(vm.CreditProfile);
        Assert.Null(vm.AvailableCreditUSD);
        Assert.Null(vm.CreditDueDate);
        Assert.Equal("Sin perfil", vm.CreditStatusDisplay);
        Assert.Null(vm.CreditOverLimitMessage);
        Assert.False(vm.CanFinalize);
        Assert.False(vm.CanCompleteCreditSale);
        Assert.False(vm.FinalizeSaleCommand.CanExecute(null));
        sales.Verify(s => s.GetCreditProfileAsync(DefaultCustomerId, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SelectCustomer_ToRegisteredCustomerWithoutActiveCreditProfile_ClearsNumbersAndShowsSinPerfil()
    {
        const int noProfileCustomerId = 55;
        var sale = DefaultCustomerSale();
        var sales = PreviewMock();
        sales.Setup(s => s.UpdateSaleCustomerAsync(SaleId, noProfileCustomerId))
            .ReturnsAsync(new SaleDto
            {
                Id = SaleId,
                CustomerId = noProfileCustomerId,
                CustomerName = "Sin Linea",
                CustomerCedula = "V-55555555",
                Customer = new CustomerDto
                {
                    Id = noProfileCustomerId,
                    Name = "Sin Linea",
                    CedulaOrRif = "V-55555555",
                    IsActive = true
                }
            });
        sales.Setup(s => s.GetCreditProfileAsync(noProfileCustomerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreditProfileClientDto
            {
                CustomerId = noProfileCustomerId,
                CustomerName = "Sin Linea",
                IsActive = true,
                IsCreditEnabled = false,
                Status = CreditStatus.Active,
                AvailableCreditUSD = 500m,
                PaymentTermDays = 30
            });

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCustomerPickerAsync(It.IsAny<int?>()))
            .ReturnsAsync(new CustomerDto
            {
                Id = noProfileCustomerId,
                Name = "Sin Linea",
                CedulaOrRif = "V-55555555",
                IsActive = true
            });

        using var vm = CreateVm(sale, sales, dialog);
        await (vm.PendingPreview ?? Task.CompletedTask);
        vm.IsCreditMode = true;
        await (vm.PendingCreditProfile ?? Task.CompletedTask);

        await vm.SelectCreditCustomerCommand.ExecuteAsync(null);
        await AwaitCheckoutLoadsAsync(vm);

        Assert.Equal("Sin Linea · V-55555555", vm.CustomerContextDisplay);
        Assert.Null(vm.AvailableCreditUSD);
        Assert.Null(vm.CreditDueDate);
        Assert.Null(vm.CreditOverLimitMessage);
        Assert.Equal("Sin perfil", vm.CreditStatusDisplay);
        Assert.False(vm.CanFinalize);
        Assert.False(vm.CanCompleteCreditSale);
    }

    [Fact]
    public async Task SelectCustomer_WhenServerRejects_KeepsPreviousCustomerAndCreditStateIntact()
    {
        const int rejectedCustomerId = 55;
        var sale = RegisteredCustomerSale();
        var sales = PreviewMock();
        sales.Setup(s => s.GetCreditProfileAsync(RegisteredCustomerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ActiveProfile());
        sales.Setup(s => s.UpdateSaleCustomerAsync(SaleId, rejectedCustomerId))
            .ThrowsAsync(new InvalidOperationException("El servidor rechazó el cambio: cliente inactivo."));

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCustomerPickerAsync(It.IsAny<int?>()))
            .ReturnsAsync(new CustomerDto
            {
                Id = rejectedCustomerId,
                Name = "Nuevo Cliente",
                CedulaOrRif = "V-55555555",
                IsActive = true
            });

        using var vm = CreateVm(sale, sales, dialog);
        await (vm.PendingPreview ?? Task.CompletedTask);
        vm.IsCreditMode = true;
        await (vm.PendingCreditProfile ?? Task.CompletedTask);
        Assert.True(vm.CanCompleteCreditSale);

        await vm.SelectCreditCustomerCommand.ExecuteAsync(null);

        sales.Verify(s => s.UpdateSaleCustomerAsync(SaleId, rejectedCustomerId), Times.Once);
        sales.Verify(s => s.GetCreditProfileAsync(rejectedCustomerId, It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(RegisteredCustomerId, sale.CustomerId);
        Assert.Equal("DIOni", sale.CustomerName);
        Assert.Equal("J-30123456-7", sale.CustomerCedula);
        Assert.Equal("DIOni · J-30123456-7", vm.CustomerContextDisplay);
        Assert.Equal(800m, vm.AvailableCreditUSD);
        Assert.Equal(DateTime.Today.AddDays(45), vm.CreditDueDate);
        Assert.Equal("Activo", vm.CreditStatusDisplay);
        Assert.True(vm.CanCompleteCreditSale);
        Assert.True(vm.SelectCreditCustomerCommand.CanExecute(null));
        dialog.Verify(d => d.ShowError(
            "Cliente",
            It.Is<string>(message => message.Contains("cliente inactivo", StringComparison.OrdinalIgnoreCase))), Times.Once);
    }

    [Fact]
    public async Task PosViewModel_WhenCheckoutClosesWithoutPaying_ReflectsCustomerChangeInCartHeader()
    {
        var sale = DefaultCustomerSale();
        var sales = PreviewMock();
        sales.Setup(s => s.UpdateSaleCustomerAsync(SaleId, RegisteredCustomerId))
            .ReturnsAsync(() => RegisteredCustomerSale());
        sales.Setup(s => s.GetCreditProfileAsync(RegisteredCustomerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ActiveProfile());

        var products = new Mock<IProductService>();
        var payments = new Mock<IPaymentService>();
        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(Rate);
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCustomerPickerAsync(It.IsAny<int?>()))
            .ReturnsAsync(RegisteredCustomer());
        dialog.Setup(d => d.ShowModalAsync(It.IsAny<object>(), "RootDialog"))
            .Returns<object, string?>(async (content, _) =>
            {
                var vm = Assert.IsType<CheckoutViewModel>(content);
                await (vm.PendingPreview ?? Task.CompletedTask);
                await vm.SelectCreditCustomerCommand.ExecuteAsync(null);
                await AwaitCheckoutLoadsAsync(vm);
                return null; // cierra sin completar el cobro
            });

        var cart = new CartViewModel(sales.Object, rate.Object);
        WeakReferenceMessenger.Default.UnregisterAll(cart);
        cart.CurrentSale = sale;
        using var pos = new PosViewModel(
            sales.Object, products.Object, payments.Object, rate.Object, cart, Session(), dialog.Object);

        await pos.CheckoutCommand.ExecuteAsync(null);

        Assert.Equal("DIOni", cart.CustomerName);
        Assert.Equal("J-30123456-7", cart.CustomerCedula);
    }
}
