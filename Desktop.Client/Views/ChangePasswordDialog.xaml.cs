using System.Linq;
using System.Windows;

namespace Desktop.Client.Views;

public partial class ChangePasswordDialog : Window
{
    public string CurrentPassword => CurrentPasswordBox.Password;
    public string NewPassword => NewPasswordBox.Password;

    public ChangePasswordDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => CurrentPasswordBox.Focus();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(CurrentPasswordBox.Password))
        {
            ShowError("Ingrese su contraseña actual.");
            return;
        }

        if (string.IsNullOrWhiteSpace(NewPasswordBox.Password))
        {
            ShowError("Ingrese una nueva contraseña.");
            return;
        }

        if (NewPasswordBox.Password != ConfirmPasswordBox.Password)
        {
            ShowError("La nueva contraseña y su confirmación no coinciden.");
            return;
        }

        if (NewPasswordBox.Password.Length < 8)
        {
            ShowError("La nueva contraseña debe tener al menos 8 caracteres.");
            return;
        }

        if (!NewPasswordBox.Password.Any(char.IsLetter))
        {
            ShowError("La nueva contraseña debe incluir al menos una letra.");
            return;
        }

        if (!NewPasswordBox.Password.Any(char.IsDigit))
        {
            ShowError("La nueva contraseña debe incluir al menos un número.");
            return;
        }

        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
