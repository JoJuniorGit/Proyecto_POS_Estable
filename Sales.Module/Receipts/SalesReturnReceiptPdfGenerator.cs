using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Core.DTOs;
using Core.Helpers;

namespace Sales.Module.Receipts;

/// <summary>
/// Fase 2 (Devoluciones): generador PDF 1.4 autocontenido para el Comprobante de Devolución /
/// Nota de Crédito (`DEV-00001`).
/// </summary>
public static class SalesReturnReceiptPdfGenerator
{
    public static byte[] BuildPdf(SalesReturnTicketDto ticket, MoneyDisplayFormat format)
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

    private static string BuildContent(SalesReturnTicketDto ticket, MoneyDisplayFormat format)
    {
        var sb = new StringBuilder();
        sb.AppendLine("0.43 0.16 0.85 rg");
        sb.AppendLine("40 700 532 58 re f");
        WriteLeft(sb, "COMPROBANTE DE DEVOLUCION / NOTA DE CREDITO", 55, 734, "/F2 14 Tf", "1 1 1 rg");
        WriteLeft(sb, Truncate(ticket.CompanyName, 60) + (string.IsNullOrWhiteSpace(ticket.CompanyRif) ? "" : $"  |  RIF: {ticket.CompanyRif}"), 55, 714, "/F1 9 Tf", "0.93 0.90 1 rg");

        sb.AppendLine("0.97 0.98 0.99 rg");
        sb.AppendLine("40 584 532 106 re f");
        sb.AppendLine("0.8 0.84 0.88 RG 1 w");
        sb.AppendLine("40 584 532 106 re S");

        var localTime = TimeZoneHelper.ToVenezuelaTime(DateTime.SpecifyKind(ticket.CreatedAtUtc, DateTimeKind.Utc));
        string createdStr = localTime.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

        WriteLeft(sb, $"Devolucion Nro: {ticket.ReturnNumber}", 52, 672, "/F2 9.5 Tf", "0.15 0.2 0.3 rg");
        WriteLeft(sb, $"Factura Orig: Nro {(ticket.OriginalInvoiceNumber?.ToString() ?? ticket.OriginalOrderId.ToString())}", 52, 656, "/F1 9 Tf", "0.2 0.25 0.33 rg");
        WriteLeft(sb, $"Fecha/Hora: {createdStr}", 52, 640, "/F1 9 Tf", "0.2 0.25 0.33 rg");
        WriteLeft(sb, $"Cajero: {Truncate(ticket.CashierName, 32)}", 52, 624, "/F1 9 Tf", "0.2 0.25 0.33 rg");
        WriteLeft(sb, $"Autorizador: {Truncate(ticket.AuthorizerName ?? "-", 30)}", 52, 608, "/F1 9 Tf", "0.2 0.25 0.33 rg");

        WriteLeft(sb, $"Cliente: {Truncate(ticket.CustomerName, 34)}", 310, 672, "/F2 9 Tf", "0.15 0.2 0.3 rg");
        WriteLeft(sb, $"Cedula/RIF: {Truncate(ticket.CustomerCedula, 26)}", 310, 656, "/F1 9 Tf", "0.2 0.25 0.33 rg");
        WriteLeft(sb, $"Resolucion: {Truncate(ticket.ResolutionLabel, 34)}", 310, 640, "/F2 9 Tf", "0.2 0.25 0.33 rg");
        WriteLeft(sb, $"Motivo: {Truncate(ticket.ReasonLabel, 34)}", 310, 624, "/F1 9 Tf", "0.2 0.25 0.33 rg");
        if (ticket.ExchangeInvoiceNumber.HasValue)
        {
            WriteLeft(sb, $"Factura Cambio: Nro {ticket.ExchangeInvoiceNumber.Value}", 310, 608, "/F2 9 Tf", "0.15 0.2 0.3 rg");
        }

        int y = 556;
        WriteLeft(sb, "DETALLE DE PRODUCTOS DEVUELTOS", 44, y, "/F2 10 Tf", "0.15 0.2 0.3 rg");
        y -= 18;
        sb.AppendLine("0.92 0.94 0.97 rg");
        sb.AppendLine($"40 {y - 4} 532 18 re f");
        WriteLeft(sb, "Producto", 48, y, "/F2 8.5 Tf", "0.2 0.25 0.33 rg");
        WriteLeft(sb, "Condicion / Destino", 280, y, "/F2 8.5 Tf", "0.2 0.25 0.33 rg");
        WriteLeft(sb, "Valor", 495, y, "/F2 8.5 Tf", "0.2 0.25 0.33 rg");
        y -= 18;

        foreach (var item in ticket.Items)
        {
            if (y < 220) break;
            var condParts = new List<string>();
            if (item.GoodConditionQty > 0m) condParts.Add($"{item.GoodConditionQty:G29} Reingreso");
            if (item.DamagedMermaQty > 0m) condParts.Add($"{item.DamagedMermaQty:G29} Merma");
            if (item.CustodyReleasedQty > 0m) condParts.Add($"{item.CustodyReleasedQty:G29} Custodia");

            string amountStr = $"{ticket.LocalCurrencySymbol} {MoneyFormat.Number(item.LineTotalBsS, format)}";
            WriteLeft(sb, Truncate(item.ProductName, 36), 48, y, "/F1 8.5 Tf", "0.15 0.2 0.3 rg");
            WriteLeft(sb, Truncate(string.Join(" / ", condParts), 34), 280, y, "/F1 8.5 Tf", "0.25 0.3 0.4 rg");
            WriteLeft(sb, amountStr, 495, y, "/F2 8.5 Tf", "0.15 0.2 0.3 rg");
            y -= 16;
        }

        y -= 10;
        sb.AppendLine("0.85 0.88 0.92 RG 0.8 w");
        sb.AppendLine($"40 {y + 6} 532 0 re S");
        y -= 14;

        WriteLeft(sb, $"TOTAL DEVUELTO HISTORICO: {ticket.LocalCurrencySymbol} {MoneyFormat.Number(ticket.TotalReturnedBsS, format)} ($ {MoneyFormat.Number(ticket.TotalReturnedUsd, format)})", 48, y, "/F2 10 Tf", "0.15 0.2 0.3 rg");
        y -= 16;

        if (ticket.CxcDebtReducedUsd > 0m)
        {
            WriteLeft(sb, $"DESCUENTO APLICADO A CxC: $ {MoneyFormat.Number(ticket.CxcDebtReducedUsd, format)}", 48, y, "/F2 9.5 Tf", "0.2 0.25 0.33 rg");
            y -= 16;
        }

        if (ticket.ExchangeAppliedBsS is > 0m)
        {
            WriteLeft(sb, $"APLICADO A CAMBIO POR MERCANCIA: {ticket.LocalCurrencySymbol} {MoneyFormat.Number(ticket.ExchangeAppliedBsS.Value, format)}", 48, y, "/F2 9.5 Tf", "0.2 0.25 0.33 rg");
            y -= 16;
        }

        if (ticket.CreditNoteGeneratedBsS > 0m)
        {
            WriteLeft(sb, $"ACREDITADO A SALDO A FAVOR ({ticket.LocalCurrencySymbol}): {ticket.LocalCurrencySymbol} {MoneyFormat.Number(ticket.CreditNoteGeneratedBsS, format)} ({ticket.CreditLotReceiptNumber ?? "Nota Credito"})", 48, y, "/F2 9.5 Tf", "0.15 0.2 0.3 rg");
            y -= 16;
        }

        if (ticket.PocketVesBalanceAfter.HasValue)
        {
            WriteLeft(sb, $"NUEVO SALDO DISPONIBLE ({ticket.LocalCurrencySymbol}): {ticket.LocalCurrencySymbol} {MoneyFormat.Number(ticket.PocketVesBalanceAfter.Value, format)}", 48, y, "/F2 9.5 Tf", "0.43 0.16 0.85 rg");
            y -= 16;
        }

        if (!string.IsNullOrWhiteSpace(ticket.Notes))
        {
            y -= 4;
            WriteLeft(sb, $"Obs: {Truncate(ticket.Notes, 82)}", 48, y, "/F1 8.5 Tf", "0.35 0.4 0.48 rg");
        }

        WriteLeft(sb, "Documento sin egreso de efectivo en caja (politica cero reembolso en efectivo).", 48, 72, "/F1 8 Tf", "0.45 0.5 0.58 rg");
        return sb.ToString();
    }

    private static void WriteLeft(StringBuilder sb, string text, int x, int y, string font, string color)
    {
        string escaped = EscapePdf(text);
        sb.AppendLine($"BT {color} {font} 1 0 0 1 {x} {y} Tm ({escaped}) Tj ET");
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var s = value.Trim();
        return s.Length <= maxLen ? s : s[..(maxLen - 3)] + "...";
    }

    private static string EscapePdf(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var clean = text
            .Replace("á", "a").Replace("é", "e").Replace("í", "i").Replace("ó", "o").Replace("ú", "u")
            .Replace("Á", "A").Replace("É", "E").Replace("Í", "I").Replace("Ó", "O").Replace("Ú", "U")
            .Replace("ñ", "n").Replace("Ñ", "N")
            .Replace("\\", "\\\\")
            .Replace("(", "\\(")
            .Replace(")", "\\)");

        var ascii = new StringBuilder(clean.Length);
        foreach (char c in clean)
        {
            ascii.Append(c <= 126 && c >= 32 ? c : ' ');
        }
        return ascii.ToString();
    }
}
