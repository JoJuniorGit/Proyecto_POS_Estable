using System;
using System.Globalization;
using System.Linq;

namespace Desktop.Client.Helpers;

/// <summary>
/// Shared UI money and rate parser for WPF ViewModels, behaviors, and dialogs.
/// Accepts es-VE/en-US decimal and thousands conventions while keeping single-separator
/// inputs strictly decimal (e.g., "1.500" -> 1.5) and rejecting malformed groupings ("1.2.3").
/// </summary>
public static class DesktopMoneyParser
{
    public static decimal ParseOrZero(string? rawText)
        => TryParse(rawText, out var value) ? value : 0m;

    public static bool TryParse(string? rawText, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return false;
        }

        string str = rawText.Trim();
        bool isNegative = str.StartsWith('-');
        if (isNegative)
        {
            str = str[1..].Trim();
        }

        if (str.StartsWith("Bs.S", StringComparison.OrdinalIgnoreCase))
        {
            str = str[4..].Trim();
        }
        else if (str.StartsWith("Bs", StringComparison.OrdinalIgnoreCase))
        {
            str = str[2..].Trim();
        }
        else if (str.StartsWith('$'))
        {
            str = str[1..].Trim();
        }

        if (!isNegative && str.StartsWith('-'))
        {
            isNegative = true;
            str = str[1..].Trim();
        }

        if (string.IsNullOrWhiteSpace(str))
        {
            return false;
        }

        if (str.Contains(",,", StringComparison.Ordinal)
            || str.Contains("..", StringComparison.Ordinal)
            || str.Contains(".,", StringComparison.Ordinal)
            || str.Contains(",.", StringComparison.Ordinal))
        {
            return false;
        }

        if (str.Any(c => !char.IsAsciiDigit(c) && c != '.' && c != ','))
        {
            return false;
        }

        int sepCount = str.Count(c => c is '.' or ',');
        if (sepCount == 0)
        {
            if (decimal.TryParse(str, NumberStyles.None, CultureInfo.InvariantCulture, out var whole))
            {
                value = isNegative ? -whole : whole;
                return true;
            }

            return false;
        }

        if (sepCount == 1)
        {
            string normalized = str.Replace(',', '.');
            if (decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var singleVal))
            {
                value = isNegative ? -singleVal : singleVal;
                return true;
            }

            return false;
        }

        int lastDot = str.LastIndexOf('.');
        int lastComma = str.LastIndexOf(',');
        int lastSepIndex = Math.Max(lastDot, lastComma);

        string rawInt = str[..lastSepIndex];
        string decPart = str[(lastSepIndex + 1)..];
        if (decPart.Length == 0 || !IsValidThousandsIntPart(rawInt))
        {
            return false;
        }

        string intPart = rawInt.Replace(".", string.Empty, StringComparison.Ordinal)
                               .Replace(",", string.Empty, StringComparison.Ordinal);
        string combined = $"{intPart}.{decPart}";
        if (decimal.TryParse(combined, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var multiVal))
        {
            value = isNegative ? -multiVal : multiVal;
            return true;
        }

        return false;
    }

    private static bool IsValidThousandsIntPart(string rawInt)
    {
        if (string.IsNullOrEmpty(rawInt))
        {
            return false;
        }

        bool hasDot = rawInt.Contains('.');
        bool hasComma = rawInt.Contains(',');
        if (hasDot && hasComma)
        {
            return false;
        }

        char thousandsSep = hasDot ? '.' : ',';
        string[] groups = rawInt.Split(thousandsSep);
        if (groups[0].Length is < 1 or > 3)
        {
            return false;
        }

        for (int i = 1; i < groups.Length; i++)
        {
            if (groups[i].Length != 3)
            {
                return false;
            }
        }

        return true;
    }
}
