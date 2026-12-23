using Core.DTOs;
using Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace Inventory.Module.Services.Ocr;

/// <summary>
/// Búsqueda de orientación por resultado: si el pipeline principal y sus respaldos (raw y
/// adaptativo) no producen líneas usables, se prueba la página rotada 90°/180°/270° con el mismo
/// pipeline (preprocesado/deskew + OCR) y gana la orientación con más líneas usables y, en
/// empate, mayor confianza. Una imagen derecha con líneas usables cortocircuita sin rotaciones.
/// </summary>
public sealed partial class OcrExtractionService
{
    /// <summary>
    /// 8.240: candidata fuerte para cortocircuitar el resto de la escalera/búsqueda: varias
    /// líneas usables con confianza razonable, o una sola línea muy confiable.
    /// </summary>
    private const decimal StrongMultiLineConfidence = 55m;
    private const decimal StrongSingleLineConfidence = 80m;
    private const decimal StrongReceiptNameConfidence = 40m;
    private const int StrongReceiptNameLines = 5;

    /// <summary>8.245: cotas para detectar columnas corridas (p. ej. precio leído como cantidad).</summary>
    private const decimal MaxPlausibleQuantity = 10_000m;
    private const decimal MaxPlausibleUnitCost = 1_000_000m;

    private static readonly int[] RotationFallbacks = [90, 180, 270];

    private static readonly OcrPreprocessingMode[] FallbackModes =
    [
        OcrPreprocessingMode.Raw,
        OcrPreprocessingMode.AdaptiveFallback,
        OcrPreprocessingMode.RawBlock
    ];

    private static bool IsStrongCandidate(OcrCandidate candidate)
    {
        if (candidate.UsableLines <= 0)
        {
            return false;
        }

        if (candidate.UsableLines >= 2 &&
            candidate.Confidence >= StrongMultiLineConfidence &&
            candidate.SuspiciousNumericLines == 0)
        {
            return true;
        }

        if (candidate.UsableLines == 1 &&
            candidate.Confidence >= StrongSingleLineConfidence &&
            candidate.SuspiciousNumericLines == 0)
        {
            return true;
        }

        // Recibos/facturas con muchas líneas de nombre claras pero sin columnas numéricas legibles
        // (p. ej. recibo térmico): alcanza para cortocircuitar sin probar rotaciones.
        return candidate.Lines.Count(line =>
            !string.IsNullOrWhiteSpace(line.Name) && line.NameConfidence >= StrongReceiptNameConfidence)
            >= StrongReceiptNameLines;
    }

    private async Task<OcrCandidate> RecognizeBestCandidateAsync(
        IReadOnlyList<OcrImage> pages,
        OcrExtractionRequestDto request,
        CancellationToken cancellationToken)
    {
        var best = await RecognizeOrientationAsync(pages, 0, request, cancellationToken).ConfigureAwait(false);
        if (IsStrongCandidate(best))
        {
            return best;
        }

        foreach (var rotationDegrees in RotationFallbacks)
        {
            var candidate = await RecognizeOrientationAsync(pages, rotationDegrees, request, cancellationToken)
                .ConfigureAwait(false);
            if (!IsBetterCandidate(candidate, best))
            {
                continue;
            }

            best = candidate;
            _logger.LogInformation(
                "OCR rotation {RotationDegrees} selected for '{FileName}': {UsableLines} usable line(s), confidence {Confidence:0.0}.",
                rotationDegrees,
                request.FileName,
                candidate.UsableLines,
                candidate.Confidence);
        }

        return best;
    }

    /// <summary>Escalera de un modo de orientación: Primary y, si no hay usables, raw y adaptativo.</summary>
    private async Task<OcrCandidate> RecognizeOrientationAsync(
        IReadOnlyList<OcrImage> pages,
        int rotationDegrees,
        OcrExtractionRequestDto request,
        CancellationToken cancellationToken)
    {
        var best = await RecognizeModeAsync(
            pages,
            rotationDegrees,
            OcrPreprocessingMode.Primary,
            request,
            cancellationToken).ConfigureAwait(false);
        if (IsStrongCandidate(best))
        {
            return best;
        }

        if (HasFixedBinarizationThreshold(request.OcrTemplate))
        {
            return best;
        }

        foreach (var mode in FallbackModes)
        {
            var candidate = await RecognizeModeAsync(pages, rotationDegrees, mode, request, cancellationToken)
                .ConfigureAwait(false);
            if (IsBetterCandidate(candidate, best))
            {
                best = candidate;
                _logger.LogInformation(
                    "OCR fallback {Mode} selected for '{FileName}' at {RotationDegrees} degrees: primary pipeline yielded no usable lines.",
                    mode,
                    request.FileName,
                    rotationDegrees);
            }

            if (IsStrongCandidate(best))
            {
                break;
            }
        }

        return best;
    }

