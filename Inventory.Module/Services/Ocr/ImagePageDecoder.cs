using System.Buffers.Binary;
using Core.Interfaces;
using OpenCvSharp;

namespace Inventory.Module.Services.Ocr;

/// <summary>
/// 8.147-T2: decodifica una imagen (PNG/JPG) a una página normalizada. OpenCvSharp decodifica y
/// re-codifica a PNG de 3 canales para que el motor OCR y las previews reciban siempre el mismo
/// formato.
/// Dimension limits are read from the header before decoding for PNG, JPEG, BMP (including OS/2
/// core), WebP and TIFF so a decompression bomb is rejected before OpenCV allocates the bitmap.
/// Any unrecognized container keeps the post-decode check only.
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

        // DoS guard: reject oversized dimensions from the header before OpenCV allocates the bitmap.
        if (TryReadHeaderDimensions(fileBytes, out var headerWidth, out var headerHeight))
        {
            ValidateDimensions(headerWidth, headerHeight, nameof(fileBytes));
        }

        using var decoded = Cv2.ImDecode(fileBytes, ImreadModes.Color);
        if (decoded.Empty())
        {
            throw new ArgumentException("Los bytes no corresponden a una imagen PNG/JPG válida.", nameof(fileBytes));
        }

        ValidateDimensions(decoded.Width, decoded.Height, nameof(fileBytes));

        var png = _preprocessor.EncodePng(decoded);
        return new OcrImage(png, decoded.Width, decoded.Height);
    }

    private static void ValidateDimensions(long width, long height, string paramName)
    {
        if (width <= 0 || height <= 0
            || width > MaxImageDimension
            || height > MaxImageDimension
            || width * height > MaxImagePixels)
        {
            throw new ArgumentException(
                $"Las dimensiones de la imagen ({width}x{height}) superan el límite permitido de {MaxImageDimension}px o {MaxImagePixels / 1_000_000} megapíxeles.",
                paramName);
        }
    }

    private static bool TryReadHeaderDimensions(byte[] bytes, out long width, out long height)
        => TryReadPng(bytes, out width, out height)
            || TryReadJpeg(bytes, out width, out height)
            || TryReadBmp(bytes, out width, out height)
            || TryReadWebp(bytes, out width, out height)
            || TryReadTiff(bytes, out width, out height);

    private static bool TryReadPng(ReadOnlySpan<byte> bytes, out long width, out long height)
    {
        width = 0;
        height = 0;
        if (bytes.Length < 24
            || bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47)
        {
            return false;
        }

        width = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
        height = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
        return width > 0 && height > 0;
    }

    private static bool TryReadJpeg(ReadOnlySpan<byte> bytes, out long width, out long height)
    {
        width = 0;
        height = 0;
        if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
        {
            return false;
        }

        var offset = 2;
        while (offset + 3 < bytes.Length)
        {
            if (bytes[offset] != 0xFF)
            {
                offset++;
                continue;
            }

            // Fill bytes are allowed between markers.
            if (bytes[offset + 1] == 0xFF)
            {
                offset++;
                continue;
            }

            var marker = bytes[offset + 1];
            if (marker == 0xD9 || marker == 0xDA) break; // EOI / start of scan before any SOF
            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                offset += 2;
                continue;
            }

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 2, 2));
            if (segmentLength < 2) break;

            var isStartOfFrame = marker >= 0xC0 && marker <= 0xCF
                && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
            if (isStartOfFrame)
            {
                if (offset + 9 > bytes.Length) break;
                height = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 5, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 7, 2));
                return width > 0 && height > 0;
            }

            offset += 2 + segmentLength;
        }

        return false;
    }

    private static bool TryReadBmp(ReadOnlySpan<byte> bytes, out long width, out long height)
    {
        width = 0;
        height = 0;
        if (bytes.Length < 26 || bytes[0] != (byte)'B' || bytes[1] != (byte)'M')
        {
            return false;
        }

        // Support BITMAPCOREHEADER (12 bytes) and BITMAPINFOHEADER+ (>= 40 bytes).
        var dibHeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(14, 4));
        if (dibHeaderSize == 12)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(18, 2));
            height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(20, 2));
            return width > 0 && height > 0;
        }

        if (dibHeaderSize < 40) return false;

        width = Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(18, 4)));
        height = Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(22, 4)));
        return width > 0 && height > 0;
    }

    private static bool TryReadWebp(ReadOnlySpan<byte> bytes, out long width, out long height)
    {
        width = 0;
        height = 0;
        if (bytes.Length < 16
            || bytes[0] != (byte)'R' || bytes[1] != (byte)'I' || bytes[2] != (byte)'F' || bytes[3] != (byte)'F'
            || bytes[8] != (byte)'W' || bytes[9] != (byte)'E' || bytes[10] != (byte)'B' || bytes[11] != (byte)'P')
        {
            return false;
        }

        var chunk = bytes.Slice(12, 4);
        if (chunk.SequenceEqual("VP8 "u8))
        {
            if (bytes.Length < 30 || bytes[23] != 0x9D || bytes[24] != 0x01 || bytes[25] != 0x2A)
            {
                return false;
            }

            width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(26, 2)) & 0x3FFF;
            height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(28, 2)) & 0x3FFF;
            return width > 0 && height > 0;
        }

        if (chunk.SequenceEqual("VP8L"u8))
        {
            if (bytes.Length < 25 || bytes[20] != 0x2F) return false;

            var bits = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(21, 4));
            width = (bits & 0x3FFF) + 1;
            height = ((bits >> 14) & 0x3FFF) + 1;
            return true;
        }

        if (chunk.SequenceEqual("VP8X"u8))
        {
            if (bytes.Length < 30) return false;

            width = (uint)(bytes[24] | (bytes[25] << 8) | (bytes[26] << 16)) + 1;
            height = (uint)(bytes[27] | (bytes[28] << 8) | (bytes[29] << 16)) + 1;
            return true;
        }

        return false;
    }

    private static bool TryReadTiff(ReadOnlySpan<byte> bytes, out long width, out long height)
    {
        width = 0;
        height = 0;
        if (bytes.Length < 8) return false;

        bool isLittleEndian = bytes[0] == (byte)'I' && bytes[1] == (byte)'I' && bytes[2] == 42 && bytes[3] == 0;
        bool isBigEndian = bytes[0] == (byte)'M' && bytes[1] == (byte)'M' && bytes[2] == 0 && bytes[3] == 42;
        if (!isLittleEndian && !isBigEndian) return false;

        uint ifdOffsetRaw = ReadUInt32(bytes.Slice(4, 4), isLittleEndian);
        if (ifdOffsetRaw < 8 || ifdOffsetRaw > (uint)(bytes.Length - 2)) return false;

        int ifdOffset = (int)ifdOffsetRaw;
        ushort entryCount = ReadUInt16(bytes.Slice(ifdOffset, 2), isLittleEndian);
        int maxAvailableEntries = (bytes.Length - ifdOffset - 2) / 12;
        int entriesToScan = Math.Min(entryCount, maxAvailableEntries);

        for (var i = 0; i < entriesToScan; i++)
        {
            int entryOffset = ifdOffset + 2 + (i * 12);
            ushort tag = ReadUInt16(bytes.Slice(entryOffset, 2), isLittleEndian);
            if (tag != 256 && tag != 257) continue;

            ushort type = ReadUInt16(bytes.Slice(entryOffset + 2, 2), isLittleEndian);
            uint count = ReadUInt32(bytes.Slice(entryOffset + 4, 4), isLittleEndian);
            if (count != 1) continue;

            long value;
            if (type == 3)
            {
                value = ReadUInt16(bytes.Slice(entryOffset + 8, 2), isLittleEndian);
            }
            else if (type == 4)
            {
                uint raw = ReadUInt32(bytes.Slice(entryOffset + 8, 4), isLittleEndian);
                if (raw > int.MaxValue) continue;
                value = raw;
            }
            else
            {
                continue;
            }

            if (tag == 256) width = value;
            else height = value;

            if (width > 0 && height > 0) return true;
        }

        return width > 0 && height > 0;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> bytes, bool isLittleEndian)
        => isLittleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(bytes)
            : BinaryPrimitives.ReadUInt16BigEndian(bytes);

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, bool isLittleEndian)
        => isLittleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(bytes)
            : BinaryPrimitives.ReadUInt32BigEndian(bytes);
}
