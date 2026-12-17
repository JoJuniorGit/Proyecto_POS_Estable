using System;
using System.Windows;
using System.Windows.Controls;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Services;
using MaterialDesignThemes.Wpf;

namespace Desktop.Client.Views;

public partial class CashTransactionDialog : UserControl
{
    public decimal Amount { get; private set; }
    public string Reason { get; private set; } = string.Empty;
    public string? ReferenceNumber { get; private set; }
    public bool RequiresReference { get; }
    public string? PaymentMethodName { get; }

    public bool IsIncome { get; }
    public bool IsWithdrawal { get; }

    public CashTransactionDialog(string title)
        : this(title, paymentMethodName: null, requiresReference: false)
    {
    }

    public CashTransactionDialog(string title, string? paymentMethodName, bool requiresReference)
    {
        ArgumentNullException.ThrowIfNull(title);
        IsWithdrawal = IsWithdrawalTitle(title);
        IsIncome = !IsWithdrawal && IsIncomeTitle(title);
        PaymentMethodName = string.IsNullOrWhiteSpace(paymentMethodName) ? null : paymentMethodName.Trim();
        RequiresReference = requiresReference;

        InitializeComponent();
        TitleText.Text = ResolveTitle(title);
        AmountCurrencyText.Text = CurrencyDisplay.LocalCurrencySymbol;
        ConfirmButton.Content = ResolveConfirmLabel(title);
        ReferenceLabel.Text = RequiresReference ? "Referencia *" : "Referencia (opcional)";
        ReferencePlaceholder.Text = RequiresReference
            ? "N° de referencia requerido (mín. 5)"
            : "N° de comprobante (opcional)";
        ReferenceBox.ToolTip = ReferencePlaceholder.Text;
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

    private void ReferenceBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ReferenceErrorText != null)
        {
            ReferenceErrorText.Visibility = Visibility.Collapsed;
        }
        if (ErrorText != null)
        {
            ErrorText.Visibility = Visibility.Collapsed;
        }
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
        ReferenceErrorText.Visibility = Visibility.Collapsed;
        ErrorText.Visibility = Visibility.Collapsed;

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

        string? reference = PaymentReferenceRules.Normalize(ReferenceBox.Text);
        if (RequiresReference && reference is null)
        {
            ShowReferenceError(CreditPaymentReferencePolicy.RequiredMessage(PaymentMethodName));
            ReferenceBox.Focus();
            return;
        }
        if (RequiresReference && !PaymentReferenceRules.MeetsMinimumLength(reference))
        {
            ShowReferenceError(PaymentReferenceRules.MinimumLengthMessageFor(PaymentMethodName));
            ReferenceBox.Focus();
            return;
        }

        if (string.IsNullOrWhiteSpace(ReasonBox.Text))
        {
            ShowError("Ingrese un motivo o descripción.");
            ReasonBox.Focus();
            return;
        }

        Amount = amount;
        ReferenceNumber = reference;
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

    private void ShowReferenceError(string message)
    {
        ReferenceErrorText.Text = message;
        ReferenceErrorText.Visibility = Visibility.Visible;
        ShowError(message);
    }
}
