using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Core.DTOs;
using Core.Helpers;

namespace Sales.Module.Receipts;

/// <summary>
/// Fase 1 (Anticipos): generador PDF del Comprobante de Anticipo de Cliente siguiendo el motor
/// PDF 1.4 autocontenido de <see cref="PettyCashVoucherPdfGenerator"/>.
/// </summary>
public static class CustomerAdvanceReceiptPdfGenerator
{
    public static byte[] BuildPdf(CustomerAdvanceTicketDto ticket, MoneyDisplayFormat format)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        var content = BuildContent(ticket, format);
        byte[] contentBytes = Encoding.ASCII.GetBytes(content);
        var objects = new List<string>
        {
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj",
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj",
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R /F2 5 0 R >> >> /Contents 6 0 R >>\nendobj",
            "4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\nendobj",
            "5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>\nendobj",
            $"6 0 obj\n<< /Length {contentBytes.Length} >>\nstream\n{content}\nendstream\nendobj"
        };

        using var ms = new MemoryStream();
        using (var writer = new StreamWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            writer.WriteLine("%PDF-1.4");
            writer.Flush();
        }

        var offsets = new List<long>();
        foreach (var obj in objects)
        {
            offsets.Add(ms.Position);
            byte[] objBytes = Encoding.ASCII.GetBytes(obj + "\n");
            ms.Write(objBytes, 0, objBytes.Length);
        }

        long startXRef = ms.Position;
        using (var writer = new StreamWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            writer.WriteLine("xref");
            writer.WriteLine($"0 {objects.Count + 1}");
            writer.WriteLine("0000000000 65535 f ");
            foreach (var off in offsets)
            {
                writer.WriteLine($"{off:D10} 00000 n ");
            }
            writer.WriteLine("trailer");
            writer.WriteLine($"<< /Size {objects.Count + 1} /Root 1 0 R >>");
            writer.WriteLine("startxref");
            writer.WriteLine(startXRef);
            writer.WriteLine("%%EOF");
            writer.Flush();
        }

