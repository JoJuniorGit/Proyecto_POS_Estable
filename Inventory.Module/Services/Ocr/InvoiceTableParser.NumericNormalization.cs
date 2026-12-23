using Core.Common;
using Core.DTOs;
using Core.Interfaces;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Inventory.Module.Services.Ocr;

/// <summary>
/// 8.242: Tesseract pierde con frecuencia la coma/punto decimal en facturas impresas (sobre todo
/// precios con 4 decimales y cantidades con checkmarks manuscritos que se fusionan como dígito
/// extra). La normalización reconstruye la escala desde el formato explícito de la columna y la
/// aritmética cantidad * costo unitario ≈ total, reescribiendo solo los tokens numéricos
/// seleccionados antes de que MapRow los proyecte.
/// </summary>
public sealed partial class InvoiceTableParser
{
    private const int NumericNormalizationMaxDecimals = 4;
    private const decimal NumericNormalizationMaxArithmeticError = 0.08m;

    private static readonly Regex NumericCorePattern = new(
        @"[-+]?(?:\d[\d.,]*\d|\d|\.\d+)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex ThousandsGroupPattern = new(
        @"^\d{1,3}(?:\.\d{3})+$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    private static void NormalizeNumericPunctuation(
        IReadOnlyList<List<OcrWord>> rows,
        IReadOnlyList<Band> bands,
        SupplierOcrTemplateDto? ocrTemplate)
    {
        if (rows.Count == 0 ||
            ocrTemplate?.DecimalSeparator is OcrDecimalSeparatorRule.Comma or OcrDecimalSeparatorRule.Dot ||
            ocrTemplate?.CostAmountRule == OcrCostAmountRule.LineTotal)
        {
            return;
        }

        var quantityBand = bands.FirstOrDefault(band => band.Column == InvoiceColumn.Quantity);
        var unitCostBand = bands.FirstOrDefault(band => band.Column == InvoiceColumn.UnitCost);
        if (quantityBand is null || unitCostBand is null)
        {
            return;
        }

        var selections = rows
            .Select((row, rowIndex) => SelectNumericRow(rowIndex, row, bands, quantityBand, unitCostBand))
            .ToList();

        // 8.242: el total es una columna alineada a la derecha; un dígito suelto del margen en una
        // fila (p. ej. "2" manuscrito) no debe robársele el lugar al total real. Se estima la X de
        // la columna total con la mediana de los candidatos derechos y luego se elige el más cercano.
        var rightCandidates = selections
            .Where(selection => selection.RightUnitNumericIndices.Count > 0)
            .Select(selection => (Selection: selection, Center: CenterX(rows[selection.RowIndex][selection.RightUnitNumericIndices[^1]])))
            .ToList();
        if (rightCandidates.Count > 0)
        {
            var medianRightCenter = Median(rightCandidates.Select(item => item.Center).ToList());
            foreach (var selection in selections)
            {
                if (selection.RightUnitNumericIndices.Count == 0)
                {
                    continue;
                }

                var row = rows[selection.RowIndex];
                selection.TotalWordIndex = selection.RightUnitNumericIndices
                    .OrderBy(index => Math.Abs(CenterX(row[index]) - medianRightCenter))
                    .ThenBy(index => CenterX(row[index]))
                    .First();
            }
        }

        var medianQuantityCharWidth = Median(selections
            .Where(selection => selection.QuantityWordIndex is not null)
            .Select(selection =>
            {
                var word = rows[selection.RowIndex][selection.QuantityWordIndex!.Value];
                return word.Width / Math.Max(1, word.Text.Trim().Length);
            })
            .ToList());

        var quantityDecimals = InferColumnDecimals(selections
            .Select(selection => selection.QuantityWordIndex is int index
                ? GetExplicitDecimalCount(rows[selection.RowIndex][index].Text)
                : null)
            .Where(value => value is not null)
            .Select(value => value!.Value)
            .ToList());
        var unitCostDecimals = InferColumnDecimals(selections
            .Select(selection => selection.UnitCostWordIndex is int index
                ? GetExplicitDecimalCount(rows[selection.RowIndex][index].Text)
                : null)
            .Where(value => value is not null)
            .Select(value => value!.Value)
            .ToList());
        var totalDecimals = InferColumnDecimals(selections
            .Select(selection => selection.TotalWordIndex is int index
                ? GetExplicitDecimalCount(rows[selection.RowIndex][index].Text)
                : null)
            .Where(value => value is not null)
            .Select(value => value!.Value)
            .ToList());

        foreach (var selection in selections)
        {
            var row = rows[selection.RowIndex];
            var totalValue = selection.TotalWordIndex is int totalIndex
                ? ResolveTotalValue(row[totalIndex], totalDecimals)
                : null;
            if (selection.TotalWordIndex is int normalizedTotalIndex &&
                totalValue is decimal normalizedTotal &&
                TryNormalizeTotalWord(row[normalizedTotalIndex], normalizedTotal, totalDecimals, out var rewrittenTotal))
            {
                row[normalizedTotalIndex] = row[normalizedTotalIndex] with { Text = rewrittenTotal };
            }

            var quantityCandidates = selection.QuantityWordIndex is int quantityIndex
                ? BuildNumericCandidates(
                    row[quantityIndex],
                    quantityDecimals,
                    isQuantity: true,
                    isWideToken: IsWideQuantityToken(row[quantityIndex], medianQuantityCharWidth))
                : [];
            var unitCostCandidates = selection.UnitCostWordIndex is int unitCostIndex
                ? BuildNumericCandidates(
                    row[unitCostIndex],
                    unitCostDecimals,
                    isQuantity: false,
                    isWideToken: false)
                : [];

            NumericCandidate? chosenQuantity = null;
            NumericCandidate? chosenUnitCost = null;
            if (totalValue is decimal total &&
                total > 0m &&
                quantityCandidates.Count > 0 &&
                unitCostCandidates.Count > 0 &&
                TryResolveByArithmetic(quantityCandidates, unitCostCandidates, total, out var arithmeticQuantity, out var arithmeticUnitCost))
            {
                chosenQuantity = arithmeticQuantity;
                chosenUnitCost = arithmeticUnitCost;
            }
            else
            {
                chosenQuantity = SelectByFormat(quantityCandidates);
                chosenUnitCost = SelectByFormat(unitCostCandidates);
                if (totalValue is decimal fallbackTotal &&
                    fallbackTotal > 0m &&
                    chosenUnitCost is { Value: > 0m } &&
                    quantityDecimals is int fallbackQuantityDecimals &&
                    selection.QuantityWordIndex is int noisyQuantityIndex &&
                    row[noisyQuantityIndex].Text.Contains('%'))
                {
                    // 8.242: token de cantidad ilegible con "%" (p. ej. "1,00✓" leído "190,%"):
                    // se reconstruye desde total / costo unitario redondeado al formato de la columna.
                    var quotient = fallbackTotal / chosenUnitCost.Value;
                    var roundedQuotient = Math.Round(quotient, fallbackQuantityDecimals, MidpointRounding.AwayFromZero);
                    if (roundedQuotient > 0m && Math.Abs(quotient - roundedQuotient) <= 0.02m)
                    {
                        chosenQuantity = new NumericCandidate(roundedQuotient, fallbackQuantityDecimals, 1.2d, PreserveOriginal: false);
                    }
                }
            }

            if (totalValue is decimal reconcileTotal &&
                reconcileTotal > 0m &&
                chosenQuantity is { Value: > 0m } reconcileQuantity &&
                chosenUnitCost is not null)
            {
                // 8.245: si el total cierra exactamente con un cociente a 2 decimales y el precio
                // elegido difiere solo en centavos (dígito OCR cambiado), se usa el cociente.
                var quotient = reconcileTotal / reconcileQuantity.Value;
                var roundedToCents = Math.Round(quotient, 2, MidpointRounding.AwayFromZero);
                if (roundedToCents > 0m &&
                    Math.Abs(roundedToCents - chosenUnitCost.Value) is > 0.0001m and <= 0.05m &&
                    roundedToCents * reconcileQuantity.Value == reconcileTotal)
                {
                    chosenUnitCost = new NumericCandidate(
                        roundedToCents,
                        2,
                        chosenUnitCost.Penalty,
                        PreserveOriginal: false);
                }
            }

            if (chosenQuantity is not null && selection.QuantityWordIndex is int chosenQuantityIndex)
            {
                RewriteNumericWord(row, chosenQuantityIndex, chosenQuantity);
            }

            if (chosenUnitCost is not null && selection.UnitCostWordIndex is int chosenUnitCostIndex)
            {
                RewriteNumericWord(row, chosenUnitCostIndex, chosenUnitCost);
            }
        }
    }

