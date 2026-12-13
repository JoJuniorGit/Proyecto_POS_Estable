using System;
using System.Globalization;
using System.Text;

namespace Sales.Module.Receipts;

/// <summary>
/// Audit Round 4 (#4): shared Td-form text layout for receipt PDF generators (the five
/// homogeneous generators that previously duplicated WriteLeft/WriteRight/Measure verbatim).
/// Coordinates are always formatted with <see cref="CultureInfo.InvariantCulture"/> so a thread
/// culture like es-VE can never emit a comma decimal separator into the content stream.
/// Per-generator layout is preserved by the <c>defaultFontSize</c> parameter: explicit font
/// sizes in the font string always win over the default, exactly as the former per-file switch
/// expressions behaved for every size those generators actually passed to WriteRight.
/// </summary>
public static class PdfTextLayout
{
    public static void WriteLeft(StringBuilder sb, string text, float x, float y, string font, string color)
    {
        sb.AppendLine("BT");
        sb.AppendLine(font);
        sb.AppendLine(color);
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0:0.##} {1:0.##} Td", x, y));
        sb.AppendLine($"({PdfTextEscape.Escape(text)}) Tj");
        sb.AppendLine("ET");
    }

    public static void WriteRight(StringBuilder sb, string text, float rightX, float y, string font, string color, bool bold = false, float defaultFontSize = 9f)
    {
        float width = MeasureTextWidth(text, font, defaultFontSize);
        float left = rightX - width;
        sb.AppendLine("BT");
        sb.AppendLine(font);
        sb.AppendLine(color);
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0:0.##} {1:0.##} Td", left, y));
        sb.AppendLine($"({PdfTextEscape.Escape(text)}) Tj");
        sb.AppendLine("ET");
    }

    public static float MeasureTextWidth(string text, string font, float defaultFontSize = 9f)
    {
        ArgumentNullException.ThrowIfNull(font);

        float size = font switch
        {
            var f when f.Contains("16 Tf") => 16f,
            var f when f.Contains("15 Tf") => 15f,
            var f when f.Contains("12 Tf") => 12f,
            var f when f.Contains("10.5 Tf") => 10.5f,
            var f when f.Contains("10 Tf") => 10f,
            var f when f.Contains("9.5 Tf") => 9.5f,
            var f when f.Contains("9 Tf") => 9f,
            var f when f.Contains("8.5 Tf") => 8.5f,
            var f when f.Contains("8 Tf") => 8f,
            _ => defaultFontSize
        };

        float scale = size / 1000f;
        float total = 0f;
        if (string.IsNullOrEmpty(text)) return total;
        foreach (char c in text)
        {
            if (c >= '0' && c <= '9') total += 556f * scale;
            else if (c == ' ') total += 278f * scale;
            else if (c == '.' || c == ',' || c == ':') total += 278f * scale;
            else if (char.IsUpper(c)) total += 667f * scale;
            else total += 500f * scale;
        }

        return total;
    }
}
