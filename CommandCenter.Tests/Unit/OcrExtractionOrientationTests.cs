using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Interfaces;
using Inventory.Module.Services.Ocr;
using OpenCvSharp;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Búsqueda de orientación por resultado: si el pipeline actual no produce líneas usables, se
/// prueban 90°/180°/270° y gana la orientación con más líneas usables y confianza; una imagen
/// derecha con líneas usables cortocircuita sin rotaciones extra.
/// </summary>
public class OcrExtractionOrientationTests
{
    private readonly ImagePreprocessor _preprocessor = new();

    private static OcrWord Word(
        string text,
        double x,
        double y,
        double confidence = 90,
        double width = 40,
        double height = 10)
        => new(text, x, y, width, height, confidence);

    private static OcrPage Page(params OcrWord[] words) => new(words);

    private static OcrWord[] Header() =>
    [
        Word("Descripción", 40, 100),
        Word("Cantidad", 200, 100),
        Word("Precio", 340, 100)
    ];

    private static OcrWord[] Row(string name, double confidence = 90, double y = 130) =>
    [
        Word(name, 40, y, confidence),
        Word("2", 200, y, confidence),
        Word("4,50", 340, y, confidence)
    ];

    [Fact]
    public async Task ExtractAsync_WhenOnlyRotated90YieldsUsableLines_ReturnsChosenOrientationPayloadAndHints()
    {
        var engine = new OrientationAwareStubOcrEngine(orientation => orientation == 90
            ? Page(
            [
                Word("J-50264127-0", 20, 5),
                Word("FACTURA", 20, 25),
                Word("NRO", 100, 25),
                Word("000123", 180, 25),
                Word("TASA", 20, 45),
                Word("BCV:", 80, 45),
                Word("78,45", 140, 45),
                .. Header(),
                .. Row("Café")
            ])
            : Page(Word("123", 40, 100), Word("456", 200, 100)));
        var service = CreateService(engine);

        var result = await service.ExtractAsync(new OcrExtractionRequestDto(CreateMarkedPng(), "factura.png", null, null));

        var line = Assert.Single(result.Lines);
        Assert.Equal("Café", line.Name);
        Assert.Equal(2m, line.Quantity);
        Assert.Equal(4.50m, line.UnitCost);
        Assert.Equal("J-50264127-0", result.DetectedRif);
        Assert.Equal("000123", result.DetectedInvoiceNumber);
        Assert.Equal(78.45m, result.DetectedExchangeRate);
        Assert.NotNull(result.RawExtractedText);
        Assert.Contains("Café", result.RawExtractedText);
        Assert.Contains("FACTURA", result.RawExtractedText);
        Assert.NotNull(result.PreprocessedPreviewPng);
        using var preview = Cv2.ImDecode(result.PreprocessedPreviewPng, ImreadModes.Color);
        Assert.Equal(60, preview.Width);
        Assert.Equal(120, preview.Height);
        Assert.Contains(90, engine.ObservedOrientations);
        Assert.Contains(180, engine.ObservedOrientations);
        Assert.Contains(270, engine.ObservedOrientations);
    }

    [Fact]
    public async Task ExtractAsync_WhenMultipleRotationsYieldUsableLines_PicksOrientationWithMostUsableLines()
    {
        var engine = new OrientationAwareStubOcrEngine(orientation => orientation switch
        {
            90 => Page([.. Header(), .. Row("Noventa")]),
            180 => Page([.. Header(), .. Row("Ciento"), .. Row("Ochenta", y: 160)]),
            _ => Page(Word("123", 40, 100), Word("456", 200, 100))
        });
        var service = CreateService(engine);

        var result = await service.ExtractAsync(new OcrExtractionRequestDto(CreateMarkedPng(), "factura.png", null, null));

        Assert.Equal(2, result.Lines.Count);
        Assert.Equal("Ciento", result.Lines[0].Name);
        Assert.Equal("Ochenta", result.Lines[1].Name);
        Assert.NotNull(result.PreprocessedPreviewPng);
        using var preview = Cv2.ImDecode(result.PreprocessedPreviewPng, ImreadModes.Color);
        Assert.Equal(120, preview.Width);
        Assert.Equal(60, preview.Height);
    }

    [Fact]
    public async Task ExtractAsync_WhenRotatedOrientationsTieOnUsableLines_PicksHigherConfidence()
    {
        var engine = new OrientationAwareStubOcrEngine(orientation => orientation switch
        {
            90 => Page([.. Header(), .. Row("Noventa", confidence: 55)]),
            270 => Page([.. Header(), .. Row("DosSetenta", confidence: 95)]),
            _ => Page(Word("123", 40, 100), Word("456", 200, 100))
        });
        var service = CreateService(engine);

        var result = await service.ExtractAsync(new OcrExtractionRequestDto(CreateMarkedPng(), "factura.png", null, null));

        Assert.Equal("DosSetenta", Assert.Single(result.Lines).Name);
    }

