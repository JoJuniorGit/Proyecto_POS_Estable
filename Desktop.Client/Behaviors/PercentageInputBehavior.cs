using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Desktop.Client.Validation;

namespace Desktop.Client.Behaviors;

/// <summary>
/// Strict percentage editor for the cash-advance commission fields. It allows digits and one
/// decimal separator with up to two decimals, rejects letters/symbols/spaces/negatives on both
/// typing and paste, and normalizes the presentation when the field loses focus.
/// </summary>
public static class PercentageInputBehavior
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(PercentageInputBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) =>
        (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) =>
        element.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox textBox) return;

        if ((bool)e.NewValue)
        {
            textBox.PreviewTextInput -= OnPreviewTextInput;
            textBox.PreviewKeyDown -= OnPreviewKeyDown;
            textBox.LostKeyboardFocus -= OnLostKeyboardFocus;
            DataObject.RemovePastingHandler(textBox, OnPasting);

            textBox.PreviewTextInput += OnPreviewTextInput;
            textBox.PreviewKeyDown += OnPreviewKeyDown;
            textBox.LostKeyboardFocus += OnLostKeyboardFocus;
            DataObject.AddPastingHandler(textBox, OnPasting);
        }
        else
        {
            textBox.PreviewTextInput -= OnPreviewTextInput;
            textBox.PreviewKeyDown -= OnPreviewKeyDown;
            textBox.LostKeyboardFocus -= OnLostKeyboardFocus;
            DataObject.RemovePastingHandler(textBox, OnPasting);
        }
    }

    private static void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is not TextBox textBox) return;

        var inserted = e.Text;
        if (string.IsNullOrEmpty(inserted))
        {
            e.Handled = true;
            return;
        }

        if (inserted.Length == 1
            && inserted[0] is '.' or ','
            && (textBox.Text.Length == 0 || textBox.SelectionLength == textBox.Text.Length))
        {
            var separator = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
            textBox.Text = "0" + separator;
            textBox.CaretIndex = textBox.Text.Length;
            e.Handled = true;
            return;
        }

        var prospective = QuantityInputParser.BuildText(
            textBox.Text,
            textBox.SelectionStart,
            textBox.SelectionLength,
            inserted);

        if (!PercentageInputParser.IsValidTypingText(prospective))
        {
            e.Handled = true;
        }
    }

    private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
            || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            return;
        }

        if (e.Key is Key.Space or Key.OemMinus or Key.Subtract or Key.OemPlus or Key.Add)
        {
            e.Handled = true;
        }
    }

    private static void OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox textBox) return;

        var normalized = PercentageInputParser.Normalize(textBox.Text);
        if (string.Equals(textBox.Text, normalized, StringComparison.Ordinal))
        {
            return;
        }

        textBox.Text = normalized;
        textBox.CaretIndex = textBox.Text.Length;
    }

    private static void OnPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (sender is not TextBox textBox) return;

        if (!e.DataObject.GetDataPresent(DataFormats.Text))
        {
            e.CancelCommand();
            e.Handled = true;
            return;
        }

        var pasted = (string)e.DataObject.GetData(DataFormats.Text);
        if (string.IsNullOrEmpty(pasted))
        {
            e.CancelCommand();
            e.Handled = true;
            return;
        }

        if (pasted[0] is '.' or ',')
        {
            pasted = "0" + pasted;
        }

        var prospective = QuantityInputParser.BuildText(
            textBox.Text,
            textBox.SelectionStart,
            textBox.SelectionLength,
            pasted);

        if (!PercentageInputParser.IsValidPaste(prospective))
        {
            e.CancelCommand();
            e.Handled = true;
            return;
        }

        var caret = textBox.SelectionStart + pasted.Length;
        textBox.Text = prospective;
        textBox.CaretIndex = Math.Min(caret, textBox.Text.Length);
        e.CancelCommand();
        e.Handled = true;
    }
}
