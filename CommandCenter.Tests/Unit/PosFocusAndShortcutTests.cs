using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Foco y atajos del POS: Esc se consume en la vista solo cuando no pertenece a un modal ni al
/// buscador, y al cerrar el selector de cliente el POS recupera explícitamente el buscador.
/// </summary>
public class PosFocusAndShortcutTests
{
    [Fact]
    public void Escape_ViewHandlesItOnlyWithoutModalAndWithoutSearchOwner()
    {
        Assert.True(PosKeyboardRouting.ShouldViewHandleEscape(hasOpenModal: false, searchWillHandleEscape: false, cartCellIsEditing: false));
        Assert.False(PosKeyboardRouting.ShouldViewHandleEscape(hasOpenModal: true, searchWillHandleEscape: false, cartCellIsEditing: false));
        Assert.False(PosKeyboardRouting.ShouldViewHandleEscape(hasOpenModal: false, searchWillHandleEscape: true, cartCellIsEditing: false));
    }

    [Fact]
    public void Escape_WhileEditingACartCell_StaysWithTheGridToCancelTheEdit()
    {
        Assert.False(PosKeyboardRouting.ShouldViewHandleEscape(
            hasOpenModal: false, searchWillHandleEscape: false, cartCellIsEditing: true));
    }

    [Fact]
    public void Escape_BelongsToTheSearchBoxOnlyWhenFocusedAndPopupOpenOrTextPresent()
    {
        Assert.True(PosKeyboardRouting.SearchWillHandleEscape(searchHasFocus: true, isPopupOpen: true, text: null));
        Assert.True(PosKeyboardRouting.SearchWillHandleEscape(searchHasFocus: true, isPopupOpen: false, text: "harina"));
        Assert.False(PosKeyboardRouting.SearchWillHandleEscape(searchHasFocus: false, isPopupOpen: true, text: "harina"));
        Assert.False(PosKeyboardRouting.SearchWillHandleEscape(searchHasFocus: true, isPopupOpen: false, text: "  "));
        Assert.False(PosKeyboardRouting.SearchWillHandleEscape(searchHasFocus: true, isPopupOpen: false, text: null));
    }

    [Fact]
    public async Task ChangeCustomer_WhenPickerIsCancelled_NotifiesPosToRestoreFocus()
    {
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCustomerPickerAsync(It.IsAny<int?>()))
            .ReturnsAsync((CustomerDto?)null);
        using var vm = CreatePosViewModel(dialog);

