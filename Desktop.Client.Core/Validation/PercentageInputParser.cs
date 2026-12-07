using System;

namespace Desktop.Client.Validation;

/// <summary>
/// Pure rules for the cash-advance commission inputs: digits plus one decimal separator,
/// at most two decimals, and a percentage inside 0..100. The WPF behavior owns the keystroke
/// filter; the ViewModel reuses this parser for defensive validation and save eligibility.
/// </summary>
public static class PercentageInputParser
{
    public const int MaxDecimalPlaces = 2;
    public const decimal MinValue = 0m;
    public const decimal MaxValue = 100m;
    public const string RangeErrorMessage = "Ingrese un porcentaje entre 0 y 100.";

    public static bool TryParse(string? text, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return QuantityInputParser.TryParse(
            text,
            allowDecimals: true,
            MaxDecimalPlaces,
            out value,
            out _);
    }

    public static bool TryParseInRange(string? text, out decimal value)
        => TryParse(text, out value) && value >= MinValue && value <= MaxValue;

    public static bool IsInRange(decimal value) => value >= MinValue && value <= MaxValue;

    public static bool IsValidTypingText(string? text)
        => string.IsNullOrEmpty(text)
           || QuantityInputParser.IsValidTypingText(text, allowDecimals: true, MaxDecimalPlaces);

    public static bool IsValidPaste(string? text)
        => !string.IsNullOrWhiteSpace(text)
           && QuantityInputParser.IsValidPaste(text, allowDecimals: true, MaxDecimalPlaces);

    public static string Normalize(string? text)
        => string.IsNullOrWhiteSpace(text)
            ? string.Empty
            : QuantityInputParser.Normalize(text, allowDecimals: true, MaxDecimalPlaces);
}
