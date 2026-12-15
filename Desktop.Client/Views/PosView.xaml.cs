using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Messaging;
using Desktop.Client.Helpers;
using Desktop.Client.Messages;

namespace Desktop.Client.Views;

public partial class PosView : UserControl, IRecipient<CheckoutDialogClosedMessage>, IRecipient<CustomerPickerDialogClosedMessage>
{
    private KeyboardWedgeScannerListener? _scannerListener;
    private Window? _ownerWindow;

    public PosView()
    {
        InitializeComponent();
        Loaded += PosView_Loaded;
        Unloaded += PosView_Unloaded;
    }

    private void PosView_Loaded(object sender, RoutedEventArgs e)
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
        WeakReferenceMessenger.Default.RegisterAll(this);

        if (_ownerWindow != null)
        {
            _ownerWindow.PreviewKeyDown -= OwnerWindow_PreviewKeyDown;
        }
        _ownerWindow = Window.GetWindow(this);
        if (_ownerWindow != null)
        {
            _ownerWindow.PreviewKeyDown += OwnerWindow_PreviewKeyDown;
        }

        _scannerListener?.Dispose();
        _scannerListener = new KeyboardWedgeScannerListener(async code =>
        {
            if (DataContext is ViewModels.PosViewModel vm)
            {
                await vm.AddProductByCodeAsync(code);
                ProductSearch.FocusInput();
            }
        });
        _scannerListener.Attach(this);
    }

    private void PosView_Unloaded(object sender, RoutedEventArgs e)
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);

        if (_ownerWindow != null)
        {
            _ownerWindow.PreviewKeyDown -= OwnerWindow_PreviewKeyDown;
            _ownerWindow = null;
        }

        _scannerListener?.Dispose();
        _scannerListener = null;
    }

    private void OwnerWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (!IsVisible || !IsEnabled) return;
        if (DataContext is not ViewModels.PosViewModel vm) return;

        // Un modal (DialogHost o ventana hija) posee el teclado: sus atajos internos
        // (Esc, Enter, Ctrl+Enter) no se interceptan desde el POS. Al cerrarse, este
        // handler vuelve a quedar activo automáticamente.
        if (vm.HasOpenModalDialog) return;

        if (e.Key == Key.Escape)
        {
            HandleEscape(e, vm);
            return;
        }

        if (Keyboard.Modifiers != ModifierKeys.None) return;

        // Atajos enrutados a nivel de ventana: responden aunque un subcontrol (o el chrome)
        // haya perdido el foco y el InputBinding del PosView quede fuera del árbol de foco.
        switch (e.Key)
        {
            case Key.F1: ExecuteShortcut(e, vm.CheckoutCommand); break;
            case Key.F2: e.Handled = true; FocusSearch(); break;
            case Key.F3: ExecuteShortcut(e, vm.ChangeCustomerCommand); break;
            case Key.F4: ExecuteShortcut(e, vm.HoldOrderCommand); break;
            case Key.F5: ExecuteShortcut(e, vm.SyncExchangeRateCommand); break;
            case Key.F6: TryHandleManualPriceF6(e); break;
            case Key.F7: ExecuteShortcut(e, vm.TogglePriceListCommand); break;
            case Key.F8: ExecuteShortcut(e, vm.ClearCartCommand); break;
        }
    }

    private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;

        if (e.Key == Key.Escape && DataContext is ViewModels.PosViewModel vm && !vm.HasOpenModalDialog)
        {
            HandleEscape(e, vm);
            return;
        }

        if (e.Key == Key.F2)
        {
            e.Handled = true;
            FocusSearch();
            return;
        }

        if (e.Key == Key.F6 && Keyboard.Modifiers == ModifierKeys.None)
        {
            TryHandleManualPriceF6(e);
        }
    }

    private static void ExecuteShortcut(KeyEventArgs e, ICommand command)
    {
        e.Handled = true;
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    private void HandleEscape(KeyEventArgs e, ViewModels.PosViewModel vm)
    {
        // El buscador cierra primero su desplegable o limpia el texto (ya reenfoca solo).
        bool searchWillHandle = PosKeyboardRouting.SearchWillHandleEscape(
            ProductSearch.IsKeyboardFocusWithin,
            ProductSearch.IsOpen,
            ProductSearch.Text);

        // Una celda del carrito en edición conserva su Esc: DataGrid cancela primero el valor
        // tecleado y, en la siguiente pulsación, la vista recupera el buscador.
        bool cartCellIsEditing = CartGrid.IsKeyboardFocusWithin && Keyboard.FocusedElement is TextBox;

        if (!PosKeyboardRouting.ShouldViewHandleEscape(vm.HasOpenModalDialog, searchWillHandle, cartCellIsEditing))
        {
            return;
        }

        e.Handled = true;
        vm.CancelOrClearCommand.Execute(null);
        FocusSearch();
    }

    private void TryHandleManualPriceF6(KeyEventArgs e)
    {
        if (!IsVisible || !IsEnabled) return;
        var ownerWindow = _ownerWindow ?? Window.GetWindow(this);
        if (ownerWindow != null && !ownerWindow.IsActive) return;

        e.Handled = true;
        if (DataContext is ViewModels.PosViewModel vm)
        {
            Core.Common.TaskExtensions.SafeFireAndForget(
                vm.HandleManualPriceShortcutAsync(),
                "PosView.F6");
        }
    }

    private void FocusSearch_Click(object sender, RoutedEventArgs e)
    {
        FocusSearch();
    }

    /// <summary>Tras cerrar un modal, devuelve el teclado al buscador (no a la barra superior).</summary>
    public void Receive(CheckoutDialogClosedMessage message) => RestoreOperationalFocus();

    public void Receive(CustomerPickerDialogClosedMessage message) => RestoreOperationalFocus();

    private void RestoreOperationalFocus()
    {
        if (!IsVisible) return;
        FocusSearch();
    }

    private void FocusSearch()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            ProductSearch.FocusInput();
            ProductSearch.SelectAll();
        }), System.Windows.Threading.DispatcherPriority.Input);
    }



    /// <summary>
    /// Auto-focus and select-all when the Quantity editing TextBox appears (double-click).
    /// Typing/paste filtering lives in QuantityInputBehavior (XAML), bound to IsFractional.
    /// </summary>
    private void EditQuantityBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb)
        {
            tb.Focus();
            tb.SelectAll();
        }
    }

    private void DataGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        // Esc cancela la edicion: no debe confirmar ningun valor.
        if (e.EditAction == DataGridEditAction.Cancel) return;

        if (e.Row.DataContext is ViewModels.CartItemViewModel itemVm && DataContext is ViewModels.PosViewModel posVm)
        {
            // La columna Cant. es una DataGridTemplateColumn: WPF entrega un ContentPresenter como
            // EditingElement, no el TextBox del CellEditingTemplate. El texto vigente es el binding
            // QuantityText (UpdateSourceTrigger=PropertyChanged); sin esto la cantidad tipeada nunca
            // llega al servidor y la lista Mayor no se aplica al cumplir la cantidad mínima.
            _ = posVm.Cart.CommitItemQuantityFromTextAsync(itemVm.Id, itemVm.QuantityText);
        }
    }
}
