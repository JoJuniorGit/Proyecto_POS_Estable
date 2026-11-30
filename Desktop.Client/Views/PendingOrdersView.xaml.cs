using System;
using System.Windows;
using System.Windows.Controls;

namespace Desktop.Client.Views;

public partial class PendingOrdersView : UserControl
{
    public PendingOrdersView()
    {
        InitializeComponent();
    }

    private void PendingOrdersGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is DataGrid grid && grid.Columns.Count >= 4)
        {
            grid.Columns[1].Width = new DataGridLength(
                Math.Max(260d, e.NewSize.Width - 165d - 185d - 92d - 8d),
                DataGridLengthUnitType.Pixel);
        }
    }
}
