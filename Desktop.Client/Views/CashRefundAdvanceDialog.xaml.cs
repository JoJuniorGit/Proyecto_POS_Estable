using System;
using System.Windows;
using Core.Common;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class CashRefundAdvanceDialog : Window
{
    public CashRefundAdvanceDialog(CashRefundAdvanceViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        ViewModel = viewModel;
        DataContext = ViewModel;
        ViewModel.RequestClose += OnRequestClose;
        Loaded += OnLoaded;
    }

    public CashRefundAdvanceViewModel ViewModel { get; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.InitializeAsync().SafeFireAndForget("CashRefundAdvanceDialog.Init");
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
        base.OnClosed(e);
    }
}
