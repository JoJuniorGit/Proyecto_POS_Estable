using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Core.DTOs;
using Desktop.Client.ViewModels;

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
                Math.Max(260d, e.NewSize.Width - 165d - 185d - 200d - 8d),
                DataGridLengthUnitType.Pixel);
        }
    }

    private void PendingOrdersGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        // Action buttons own their click: Cobrar, Ver and the overflow menu never open the drawer.
        if (FindAncestor<Button>(source) is not null)
        {
            return;
        }

        if (FindAncestor<DataGridRow>(source) is not { Item: SaleDto sale })
        {
            return;
        }

        if (DataContext is PendingOrdersViewModel vm)
        {
            vm.OpenDetailCommand.Execute(sale);
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void MoreActionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: not null } button)
        {
            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            button.ContextMenu.IsOpen = true;
            e.Handled = true;
        }
    }
}
