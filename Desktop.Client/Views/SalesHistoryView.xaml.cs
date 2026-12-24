using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class SalesHistoryView : UserControl
{
    public SalesHistoryView()
    {
        InitializeComponent();
        Loaded += SalesHistoryView_Loaded;
        Unloaded += SalesHistoryView_Unloaded;
    }

    private void SalesHistoryView_Loaded(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not Window window) return;
        window.PreviewKeyDown -= Window_PreviewKeyDown;
        window.PreviewKeyDown += Window_PreviewKeyDown;
    }

    private void SalesHistoryView_Unloaded(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is Window window)
        {
            window.PreviewKeyDown -= Window_PreviewKeyDown;
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || DataContext is not SalesHistoryViewModel vm) return;

        if (vm.IsDetailOpen)
        {
            vm.CloseDetailCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (!vm.IsFilterFlyoutOpen) return;
        vm.CloseFilterFlyoutCommand.Execute(null);
        e.Handled = true;
    }

    private void FilterFlyoutPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            Dispatcher.BeginInvoke(() => DraftCashierCombo.Focus());
        }
    }
}
