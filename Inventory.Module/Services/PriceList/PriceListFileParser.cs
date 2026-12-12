using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using Core.Helpers;

namespace Inventory.Module.Services.PriceList;

/// <summary>
/// 06-E (D2=A/D3): parser tolerante de listas de precio. No asume un layout fijo: escanea las
/// primeras filas de cada hoja, puntúa encabezados por keywords y elige la columna de precio de
/// venta (prefiere USD/$ sobre Bs.S). Devuelve filas crudas; la comparación vive en el servicio.
/// </summary>
public static class PriceListFileParser
{
    public const int MaxDataRows = 20_000;
    private const int HeaderScanRows = 40;
    private const int MaxColumns = 200;

    public static PriceListParseResult Parse(byte[] content, string fileName)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        var extension = Path.GetExtension(fileName).Trim().ToLowerInvariant();
        return extension switch
        {
            ".xlsx" => ParseWorkbook(content),
            ".csv" => ParseCsv(content),
            ".xls" => throw new NotSupportedException(
                "El formato .xls antiguo no está soportado; guarde la lista como .xlsx o .csv."),
            _ => throw new NotSupportedException(
                $"La extensión '{extension}' no está soportada; use .xlsx o .csv.")
        };
    }

    private static PriceListParseResult ParseWorkbook(byte[] content)
    {
        using var stream = new MemoryStream(content, writable: false);
        try
        {
            using var workbook = new XLWorkbook(stream);
            PriceListParseResult? best = null;
            var bestScore = int.MinValue;

            foreach (var worksheet in workbook.Worksheets)
            {
                var lastRow = worksheet.LastRowUsed()?.RowNumber() ?? 0;
                var lastColumn = Math.Min(worksheet.LastColumnUsed()?.ColumnNumber() ?? 0, MaxColumns);
                if (lastRow == 0 || lastColumn == 0)
                {
                    continue;
                }

                if (lastRow > HeaderScanRows + MaxDataRows + 1)
                {
                    throw new InvalidDataException(
                        $"La hoja '{worksheet.Name}' supera el máximo de {MaxDataRows} filas de datos.");
                }

                var rows = ReadSheetRows(worksheet, lastRow, lastColumn);
                var candidate = TryParseRows(rows, worksheet.Name, lastRow);
                if (candidate is null)
                {
                    continue;
                }

                if (candidate.Score > bestScore)
                {
                    best = candidate.Result;
                    bestScore = candidate.Score;
                }
            }

            return best ?? throw new InvalidDataException(
                "No se pudo detectar el encabezado de la lista de precios. " +
                "Se esperaba una fila con columnas de código y precio (por ejemplo CODIGO y PRECIO).");
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new InvalidDataException(
                "El archivo Excel no se pudo leer. Verifique que sea un .xlsx válido y no esté dañado.",
                exception);
        }
    }

    private static PriceListParseResult ParseCsv(byte[] content)
    {
        using var reader = new StreamReader(new MemoryStream(content, writable: false), Encoding.UTF8, true);
        var sourceLines = reader.ReadToEnd().Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        var nonEmpty = sourceLines.Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        if (nonEmpty.Length == 0)
        {
            throw new InvalidDataException("El archivo CSV está vacío.");
        }

        var delimiter = DetectDelimiter(nonEmpty[0]);
        var rows = nonEmpty.Select(line => ParseCsvLine(line.TrimStart('\uFEFF'), delimiter)).ToList();
        var candidate = TryParseRows(rows, "CSV", rows.Count);
        return candidate?.Result ?? throw new InvalidDataException(
            "No se pudo detectar el encabezado de la lista CSV. " +
            "Se esperaba una fila con columnas de código y precio (por ejemplo CODIGO y PRECIO).");
    }

    private static List<string[]> ReadSheetRows(IXLWorksheet worksheet, int lastRow, int lastColumn)
    {
        var rows = new List<string[]>(lastRow);
        for (var rowNumber = 1; rowNumber <= lastRow; rowNumber++)
        {
            var row = worksheet.Row(rowNumber);
            var cells = new string[lastColumn];
            for (var column = 1; column <= lastColumn; column++)
            {
                cells[column - 1] = CellText(row.Cell(column));
            }

            rows.Add(cells);
        }

        return rows;
    }

    private static HeaderCandidate? TryParseRows(List<string[]> rows, string sheetName, int lastRow)
    {
        HeaderMatch? bestHeader = null;
        var scanLimit = Math.Min(rows.Count, HeaderScanRows);
        for (var index = 0; index < scanLimit; index++)
        {
            var match = MatchHeader(rows[index], index + 1);
            if (match is not null && (bestHeader is null || match.Score > bestHeader.Score))
            {
                bestHeader = match;
            }
        }

        if (bestHeader is null)
        {
            return null;
        }

        if (rows.Count - bestHeader.HeaderRowNumber > MaxDataRows)
        {
            throw new InvalidDataException(
                $"La lista supera el máximo de {MaxDataRows} filas de datos.");
        }

        var parsedRows = new List<PriceListParsedRow>();
        for (var index = bestHeader.HeaderRowNumber; index < rows.Count; index++)
        {
            var row = rows[index];
            var rowNumber = index + 1;
            var code = GetCell(row, bestHeader.CodeIndex);
            var barcode = GetCell(row, bestHeader.BarcodeIndex);
            var name = GetCell(row, bestHeader.NameIndex);
            if (string.IsNullOrWhiteSpace(code)
                && string.IsNullOrWhiteSpace(barcode)
                && string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var priceText = GetCell(row, bestHeader.PriceIndex);
            string? error = null;
            var price = 0m;
            if (string.IsNullOrWhiteSpace(priceText))
            {
                error = "Precio vacío.";
            }
            else if (!TryParsePrice(priceText, out price) || price <= 0m)
            {
                error = $"Precio inválido: '{priceText}'.";
            }

            parsedRows.Add(new PriceListParsedRow(rowNumber, code, barcode, name, price, error));
        }

        if (parsedRows.Count == 0)
        {
            return null;
        }

        var headers = rows[bestHeader.HeaderRowNumber - 1]
            .Select(value => value?.Trim() ?? string.Empty)
            .ToArray();
        var result = new PriceListParseResult(
            sheetName,
            bestHeader.HeaderRowNumber,
            headers,
            headers[bestHeader.CodeIndex],
            bestHeader.NameIndex >= 0 ? headers[bestHeader.NameIndex] : null,
            bestHeader.BarcodeIndex >= 0 ? headers[bestHeader.BarcodeIndex] : null,
            headers[bestHeader.PriceIndex],
            bestHeader.Currency,
            parsedRows,
            []);

        return new HeaderCandidate(bestHeader.Score, result);
    }

    private static HeaderMatch? MatchHeader(string[] cells, int rowNumber)
    {
        var codeIndex = -1;
        var barcodeIndex = -1;
        var nameIndex = -1;
        var priceIndex = -1;
        var priceScore = int.MinValue;
        var priceCurrency = "USD";
        var recognized = 0;

        for (var index = 0; index < cells.Length; index++)
        {
            var header = NormalizeHeader(cells[index]);
            if (header.Length == 0)
            {
                continue;
            }

            if (IsBarcodeHeader(header))
            {
                if (barcodeIndex < 0)
                {
                    barcodeIndex = index;
                    recognized++;
                }

                continue;
            }

            if (IsCodeHeader(header))
            {
                if (codeIndex < 0)
                {
                    codeIndex = index;
                    recognized++;
                }

                continue;
            }

            if (IsNameHeader(header))
            {
                if (nameIndex < 0)
                {
                    nameIndex = index;
                    recognized++;
                }

                continue;
            }

            var score = PriceHeaderScore(header);
            if (score > priceScore)
            {
                priceScore = score;
                priceIndex = index;
                priceCurrency = DetectCurrency(header);
            }
        }

        if (codeIndex < 0 || priceIndex < 0 || priceScore < 0)
        {
            return null;
        }

        var scoreTotal = 3 + 3 + recognized
            + (nameIndex >= 0 ? 2 : 0)
            + (barcodeIndex >= 0 ? 1 : 0)
            + Math.Min(priceScore, 5);
        return new HeaderMatch(
            scoreTotal,
            rowNumber,
            codeIndex,
            barcodeIndex,
            nameIndex,
            priceIndex,
            priceCurrency);
    }

    private static bool IsBarcodeHeader(string header) =>
        header.Contains("COD BARRAS", StringComparison.Ordinal)
        || header.Contains("CODIGO DE BARRAS", StringComparison.Ordinal)
        || header.Contains("CODIGO BARRAS", StringComparison.Ordinal)
        || header.Contains("BARCODE", StringComparison.Ordinal)
        || header.Contains("EAN", StringComparison.Ordinal)
        || header == "BARRAS";

    private static bool IsCodeHeader(string header) =>
        header == "COD"
        || header == "SKU"
        || header.Contains("CODIGO", StringComparison.Ordinal)
        || header.Contains("REFERENCIA", StringComparison.Ordinal)
        || header.Contains("COD PRODUCTO", StringComparison.Ordinal);

    private static bool IsNameHeader(string header) =>
        header.Contains("DESCRIPCION", StringComparison.Ordinal)
        || header.Contains("PRODUCTO", StringComparison.Ordinal)
        || header.Contains("NOMBRE", StringComparison.Ordinal)
        || header.Contains("DETALLE", StringComparison.Ordinal);

    private static int PriceHeaderScore(string header)
    {
        if (!header.Contains("PRECIO", StringComparison.Ordinal)
            && !header.Contains("PVP", StringComparison.Ordinal)
            && !header.Contains("P V P", StringComparison.Ordinal))
        {
            return int.MinValue;
        }

        if (header.Contains("COSTO", StringComparison.Ordinal)
            || header.Contains("ALICUOTA", StringComparison.Ordinal)
            || header.Contains("IVA", StringComparison.Ordinal))
        {
            return int.MinValue;
        }

        var score = 3;
        if (header.Contains("VENTA", StringComparison.Ordinal))
        {
            score += 2;
        }

        if (header.Contains("USD", StringComparison.Ordinal)
            || header.Contains("DOLAR", StringComparison.Ordinal))
        {
            score += 5;
        }

        if (header.Contains('$'))
        {
            score += 4;
        }

        if (header.Contains("BS", StringComparison.Ordinal)
            || header.Contains("BOLIVAR", StringComparison.Ordinal)
            || header.Contains("VES", StringComparison.Ordinal))
        {
            score -= 3;
        }

        if (header.Contains("DESCUENTO", StringComparison.Ordinal))
        {
            score -= 2;
        }

        if (header.Contains("UNIT", StringComparison.Ordinal))
        {
            score += 1;
        }

        if (header.Contains("TOTAL", StringComparison.Ordinal))
        {
            score -= 5;
        }

        return score;
    }

    private static string DetectCurrency(string header)
    {
        if (header.Contains("USD", StringComparison.Ordinal)
            || header.Contains("DOLAR", StringComparison.Ordinal)
            || header.Contains('$'))
        {
            return "USD";
        }

        if (header.Contains("BS", StringComparison.Ordinal)
            || header.Contains("BOLIVAR", StringComparison.Ordinal)
            || header.Contains("VES", StringComparison.Ordinal))
        {
            return "VES";
        }

        return "USD";
    }

    internal static string NormalizeHeader(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            builder.Append(char.IsLetterOrDigit(character) || character is '$' or '%'
                ? char.ToUpperInvariant(character)
                : ' ');
        }

        return string.Join(' ', builder.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private static string CellText(IXLCell cell)
    {
        if (cell.IsEmpty())
        {
            return string.Empty;
        }

        return cell.DataType switch
        {
            XLDataType.Number => cell.GetDouble().ToString("0.##########", CultureInfo.InvariantCulture),
            XLDataType.DateTime => cell.GetDateTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            XLDataType.Boolean => cell.GetBoolean().ToString(CultureInfo.InvariantCulture),
            _ => cell.GetString().Trim()
        };
    }

    internal static bool TryParsePrice(string raw, out decimal value)
    {
        var cleaned = raw
            .Replace("Bs.S", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("Bs", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("USD", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("VES", string.Empty, StringComparison.OrdinalIgnoreCase);
        return FlexibleDecimalParser.TryParse(cleaned, out value);
    }

    private static string? GetCell(string[] row, int index) =>
        index >= 0 && index < row.Length && !string.IsNullOrWhiteSpace(row[index]) ? row[index].Trim() : null;

    private static char DetectDelimiter(string headerLine)
    {
        var semicolons = CountOutsideQuotes(headerLine, ';');
        var commas = CountOutsideQuotes(headerLine, ',');
        var tabs = CountOutsideQuotes(headerLine, '\t');
        if (tabs > semicolons && tabs > commas)
        {
            return '\t';
        }

        return semicolons >= commas && semicolons > 0 ? ';' : ',';
    }

    private static int CountOutsideQuotes(string value, char target)
    {
        var count = 0;
        var inQuotes = false;
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '"')
            {
                if (inQuotes && index + 1 < value.Length && value[index + 1] == '"')
                {
                    index++;
                    continue;
                }

                inQuotes = !inQuotes;
            }
            else if (!inQuotes && value[index] == target)
            {
                count++;
            }
        }

        return count;
    }

    private static string[] ParseCsvLine(string line, char delimiter)
    {
        var values = new List<string>();
        var value = new StringBuilder();
        var inQuotes = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '"')
            {
                if (inQuotes && index + 1 < line.Length && line[index + 1] == '"')
                {
                    value.Append('"');
                    index++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (!inQuotes && character == delimiter)
            {
                values.Add(value.ToString().Trim());
                value.Clear();
            }
            else
            {
                value.Append(character);
            }
        }

        values.Add(value.ToString().Trim());
        return values.ToArray();
    }

    private sealed record HeaderMatch(
        int Score,
        int HeaderRowNumber,
        int CodeIndex,
        int BarcodeIndex,
        int NameIndex,
        int PriceIndex,
        string Currency);

    private sealed record HeaderCandidate(int Score, PriceListParseResult Result);
}

public sealed record PriceListParsedRow(
    int RowNumber,
    string? Code,
    string? Barcode,
    string? Name,
    decimal Price,
    string? Error);

public sealed record PriceListParseResult(
    string SheetName,
    int HeaderRowNumber,
    IReadOnlyList<string> Headers,
    string CodeColumn,
    string? NameColumn,
    string? BarcodeColumn,
    string PriceColumn,
    string Currency,
    IReadOnlyList<PriceListParsedRow> Rows,
    IReadOnlyList<string> Warnings);
