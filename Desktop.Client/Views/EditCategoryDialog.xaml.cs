using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views
{
    public partial class EditCategoryDialog : Window
    {
        public EditCategoryDialogViewModel ViewModel { get; }

        private Action<bool>? _closeHandler;

        public EditCategoryDialog(EditCategoryDialogViewModel viewModel)
        {
            InitializeComponent();
            ViewModel = viewModel;
            DataContext = ViewModel;

            // Mismo contrato de cierre que los demás modales de categorías (delegado con
            // desuscripción en OnClosed, sin lambdas vivas).
            _closeHandler = result =>
            {
                DialogResult = result;
            };
            ViewModel.RequestClose += _closeHandler;
        }

        private void EditCategoryDialog_Loaded(object sender, RoutedEventArgs e)
        {
            NameTextBox.Focus();
            NameTextBox.CaretIndex = NameTextBox.Text.Length;
        }

        private void EditCategoryDialog_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                ViewModel.CancelCommand.Execute(null);
                e.Handled = true;
                return;
            }

            // Enter guarda solo si el formulario es válido y hay cambios reales; con el
            // desplegable de padre abierto o el foco en un control nativo (combo, ítem del
            // combo o botón) se deja el Enter al control para abrir/elegir/activar.
            if (e.Key == Key.Enter &&
                !ParentCategoryComboBox.IsDropDownOpen &&
                Keyboard.FocusedElement is not (ComboBox or ComboBoxItem or Button) &&
                ViewModel.SaveCommand.CanExecute(null))
            {
                ViewModel.SaveCommand.Execute(null);
                e.Handled = true;
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_closeHandler != null)
            {
                ViewModel.RequestClose -= _closeHandler;
                _closeHandler = null;
            }

            ViewModel?.Dispose();
            base.OnClosed(e);
        }
    }
}
