using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Desktop.Client.Validation;

namespace Desktop.Client.Behaviors;

/// <summary>Input families guarded by <see cref="NumericInputBehavior"/>.</summary>
public enum InputKind
{
    Integer,
    Decimal,
    Money,
    TimeHHmm,
    CedulaRif,
    Phone,
    CurrencyCode
}

/// <summary>
/// Attached behavior for strict typing and paste filtering on structured inputs.
/// The pure <see cref="IsValidCandidate"/> rule is shared by PreviewTextInput (typing),
/// PreviewKeyDown (Space/sign keys) and DataObject.Pasting (whole-text validation), so
/// letters, "e/E" exponent notation, signs and spaces never reach the bound text.
/// Paste policy: cancel-on-invalid (never strip-and-apply), matching QuantityInputBehavior;
/// oversized pastes are cancelled by the candidate length check instead of being truncated,
/// which keeps codes (Cédula/RIF, currency) from being silently cut mid-value.
/// Money candidates stay compatible with DesktopMoneyParser semantics: a single separator
/// is always decimal ("1.500" -> 1.5) while multi-separator texts group thousands before
/// the last separator. The 12-integer-digit cap mirrors the §6 money ceiling.
/// </summary>
public static class NumericInputBehavior
{
    public const int MoneyMaxIntegerDigits = 12;

    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(NumericInputBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static readonly DependencyProperty KindProperty =
        DependencyProperty.RegisterAttached(
            "Kind",
            typeof(InputKind),
            typeof(NumericInputBehavior),
            new PropertyMetadata(InputKind.Integer));

    public static readonly DependencyProperty MaxDecimalsProperty =
        DependencyProperty.RegisterAttached(
            "MaxDecimals",
            typeof(int),
            typeof(NumericInputBehavior),
            new PropertyMetadata(2));

    public static bool GetIsEnabled(DependencyObject element) =>
        (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) =>
        element.SetValue(IsEnabledProperty, value);

    public static InputKind GetKind(DependencyObject element) =>
        (InputKind)element.GetValue(KindProperty);

    public static void SetKind(DependencyObject element, InputKind value) =>
        element.SetValue(KindProperty, value);

    public static int GetMaxDecimals(DependencyObject element) =>
        (int)element.GetValue(MaxDecimalsProperty);

    public static void SetMaxDecimals(DependencyObject element, int value) =>
        element.SetValue(MaxDecimalsProperty, value);

    // ------------------------------------------------------------------
    // Pure candidate rule (testable without any STA/UI pump).
    // Empty text is always a valid intermediate typing state.
    // ------------------------------------------------------------------
    public static bool IsValidCandidate(
        string? proposedText,
        InputKind kind,
        int maxDecimalPlaces = 2,
        int maxLength = 0)
    {
        if (string.IsNullOrEmpty(proposedText))
        {
            return true;
        }

        if (maxLength > 0 && proposedText.Length > maxLength)
        {
            return false;
        }

        return kind switch
        {
            InputKind.Integer => IsIntegerCandidate(proposedText),
            InputKind.Decimal => IsDecimalCandidate(proposedText, Math.Max(0, maxDecimalPlaces)),
            InputKind.Money => IsMoneyCandidate(proposedText, Math.Max(0, maxDecimalPlaces)),
            InputKind.TimeHHmm => IsTimeCandidate(proposedText),
            InputKind.CedulaRif => proposedText.All(IsCedulaRifChar),
            InputKind.Phone => IsPhoneCandidate(proposedText),
            InputKind.CurrencyCode => proposedText.All(character => character is >= 'A' and <= 'Z'),
            _ => false
        };
    }

    private static bool IsIntegerCandidate(string text) =>
        text.All(char.IsAsciiDigit);

    private static bool IsDecimalCandidate(string text, int maxDecimalPlaces)
    {
        if (!text.All(character => char.IsAsciiDigit(character) || character is '.' or ','))
        {
            return false;
        }

        var separatorCount = text.Count(character => character is '.' or ',');
        if (separatorCount > 1)
        {
            return false;
        }

        if (separatorCount == 0)
        {
            return true;
        }

        var separatorIndex = text.IndexOfAny(['.', ',']);
        return text.Length - separatorIndex - 1 <= maxDecimalPlaces;
    }

    private static bool IsMoneyCandidate(string text, int maxDecimalPlaces)
    {
        if (!text.All(character => char.IsAsciiDigit(character) || character is '.' or ','))
        {
            return false;
        }

        // Parser-compatible: adjacent separators are malformed groupings.
        for (var i = 1; i < text.Length; i++)
        {
            if (text[i] is '.' or ',' && text[i - 1] is '.' or ',')
            {
                return false;
            }
        }

        var separatorCount = text.Count(character => character is '.' or ',');
        if (separatorCount == 0)
        {
            return text.Length <= MoneyMaxIntegerDigits;
        }

        if (separatorCount == 1)
        {
            var separatorIndex = text.IndexOfAny(['.', ',']);
            var integerDigits = separatorIndex;
            var decimalDigits = text.Length - separatorIndex - 1;
            // A 3-digit tail still types as a local-thousands candidate ("1.500"); the
            // bound parser decides the final value. Four or more decimals never type.
            return integerDigits <= MoneyMaxIntegerDigits
                   && decimalDigits <= Math.Max(3, maxDecimalPlaces);
        }

        var lastSeparatorIndex = Math.Max(text.LastIndexOf('.'), text.LastIndexOf(','));
        var decimalPartLength = text.Length - lastSeparatorIndex - 1;
        if (decimalPartLength > maxDecimalPlaces)
        {
            return false;
        }

        return IsValidThousandsPart(text[..lastSeparatorIndex]);
    }

    private static bool IsValidThousandsPart(string integerPart)
    {
        var hasDot = integerPart.Contains('.');
        var hasComma = integerPart.Contains(',');
        if (hasDot && hasComma)
        {
            return false;
        }

        var groups = integerPart.Split(hasDot ? '.' : ',');
        if (groups.Length == 0 || groups[0].Length is < 1 or > 3 || !groups[0].All(char.IsAsciiDigit))
        {
            return false;
        }

        var integerDigits = groups[0].Length;
        for (var i = 1; i < groups.Length; i++)
        {
            // Last group may be partial while typing ("1.500.0,00"); middle groups are complete.
            var isLast = i == groups.Length - 1;
            if ((!isLast && groups[i].Length != 3) || (isLast && groups[i].Length is < 1 or > 3)
                || !groups[i].All(char.IsAsciiDigit))
            {
                return false;
            }

            integerDigits += groups[i].Length;
        }

        return integerDigits <= MoneyMaxIntegerDigits;
    }

    private static bool IsTimeCandidate(string text)
    {
        if (text.Length > 5 || text.Count(character => character == ':') > 1)
        {
            return false;
        }

        var colonIndex = text.IndexOf(':');
        if (colonIndex < 0)
        {
            return text.All(char.IsAsciiDigit)
                   && text.Length <= 2
                   && (text.Length < 2 || ParseTwoDigits(text, 0) <= 23);
        }

        var hourPart = text[..colonIndex];
        var minutePart = text[(colonIndex + 1)..];
        if (hourPart.Length is < 1 or > 2 || !hourPart.All(char.IsAsciiDigit)
            || minutePart.Length > 2 || !minutePart.All(char.IsAsciiDigit))
        {
            return false;
        }

        var hour = hourPart.Length == 2 ? ParseTwoDigits(hourPart, 0) : hourPart[0] - '0';
        if (hour > 23)
        {
            return false;
        }

        return minutePart.Length < 2 || ParseTwoDigits(minutePart, 0) <= 59;
    }

    private static int ParseTwoDigits(string text, int start) =>
        (text[start] - '0') * 10 + (text[start + 1] - '0');

    private static bool IsCedulaRifChar(char character) =>
        character is (>= '0' and <= '9') or '-' or 'V' or 'E' or 'J' or 'G' or 'P'
            or 'v' or 'e' or 'j' or 'g' or 'p';

    private static bool IsPhoneCandidate(string text)
    {
        var plusCount = text.Count(character => character == '+');
        if (plusCount > 1 || (plusCount == 1 && text[0] != '+'))
        {
            return false;
        }

        return text.All(character =>
            char.IsAsciiDigit(character) || character is '+' or '-' or ' ' or '(' or ')');
    }

    // ------------------------------------------------------------------
    // Attached wiring (typing, keys, paste).
    // ------------------------------------------------------------------
    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox textBox)
        {
            return;
        }