        return ms.ToArray();
    }

    private static string BuildContent(CustomerAdvanceTicketDto ticket, MoneyDisplayFormat format)
    {
        var sb = new StringBuilder();
        sb.AppendLine("0.43 0.16 0.85 rg"); // #6D28D9 brand violet header
        sb.AppendLine("40 700 532 58 re f");
        WriteLeft(sb, "COMPROBANTE DE ANTICIPO DE CLIENTE", 55, 734, "/F2 15 Tf", "1 1 1 rg");
        WriteLeft(sb, Truncate(ticket.BusinessName, 60) + (string.IsNullOrWhiteSpace(ticket.BusinessRif) ? "" : $"  |  RIF: {ticket.BusinessRif}"), 55, 714, "/F1 9 Tf", "0.93 0.90 1 rg");

        sb.AppendLine("0.97 0.98 0.99 rg");
        sb.AppendLine("40 600 532 90 re f");
        sb.AppendLine("0.8 0.84 0.88 RG 1 w");
        sb.AppendLine("40 600 532 90 re S");

        WriteLeft(sb, $"Comprobante Nro: {ticket.ReceiptNumber}", 52, 672, "/F2 9.5 Tf", "0.15 0.2 0.3 rg");
        WriteLeft(sb, $"Fecha/Hora: {ticket.CreatedAtLocalFormatted}", 52, 656, "/F1 9 Tf", "0.2 0.25 0.33 rg");
        WriteLeft(sb, $"Cajero: {Truncate(ticket.CashierName, 36)}", 52, 640, "/F1 9 Tf", "0.2 0.25 0.33 rg");
        WriteLeft(sb, $"Estado: {ticket.StatusLabel}", 52, 624, "/F2 9 Tf", "0.2 0.25 0.33 rg");

        WriteLeft(sb, $"Cliente: {Truncate(ticket.CustomerName, 34)}", 320, 672, "/F2 9 Tf", "0.15 0.2 0.3 rg");
        WriteLeft(sb, $"Cedula/RIF: {Truncate(ticket.CustomerCedulaOrRif, 28)}", 320, 656, "/F1 9 Tf", "0.2 0.25 0.33 rg");
        WriteLeft(sb, $"Metodo de Pago: {Truncate(ticket.PaymentMethodName, 28)}", 320, 640, "/F1 9 Tf", "0.2 0.25 0.33 rg");
        WriteLeft(sb, $"Referencia: {Truncate(ticket.PaymentReference ?? "-", 28)}", 320, 624, "/F1 9 Tf", "0.2 0.25 0.33 rg");
        WriteLeft(sb, $"Vigencia: {ticket.ExpirationLabel}", 320, 608, "/F2 9 Tf", "0.2 0.25 0.33 rg");

        sb.AppendLine("0.2 0.25 0.33 rg");
        sb.AppendLine("40 562 532 24 re f");
        WriteLeft(sb, $"MOVIMIENTO DE BOLSILLO ({ticket.CurrencySymbol})", 48, 570, "/F2 9 Tf", "1 1 1 rg");

        WriteLeft(sb, $"Saldo anterior del bolsillo ({ticket.CurrencySymbol}):", 52, 536, "/F1 10 Tf", "0.2 0.25 0.33 rg");
        WriteRight(sb, $"{ticket.CurrencySymbol} {MoneyFormat.Number(ticket.BalanceBefore, format, 2)}", 560, 536, "/F1 10 Tf", "0.2 0.25 0.33 rg");

        WriteLeft(sb, $"Monto recibido en anticipo ({ticket.CurrencySymbol}):", 52, 514, "/F2 10.5 Tf", "0.1 0.1 0.1 rg");
        WriteRight(sb, $"+ {ticket.CurrencySymbol} {MoneyFormat.Number(ticket.AmountReceived, format, 2)}", 560, 514, "/F2 10.5 Tf", "0.09 0.55 0.27 rg");

        sb.AppendLine("0.43 0.16 0.85 rg");
        sb.AppendLine("40 468 532 30 re f");
        WriteLeft(sb, $"NUEVO SALDO DISPONIBLE ({ticket.CurrencySymbol})", 48, 479, "/F2 10.5 Tf", "1 1 1 rg");
        WriteRight(sb, $"{ticket.CurrencySymbol} {MoneyFormat.Number(ticket.BalanceAfter, format, 2)}", 560, 479, "/F2 12 Tf", "1 1 1 rg");

        if (string.Equals(ticket.StatusLabel, "ANULADO", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("0.72 0.11 0.11 rg");
            sb.AppendLine("40 412 532 36 re f");
            WriteLeft(sb, "ANTICIPO ANULADO - SIN SALDO DISPONIBLE", 55, 426, "/F2 11 Tf", "1 1 1 rg");
        }

        sb.AppendLine("0.96 0.97 0.98 rg");
        sb.AppendLine("40 330 532 52 re f");
        sb.AppendLine("0.8 0.84 0.88 RG 0.8 w");
        sb.AppendLine("40 330 532 52 re S");
        WriteLeft(sb, "Nota Legal:", 52, 364, "/F2 9 Tf", "0.2 0.25 0.33 rg");
        WriteLeft(sb, ticket.LegalNotice, 52, 348, "/F1 8.5 Tf", "0.3 0.35 0.43 rg");

        if (!string.IsNullOrWhiteSpace(ticket.BusinessAddress) || !string.IsNullOrWhiteSpace(ticket.BusinessPhone))
        {
            WriteLeft(sb, $"{Truncate(ticket.BusinessAddress, 70)}  {ticket.BusinessPhone}".Trim(), 40, 50, "/F1 8 Tf", "0.45 0.45 0.45 rg");
        }
        WriteLeft(sb, "CommandCenter POS - Documento no fiscal", 40, 35, "/F1 8 Tf", "0.5 0.5 0.5 rg");

        return sb.ToString();
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var s = value.Trim();
        return s.Length <= maxLen ? s : s[..maxLen];
    }

    private static void WriteLeft(StringBuilder sb, string text, float x, float y, string font, string color)
    {
        sb.AppendLine("BT");
        sb.AppendLine(font);
        sb.AppendLine(color);
        sb.AppendLine($"{x:0.##} {y:0.##} Td");
        sb.AppendLine($"({PdfTextEscape.Escape(text)}) Tj");
        sb.AppendLine("ET");
    }

    private static void WriteRight(StringBuilder sb, string text, float rightX, float y, string font, string color)
    {
        float fontSize = 9.5f;
        if (font.Contains("12", StringComparison.Ordinal)) fontSize = 12f;
        else if (font.Contains("10.5", StringComparison.Ordinal)) fontSize = 10.5f;
        else if (font.Contains("10", StringComparison.Ordinal)) fontSize = 10f;

        float width = text.Length * (fontSize * 0.52f);
        float leftX = Math.Max(48f, rightX - width);
        WriteLeft(sb, text, leftX, y, font, color);
    }
}
