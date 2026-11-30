using System;
using System.Windows;
using System.Windows.Input;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

/// <summary>
/// Confirmación previa al hold del POS. No ejecuta la operación: solo devuelve el cliente
/// confirmado para que <c>PosViewModel.HoldOrderAsync</c> lo asigne y guarde el pedido.
/// </summary>
public partial class HoldSaleDialog : Window
{
    public HoldSaleDialog(HoldSaleDialogViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Activate();
        Focus();
    }

    private void ConfirmButton_Click(object sender, RoutedEventArgs e) => TryConfirm();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            TryConfirm();
            e.Handled = true;
        }
    }

    private void TryConfirm()
    {
        if (DataContext is not HoldSaleDialogViewModel viewModel || !viewModel.CanConfirm)
        {
            return;
        }

        viewModel.ConfirmCommand.Execute(null);
        if (viewModel.Result != null)
        {
            DialogResult = true;
        }
    }
}
