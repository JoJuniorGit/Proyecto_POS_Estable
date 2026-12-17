using System;
using System.Windows;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class ChangeDistributionDialog : Window
{
    public ChangeDistributionDialog(ChangeDistributionViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        ViewModel = viewModel;
        DataContext = ViewModel;
        ViewModel.RequestClose += OnRequestClose;
    }

    public ChangeDistributionViewModel ViewModel { get; }

    private void OnRequestClose(object? sender, bool confirmed)
    {
        if (!IsVisible)
        {
            return;
        }

        if (confirmed)
        {
            DialogResult = true;
        }
        else
        {
            DialogResult = false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        base.OnClosed(e);
    }
}