    private async Task<OcrCandidate> RecognizeModeAsync(
        IReadOnlyList<OcrImage> pages,
        int rotationDegrees,
        OcrPreprocessingMode mode,
        OcrExtractionRequestDto request,
        CancellationToken cancellationToken)
    {
        var (ocrPages, previewPng) = await RecognizeDocumentAsync(
            pages,
            rotationDegrees,
            mode,
            request.OcrTemplate,
            cancellationToken).ConfigureAwait(false);
        var lines = _parser.Parse(ocrPages, request.ColumnMapping, request.OcrTemplate);
        return CreateCandidate(ocrPages, previewPng, lines);
    }

    private static OcrCandidate CreateCandidate(
        IReadOnlyList<OcrPage> pages,
        byte[]? previewPng,
        IReadOnlyList<OcrExtractedLineDto> lines)
    {
        var usableLines = CountUsableLines(lines);
        return new OcrCandidate(
            pages,
            previewPng,
            lines,
            usableLines,
            ComputeConfidence(pages, lines),
            CountSuspiciousNumericLines(lines));
    }

    private static int CountSuspiciousNumericLines(IReadOnlyList<OcrExtractedLineDto> lines) =>
        lines.Count(line =>
            line.Quantity is < 0m or > MaxPlausibleQuantity ||
            line.UnitCost is < 0m or > MaxPlausibleUnitCost);

    private static bool IsBetterCandidate(OcrCandidate candidate, OcrCandidate current)
    {
        var candidateScore = candidate.UsableLines - candidate.SuspiciousNumericLines;
        var currentScore = current.UsableLines - current.SuspiciousNumericLines;
        if (candidateScore != currentScore)
        {
            return candidateScore > currentScore;
        }

        if (candidate.UsableLines != current.UsableLines)
        {
            return candidate.UsableLines > current.UsableLines;
        }

        return candidate.Confidence > current.Confidence;
    }

    /// <summary>
    /// Confianza de la orientación: promedio de las confianzas de campo de las líneas usables;
    /// sin líneas usables, promedio de confianza de las palabras reconocidas (permite elegir una
    /// orientación que al menos mejora las pistas detectadas).
    /// </summary>
    private static decimal ComputeConfidence(
        IReadOnlyList<OcrPage> pages,
        IReadOnlyList<OcrExtractedLineDto> lines)
    {
        var usableLines = lines.Where(IsUsableLine).ToList();
        if (usableLines.Count > 0)
        {
            return usableLines.Average(line =>
                (ClampConfidence(line.NameConfidence)
                 + ClampConfidence(line.QuantityConfidence)
                 + ClampConfidence(line.UnitCostConfidence)) / 3m);
        }

        var wordConfidences = pages
            .SelectMany(page => page.Words)
            .Where(word => !string.IsNullOrWhiteSpace(word.Text))
            .Select(word => ClampConfidence((decimal)word.Confidence))
            .ToList();
        return wordConfidences.Count == 0 ? 0m : wordConfidences.Average();
    }

    /// <summary>
    /// 8.240: confianza mínima de nombre para contar una línea como usable en la selección de
    /// orientación/fallback (evita que líneas basura de Adaptive ganen a Raw bueno).
    /// </summary>
    private const decimal MinUsableNameConfidence = 25m;

    private static bool IsUsableLine(OcrExtractedLineDto line) =>
        (!string.IsNullOrWhiteSpace(line.Name) && line.NameConfidence >= MinUsableNameConfidence) ||
        IsCredibleSupplierCode(line.SupplierCode) ||
        IsCredibleBarcode(line.Barcode);

    private static bool IsCredibleSupplierCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        var trimmed = code.Trim();
        if (trimmed.Length is < 4 or > 24 || trimmed.Any(char.IsWhiteSpace))
        {
            return false;
        }

        return trimmed.Count(char.IsDigit) >= 2;
    }

    private static bool IsCredibleBarcode(string? barcode)
    {
        if (string.IsNullOrWhiteSpace(barcode))
        {
            return false;
        }

        var trimmed = barcode.Trim();
        return trimmed.Length is >= 8 and <= 14 && trimmed.All(char.IsDigit);
    }

    private static bool HasFixedBinarizationThreshold(SupplierOcrTemplateDto? ocrTemplate) =>
        ocrTemplate is not null && ocrTemplate.BinarizationThreshold is >= 1 and <= 254;

    private static decimal ClampConfidence(decimal confidence) => Math.Clamp(confidence, 0m, 100m);

    private sealed record OcrCandidate(
        IReadOnlyList<OcrPage> Pages,
        byte[]? PreviewPng,
        IReadOnlyList<OcrExtractedLineDto> Lines,
        int UsableLines,
        decimal Confidence,
        int SuspiciousNumericLines);
}
