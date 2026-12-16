using System;
using System.Windows;
using System.Windows.Controls;
using Desktop.Client.Helpers;
using Desktop.Client.Services;
using MaterialDesignThemes.Wpf;

namespace Desktop.Client.Views;

public partial class CashTransactionDialog : UserControl
{
    public decimal Amount { get; private set; }
    public string Reason { get; private set; } = string.Empty;

    public bool IsIncome { get; }
    public bool IsWithdrawal { get; }

    public CashTransactionDialog(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        IsWithdrawal = IsWithdrawalTitle(title);
        IsIncome = !IsWithdrawal && IsIncomeTitle(title);

        InitializeComponent();
        TitleText.Text = ResolveTitle(title);
        AmountCurrencyText.Text = CurrencyDisplay.LocalCurrencySymbol;
        ConfirmButton.Content = ResolveConfirmLabel(title);
    }

    /// <summary>
    /// Los llamadores históricos pasan títulos en inglés; el modal muestra siempre el título
    /// operativo en español y conserva el original cuando no reconoce la intención.
    /// </summary>
    public static string ResolveTitle(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        if (IsWithdrawalTitle(title))
        {
            return "Retiro de caja";
        }

        return IsIncomeTitle(title) ? "Ingreso de caja" : title;
    }

    public static string ResolveConfirmLabel(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        if (IsWithdrawalTitle(title))
        {
            return "Confirmar retiro";
        }

        return IsIncomeTitle(title) ? "Confirmar ingreso" : "Confirmar";
    }

    private static bool IsWithdrawalTitle(string title)
        => title.Contains("Out", StringComparison.OrdinalIgnoreCase)
           || title.Contains("Withdraw", StringComparison.OrdinalIgnoreCase)
           || title.Contains("Retiro", StringComparison.OrdinalIgnoreCase);

    private static bool IsIncomeTitle(string title)
        => title.Contains("In (", StringComparison.OrdinalIgnoreCase)
           || title.Contains("Add", StringComparison.OrdinalIgnoreCase)
           || title.Contains("Ingreso", StringComparison.OrdinalIgnoreCase);

    private void ReasonBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ReasonCounter.Text = $"{ReasonBox.Text.Length} / 40";
    }

    public static bool TryParseAmount(string? text, out decimal amount)
    {
        if (!DesktopMoneyParser.TryParse(text, out amount) || amount <= 0m)
        {
            amount = 0m;
            return false;
        }

        return true;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(AmountBox.Text))
        {
            ShowError("Ingrese un monto válido.");
            return;
        }

        if (!TryParseAmount(AmountBox.Text, out decimal amount))
        {
            ShowError("El monto debe ser un número positivo mayor que cero.");
            return;
        }

        if (string.IsNullOrWhiteSpace(ReasonBox.Text))
        {
            ShowError("Ingrese un motivo o descripción.");
            ReasonBox.Focus();
            return;
        }

        Amount = amount;
        string reasonText = ReasonBox.Text.Trim();
        if (reasonText.Length > 40)
        {
            reasonText = reasonText.Substring(0, 40).Trim();
        }
        Reason = reasonText;

        DialogHost.CloseDialogCommand.Execute(true, this);
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
