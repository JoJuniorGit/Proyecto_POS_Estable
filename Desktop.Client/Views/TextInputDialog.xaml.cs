using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MaterialDesignThemes.Wpf;

namespace Desktop.Client.Views;

public partial class TextInputDialog : UserControl
{
    public TextInputDialog(string prompt, string hint = "Name", string? subtitle = null)
    {
        InitializeComponent();
        PromptText.Text = prompt;
        SubtitleText.Text = subtitle ?? string.Empty;
        SubtitleText.Visibility = string.IsNullOrWhiteSpace(subtitle)
            ? Visibility.Collapsed
            : Visibility.Visible;
        PlaceholderText.Text = hint;

        Loaded += (_, _) =>
        {
            InputTextBox.Focus();
            InputTextBox.SelectAll();
        };
    }

    private void InputTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        if (!string.IsNullOrWhiteSpace(InputTextBox.Text))
        {
            DialogHost.CloseDialogCommand.Execute(InputTextBox.Text, this);
        }
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        DialogHost.CloseDialogCommand.Execute(InputTextBox.Text, this);
    }
}
