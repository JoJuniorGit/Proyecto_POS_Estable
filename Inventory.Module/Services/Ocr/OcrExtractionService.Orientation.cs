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
    private static readonly int[] RotationFallbacks = [90, 180, 270];

    private static readonly OcrPreprocessingMode[] FallbackModes =
    [
        OcrPreprocessingMode.Raw,
        OcrPreprocessingMode.AdaptiveFallback
    ];

    private async Task<OcrCandidate> RecognizeBestCandidateAsync(
        IReadOnlyList<OcrImage> pages,
        OcrExtractionRequestDto request,
        CancellationToken cancellationToken)
    {
        var best = await RecognizeOrientationAsync(pages, 0, request, cancellationToken).ConfigureAwait(false);
        if (best.UsableLines > 0)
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
        if (best.UsableLines > 0 || HasFixedBinarizationThreshold(request.OcrTemplate))
        {
            return best;
        }

        foreach (var mode in FallbackModes)
        {
            var candidate = await RecognizeModeAsync(pages, rotationDegrees, mode, request, cancellationToken)
                .ConfigureAwait(false);
            if (candidate.UsableLines > best.UsableLines)
            {
                best = candidate;
                _logger.LogInformation(
                    "OCR fallback {Mode} selected for '{FileName}' at {RotationDegrees} degrees: primary pipeline yielded no usable lines.",
                    mode,
                    request.FileName,
                    rotationDegrees);
            }

            if (best.UsableLines > 0)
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
        return new OcrCandidate(pages, previewPng, lines, usableLines, ComputeConfidence(pages, lines));
    }

    private static bool IsBetterCandidate(OcrCandidate candidate, OcrCandidate current)
    {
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

    private static bool IsUsableLine(OcrExtractedLineDto line) =>
        !string.IsNullOrWhiteSpace(line.Name) ||
        !string.IsNullOrWhiteSpace(line.SupplierCode) ||
        !string.IsNullOrWhiteSpace(line.Barcode);

    private static bool HasFixedBinarizationThreshold(SupplierOcrTemplateDto? ocrTemplate) =>
        ocrTemplate is not null && ocrTemplate.BinarizationThreshold is >= 1 and <= 254;

    private static decimal ClampConfidence(decimal confidence) => Math.Clamp(confidence, 0m, 100m);

    private sealed record OcrCandidate(
        IReadOnlyList<OcrPage> Pages,
        byte[]? PreviewPng,
        IReadOnlyList<OcrExtractedLineDto> Lines,
        int UsableLines,
        decimal Confidence);
}
