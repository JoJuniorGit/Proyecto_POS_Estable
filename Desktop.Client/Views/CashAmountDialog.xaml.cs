using System.Windows;
using System.Windows.Controls;
using Desktop.Client.Services;
using MaterialDesignThemes.Wpf;

namespace Desktop.Client.Views;

public partial class CashAmountDialog : UserControl
{
    public long Amount { get; private set; }
    private readonly long? _expectedAmount;

    public CashAmountDialog(string title, long? expectedAmount = null)
    {
        InitializeComponent();
        TitleText.Text = title;
        AmountCurrencyText.Text = CurrencyDisplay.LocalCurrencySymbol;
        _expectedAmount = expectedAmount;

        if (_expectedAmount.HasValue)
        {
            BtnKeepAmount.Content = BuildExpectedCashLabel(_expectedAmount.Value);
            BtnKeepAmount.Visibility = Visibility.Visible;
        }

        Loaded += (_, _) =>
        {
            AmountBox.Focus();
            AmountBox.SelectAll();
        };
    }

    /// <summary>
    /// Etiqueta del atajo de efectivo esperado: símbolo y separadores salen del perfil
    /// monetario vigente (local en Dual, primaria en Single), nunca de un literal.
    /// </summary>
    public static string BuildExpectedCashLabel(long expectedAmount)
        => $"Usar efectivo esperado ({CurrencyDisplay.FormatSecondary(expectedAmount)})";

    private void BtnKeepAmount_Click(object sender, RoutedEventArgs e)
    {
        if (_expectedAmount.HasValue)
        {
            AmountBox.Text = _expectedAmount.Value.ToString();
            AmountBox.Focus();
            AmountBox.SelectAll();
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (long.TryParse(AmountBox.Text, out long amount) && amount >= 0)
        {
            Amount = amount;
            DialogHost.CloseDialogCommand.Execute(true, this);
        }
        else
        {
            ErrorText.Text = "Ingrese un monto válido.";
            ErrorText.Visibility = Visibility.Visible;
        }
    }
}
