using Core.Common;
using Core.DTOs;
using Core.Interfaces;
using System.Text.RegularExpressions;

namespace Inventory.Module.Services.Ocr;

/// <summary>
/// 8.240: fallback para facturas impresas cuyo encabezado no llega en el OCR (fórmula libre de
/// columnas fijas o recibo térmico por pares). Infiere las bandas de código/descripción/cantidad/
/// costo desde la geometría de las filas de producto; no emite filas de encabezado, pie ni texto
/// suelto sin evidencia de producto.
/// </summary>
public sealed partial class InvoiceTableParser
{
    private const int HeaderlessMinCodeLength = 4;
    private const int HeaderlessMinCodeDigits = 4;

    private static readonly HashSet<string> HeaderlessUnitTokens =
    [
        "uni", "un", "und", "unid", "unidad", "unidades", "ul", "unl",
        "dis", "disp", "display",
        "bul", "bult", "bulto", "bultos",
        "pza", "pz", "pzas", "paq", "paquete", "caja", "cj", "cajas",
        "docena", "doc"
    ];

    private static readonly HashSet<string> ReceiptFooterStarters =
    [
        "subttl", "subtt", "subtotal", "total", "iva", "ivag", "bi", "b1", "bl",
        "base", "exento", "efectivo", "referencial", "refer", "tasa", "igtf"
    ];

    private static readonly HashSet<string> ReceiptCurrencyTokens = ["bs", "8s", "es", "b5", "ss"];

    private static readonly Regex ReceiptQuantityLinePattern = new(
        @"(?<qty>\d{1,3})\s*[xX*%Kk]\s*(?:Bs\.?|BS\.?|8s\.?)\s*(?<unit>\d[\d.,]*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    private static IReadOnlyList<OcrExtractedLineDto> ParseHeaderlessRows(
        IReadOnlyList<OcrWord> pageWords,
        List<List<OcrWord>> rows,
        SupplierOcrTemplateDto? ocrTemplate,
        IReadOnlyList<string> customFooterKeywords)
    {
        var formulaLines = TryParseHeaderlessFormulaLibre(rows, ocrTemplate, customFooterKeywords);
        if (formulaLines.Count > 0)
        {
            return formulaLines;
        }

        return TryParseReceiptLines(pageWords, ocrTemplate, customFooterKeywords);
    }

