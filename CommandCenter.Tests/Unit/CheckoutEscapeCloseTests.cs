using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using ISalesService = Desktop.Client.Services.ISalesService;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Cierre inteligente con Esc del modal de cobro: inmediato sin pagos, con confirmación cuando
/// hay pagos cargados y bloqueado mientras la venta se está guardando.
/// </summary>
public class CheckoutEscapeCloseTests
{
    private static CheckoutViewModel CreateCheckout(Mock<IDialogService> dialog, int payments = 0)
    {
        var sales = new Mock<ISalesService>();
        var sale = new SaleDto { Id = 0, TotalUSD = 100m, AppliedRate = 50m };
        var vm = new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto>(),
            sales.Object,
            currentExchangeRate: 50m,
            dialogService: dialog.Object);

        // Aislamiento del bus global compartido entre pruebas.
        WeakReferenceMessenger.Default.UnregisterAll(vm);

        for (int index = 0; index < payments; index++)
        {
            vm.Payments.Add(new CheckoutPaymentItem(
                new SalePaymentDto(1, 2m, 100m, null),
                "Efectivo",
                100m,
                isCash: true,
                amountUsd: 2m));
        }

        return vm;
    }

    [Fact]
    public void Escape_WithoutPayments_ClosesImmediatelyWithoutConfirmation()
    {
        var dialog = new Mock<IDialogService>();
        using var vm = CreateCheckout(dialog);

        vm.HandleEscape();

        dialog.Verify(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        dialog.Verify(d => d.CloseCurrentModal(null), Times.Once);
    }

    [Fact]
    public void Escape_WithPayments_DeclinedConfirmation_StaysOpenAndKeepsPayments()
    {
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(false);
        using var vm = CreateCheckout(dialog, payments: 1);

        vm.HandleEscape();

        // El mensaje pide confirmación explícita antes de descartar los pagos cargados.
        dialog.Verify(d => d.ShowConfirm(
            CheckoutViewModel.DiscardPaymentsTitle,
            CheckoutViewModel.DiscardPaymentsConfirmation), Times.Once);
        dialog.Verify(d => d.CloseCurrentModal(It.IsAny<object?>()), Times.Never);
        Assert.Single(vm.Payments);
    }

    [Fact]
    public void Escape_WithPayments_AcceptedConfirmation_ClosesAndDiscardsPayments()
    {
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        using var vm = CreateCheckout(dialog, payments: 2);

        vm.HandleEscape();

        dialog.Verify(d => d.CloseCurrentModal(null), Times.Once);
        Assert.Empty(vm.Payments);
    }

    [Fact]
    public void Escape_WhileProcessing_IsIgnored()
    {
        var dialog = new Mock<IDialogService>();
        using var vm = CreateCheckout(dialog, payments: 1);
        vm.IsProcessing = true;

        vm.HandleEscape();

        dialog.Verify(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        dialog.Verify(d => d.CloseCurrentModal(It.IsAny<object?>()), Times.Never);
        Assert.Single(vm.Payments);
    }

    [Fact]
    public void Escape_WithoutDialogService_WithPayments_DoesNotCloseSilently()
    {
        var sales = new Mock<ISalesService>();
        using var vm = new CheckoutViewModel(
            new SaleDto { Id = 0, TotalUSD = 100m, AppliedRate = 50m },
            new ObservableCollection<PaymentMethodDto>(),
            sales.Object,
            currentExchangeRate: 50m,
            dialogService: null);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        vm.Payments.Add(new CheckoutPaymentItem(new SalePaymentDto(1, 2m, 100m, null), "Efectivo", 100m, true, 2m));

        // No hay UI con la que confirmar: nunca se descartan pagos en silencio.
        vm.HandleEscape();

        Assert.Single(vm.Payments);
    }

    [Fact]
    public async Task CheckoutCommand_AfterModalCloses_AsksPosToRestoreSearchFocus()
    {
        var mockSales = new Mock<ISalesService>();
        var mockProducts = new Mock<IProductService>();
        var mockPayments = new Mock<IPaymentService>();
        var mockRate = new Mock<IExchangeRateService>();
        var mockDialog = new Mock<IDialogService>();

        mockRate.SetupGet(r => r.CurrentRate).Returns(60m);
        var sale = new SaleDto
        {
            Id = 301,
            Status = "Draft",
            TotalUSD = 10m,
            Items = new List<SaleItemDto>
            {
                new() { Id = 1, ProductId = 1, ProductName = "Item", Quantity = 1, UnitPrice = 10m, Subtotal = 10m }
            }
        };

        mockSales.Setup(s => s.StartSaleAsync(It.IsAny<int?>())).ReturnsAsync(sale);
        mockSales.Setup(s => s.GetSaleAsync(301)).ReturnsAsync(sale);
        mockSales.Setup(s => s.UpdateItemQuantityAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<decimal>()))
            .ReturnsAsync(sale);
        mockDialog.Setup(d => d.ShowModalAsync(It.IsAny<CheckoutViewModel>(), "RootDialog"))
            .ReturnsAsync((object?)null);

        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Name = "Cajero", Role = UserRole.Cashier }, "token");

        var cart = new CartViewModel(mockSales.Object, mockRate.Object);
        WeakReferenceMessenger.Default.UnregisterAll(cart);
        cart.CurrentSale = sale;

        using var posVm = new PosViewModel(
            mockSales.Object,
            mockProducts.Object,
            mockPayments.Object,
            mockRate.Object,
            cart,
            session,
            mockDialog.Object);

        var recipient = new object();
        bool focusRequested = false;
        WeakReferenceMessenger.Default.Register<CheckoutDialogClosedMessage>(
            recipient, (_, _) => focusRequested = true);

        try
        {
            await posVm.CheckoutCommand.ExecuteAsync(null);
        }
        finally
        {
            WeakReferenceMessenger.Default.UnregisterAll(recipient);
        }

        Assert.True(focusRequested);
    }

    [Fact]
    public void CheckoutDialog_InterceptsEscapeBeforeCancelButtonsAndYieldsOpenDropDowns()
    {
        string xaml = ReadView("CheckoutDialog.xaml");
        string codeBehind = ReadView("CheckoutDialog.xaml.cs");

        Assert.Contains("PreviewKeyDown=\"Dialog_PreviewKeyDown\"", xaml, StringComparison.Ordinal);
        // Ningún botón IsCancel puede cerrar el modal saltándose la confirmación.
        Assert.DoesNotContain("IsCancel=\"True\"", xaml, StringComparison.Ordinal);

        Assert.Contains("Key.Escape", codeBehind, StringComparison.Ordinal);
        Assert.Contains("viewModel.HandleEscape();", codeBehind, StringComparison.Ordinal);
        Assert.Contains("IsDropDownOpen", codeBehind, StringComparison.Ordinal);

        // Un desplegable abierto se evalúa antes de marcar el evento como manejado.
        int dropDownCheck = codeBehind.IndexOf("HasOpenDropDown(this)", StringComparison.Ordinal);
        int handled = codeBehind.IndexOf("e.Handled = true", StringComparison.Ordinal);
        Assert.True(dropDownCheck >= 0, "Falta la verificación de desplegables abiertos.");
        Assert.True(handled > dropDownCheck, "El modal debe ceder Esc al desplegable antes de manejarlo.");
    }

    private static string ReadView(string fileName)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", fileName);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró Desktop.Client/Views/{fileName}.");
    }
}
