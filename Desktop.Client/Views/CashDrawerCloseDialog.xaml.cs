using System;
using System.Globalization;
using System.Windows;
using Desktop.Client.Helpers;
using Desktop.Client.Services;

namespace Desktop.Client.Views;

/// <summary>
/// T4 (Paso 13 / 8.188, S2): arqueo de cierre de la sesión de caja. El conteo Bs.S es obligatorio
/// y el USD es opcional; sin el segundo, el cierre conserva el comportamiento previo.
/// </summary>
public partial class CashDrawerCloseDialog : Window
{
    public CashDrawerCloseDialog(
        decimal exchangeRate,
        decimal currentBalanceBsS,
        decimal? currentBalanceUsd,
        bool showExpectedBalances = true)
    {
        InitializeComponent();

        RateText.Text = $"Tasa: {CurrencyDisplay.LocalCurrencyCode} {CurrencyDisplay.Number(exchangeRate, 2)} / {CurrencyDisplay.PrimaryCurrencyCode}";

        // Model A (S1): only Admin may see expected/available cash figures. Non-Admin closers
        // get a blind dialog with no expected strip or inline expected hint.
        ExpectedStrip.Visibility = showExpectedBalances ? Visibility.Visible : Visibility.Collapsed;
        ExpectedLocalInline.Visibility = showExpectedBalances ? Visibility.Visible : Visibility.Collapsed;
        if (showExpectedBalances)
        {
            ExpectedLocalCaption.Text = $"EFECTIVO ESPERADO {CurrencyDisplay.LocalCurrencyCode}";
            ExpectedLocalAmount.Text = CurrencyDisplay.FormatSecondary(currentBalanceBsS);
            ExpectedLocalInline.Text = $"Esperado: {CurrencyDisplay.FormatSecondary(currentBalanceBsS)}";
            ExpectedUsdCaption.Text = $"EFECTIVO ESPERADO {CurrencyDisplay.PrimaryCurrencyCode}";
            ExpectedUsdAmount.Text = currentBalanceUsd.HasValue
                ? CurrencyDisplay.FormatPrimary(currentBalanceUsd.Value)
                : "No disponible";
        }
        else
        {
            ExpectedLocalAmount.Text = string.Empty;
            ExpectedLocalInline.Text = string.Empty;
            ExpectedUsdAmount.Text = string.Empty;
        }

        LocalFieldLabel.Text = $"Efectivo contado ({CurrencyDisplay.LocalCurrencySymbol} / Moneda local)";
        LocalCurrencyAdornmentText.Text = CurrencyDisplay.LocalCurrencySymbol;
        UsdFieldLabel.Text = $"Efectivo contado ({CurrencyDisplay.PrimaryCurrencyCode})";
        UsdCurrencyAdornmentText.Text = CurrencyDisplay.PrimaryCurrencySymbol;
        UsdOptionalNoteText.Text = $"El conteo en {CurrencyDisplay.PrimaryCurrencyCode} es opcional; si se deja vacío, el cierre se registra únicamente con el conteo en moneda local.";

        Loaded += (_, _) => LocalAmountBox.Focus();
    }

    public decimal ActualClosingBalanceLocal { get; private set; }

    public decimal? ActualClosingBalanceUsd { get; private set; }

    /// <summary>Model A (S2): optional next-shift opening fund captured in the dialog (blank = legacy).</summary>
    public decimal? NextOpeningFundLocal { get; private set; }

    public decimal? NextOpeningFundUsd { get; private set; }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseAmount(LocalAmountBox.Text, out decimal local) || local < 0m)
        {
            ShowError($"Ingrese un conteo válido de efectivo {CurrencyDisplay.LocalCurrencyCode} (mayor o igual a cero).");
            return;
        }

        decimal? usd = null;
        if (!string.IsNullOrWhiteSpace(UsdAmountBox.Text))
        {
            if (!TryParseAmount(UsdAmountBox.Text, out decimal parsedUsd) || parsedUsd < 0m)
            {
                ShowError($"Ingrese un conteo válido de efectivo {CurrencyDisplay.PrimaryCurrencyCode} (mayor o igual a cero) o déjelo vacío.");
                return;
            }

            usd = parsedUsd;
        }

        // Model A (S2): fondo inicial del siguiente turno opcional por moneda (vacío = legacy, 0 = apertura en cero).
        decimal? nextOpeningFundLocal = null;
        if (!string.IsNullOrWhiteSpace(NextOpeningFundLocalBox.Text))
        {
            if (!TryParseAmount(NextOpeningFundLocalBox.Text, out decimal parsedLocal) || parsedLocal < 0m)
            {
                ShowError("Ingrese un fondo inicial siguiente turno válido en moneda local (mayor o igual a cero) o déjelo vacío.");
                return;
            }

            nextOpeningFundLocal = parsedLocal;
        }

        decimal? nextOpeningFundUsd = null;
        if (!string.IsNullOrWhiteSpace(NextOpeningFundUsdBox.Text))
        {
            if (!TryParseAmount(NextOpeningFundUsdBox.Text, out decimal parsedUsdFund) || parsedUsdFund < 0m)
            {
                ShowError($"Ingrese un fondo inicial siguiente turno válido en {CurrencyDisplay.PrimaryCurrencyCode} (mayor o igual a cero) o déjelo vacío.");
                return;
            }

            nextOpeningFundUsd = parsedUsdFund;
        }

        ActualClosingBalanceLocal = local;
        ActualClosingBalanceUsd = usd;
        NextOpeningFundLocal = nextOpeningFundLocal;
        NextOpeningFundUsd = nextOpeningFundUsd;
        DialogResult = true;
    }

    private static bool TryParseAmount(string? text, out decimal value)
        => DesktopMoneyParser.TryParse(text, out value);

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
