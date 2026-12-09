using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Sales.Module.Receipts;

/// <summary>
/// PDF 1.4 container shared by the document generators: object table, byte offsets, xref and
/// trailer. Callers pass the complete object bodies (catalog/pages/fonts/content), so each
/// document keeps its own object numbering and page layout.
/// </summary>
public static class PdfDocumentWriter
{
    public static byte[] Write(IReadOnlyList<string> objects)
    {
        ArgumentNullException.ThrowIfNull(objects);

        using var stream = new MemoryStream();
        using (var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true))
        {
            writer.WriteLine("%PDF-1.4");
            writer.Flush();
        }

        var offsets = new List<long>(objects.Count);
        foreach (string pdfObject in objects)
        {
            offsets.Add(stream.Position);
            byte[] objectBytes = Encoding.ASCII.GetBytes(pdfObject + "\n");
            stream.Write(objectBytes, 0, objectBytes.Length);
        }

        long startXRef = stream.Position;
        using (var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true))
        {
            writer.WriteLine("xref");
            writer.WriteLine($"0 {objects.Count + 1}");
            writer.WriteLine("0000000000 65535 f ");
            foreach (long offset in offsets)
            {
                writer.WriteLine($"{offset:D10} 00000 n ");
            }

            writer.WriteLine("trailer");
            writer.WriteLine($"<< /Size {objects.Count + 1} /Root 1 0 R >>");
            writer.WriteLine("startxref");
            writer.WriteLine(startXRef);
            writer.WriteLine("%%EOF");
            writer.Flush();
        }

        return stream.ToArray();
    }
}