    [Fact]
    public async Task ExtractAsync_WhenUprightOrientationYieldsUsableLines_DoesNotTryRotations()
    {
        var engine = new OrientationAwareStubOcrEngine(orientation => orientation == 0
            ? Page([.. Header(), .. Row("Derecha")])
            : Page([.. Header(), .. Row("Rotada")]));
        var service = CreateService(engine);

        var result = await service.ExtractAsync(new OcrExtractionRequestDto(CreateMarkedPng(), "factura.png", null, null));

        Assert.Equal("Derecha", Assert.Single(result.Lines).Name);
        Assert.Equal(1, engine.Calls);
        Assert.Equal([0], engine.ObservedOrientations);
        using var preview = Cv2.ImDecode(result.PreprocessedPreviewPng!, ImreadModes.Color);
        Assert.Equal(120, preview.Width);
        Assert.Equal(60, preview.Height);
    }

    [Fact]
    public async Task ExtractAsync_WhenRawFailsAndAdaptiveFallbackYieldsUsableLines_DoesNotTryRotations()
    {
        var engine = new StubOcrEngine(call => call switch
        {
            0 => Page(Word("123", 40, 100), Word("456", 200, 100)),
            1 => Page(Word("123", 40, 100), Word("456", 200, 100)),
            _ => Page([.. Header(), .. Row("Adaptativo")])
        });
        var service = CreateService(engine);

        var result = await service.ExtractAsync(new OcrExtractionRequestDto(CreateMarkedPng(), "factura.png", null, null));

        Assert.Equal("Adaptativo", Assert.Single(result.Lines).Name);
        Assert.Equal(3, engine.Calls);
    }

    [Fact]
    public async Task ExtractAsync_WhenOnlyRotatedRawIsUsable_UsesRotatedUpscaledRawCandidate()
    {
        var engine = new RawOrientationStubOcrEngine(image =>
        {
            var orientation = DetectOrientation(image);
            if (orientation == 90 && image.PixelWidth == 120 && image.PixelHeight == 240)
            {
                return Page([.. Header(), .. Row("RotadaRaw")]);
            }

            return Page(Word("123", 40, 100), Word("456", 200, 100));
        });
        var service = CreateService(engine);

        var result = await service.ExtractAsync(new OcrExtractionRequestDto(CreateMarkedPng(), "factura.png", null, null));

        Assert.Equal("RotadaRaw", Assert.Single(result.Lines).Name);
        Assert.NotNull(result.PreprocessedPreviewPng);
        using var preview = Cv2.ImDecode(result.PreprocessedPreviewPng, ImreadModes.Color);
        Assert.Equal(120, preview.Width);
        Assert.Equal(240, preview.Height);
    }

    [Fact]
    public async Task ExtractAsync_WhenOneRotationYieldsManyLowConfidenceLinesAndAnotherCredibleLine_PicksCredible()
    {
        var engine = new OrientationAwareStubOcrEngine(orientation => orientation switch
        {
            90 => Page(
            [
                .. Header(),
                .. Row("BasuraUno", confidence: 5),
                .. Row("BasuraDos", confidence: 8, y: 160),
                .. Row("BasuraTres", confidence: 10, y: 190)
            ]),
            270 => Page([.. Header(), .. Row("Buena", confidence: 90)]),
            _ => Page(Word("123", 40, 100), Word("456", 200, 100))
        });
        var service = CreateService(engine);

        var result = await service.ExtractAsync(new OcrExtractionRequestDto(CreateMarkedPng(), "factura.png", null, null));

        Assert.Equal("Buena", Assert.Single(result.Lines).Name);
    }

    [Fact]
    public async Task ExtractAsync_WhenPrimaryHasWeakConfidenceAndRawIsStrong_PrefersRaw()
    {
        var engine = new StubOcrEngine(call => call == 0
            ? Page(
            [
                .. Header(),
                Word("Primario", 40, 130, confidence: 60),
                Word("2", 200, 130, confidence: 45),
                Word("4,50", 340, 130, confidence: 45)
            ])
            : Page([.. Header(), .. Row("RawFuerte", confidence: 95)]));
        var service = CreateService(engine);

        var result = await service.ExtractAsync(new OcrExtractionRequestDto(CreateMarkedPng(), "factura.png", null, null));

        Assert.Equal("RawFuerte", Assert.Single(result.Lines).Name);
    }

    [Fact]
    public async Task ExtractAsync_WhenPrimaryHasSuspiciousQuantitiesAndRawIsPlausible_PrefersRaw()
    {
        var engine = new StubOcrEngine(call => call == 0
            ? Page(
            [
                .. Header(),
                Word("ProductoSospechoso", 40, 130),
                Word("24000", 200, 130),
                Word("2,4000", 340, 130)
            ])
            : Page([.. Header(), .. Row("RawPlausible")]));
        var service = CreateService(engine);

        var result = await service.ExtractAsync(new OcrExtractionRequestDto(CreateMarkedPng(), "factura.png", null, null));

        Assert.Equal("RawPlausible", Assert.Single(result.Lines).Name);
        Assert.Equal(2, engine.Calls);
    }

