using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Desktop.Client.Helpers;

namespace Desktop.Client.Views;

public partial class PosView : UserControl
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
            }
        });
        _scannerListener.Attach(this);
    }

    private void PosView_Unloaded(object sender, RoutedEventArgs e)
    {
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
        if (e.Key == Key.F6 && Keyboard.Modifiers == ModifierKeys.None)
        {
            TryHandleManualPriceF6(e);
        }
    }

    private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {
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

    private void FocusSearch()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            SearchInput.Focus();
            SearchInput.SelectAll();
        }), System.Windows.Threading.DispatcherPriority.Input);
    }



    /// <summary>
    /// Auto-focus and select-all when the Quantity editing TextBox appears (double-click).
    /// Wires PreviewTextInput and DataObject.Pasting handlers for strict quantity validation.
    /// </summary>
    private void EditQuantityBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb)
        {
            tb.Focus();
            tb.SelectAll();

            tb.PreviewTextInput -= EditQuantityBox_PreviewTextInput;
            tb.PreviewTextInput += EditQuantityBox_PreviewTextInput;

            DataObject.RemovePastingHandler(tb, EditQuantityBox_Pasting);
            DataObject.AddPastingHandler(tb, EditQuantityBox_Pasting);
        }
    }

    private void EditQuantityBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is TextBox tb && tb.DataContext is ViewModels.CartItemViewModel itemVm)
        {
            string proposedText = GetProposedText(tb, e.Text);
            if (!IsQuantityTextValid(proposedText, itemVm.Model.IsFractional))
            {
                e.Handled = true;
            }
        }
    }

    private void EditQuantityBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (sender is TextBox tb && tb.DataContext is ViewModels.CartItemViewModel itemVm)
        {
            if (e.DataObject.GetDataPresent(typeof(string)))
            {
                string pasteText = e.DataObject.GetData(typeof(string)) as string ?? string.Empty;
                string proposedText = GetProposedText(tb, pasteText);

                if (!IsQuantityTextValid(proposedText, itemVm.Model.IsFractional))
                {
                    e.CancelCommand();
                    e.Handled = true;
                }
            }
            else
            {
                e.CancelCommand();
                e.Handled = true;
            }
        }
    }

    private static string GetProposedText(TextBox tb, string newText)
    {
        string currentText = tb.Text ?? string.Empty;
        int selectionStart = tb.SelectionStart;
        int selectionLength = tb.SelectionLength;

        if (selectionLength > 0 && selectionStart + selectionLength <= currentText.Length)
        {
            currentText = currentText.Remove(selectionStart, selectionLength);
        }

        return currentText.Insert(selectionStart, newText);
    }

    private static bool IsQuantityTextValid(string text, bool isFractional)
    {
        if (string.IsNullOrEmpty(text)) return true;

        int separatorCount = 0;
        int separatorIndex = -1;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '.' || c == ',')
            {
                if (!isFractional) return false;
                separatorCount++;
                separatorIndex = i;
                if (separatorCount > 1) return false;
            }
            else if (c < '0' || c > '9')
            {
                return false;
            }
        }

        // Max 3 decimal digits
        if (separatorIndex >= 0)
        {
            int decimalDigits = text.Length - 1 - separatorIndex;
            if (decimalDigits > 3) return false;
        }

        return true;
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
