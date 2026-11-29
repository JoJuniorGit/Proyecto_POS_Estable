using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
        double height = Math.Max(680d, workArea.Height * 0.85d);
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
            SearchTextBox.Focus();
            SearchTextBox.SelectAll();
        }), DispatcherPriority.Input);
    }

    private void FocusSearchBox()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            SearchTextBox.Focus();
        }), DispatcherPriority.Input);
    }

    private async void SearchTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                if (_viewModel.IsSuggestionsOpen && LstSuggestions.Items.Count > 0)
                {
                    int nextIndex = Math.Min(LstSuggestions.SelectedIndex + 1, LstSuggestions.Items.Count - 1);
                    LstSuggestions.SelectedIndex = nextIndex < 0 ? 0 : nextIndex;
                    LstSuggestions.ScrollIntoView(LstSuggestions.SelectedItem);
                    e.Handled = true;
                }
                break;

            case Key.Up:
                if (_viewModel.IsSuggestionsOpen && LstSuggestions.Items.Count > 0)
                {
                    int prevIndex = LstSuggestions.SelectedIndex <= 0 ? 0 : LstSuggestions.SelectedIndex - 1;
                    LstSuggestions.SelectedIndex = prevIndex;
                    LstSuggestions.ScrollIntoView(LstSuggestions.SelectedItem);
                    e.Handled = true;
                }
                break;

            case Key.Enter:
                if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
                {
                    return;
                }

                e.Handled = true;
                await _viewModel.SubmitSearchOrScanAsync();
                break;
        }
    }

    private void LstSuggestions_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;

        var container = FindAncestor<ListBoxItem>(source);
        if (container?.DataContext is ProductQuickInfoDto product)
        {
            _viewModel.SelectedSuggestion = product;
            if (_viewModel.SelectSuggestionCommand.CanExecute(null))
            {
                _viewModel.SelectSuggestionCommand.Execute(null);
            }
            e.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void OnViewModelCloseRequested(object? sender, EventArgs e)
    {
        DialogResult = _viewModel.HasChanges;
        Close();
    }
}