    private static IReadOnlyList<OcrExtractedLineDto> TryParseHeaderlessFormulaLibre(
        List<List<OcrWord>> rows,
        SupplierOcrTemplateDto? ocrTemplate,
        IReadOnlyList<string> customFooterKeywords)
    {
        var productRows = CollectHeaderlessProductRows(rows, customFooterKeywords);
        if (productRows.Count == 0)
        {
            return Array.Empty<OcrExtractedLineDto>();
        }

        var allWords = productRows.SelectMany(row => row.Row).ToList();
        var medianHeight = ComputeMedianWordHeight(allWords);
        var pageRight = allWords.Max(word => word.X + word.Width);
        var thresholdX = pageRight * 0.45;
        var numericEntries = productRows
            .SelectMany(row => row.NumericWords.Select(word => (row.Index, Center: CenterX(word))))
            .ToList();
        var clusterTolerance = Math.Max(18.0, medianHeight * 1.6);
        var clusters = ClusterNumericValues(numericEntries, clusterTolerance);
        var minimumSupport = productRows.Count >= 3 ? 2 : 1;
        var significant = clusters
            .Where(cluster => cluster.DistinctRows >= minimumSupport)
            .OrderBy(cluster => cluster.Center)
            .ToList();
        var valueClusters = significant.Where(cluster => cluster.Center > thresholdX).ToList();
        if (valueClusters.Count < 2)
        {
            var descriptionMidpoint = Median(productRows
                .SelectMany(row => row.DescriptionWords)
                .Select(CenterX)
                .ToList());
            valueClusters = significant.Where(cluster => cluster.Center > descriptionMidpoint).ToList();
        }

        if (valueClusters.Count < 2)
        {
            return Array.Empty<OcrExtractedLineDto>();
        }

        var quantityCluster = valueClusters[0];
        var unitCostCluster = valueClusters[1];
        var codeCenters = productRows
            .Where(row => row.CodeWord is not null)
            .Select(row => CenterX(row.CodeWord!))
            .ToList();
        var descriptionLeftBoundary = codeCenters.Count > 0 ? codeCenters.Max() : double.NegativeInfinity;
        var nonNumericLetterCenters = new List<double>();
        foreach (var productRow in productRows)
        {
            foreach (var word in productRow.Row)
            {
                if (ReferenceEquals(word, productRow.CodeWord) ||
                    word.Text.Contains('%') ||
                    TryParseDecimal(word.Text, out _) ||
                    !word.Text.Any(char.IsLetter))
                {
                    continue;
                }

                var center = CenterX(word);
                if (center > descriptionLeftBoundary && center < quantityCluster.Center)
                {
                    nonNumericLetterCenters.Add(center);
                }
            }
        }

        var unitGuessCenters = nonNumericLetterCenters.Where(center => center > thresholdX).ToList();
        double? unitGuessCenter = unitGuessCenters.Count == 0 ? null : Median(unitGuessCenters);
        var descriptionCutoff = unitGuessCenter is double unitX
            ? unitX - (clusterTolerance * 0.5)
            : quantityCluster.Center;
        var descriptionCenters = nonNumericLetterCenters
            .Where(center => center < descriptionCutoff)
            .ToList();
        if (descriptionCenters.Count == 0)
        {
            return Array.Empty<OcrExtractedLineDto>();
        }

        var quantityUpper = (quantityCluster.MaxCenter + unitCostCluster.MinCenter) / 2;
        if (quantityUpper <= quantityCluster.MaxCenter)
        {
            quantityUpper = (quantityCluster.Center + unitCostCluster.Center) / 2;
        }

        var minDescriptionCenter = descriptionCenters.Min();
        var maxDescriptionCenter = descriptionCenters.Max();
        var nameBoundary = Math.Min(unitGuessCenter ?? quantityCluster.Center, quantityCluster.Center);
        var nameUpper = (maxDescriptionCenter + nameBoundary) / 2;

        var bands = new List<Band>();
        if (codeCenters.Count > 0)
        {
            var codeUpper = (codeCenters.Max() + minDescriptionCenter) / 2;
            if (codeUpper < minDescriptionCenter)
            {
                bands.Add(new Band(InvoiceColumn.SupplierCode, codeUpper, Median(codeCenters)));
            }
        }

        bands.Add(new Band(InvoiceColumn.Name, nameUpper, Median(descriptionCenters)));
        bands.Add(new Band(InvoiceColumn.Quantity, quantityUpper, quantityCluster.Center));
        bands.Add(new Band(InvoiceColumn.UnitCost, double.PositiveInfinity, unitCostCluster.Center));

        var codeLeft = codeCenters.Count > 0 ? codeCenters.Min() : double.NegativeInfinity;
        var cleanRows = productRows
            .Select(productRow => productRow.Row
                .Where(word => !IsNoiseSeparatorToken(word.Text) && CenterX(word) >= codeLeft - 0.5)
                .ToList())
            .ToList();
        // 8.242: recuperar comas/puntos perdidos por OCR antes de proyectar las filas.
        NormalizeNumericPunctuation(cleanRows, bands, ocrTemplate);

        var lines = new List<OcrExtractedLineDto>();
        foreach (var cleanRow in cleanRows)
        {
            var line = MapRow(cleanRow, bands, ocrTemplate);
            if (line is not null)
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    private static List<HeaderlessRow> CollectHeaderlessProductRows(
        List<List<OcrWord>> rows,
        IReadOnlyList<string> customFooterKeywords)
    {
        var productRows = new List<HeaderlessRow>();
        foreach (var row in rows)
        {
            if (IsFooterRow(row, customFooterKeywords))
            {
                if (productRows.Count > 0)
                {
                    break;
                }

                continue;
            }

            var shape = AnalyzeHeaderlessRow(row, productRows.Count);
            if (shape is not null)
            {
                productRows.Add(shape);
            }
        }

        return productRows;
    }

    private static HeaderlessRow? AnalyzeHeaderlessRow(List<OcrWord> row, int index)
    {
        if (row.Count < 3)
        {
            return null;
        }

        var codeIndex = FindLeadingCodeIndex(row);
        var codeWord = codeIndex >= 0 ? row[codeIndex] : null;
        var descriptionWords = new List<OcrWord>();
        var numericWords = new List<OcrWord>();
        var unitWords = new List<OcrWord>();
        for (var wordIndex = 0; wordIndex < row.Count; wordIndex++)
        {
            if (wordIndex == codeIndex)
            {
                continue;
            }

            var word = row[wordIndex];
            if (IsUnitOfMeasureWord(word.Text))
            {
                unitWords.Add(word);
            }
            else if (IsNumericValueWord(word))
            {
                numericWords.Add(word);
            }
            else if (word.Text.Any(char.IsLetter))
            {
                descriptionWords.Add(word);
            }
        }

        var letterCount = descriptionWords.Sum(word => word.Text.Count(char.IsLetter));
        if (letterCount < 3 || !descriptionWords.Any(word => word.Text.Count(char.IsLetter) >= 3))
        {
            return null;
        }

        if (codeWord is null && (unitWords.Count == 0 || numericWords.Count < 2))
        {
            return null;
        }

        if (codeWord is not null && numericWords.Count == 0)
        {
            return null;
        }

        return new HeaderlessRow(index, row, codeWord, descriptionWords, numericWords, unitWords);
    }

    private static int FindLeadingCodeIndex(IReadOnlyList<OcrWord> row)
    {
        var inspected = 0;
        for (var index = 0; index < row.Count; index++)
        {
            var word = row[index];
            if (IsNoiseSeparatorToken(word.Text) || word.Text.Trim().Length <= 1)
            {
                continue;
            }

            if (IsCodeLikeToken(word.Text))
            {
                return index;
            }

            inspected++;
            if (inspected >= 3)
            {
                break;
            }
        }

        return -1;
    }

    private static bool IsCodeLikeToken(string text)
    {
        var trimmed = text.Trim().Trim('(', ')', '[', ']', '.', ',', ';', ':', '|', '—', '\'', '"', '*');
        if (trimmed.Length is < HeaderlessMinCodeLength or > 22)
        {
            return false;
        }

        if (trimmed.Count(char.IsDigit) < HeaderlessMinCodeDigits)
        {
            return false;
        }

        return trimmed.All(character => char.IsLetterOrDigit(character) || character is '-' or '.' or '/');
    }

    private static bool IsNoiseSeparatorToken(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length > 0 && trimmed.All(character => character is '|' or '¦' or '│');
    }

    private static bool IsUnitOfMeasureWord(string text) =>
        HeaderlessUnitTokens.Contains(Normalize(text));

    private static bool IsNumericValueWord(OcrWord word) =>
        !word.Text.Contains('%') && TryParseDecimal(word.Text, out _);

    private static List<NumericCluster> ClusterNumericValues(
        IReadOnlyList<(int Index, double Center)> entries,
        double tolerance)
    {
        var ordered = entries.OrderBy(entry => entry.Center).ToList();
        var clusters = new List<NumericCluster>();
        foreach (var entry in ordered)
        {
            if (clusters.Count > 0 && Math.Abs(entry.Center - clusters[^1].Center) <= tolerance)
            {
                clusters[^1].Add(entry);
                continue;
            }

            var cluster = new NumericCluster();
            cluster.Add(entry);
            clusters.Add(cluster);
        }

        return clusters;
    }

    private static IReadOnlyList<OcrExtractedLineDto> TryParseReceiptLines(
        IReadOnlyList<OcrWord> pageWords,
        SupplierOcrTemplateDto? ocrTemplate,
        IReadOnlyList<string> customFooterKeywords)
    {
        var visible = pageWords.Where(word => !string.IsNullOrWhiteSpace(word.Text)).ToList();
        if (visible.Count == 0)
        {
            return Array.Empty<OcrExtractedLineDto>();
        }

        var medianHeight = ComputeMedianWordHeight(visible);
        var pageRight = visible.Max(word => word.X + word.Width);
        var lineTolerance = Math.Max(12.0, medianHeight * 0.85);
        var middleX = pageRight * 0.5;
        var quantityCandidates = CollectReceiptQuantityCandidates(visible, middleX, lineTolerance);
        var lines = new List<OcrExtractedLineDto>();

        var rightAnchors = visible
            .Where(word => ReceiptCurrencyTokens.Contains(Normalize(word.Text)) && CenterX(word) > middleX)
            .OrderBy(CenterY)
            .ToList();
        foreach (var anchor in rightAnchors)
        {
            var anchorY = CenterY(anchor);
            var lineWords = visible
                .Where(word => Math.Abs(CenterY(word) - anchorY) <= lineTolerance &&
                               CenterX(word) < CenterX(anchor) &&
                               !IsNoiseSeparatorToken(word.Text) &&
                               word.Text.Any(char.IsLetterOrDigit))
                .OrderBy(CenterX)
                .ToList();
            if (lineWords.Count == 0)
            {
                continue;
            }

            if (lineWords.Any(word => ReceiptFooterStarters.Contains(Normalize(word.Text))) ||
                IsFooterRow(lineWords, customFooterKeywords))
            {
                break;
            }

            if (!lineWords.Any(word => word.Text.Count(char.IsLetter) >= 3))
            {
                continue;
            }

            var pending = quantityCandidates
                .Where(candidate => candidate.Y < anchorY &&
                                    anchorY - candidate.Y <= Math.Max(medianHeight * 3, 80.0))
                .OrderByDescending(candidate => candidate.Y)
                .FirstOrDefault();
            var name = string.Join(' ', lineWords.Select(word => word.Text)).Trim();
            var quantityValue = pending?.Quantity;
            var unitCostValue = pending?.UnitCost;
            var pendingConfidence = pending?.Confidence ?? OcrConfidence.Unresolved;
            var line = CreateExtractedLine(
                (name, MinConfidence(lineWords)),
                (null, OcrConfidence.Unresolved),
                (null, OcrConfidence.Unresolved),
                (quantityValue, quantityValue is null ? OcrConfidence.Unresolved : pendingConfidence),
                (unitCostValue, unitCostValue is null ? OcrConfidence.Unresolved : pendingConfidence),
                ocrTemplate);
            if (line is not null)
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    private static List<ReceiptQuantityCandidate> CollectReceiptQuantityCandidates(
        IReadOnlyList<OcrWord> words,
        double middleX,
        double lineTolerance)
    {
        var candidates = new List<ReceiptQuantityCandidate>();
        var leftAnchors = words
            .Where(word => ReceiptCurrencyTokens.Contains(Normalize(word.Text)) && CenterX(word) <= middleX)
            .OrderBy(CenterY)
            .ToList();
        foreach (var anchor in leftAnchors)
        {
            var anchorY = CenterY(anchor);
            var bandWords = words
                .Where(word => Math.Abs(CenterY(word) - anchorY) <= lineTolerance && CenterX(word) < middleX)
                .OrderBy(CenterX)
                .ToList();
            var bandText = string.Join(' ', bandWords.Select(word => word.Text));
            var match = ReceiptQuantityLinePattern.Match(bandText);
            if (!match.Success ||
                !TryParseDecimal(match.Groups["qty"].Value, out var quantity) ||
                !TryParseDecimal(match.Groups["unit"].Value, out var unitCost) ||
                quantity <= 0m || unitCost <= 0m)
            {
                continue;
            }

            if (candidates.Any(candidate =>
                    Math.Abs(candidate.Y - anchorY) <= lineTolerance &&
                    candidate.Quantity == quantity &&
                    candidate.UnitCost == unitCost))
            {
                continue;
            }

            candidates.Add(new ReceiptQuantityCandidate(anchorY, quantity, unitCost, MinConfidence(bandWords)));
        }

        return candidates;
    }

    private static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var ordered = values.OrderBy(value => value).ToArray();
        return ordered.Length % 2 == 1
            ? ordered[ordered.Length / 2]
            : (ordered[(ordered.Length / 2) - 1] + ordered[ordered.Length / 2]) / 2;
    }

    private sealed record HeaderlessRow(
        int Index,
        List<OcrWord> Row,
        OcrWord? CodeWord,
        List<OcrWord> DescriptionWords,
        List<OcrWord> NumericWords,
        List<OcrWord> UnitWords);

    private sealed record ReceiptQuantityCandidate(double Y, decimal Quantity, decimal UnitCost, decimal Confidence);

    private sealed class NumericCluster
    {
        private readonly List<(int Index, double Center)> _entries = [];

        public double Center { get; private set; }

        public double MinCenter => _entries.Min(entry => entry.Center);

        public double MaxCenter => _entries.Max(entry => entry.Center);

        public int DistinctRows => _entries.Select(entry => entry.Index).Distinct().Count();

        public void Add((int Index, double Center) entry)
        {
            _entries.Add(entry);
            Center = _entries.Average(item => item.Center);
        }
    }
}
