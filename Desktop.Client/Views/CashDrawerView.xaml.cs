using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Desktop.Client.Views;

public partial class CashDrawerView : UserControl
{
    public CashDrawerView()
    {
        InitializeComponent();
    }

    private void MovementsGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled) return;

        // Forward wheel events past PerformantDataGrid's internal ScrollViewer so the outer
        // section ScrollViewer scrolls when the cursor is over the movements table.
        e.Handled = true;
        var eventArgs = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender
        };
        MainScrollViewer.RaiseEvent(eventArgs);
    }
}
