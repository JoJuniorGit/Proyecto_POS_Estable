using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class PendingPickupsView : UserControl
{
    private PendingPickupsViewModel? _vm;

    public PendingPickupsView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as PendingPickupsViewModel);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachViewModel();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachViewModel();
        AttachViewModel(e.NewValue as PendingPickupsViewModel);
    }

    private void AttachViewModel(PendingPickupsViewModel? vm)
    {
        if (ReferenceEquals(_vm, vm)) return;

        DetachViewModel();
        _vm = vm;

        if (_vm == null) return;

        _vm.RequestClipboardCopy += OnRequestClipboardCopy;
    }

    private void DetachViewModel()
    {
        if (_vm == null) return;

        _vm.RequestClipboardCopy -= OnRequestClipboardCopy;
        _vm = null;
    }

    private void PickupsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is DataGrid grid && grid.Columns.Count >= 7)
        {
            // Keep CLIENTE column filling available width without horizontal scrollbars.
            grid.Columns[2].Width = new DataGridLength(
                Math.Max(220d, e.NewSize.Width - 135d - 140d - 155d - 150d - 130d - 90d - 12d),
                DataGridLengthUnitType.Pixel);
        }
    }

    private void PickupsGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        // The eye button owns its click; clicking the row keeps opening the same detail drawer.
        if (FindAncestor<Button>(source) is not null)
        {
            return;
        }

        if (FindAncestor<DataGridRow>(source) is not { Item: PendingPickupClientDto pickup })
        {
            return;
        }

        if (DataContext is PendingPickupsViewModel vm)
        {
            vm.OpenDetailCommand.Execute(pickup);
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

    private void OnRequestClipboardCopy(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            // The Windows clipboard is a shared OS resource that another process may be
            // holding; a failed copy must never break the dispatch workflow.
            Core.Logging.ClientStateLogger.LogWarning(
                $"[PendingPickupsView] Error al copiar al portapapeles: {ex.Message}");
        }
    }
}
