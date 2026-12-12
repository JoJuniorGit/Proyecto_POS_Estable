using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Threading;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class EditSaleDialog : Window
{
    private readonly EditSaleDialogViewModel _viewModel = new();

    public bool HasChanges => _viewModel.HasChanges;
    public IEnumerable<UpdateSaleItemDto>? ModifiedItems => _viewModel.ModifiedItems;

    public EditSaleDialog()
    {
        InitializeComponent();
        ApplyResponsiveSize(SystemParameters.WorkArea);
        DataContext = _viewModel;
        _viewModel.CloseRequested += OnViewModelCloseRequested;
        _viewModel.ProductAddedOrUpdated += OnProductAddedOrUpdated;
        _viewModel.FocusSearchRequested += OnFocusSearchRequested;
        _viewModel.SelectAllSearchRequested += OnSelectAllSearchRequested;
        Loaded += OnLoaded;
        Closed += OnWindowClosed;
    }

    public static Size CalculateDialogSize(Rect workArea)
    {
        double width = Math.Max(960d, Math.Min(workArea.Width * 0.85d, 1600d));
        double height = Math.Max(680d, workArea.Height * 0.90d);
        return new Size(
            Math.Min(width, workArea.Width),
            Math.Min(height, workArea.Height));
    }

    private void ApplyResponsiveSize(Rect workArea)
    {
        var size = CalculateDialogSize(workArea);
        Width = size.Width;
        Height = size.Height;
    }

    public void LoadSale(SaleDto sale, decimal exchangeRate, IProductService? productService = null)
    {
        _viewModel.LoadSale(sale, exchangeRate, productService);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var workArea = SystemParameters.WorkArea;
        ApplyResponsiveSize(workArea);
        if (Owner is not { IsVisible: true })
        {
            Left = workArea.Left + (workArea.Width - Width) / 2d;
            Top = workArea.Top + (workArea.Height - Height) / 2d;
        }

        FocusSearchBox();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _viewModel.CloseRequested -= OnViewModelCloseRequested;
        _viewModel.ProductAddedOrUpdated -= OnProductAddedOrUpdated;
        _viewModel.FocusSearchRequested -= OnFocusSearchRequested;
        _viewModel.SelectAllSearchRequested -= OnSelectAllSearchRequested;
        _viewModel.Dispose();
    }

    private void OnProductAddedOrUpdated(object? sender, EditableSaleItemVm item)
    {
        ItemsDataGrid?.ScrollIntoView(item);
        FocusSearchBox();
    }

    private void OnFocusSearchRequested(object? sender, EventArgs e) => FocusSearchBox();

    private void OnSelectAllSearchRequested(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            ProductSearch.FocusInput();
            ProductSearch.SelectAll();
        }), DispatcherPriority.Input);
    }

    private void FocusSearchBox()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            ProductSearch.FocusInput();
        }), DispatcherPriority.Input);
    }

    private void OnViewModelCloseRequested(object? sender, EventArgs e)
    {
        DialogResult = _viewModel.HasChanges;
        Close();
    }
}
