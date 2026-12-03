using System;
using System.Windows;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class RegisterReturnDialog : Window
{
    public RegisterReturnDialog(RegisterReturnViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        ViewModel = viewModel;
        DataContext = ViewModel;
        ViewModel.RequestClose += OnRequestClose;
    }

    public RegisterReturnViewModel ViewModel { get; }

    private void OnRequestClose(object? sender, bool _)
    {
        if (IsVisible)
        {
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        base.OnClosed(e);
    }
}