    private static NumericRowSelection SelectNumericRow(
        int rowIndex,
        List<OcrWord> row,
        IReadOnlyList<Band> bands,
        Band quantityBand,
        Band unitCostBand)
    {
        int? quantityIndex = null;
        var quantityDistance = double.MaxValue;
        int? unitCostIndex = null;
        var unitCostDistance = double.MaxValue;
        var unitCandidates = new List<int>();
        for (var index = 0; index < row.Count; index++)
        {
            var word = row[index];
            var column = FindBand(word, bands);
            if (column == InvoiceColumn.Quantity)
            {
                if (!IsQuantityNumericWord(word))
                {
                    continue;
                }

                var distance = Math.Abs(CenterX(word) - quantityBand.AnchorX);
                if (quantityIndex is null ||
                    distance < quantityDistance ||
                    (distance == quantityDistance && CenterX(word) < CenterX(row[quantityIndex.Value])))
                {
                    quantityIndex = index;
                    quantityDistance = distance;
                }
            }
            else if (column == InvoiceColumn.UnitCost)
            {
                if (!IsNormalizedNumericWord(word))
                {
                    continue;
                }

                unitCandidates.Add(index);
                var distance = Math.Abs(CenterX(word) - unitCostBand.AnchorX);
                if (unitCostIndex is null ||
                    distance < unitCostDistance ||
                    (distance == unitCostDistance && CenterX(word) < CenterX(row[unitCostIndex.Value])))
                {
                    unitCostIndex = index;
                    unitCostDistance = distance;
                }
            }
        }

        var rightNumericIndices = new List<int>();
        if (unitCostIndex is int selectedUnitIndex)
        {
            var selectedCenter = CenterX(row[selectedUnitIndex]);
            rightNumericIndices.AddRange(unitCandidates
                .Where(candidateIndex => candidateIndex != selectedUnitIndex &&
                                         CenterX(row[candidateIndex]) > selectedCenter)
                .OrderBy(candidateIndex => CenterX(row[candidateIndex])));
        }

        return new NumericRowSelection
        {
            RowIndex = rowIndex,
            QuantityWordIndex = quantityIndex,
            UnitCostWordIndex = unitCostIndex,
            RightUnitNumericIndices = rightNumericIndices
        };
    }

