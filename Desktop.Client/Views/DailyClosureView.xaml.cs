using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Desktop.Client.Views;

public partial class DailyClosureView : UserControl
{
    public DailyClosureView()
    {
        InitializeComponent();
    }

    private void AmountInput_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox textBox) return;

        // Select the current amount so typing replaces it instead of appending cents.
        textBox.Dispatcher.BeginInvoke(new Action(textBox.SelectAll), DispatcherPriority.Input);
    }

    private void AmountInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox textBox) return;

        // Keep the operator's flow: Enter advances to the next amount field.
        textBox.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        e.Handled = true;
    }
}
