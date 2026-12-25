using System.Windows.Controls;
using System.Windows.Input;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class NewCreditDebtDialog : UserControl
{
    public NewCreditDebtDialog()
    {
        InitializeComponent();
    }

    private void Dialog_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not NewCreditDebtDialogViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Escape && !vm.IsProcessing && vm.CloseCommand.CanExecute(null))
        {
            vm.CloseCommand.Execute(null);
            e.Handled = true;
        }
    }
}
