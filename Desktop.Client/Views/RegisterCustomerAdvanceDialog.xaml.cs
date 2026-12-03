using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Core.Common;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class RegisterCustomerAdvanceDialog : Window
{
    public RegisterCustomerAdvanceDialog(RegisterCustomerAdvanceViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        ViewModel = viewModel;
        DataContext = ViewModel;
        ViewModel.RequestClose += OnRequestClose;
        Loaded += OnLoaded;
    }

    public RegisterCustomerAdvanceViewModel ViewModel { get; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        MaxHeight = Math.Max(480, SystemParameters.WorkArea.Height * 0.88);
        ViewModel.InitializeAsync().SafeFireAndForget("RegisterCustomerAdvanceDialog.Init");
        if (!ViewModel.HasSelectedCustomer)
        {
            Dispatcher.BeginInvoke(() =>
            {
                CustomerSearchBox.Focus();
                CustomerSearchBox.SelectAll();
            }, DispatcherPriority.Input);
        }
    }

    private void ChangeCustomerButton_Click(object sender, RoutedEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            CustomerSearchBox.Focus();
        }, DispatcherPriority.Input);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnRequestClose(object? sender, bool _)
    {
        if (IsVisible)
        {
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Loaded -= OnLoaded;
        ViewModel.RequestClose -= OnRequestClose;
        ViewModel.Dispose();
        base.OnClosed(e);
    }
}
