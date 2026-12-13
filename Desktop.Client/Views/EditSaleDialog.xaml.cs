using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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
        PreviewKeyDown += OnWindowPreviewKeyDown;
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
        if (ItemsDataGrid.SelectedItem == null)
        {
            SelectRow(0);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        PreviewKeyDown -= OnWindowPreviewKeyDown;
        _viewModel.CloseRequested -= OnViewModelCloseRequested;
        _viewModel.ProductAddedOrUpdated -= OnProductAddedOrUpdated;
        _viewModel.FocusSearchRequested -= OnFocusSearchRequested;
        _viewModel.SelectAllSearchRequested -= OnSelectAllSearchRequested;
        _viewModel.Dispose();
    }

    private void OnProductAddedOrUpdated(object? sender, EditableSaleItemVm item)
    {
        if (ItemsDataGrid != null)
        {
            ItemsDataGrid.SelectedItem = item;
            ItemsDataGrid.ScrollIntoView(item);
        }

        FocusSearchBox();
    }

    private void OnFocusSearchRequested(object? sender, EventArgs e) => FocusSearchBox();

    private void OnSelectAllSearchRequested(object? sender, EventArgs e) => FocusSearchAndSelect();

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var selectedItem = ItemsDataGrid?.SelectedItem as EditableSaleItemVm;
        var shortcut = EditSaleDialogKeyboard.Resolve(
            e.Key,
            isEditableTextFocus: Keyboard.FocusedElement is TextBoxBase,
            isSearchSuggestionsOpen: ProductSearch.IsOpen,
            hasSelectedItem: selectedItem != null,
            isSelectedLineQuantityLocked: selectedItem?.IsQuantityLocked == true,
            canSave: _viewModel.SaveCommand.CanExecute(null),
            itemCount: _viewModel.Items.Count);

        if (!shortcut.Handled)
        {
            return;
        }

        // Se consume antes de ejecutar: F2/F4/F8 y Supr nunca alcanzan al POS de fondo.
        e.Handled = true;

        switch (shortcut.Action)
        {
            case EditSaleDialogKeyAction.FocusSearch:
                FocusSearchAndSelect();
                break;
            case EditSaleDialogKeyAction.Save:
                _viewModel.SaveCommand.Execute(null);
                break;
            case EditSaleDialogKeyAction.Cancel:
                _viewModel.CloseCommand.Execute(null);
                break;
            case EditSaleDialogKeyAction.MoveSelection:
                MoveSelection(shortcut.SelectionDelta);
                break;
            case EditSaleDialogKeyAction.IncreaseQuantity:
                AdjustSelectedQuantity(1);
                break;
            case EditSaleDialogKeyAction.DecreaseQuantity:
                AdjustSelectedQuantity(-1);
                break;
            case EditSaleDialogKeyAction.RemoveItem:
                RemoveSelectedItem();
                break;
        }
    }

    private void FocusSearchAndSelect()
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

    private void MoveSelection(int delta)
    {
        int count = _viewModel.Items.Count;
        if (count == 0)
        {
            return;
        }

        int current = ItemsDataGrid.SelectedIndex;
        int next = current < 0 ? 0 : Math.Clamp(current + delta, 0, count - 1);
        SelectRow(next);
    }

    private void SelectRow(int index)
    {
        if (index < 0 || index >= _viewModel.Items.Count)
        {
            return;
        }

        var item = _viewModel.Items[index];
        ItemsDataGrid.SelectedItem = item;
        ItemsDataGrid.ScrollIntoView(item);
    }

    private void AdjustSelectedQuantity(int direction)
    {
        if (ItemsDataGrid.SelectedItem is not EditableSaleItemVm item || item.IsQuantityLocked)
        {
            return;
        }

        if (direction > 0)
        {
            item.IncreaseQuantityCommand.Execute(null);
        }
        else if (item.CanDecrease)
        {
            item.DecreaseQuantityCommand.Execute(null);
        }
    }

    private void RemoveSelectedItem()
    {
        int index = ItemsDataGrid.SelectedIndex;
        if (index < 0 || index >= _viewModel.Items.Count)
        {
            return;
        }

        _viewModel.Items[index].RemoveItemCommand.Execute(null);

        if (_viewModel.Items.Count == 0)
        {
            ItemsDataGrid.SelectedItem = null;
            return;
        }

        SelectRow(Math.Min(index, _viewModel.Items.Count - 1));
    }

    private void OnViewModelCloseRequested(object? sender, EventArgs e)
    {
        DialogResult = _viewModel.HasChanges;
        Close();
    }
}