    private static bool IsNormalizedNumericWord(OcrWord word)
    {
        if (string.IsNullOrWhiteSpace(word.Text) || word.Text.Contains('%') || word.Text.Any(char.IsLetter))
        {
            return false;
        }

        return TryExtractNumericCore(word.Text, out _);
    }

    /// <summary>8.242: en la banda de cantidad se admite un token con "%" pegado (checkmark ruidoso).</summary>
    private static bool IsQuantityNumericWord(OcrWord word)
    {
        if (string.IsNullOrWhiteSpace(word.Text) || word.Text.Any(char.IsLetter))
        {
            return false;
        }

        return TryExtractNumericCore(word.Text, out _);
    }

    private static bool TryExtractNumericCore(string text, out string core)
    {
        var match = NumericCorePattern.Match(text.Trim());
        if (!match.Success)
        {
            core = string.Empty;
            return false;
        }

        core = match.Value;
        return true;
    }

    private static int? GetExplicitDecimalCount(string text)
    {
        if (!TryExtractNumericCore(text, out var core) ||
            core.IndexOfAny(['.', ',']) < 0 ||
            ThousandsGroupPattern.IsMatch(core))
        {
            return null;
        }

        return GetTextualFractionDigits(core);
    }

    private static int? GetTextualFractionDigits(string core)
    {
        var lastSeparator = Math.Max(core.LastIndexOf('.'), core.LastIndexOf(','));
        if (lastSeparator < 0 || lastSeparator >= core.Length - 1)
        {
            return null;
        }

        var fractional = core[(lastSeparator + 1)..];
        if (fractional.Length is 0 or > NumericNormalizationMaxDecimals || !fractional.All(char.IsAsciiDigit))
        {
            return null;
        }

        return fractional.Length;
    }

    private static int? InferColumnDecimals(IReadOnlyList<int> explicitDecimalCounts)
    {
        if (explicitDecimalCounts.Count == 0)
        {
            return null;
        }

        var groups = explicitDecimalCounts
            .Where(count => count is >= 0 and <= NumericNormalizationMaxDecimals)
            .GroupBy(count => count)
            .Select(group => new { Decimals = group.Key, Count = group.Count() })
            .OrderByDescending(item => item.Count)
            .ToList();
        if (groups.Count == 0 || (groups.Count > 1 && groups[0].Count == groups[1].Count))
        {
            return null;
        }

        return groups[0].Decimals;
    }

    private static decimal? ResolveTotalValue(OcrWord word, int? totalDecimals)
    {
        if (!TryExtractNumericCore(word.Text, out var core))
        {
            return null;
        }

        if (core.All(char.IsAsciiDigit) && totalDecimals is int decimals)
        {
            return ScaleDigits(core, decimals);
        }

        return TryParseDecimal(core, out var parsed) ? parsed : null;
    }

