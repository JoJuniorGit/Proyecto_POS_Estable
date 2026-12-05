using System;

namespace Core.Helpers;

/// <summary>
/// CWE-1236 CSV/Excel formula injection neutralizer shared across all CSV exporters.
/// </summary>
public static class CsvSanitizer
{
    public static string EscapeField(string? field)
    {
        if (string.IsNullOrEmpty(field))
        {
            return string.Empty;
        }

        // 8I-M8: neutralizar NUL, espacios iniciales y prefijos interpretables como fórmula por Excel.
        field = field.Replace("\0", string.Empty);
        var trimmedStart = field.TrimStart();
        bool hadLeadingSpace = trimmedStart.Length != field.Length;

        if (hadLeadingSpace
            || field.StartsWith('=') || field.StartsWith('+')
            || field.StartsWith('-') || field.StartsWith('@')
            || field.StartsWith('\t') || field.StartsWith('\r'))
        {
            field = "'" + trimmedStart;
        }

        if (field.Contains(';') || field.Contains('"') || field.Contains('\n') || field.Contains('\r'))
        {
            return "\"" + field.Replace("\"", "\"\"") + "\"";
        }

        return field;
    }
}
