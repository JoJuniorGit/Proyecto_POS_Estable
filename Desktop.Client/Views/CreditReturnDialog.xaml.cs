using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class CreditReturnDialog : UserControl
{
    public CreditReturnDialog()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Valida el texto que quedaría en el campo cantidad: formato por tipo de producto
    /// (enteros vs. hasta 3 decimales) y tope en la cantidad vendida. La usan tecleo y pegado.
    /// </summary>
    public static bool IsQuantityChangeAllowed(
        string? currentText,
        int selectionStart,
        int selectionLength,
        string? insertedText,
        CreditReturnLineViewModel? line)
    {
        if (line is null)
        {
            return false;
        }

        string proposed = ComposeCandidateText(currentText, selectionStart, selectionLength, insertedText);
        if (!AdjustStockDialog.IsQuantityTextAllowed(proposed, line.IsFractional))
        {
            return false;
        }

        return CheckoutViewModel.ParseAmount(proposed) <= line.MaxQuantity;
    }

    private static string ComposeCandidateText(
        string? currentText,
        int selectionStart,
        int selectionLength,
        string? insertedText)
    {
        var text = currentText ?? string.Empty;
        int start = Math.Clamp(selectionStart, 0, text.Length);
        int length = Math.Clamp(selectionLength, 0, text.Length - start);
        return text.Remove(start, length).Insert(start, insertedText ?? string.Empty);
    }

    private void QuantityInput_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox textBox)
        {
            return;
        }

        // Los handlers se re-adjuntan en cada carga para que el reciclaje de plantillas no los duplique.
        textBox.PreviewTextInput -= QuantityInput_PreviewTextInput;
        textBox.PreviewTextInput += QuantityInput_PreviewTextInput;
        DataObject.RemovePastingHandler(textBox, QuantityInput_Pasting);
        DataObject.AddPastingHandler(textBox, QuantityInput_Pasting);
    }

    private void QuantityInput_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.DataContext is not CreditReturnLineViewModel line)
        {
            return;
        }

        if (!IsQuantityChangeAllowed(textBox.Text, textBox.SelectionStart, textBox.SelectionLength, e.Text, line))
        {
            e.Handled = true;
        }
    }

    private void QuantityInput_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.DataContext is not CreditReturnLineViewModel line)
        {
            return;
        }

        var pastedText = GetPastedText(e.SourceDataObject);
        if (pastedText is null
            || !IsQuantityChangeAllowed(textBox.Text, textBox.SelectionStart, textBox.SelectionLength, pastedText, line))
        {
            e.CancelCommand();
        }
    }

    private static string? GetPastedText(IDataObject dataObject)
    {
        if (dataObject.GetDataPresent(DataFormats.UnicodeText))
        {
            return dataObject.GetData(DataFormats.UnicodeText) as string;
        }

        return dataObject.GetDataPresent(DataFormats.Text)
            ? dataObject.GetData(DataFormats.Text) as string
            : null;
    }
}