    [Fact]
    public async Task ExtractAsync_WhenOnlyBlockSegmentationYieldsUsableLines_UsesBlockOcr()
    {
        var engine = new BlockAwareStubOcrEngine();
        var service = CreateService(engine);

        var result = await service.ExtractAsync(new OcrExtractionRequestDto(CreateMarkedPng(), "factura.png", null, null));

        Assert.Equal("Bloque", Assert.Single(result.Lines).Name);
        Assert.True(engine.BlockCalls >= 1);
    }

    private OcrExtractionService CreateService(IOcrEngine engine)
    {
        var documentDecoder = new DocumentPageDecoder(new ImagePageDecoder(_preprocessor), new PdfPageDecoder(72));
        return new OcrExtractionService(documentDecoder, _preprocessor, engine, new InvoiceTableParser());
    }

    private byte[] CreateMarkedPng(int width = 120, int height = 60)
    {
        using var image = new Mat(height, width, MatType.CV_8UC3, Scalar.White);
        Cv2.Rectangle(image, new Rect(10, 10, width / 2, height / 3), Scalar.Black, thickness: -1);
        return _preprocessor.EncodePng(image);
    }

    /// <summary>Deduce la orientación aplicada por la posición de la marca negra (cuadrante).</summary>
    private static int DetectOrientation(OcrImage image)
    {
        using var decoded = Cv2.ImDecode(image.EncodedBytes, ImreadModes.Color);
        using var gray = decoded.CvtColor(ColorConversionCodes.BGR2GRAY);
        var halfWidth = gray.Width / 2;
        var halfHeight = gray.Height / 2;
        var darkness = new[]
        {
            MeanDarkness(gray, new Rect(0, 0, halfWidth, halfHeight)),
            MeanDarkness(gray, new Rect(halfWidth, 0, gray.Width - halfWidth, halfHeight)),
            MeanDarkness(gray, new Rect(halfWidth, halfHeight, gray.Width - halfWidth, gray.Height - halfHeight)),
            MeanDarkness(gray, new Rect(0, halfHeight, halfWidth, gray.Height - halfHeight))
        };

        var best = 0;
        for (var index = 1; index < darkness.Length; index++)
        {
            if (darkness[index] > darkness[best])
            {
                best = index;
            }
        }

        return best * 90;
    }

    private static double MeanDarkness(Mat gray, Rect region)
    {
        using var roi = new Mat(gray, region);
        return 255.0 - Cv2.Mean(roi).Val0;
    }

    private sealed class OrientationAwareStubOcrEngine : IOcrEngine
    {
        private readonly Func<int, OcrPage> _pageFactory;

        public OrientationAwareStubOcrEngine(Func<int, OcrPage> pageFactory)
        {
            _pageFactory = pageFactory;
        }

        public int Calls { get; private set; }

        public List<int> ObservedOrientations { get; } = [];

        public Task<OcrPage> RecognizeAsync(OcrImage image, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            var orientation = DetectOrientation(image);
            ObservedOrientations.Add(orientation);
            return Task.FromResult(_pageFactory(orientation));
        }
    }

    private sealed class BlockAwareStubOcrEngine : IOcrEngine
    {
        public int BlockCalls { get; private set; }

        public Task<OcrPage> RecognizeAsync(OcrImage image, CancellationToken cancellationToken = default) =>
            Task.FromResult(Page(Word("123", 40, 100), Word("456", 200, 100)));

        public Task<OcrPage> RecognizeBlockAsync(OcrImage image, CancellationToken cancellationToken = default)
        {
            BlockCalls++;
            return Task.FromResult(Page([.. Header(), .. Row("Bloque")]));
        }
    }

    private sealed class RawOrientationStubOcrEngine : IOcrEngine
    {
        private readonly Func<OcrImage, OcrPage> _pageFactory;

        public RawOrientationStubOcrEngine(Func<OcrImage, OcrPage> pageFactory)
        {
            _pageFactory = pageFactory;
        }

        public Task<OcrPage> RecognizeAsync(OcrImage image, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_pageFactory(image));
        }
    }

    private sealed class StubOcrEngine : IOcrEngine
    {
        private readonly Func<int, OcrPage> _pageFactory;
        private int _calls;

        public StubOcrEngine(Func<int, OcrPage> pageFactory)
        {
            _pageFactory = pageFactory;
        }

        public int Calls => _calls;

        public Task<OcrPage> RecognizeAsync(OcrImage image, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_pageFactory(_calls++));
        }
    }
}
