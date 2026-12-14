using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views
{
    public partial class CheckoutDialog : UserControl
    {
        public CheckoutDialog()
        {
            InitializeComponent();
        }

        private void Dialog_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape)
            {
                return;
            }

            // Un desplegable abierto (ComboBox de método de pago, cliente/anticipo o sub-modal)
            // consume Esc primero: cierra su propio popup y el cobro permanece abierto.
            if (HasOpenDropDown(this))
            {
                return;
            }

            e.Handled = true;

            if (DataContext is CheckoutViewModel viewModel)
            {
                viewModel.HandleEscape();
            }
        }

        private static bool HasOpenDropDown(DependencyObject parent)
        {
            int children = VisualTreeHelper.GetChildrenCount(parent);
            for (int index = 0; index < children; index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is ComboBox { IsDropDownOpen: true })
                {
                    return true;
                }

                if (HasOpenDropDown(child))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