    private static bool TryNormalizeTotalWord(
        OcrWord word,
        decimal totalValue,
        int? totalDecimals,
        out string rewritten)
    {
        rewritten = word.Text;
        if (!TryExtractNumericCore(word.Text, out var core) ||
            !core.All(char.IsAsciiDigit) ||
            totalDecimals is not int decimals ||
            !TryScaleDigits(core, decimals, out var scaled) ||
            scaled != totalValue)
        {
            return false;
        }

        rewritten = totalValue.ToString($"F{decimals}", CultureInfo.InvariantCulture);
        return true;
    }

    private static bool IsWideQuantityToken(OcrWord word, double medianCharWidth)
    {
        if (medianCharWidth <= 0)
        {
            return false;
        }

        var charWidth = word.Width / Math.Max(1, word.Text.Trim().Length);
        return charWidth > medianCharWidth * 1.55;
    }

    private static List<NumericCandidate> BuildNumericCandidates(
        OcrWord word,
        int? columnDecimals,
        bool isQuantity,
        bool isWideToken)
    {
        var candidates = new List<NumericCandidate>();
        if (!TryExtractNumericCore(word.Text, out var core))
        {
            return candidates;
        }

        if (core[0] is '-' or '+')
        {
            if (TryParseDecimal(core, out var signedValue))
            {
                candidates.Add(new NumericCandidate(signedValue, 0, 0, PreserveOriginal: true));
            }

            return candidates;
        }

        var explicitCount = GetExplicitDecimalCount(core);
        var textualDecimals = GetTextualFractionDigits(core);
        var hasSeparator = core.IndexOfAny(['.', ',']) >= 0;
        if (hasSeparator && TryParseDecimal(core, out var explicitValue))
        {
            // Un token con separador ya presente se conserva tal cual salvo que la aritmética de
            // la fila demuestre que fue mal interpretado (p. ej. "2.004" leído como miles).
            candidates.Add(new NumericCandidate(explicitValue, explicitCount ?? textualDecimals ?? 0, 0d, PreserveOriginal: true));
        }

        var digits = new string(core.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length == 0 || digits.Length > 18)
        {
            return candidates;
        }

        if (hasSeparator && textualDecimals is int literalDecimals)
        {
            if (TryScaleDigits(digits, literalDecimals, out var literalValue))
            {
                var literalPenalty = columnDecimals is int columnPreferred
                    ? literalDecimals == columnPreferred
                        ? 0.3d
                        : 1.0d + Math.Abs(literalDecimals - columnPreferred) * 0.5d
                    : 0.6d;
                AddCandidate(candidates, new NumericCandidate(literalValue, literalDecimals, literalPenalty, PreserveOriginal: false));
            }
        }
        else
        {
            foreach (var candidate in BuildScalingCandidates(digits, columnDecimals))
            {
                AddCandidate(candidates, candidate);
            }
        }

        if (isQuantity && digits.Length >= 2)
        {
            // Checkmark manuscrito fusionado (p. ej. "4,00✓" → "4007" o "2,00✓" → "2.004"):
            // probar quitando el último dígito; solo gana si la aritmética de la fila o el ancho
            // anómalo lo respaldan.
            var stripPenaltyBase = isWideToken ? 0.4d : 0.9d;
            if (hasSeparator && textualDecimals is int textual && textual > 0)
            {
                if (TryScaleDigits(digits[..^1], textual - 1, out var repairedValue))
                {
                    var repairedDecimals = textual - 1;
                    var penalty = stripPenaltyBase +
                                  (columnDecimals is int col && col != repairedDecimals ? 0.5d : 0d);
                    AddCandidate(candidates, new NumericCandidate(repairedValue, repairedDecimals, penalty, PreserveOriginal: false));
                }
            }
            else
            {
                var prefix = digits[..^1];
                foreach (var candidate in BuildScalingCandidates(prefix, columnDecimals))
                {
                    AddCandidate(candidates, candidate with { Penalty = candidate.Penalty + stripPenaltyBase });
                }
            }
        }

        return candidates;
    }

