using Core.DTOs;
using Desktop.Client.ViewModels;
using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Desktop.Client.Views;

public partial class CustomerPickerDialog : Window
{
    public CustomerPickerViewModel ViewModel { get; }
    public CustomerDto? SelectedCustomer { get; private set; }

    private bool _isClosing;

    public CustomerPickerDialog(CustomerPickerViewModel viewModel)
    {
        InitializeComponent();
        ViewModel = viewModel;
        DataContext = viewModel;
        ApplyWorkAreaBounds();
        Closed += (s, e) =>
        {
            _isClosing = true;
            (DataContext as IDisposable)?.Dispose();
        };
    }

    /// <summary>
    /// La tarjeta visible mide 680x620 y el margen de 16 reserva la sombra. En pantallas
    /// pequeñas se respeta el 85% del área útil sin bajar del MinHeight usable.
    /// </summary>
    private void ApplyWorkAreaBounds()
    {
        double maxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height * 0.85);
        MaxHeight = maxHeight;

        if (Height > maxHeight)
            Height = maxHeight;
    }

    // El code-behind se limita a ergonomía de vista (foco, teclado, doble clic y DialogResult);
    // las reglas de negocio y validaciones viven en CustomerPickerViewModel.
    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        FocusInput(SearchBox, selectAll: false);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            // Esc siempre cierra el modal (incluida la pestaña de alta): el POS recupera el foco
            // al volver y nunca queda atrapado en un formulario a medio llenar.
            e.Handled = true;
            CloseWithResult(false);
            return;
        }

        if (e.Key != Key.Enter)
            return;

        bool controlPressed = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;

        if (ViewModel.IsCreateTab)
        {
            // En Nuevo Cliente solo Ctrl+Enter guarda; Enter suelto no envía formularios a medias.
            if (controlPressed)
            {
                e.Handled = true;
                _ = ExecutePrimaryActionAsync();
            }

            return;
        }

        if (controlPressed)
            return;

        bool searchSurfaceFocused = SearchBox.IsKeyboardFocusWithin || CustomerList.IsKeyboardFocusWithin;
        if (searchSurfaceFocused && ViewModel.CanConfirm && !ViewModel.IsSearching)
        {
            e.Handled = true;
            ConfirmSelection();
        }
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Down && e.Key != Key.Up)
            return;

        if (ViewModel.Customers.Count == 0)
            return;

        MoveSelection(e.Key == Key.Down ? 1 : -1);
        e.Handled = true;
    }

    private void MoveSelection(int delta)
    {
        int currentIndex = ViewModel.SelectedCustomer is null
            ? -1
            : ViewModel.Customers.IndexOf(ViewModel.SelectedCustomer);

        int nextIndex = currentIndex < 0
            ? (delta > 0 ? 0 : ViewModel.Customers.Count - 1)
            : Math.Clamp(currentIndex + delta, 0, ViewModel.Customers.Count - 1);

        var next = ViewModel.Customers[nextIndex];
        ViewModel.SelectedCustomer = next;
        CustomerList.ScrollIntoView(next);
    }

    private void CustomerList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is not CustomerDto customer)
            return;

        ViewModel.SelectedCustomer = customer;
        e.Handled = true;
        ConfirmSelection();
    }

    private async Task ExecutePrimaryActionAsync()
    {
        if (ViewModel.IsCreating)
            return;

        if (!ViewModel.IsCreateTab)
        {
            ConfirmSelection();
            return;
        }

        await ViewModel.CreateCustomerCommand.ExecuteAsync(null);

        // Alt+F4 o Cancelar pudieron cerrar la ventana mientras la petición estaba en vuelo.
        if (_isClosing)
            return;

        if (ViewModel.HasCreateValidationErrors)
        {
            FocusFirstInvalidField();
            return;
        }

        // Alta exitosa: el cliente ya quedó seleccionado en el ViewModel y se asigna al cerrar.
        if (ViewModel.SelectedCustomer is not null && ViewModel.IsSearchTab)
            ConfirmSelection();
    }

    private void FocusFirstInvalidField()
    {
        if (ViewModel.CedulaError is not null)
        {
            FocusInput(CedulaDigitsBox, selectAll: true);
            return;
        }

        if (ViewModel.NameError is not null)
        {
            FocusInput(NameBox, selectAll: true);
            return;
        }

        if (ViewModel.PhoneError is not null)
            FocusInput(PhoneBox, selectAll: true);
    }

    private void ConfirmSelection()
    {
        if (_isClosing || ViewModel.SelectedCustomer is null)
            return;

        SelectedCustomer = ViewModel.SelectedCustomer;
        CloseWithResult(true);
    }

    private void Header_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
            return;

        // No arrastrar cuando el clic nace en el botón de cierre.
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) is not null)
            return;

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // El botón se liberó antes de iniciar el arrastre; no hay nada que recuperar.
        }
    }

    private void SearchTab_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SwitchToSearch();
        FocusInput(SearchBox, selectAll: false);
    }

    private void CreateTab_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SwitchToCreate();
        FocusInput(CedulaDigitsBox, selectAll: false);
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ClearSearchCommand.Execute(null);
        FocusInput(SearchBox, selectAll: false);
    }

    private void QuickCreate_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.StartCreateFromSearchCommand.Execute(null);

        if (ViewModel.PrefillTarget == "cedula")
            FocusInput(CedulaDigitsBox, selectAll: true);
        else
            FocusInput(NameBox, selectAll: true);
    }

    private async void Confirm_Click(object sender, RoutedEventArgs e)
    {
        await ExecutePrimaryActionAsync();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        CloseWithResult(false);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        CloseWithResult(false);
    }

    private void FocusInput(Control control, bool selectAll)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            control.Focus();
            Keyboard.Focus(control);

            if (selectAll && control is TextBox textBox)
                textBox.SelectAll();
        }), DispatcherPriority.Input);
    }

    private void CloseWithResult(bool result)
    {
        if (_isClosing)
            return;

        _isClosing = true;

        try
        {
            DialogResult = result;
        }
        catch (InvalidOperationException)
        {
            // Ventana abierta sin ShowDialog: el cierre simple conserva la semántica de cancelar.
            Close();
        }
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
                return match;

            source = VisualTreeHelper.GetParent(source);
        }

        return null;
    }
}
