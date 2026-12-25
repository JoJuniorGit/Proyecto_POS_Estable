using System.Windows.Controls;
using System.Windows.Input;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class AddReceivableLineDialog : UserControl
{
    public AddReceivableLineDialog()
    {
        InitializeComponent();
    }

    private void Dialog_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not AddReceivableLineDialogViewModel vm)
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
