using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class CreateCategoryDialog : Window
{
    public CreateCategoryDialogViewModel ViewModel { get; }

    private Action<bool>? _closeHandler;

    public CreateCategoryDialog(CreateCategoryDialogViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        InitializeComponent();
        ViewModel = viewModel;
        DataContext = ViewModel;

        // Mismo contrato de cierre que CategoryManagementDialog: delegado con desuscripción en
        // OnClosed (sin lambdas vivas) para no retener la ventana tras el cierre.
        _closeHandler = result =>
        {
            DialogResult = result;
        };
        ViewModel.RequestClose += _closeHandler;
    }

    private void CreateCategoryDialog_Loaded(object sender, RoutedEventArgs e)
    {
        NameTextBox.Focus();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ViewModel.CancelCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter &&
            ViewModel.CanSave &&
            ViewModel.CreateCommand.CanExecute(null) &&
            !ParentCategoryComboBox.IsDropDownOpen &&
            Keyboard.FocusedElement is not ComboBox &&
            Keyboard.FocusedElement is not ComboBoxItem &&
            Keyboard.FocusedElement is not Button)
        {
            ViewModel.CreateCommand.Execute(null);
            e.Handled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_closeHandler is not null)
        {
            ViewModel.RequestClose -= _closeHandler;
            _closeHandler = null;
        }

        ViewModel.Dispose();
        base.OnClosed(e);
    }
}