        textBox.PreviewTextInput -= OnPreviewTextInput;
        textBox.PreviewKeyDown -= OnPreviewKeyDown;
        DataObject.RemovePastingHandler(textBox, OnPasting);

        if ((bool)e.NewValue)
        {
            textBox.PreviewTextInput += OnPreviewTextInput;
            textBox.PreviewKeyDown += OnPreviewKeyDown;
            DataObject.AddPastingHandler(textBox, OnPasting);
        }
    }

    private static void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is not TextBox textBox)
        {
            return;
        }

        var kind = GetKind(textBox);
        var inserted = NormalizeInserted(e.Text ?? string.Empty, kind);
        if (inserted.Length == 0)
        {
            e.Handled = true;
            return;
        }

        if (inserted.Length == 1
            && inserted[0] is '.' or ','
            && kind is InputKind.Decimal or InputKind.Money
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

        if (!IsValidCandidate(prospective, kind, GetMaxDecimals(textBox), textBox.MaxLength))
        {
            e.Handled = true;
        }
    }

    private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox textBox)
        {
            return;
        }

        // Preserve Ctrl+A/C/V/X and navigation/editing keys untouched.
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
            || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            return;
        }

        var kind = GetKind(textBox);
        if (kind == InputKind.Phone)
        {
            return;
        }

        if (e.Key is Key.Space or Key.OemMinus or Key.Subtract or Key.OemPlus or Key.Add)
        {
            e.Handled = true;
        }
    }

    private static void OnPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (sender is not TextBox textBox)
        {
            return;
        }

        if (!e.DataObject.GetDataPresent(DataFormats.Text))
        {
            e.CancelCommand();
            e.Handled = true;
            return;
        }

        var kind = GetKind(textBox);
        var pasted = NormalizeInserted((string)e.DataObject.GetData(DataFormats.Text) ?? string.Empty, kind);
        if (pasted.Length == 0)
        {
            e.CancelCommand();
            e.Handled = true;
            return;
        }

        if (kind is InputKind.Decimal or InputKind.Money && pasted[0] is '.' or ',')
        {
            pasted = "0" + pasted;
        }

        var prospective = QuantityInputParser.BuildText(
            textBox.Text,
            textBox.SelectionStart,
            textBox.SelectionLength,
            pasted);

        if (!IsValidCandidate(prospective, kind, GetMaxDecimals(textBox), textBox.MaxLength))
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

    private static string NormalizeInserted(string inserted, InputKind kind) =>
        kind is InputKind.CedulaRif or InputKind.CurrencyCode
            ? inserted.ToUpperInvariant()
            : inserted;
}