        Assert.Equal(1, await RunAndCountFocusRestoreAsync(vm));
    }

    [Fact]
    public async Task ChangeCustomer_WhenCustomerIsSelected_NotifiesPosToRestoreFocus()
    {
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCustomerPickerAsync(It.IsAny<int?>()))
            .ReturnsAsync(new CustomerDto { Id = 9, Name = "Maria" });
        using var vm = CreatePosViewModel(dialog);

        Assert.Equal(1, await RunAndCountFocusRestoreAsync(vm));
    }

    [Fact]
    public void HasOpenModalDialog_TracksTheDialogService()
    {
        var dialog = new Mock<IDialogService>();
        dialog.SetupGet(d => d.HasOpenModalDialog).Returns(true);
        using var vm = CreatePosViewModel(dialog);

        Assert.True(vm.HasOpenModalDialog);
    }

    [Fact]
    public void PosView_RoutesShortcutsFromTheOwnerWindowAndRefocusesTheSearchBox()
    {
        string codeBehind = ReadFile("Desktop.Client", "Views", "PosView.xaml.cs");
        string searchBox = ReadFile("Desktop.Client", "Controls", "ProductSearchBox.xaml.cs");

        // Los atajos ya no dependen de que el foco esté dentro del PosView.
        Assert.Contains("OwnerWindow_PreviewKeyDown", codeBehind, StringComparison.Ordinal);
        Assert.Contains("vm.HasOpenModalDialog", codeBehind, StringComparison.Ordinal);
        Assert.Contains("vm.CheckoutCommand", codeBehind, StringComparison.Ordinal);
        Assert.Contains("vm.ChangeCustomerCommand", codeBehind, StringComparison.Ordinal);
        Assert.Contains("vm.HoldOrderCommand", codeBehind, StringComparison.Ordinal);

        // Esc consume y devuelve el foco al buscador; el cierre de modales dispara el mismo refoco.
        Assert.Contains("HandleEscape(e, vm);", codeBehind, StringComparison.Ordinal);
        Assert.Contains("Receive(CustomerPickerDialogClosedMessage message) => RestoreOperationalFocus();", codeBehind, StringComparison.Ordinal);
        Assert.Contains("DispatcherPriority.Input", codeBehind, StringComparison.Ordinal);
        Assert.Contains("Keyboard.Focus(InputBox)", searchBox, StringComparison.Ordinal);
    }

    [Fact]
    public void CustomerPicker_FocusesItsSearchBoxAndEscAlwaysCloses()
    {
        string xaml = ReadFile("Desktop.Client", "Views", "CustomerPickerDialog.xaml");
        string codeBehind = ReadFile("Desktop.Client", "Views", "CustomerPickerDialog.xaml.cs");

        Assert.Contains("FocusManager.FocusedElement=\"{Binding ElementName=SearchBox}\"", xaml, StringComparison.Ordinal);

        int escape = codeBehind.IndexOf("Key.Escape", StringComparison.Ordinal);
        int end = codeBehind.IndexOf("return;", escape, StringComparison.Ordinal);
        Assert.True(escape >= 0 && end > escape, "No se encontró el bloque de Escape del selector.");
        string escapeBlock = codeBehind[escape..end];
        Assert.Contains("CloseWithResult(false);", escapeBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("IsCreating", escapeBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void MainShell_KeepsChromeAndNonInteractiveWrappersOutOfTheFocusTree()
    {
        string xaml = ReadFile("Desktop.Client", "MainWindow.xaml");

        Assert.Contains("Focusable=\"False\"", xaml, StringComparison.Ordinal);
        Assert.Contains("<ContentControl x:Name=\"MainContent\" Focusable=\"False\"/>", xaml, StringComparison.Ordinal);
        int drawer = xaml.IndexOf("<materialDesign:DrawerHost", StringComparison.Ordinal);
        Assert.True(drawer > 0, "No se encontró el DrawerHost raíz.");
        int drawerTagEnd = xaml.IndexOf('>', drawer);
        Assert.Contains("Focusable=\"False\"", xaml[drawer..drawerTagEnd], StringComparison.Ordinal);
        Assert.Contains("Focusable=\"False\"", xaml[..drawer], StringComparison.Ordinal);
    }

    private static PosViewModel CreatePosViewModel(Mock<IDialogService> dialog)
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.UpdateSaleCustomerAsync(It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync((int saleId, int customerId) => new SaleDto
            {
                Id = saleId,
                CustomerId = customerId,
                CustomerName = "Maria"
            });

        var rate = new Mock<IExchangeRateService>();
        var cart = new CartViewModel(sales.Object, rate.Object);
        WeakReferenceMessenger.Default.UnregisterAll(cart);
        cart.CurrentSale = new SaleDto { Id = 10, CustomerId = 3, CustomerName = "Cliente" };

        var vm = new PosViewModel(
            sales.Object,
            new Mock<IProductService>().Object,
            new Mock<IPaymentService>().Object,
            rate.Object,
            cart,
            new UserSession(),
            dialog.Object);

        WeakReferenceMessenger.Default.UnregisterAll(vm);
        return vm;
    }

    private static async Task<int> RunAndCountFocusRestoreAsync(PosViewModel vm)
    {
        var recipient = new object();
        int notified = 0;
        WeakReferenceMessenger.Default.Register<CustomerPickerDialogClosedMessage>(
            recipient, (_, _) => notified++);

        try
        {
            await vm.ChangeCustomerCommand.ExecuteAsync(null);
        }
        finally
        {
            WeakReferenceMessenger.Default.UnregisterAll(recipient);
        }

        return notified;
    }

    private static string ReadFile(params string[] parts)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(new[] { current.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró {Path.Combine(parts)}.");
    }
}
