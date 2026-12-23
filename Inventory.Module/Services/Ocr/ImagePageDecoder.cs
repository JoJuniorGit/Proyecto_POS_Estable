using Core.Interfaces;
using OpenCvSharp;

namespace Inventory.Module.Services.Ocr;

/// <summary>
/// 8.147-T2: decodifica una imagen (PNG/JPG) a una página normalizada. OpenCvSharp decodifica y
/// re-codifica a PNG de 3 canales para que el motor OCR y las previews reciban siempre el mismo
/// formato. ImDecode (OpenCV 4.13) ya aplica la orientación EXIF 1-8 al decodificar (rotaciones
/// 90/180/270 y espejos); no se re-aplica para evitar una doble rotación.
/// </summary>
public sealed class ImagePageDecoder
{
    public const int MaxImageDimension = 8000;
    public const long MaxImagePixels = 25_000_000L;

    private readonly ImagePreprocessor _preprocessor;

    public ImagePageDecoder(ImagePreprocessor preprocessor)
    {
        ArgumentNullException.ThrowIfNull(preprocessor);
        _preprocessor = preprocessor;
    }

    /// <summary>Decodifica los bytes de una imagen a una página PNG con sus dimensiones.</summary>
    public OcrImage Decode(byte[] fileBytes)
    {
        ArgumentNullException.ThrowIfNull(fileBytes);
        using var decoded = Cv2.ImDecode(fileBytes, ImreadModes.Color);
        if (decoded.Empty())
        {
            throw new ArgumentException("Los bytes no corresponden a una imagen PNG/JPG válida.", nameof(fileBytes));
        }

        var pixelCount = (long)decoded.Width * decoded.Height;
        if (decoded.Width <= 0 || decoded.Height <= 0
            || decoded.Width > MaxImageDimension
            || decoded.Height > MaxImageDimension
            || pixelCount > MaxImagePixels)
        {
            throw new ArgumentException(
                $"Las dimensiones de la imagen ({decoded.Width}x{decoded.Height}) superan el límite permitido de {MaxImageDimension}px o {MaxImagePixels / 1_000_000} megapíxeles.",
                nameof(fileBytes));
        }

        var png = _preprocessor.EncodePng(decoded);
        return new OcrImage(png, decoded.Width, decoded.Height);
    }
}
