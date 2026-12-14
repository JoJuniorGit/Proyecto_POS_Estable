using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Desktop.Client.Messages;

namespace Desktop.Client.Views;

public partial class PendingOrdersView : UserControl, IRecipient<EditSaleDialogClosedMessage>
{
    public PendingOrdersView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        WeakReferenceMessenger.Default.Register(this);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }

    /// <summary>Tras cerrar el modal de edición, el buscador de pedidos recupera el teclado.</summary>
    public void Receive(EditSaleDialogClosedMessage message)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }), DispatcherPriority.Input);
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