    private static IEnumerable<NumericCandidate> BuildScalingCandidates(string digits, int? columnDecimals)
    {
        var maxDecimals = Math.Min(NumericNormalizationMaxDecimals, digits.Length);
        var foundAny = false;
        for (var decimals = 0; decimals <= maxDecimals; decimals++)
        {
            if (!TryScaleDigits(digits, decimals, out var value))
            {
                continue;
            }

            foundAny = true;
            var penalty = columnDecimals is int preferred
                ? decimals == preferred
                    ? 0.2d
                    : 1.0d + Math.Abs(decimals - preferred) * 0.75d
                : decimals == 0
                    ? 0.5d
                    : 1.0d + decimals * 0.5d;
            var preserveOriginal = decimals == 0 && !digits.StartsWith('0');
            yield return new NumericCandidate(value, decimals, penalty, preserveOriginal);
        }

        if (!foundAny && digits.All(character => character == '0'))
        {
            yield return new NumericCandidate(0m, 0, 2.0d, PreserveOriginal: false);
        }
    }

    private static void AddCandidate(List<NumericCandidate> candidates, NumericCandidate candidate)
    {
        var existingIndex = candidates.FindIndex(item =>
            item.Value == candidate.Value && item.Decimals == candidate.Decimals);
        if (existingIndex < 0)
        {
            candidates.Add(candidate);
            return;
        }

        var existing = candidates[existingIndex];
        if (candidate.Penalty < existing.Penalty)
        {
            candidates[existingIndex] = candidate;
        }
    }

    private static bool TryScaleDigits(string digits, int decimals, out decimal value)
    {
        value = 0m;
        if (decimals < 0 || decimals > NumericNormalizationMaxDecimals || digits.Length == 0)
        {
            return false;
        }

        if (!decimal.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var integer))
        {
            return false;
        }

        value = integer / Pow10(decimals);
        return true;
    }

    private static decimal ScaleDigits(string digits, int decimals) =>
        TryScaleDigits(digits, decimals, out var value) ? value : 0m;

    private static decimal Pow10(int exponent)
    {
        var result = 1m;
        for (var index = 0; index < exponent; index++)
        {
            result *= 10m;
        }

        return result;
    }

    private static NumericCandidate? SelectByFormat(IReadOnlyList<NumericCandidate> candidates) =>
        candidates
            .OrderBy(candidate => candidate.Penalty)
            .ThenBy(candidate => candidate.Decimals)
            .FirstOrDefault();

    private static bool TryResolveByArithmetic(
        IReadOnlyList<NumericCandidate> quantityCandidates,
        IReadOnlyList<NumericCandidate> unitCostCandidates,
        decimal total,
        out NumericCandidate quantity,
        out NumericCandidate unitCost)
    {
        quantity = null!;
        unitCost = null!;
        var found = false;
        var bestScore = decimal.MaxValue;
        var bestError = decimal.MaxValue;
        var denominator = Math.Max(total, 0.01m);
        foreach (var quantityCandidate in quantityCandidates)
        {
            if (quantityCandidate.Value <= 0m)
            {
                continue;
            }

            foreach (var unitCostCandidate in unitCostCandidates)
            {
                if (unitCostCandidate.Value < 0m)
                {
                    continue;
                }

                var expected = quantityCandidate.Value * unitCostCandidate.Value;
                var relativeError = Math.Abs(expected - total) / denominator;
                if (relativeError > NumericNormalizationMaxArithmeticError)
                {
                    continue;
                }

                var score = relativeError * 100m +
                            (decimal)(quantityCandidate.Penalty + unitCostCandidate.Penalty) * 3m;
                if (!found || score < bestScore)
                {
                    found = true;
                    bestScore = score;
                    bestError = relativeError;
                    quantity = quantityCandidate;
                    unitCost = unitCostCandidate;
                }
            }
        }

        return found && bestError <= NumericNormalizationMaxArithmeticError;
    }

    private static void RewriteNumericWord(List<OcrWord> row, int index, NumericCandidate candidate)
    {
        var word = row[index];
        if (candidate.PreserveOriginal &&
            TryParseDecimal(word.Text, out var rawParsed) &&
            rawParsed == candidate.Value)
        {
            return;
        }

        var formatted = candidate.Value.ToString($"F{candidate.Decimals}", CultureInfo.InvariantCulture);
        if (string.Equals(word.Text.Trim(), formatted, StringComparison.Ordinal))
        {
            return;
        }

        row[index] = word with { Text = formatted };
    }

    private sealed class NumericRowSelection
    {
        public int RowIndex { get; init; }
        public int? QuantityWordIndex { get; init; }
        public int? UnitCostWordIndex { get; init; }
        public int? TotalWordIndex { get; set; }
        public List<int> RightUnitNumericIndices { get; init; } = [];
    }

    private sealed record NumericCandidate(
        decimal Value,
        int Decimals,
        double Penalty,
        bool PreserveOriginal);
}
