using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views
{
    public partial class CategoryManagementDialog : Window
    {
        public CategoryManagementDialogViewModel ViewModel { get; }

        private Action<bool>? _closeHandler;

        public CategoryManagementDialog(CategoryManagementDialogViewModel viewModel)
        {
            InitializeComponent();
            ViewModel = viewModel;
            DataContext = ViewModel;

            // 8.179-T2 (S3): mismo contrato de cierre que RegisterSupplierDialog (delegado con
            // desuscripción en OnClosed, sin lambdas vivas); el resultado lleva si hubo cambios.
            _closeHandler = result =>
            {
                DialogResult = result;
            };
            ViewModel.RequestClose += _closeHandler;
        }

        private void CategoryManagementDialog_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                ViewModel.CloseCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (e.Key != Key.F2 && e.Key != Key.Enter)
            {
                return;
            }

            // En Enter, el foco en un control interactivo conserva su comportamiento nativo
            // (activar el botón, elegir en el combo, buscar); F2 siempre edita el nodo.
            if (e.Key == Key.Enter && IsInteractiveElement(Keyboard.FocusedElement))
            {
                return;
            }

            if (ViewModel.SelectedCategory is { } category &&
                ViewModel.EditCategoryCommand.CanExecute(category))
            {
                ViewModel.EditCategoryCommand.Execute(category);
                e.Handled = true;
            }
        }

        private void CategoryTree_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            // El doble clic sobre las acciones de la fila (+ Subcategoría/Editar/papelera) no debe
            // abrir el editor del nodo; el clic en zona vacía del ListBox tampoco.
            var source = e.OriginalSource as DependencyObject;
            if (FindAncestor<Button>(source) is not null || FindAncestor<ListBoxItem>(source) is null)
            {
                return;
            }

            if (ViewModel.SelectedCategory is { } category &&
                ViewModel.EditCategoryCommand.CanExecute(category))
            {
                ViewModel.EditCategoryCommand.Execute(category);
                e.Handled = true;
            }
        }

        private static bool IsInteractiveElement(IInputElement? focused) =>
            focused is TextBoxBase or ComboBox or ComboBoxItem or Button;

        private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
        {
            while (current is not null)
            {
                if (current is T match)
                {
                    return match;
                }

                current = current is Visual
                    ? VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current);
            }

            return null;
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
