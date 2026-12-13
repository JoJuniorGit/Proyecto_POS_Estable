using System;
using System.Collections.Generic;
using System.Globalization;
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

        return PdfDocumentWriter.Write(objects);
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
            // Bs.S principal + equivalencia USD: la tasa se deriva de los totales congelados del
            // ticket (local / USD), nunca de la tasa del día.
            decimal cxcLocal = 0m;
            if (ticket.TotalReturnedUsd > 0m)
            {
                cxcLocal = System.Math.Round(
                    ticket.CxcDebtReducedUsd * (ticket.TotalReturnedBsS / ticket.TotalReturnedUsd),
                    2,
                    System.MidpointRounding.AwayFromZero);
            }

            string cxcLine = cxcLocal > 0m
                ? $"DESCUENTO APLICADO A CxC: {ticket.LocalCurrencySymbol} {MoneyFormat.Number(cxcLocal, format)} ($ {MoneyFormat.Number(ticket.CxcDebtReducedUsd, format)})"
                : $"DESCUENTO APLICADO A CxC: $ {MoneyFormat.Number(ticket.CxcDebtReducedUsd, format)}";

            WriteLeft(sb, cxcLine, 48, y, "/F2 9.5 Tf", "0.2 0.25 0.33 rg");
            y -= 16;
        }

        decimal refundedLocalForPrint = ticket.RefundedLocal > 0m ? ticket.RefundedLocal : ticket.CashRefundedBsS;
        decimal refundedUsdForPrint = ticket.RefundedUsd > 0m ? ticket.RefundedUsd : ticket.CashRefundedUsd;
        if (refundedLocalForPrint > 0m || refundedUsdForPrint > 0m)
        {
            bool isPhysical = ticket.RefundIsPhysicalCash ?? true;
            string payoutMethodName = !string.IsNullOrWhiteSpace(ticket.RefundPayoutMethodName)
                ? ticket.RefundPayoutMethodName
                : isPhysical ? "Efectivo" : "Pago electrónico";
            string channel = isPhysical
                ? "Efectivo - egreso fisico de caja"
                : "Pago electrónico · sin egreso físico de caja";
            string reference = string.IsNullOrWhiteSpace(ticket.RefundReferenceNumber)
                ? string.Empty
                : $" Ref: {ticket.RefundReferenceNumber}";
            WriteLeft(sb, Truncate(
                $"REEMBOLSO DE DINERO ({payoutMethodName}): {ticket.LocalCurrencySymbol} {MoneyFormat.Number(refundedLocalForPrint, format)} ($ {MoneyFormat.Number(refundedUsdForPrint, format)})",
                96), 48, y, "/F2 9.5 Tf", "0.15 0.2 0.3 rg");
            y -= 14;
            WriteLeft(sb, Truncate($"{channel}{reference}", 96), 48, y, "/F1 8.5 Tf", "0.15 0.2 0.3 rg");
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

        bool hasMoneyRefund = ticket.RefundedUsd > 0m || ticket.RefundedLocal > 0m
            || ticket.CashRefundedUsd > 0m || ticket.CashRefundedBsS > 0m;
        bool refundIsPhysical = ticket.RefundIsPhysicalCash ?? true;
        WriteLeft(sb, hasMoneyRefund
            ? refundIsPhysical
                ? "Reembolso de dinero en efectivo asentado en caja (egreso fisico). Conserve este comprobante."
                : "Reembolso de dinero electronico asentado sin egreso fisico de caja. Conserve este comprobante."
            : "Documento sin egreso de efectivo en caja (politica cero reembolso en efectivo).", 48, 72, "/F1 8 Tf", "0.45 0.5 0.58 rg");
        return sb.ToString();
    }

    private static void WriteLeft(StringBuilder sb, string text, int x, int y, string font, string color)
    {
        string escaped = PdfTextEscape.Escape(text);
        sb.AppendLine($"BT {color} {font} 1 0 0 1 {x} {y} Tm ({escaped}) Tj ET");
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var s = value.Trim();
        return s.Length <= maxLen ? s : s[..(maxLen - 3)] + "...";
    }
}
