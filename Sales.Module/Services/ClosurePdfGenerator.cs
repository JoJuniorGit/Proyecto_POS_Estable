using Core.Helpers;
using Sales.Module.DTOs;
using Sales.Module.Receipts;
using System;
using System.Collections.Generic;
using System.Text;

namespace Sales.Module.Services;

public static class ClosurePdfGenerator
{
    public static byte[] GeneratePdf(
        DailyClosureResponseDto closure,
        bool isBlind = false,
        MoneyDisplayFormat format = MoneyDisplayFormat.Venezuelan,
        string localCurrencyLabel = ReceiptCurrencyFormatter.LegacyLocalCode,
        TimeZoneInfo? timeZone = null,
        decimal usdTolerance = ClosureTolerancePolicy.DefaultUsdTolerance,
        decimal bsSTolerance = ClosureTolerancePolicy.DefaultBsSTolerance)
    {
        // 8.211-T4a (S10/F4a): el cierre rotula con la moneda local del perfil, no con Bs.S fijo.
        // El default conserva la presentación histórica para composiciones sin perfil.
        string currencyLabel = ReceiptCurrencyFormatter.PresentationCode(localCurrencyLabel);
        if (string.IsNullOrEmpty(currencyLabel))
        {
            currencyLabel = ReceiptCurrencyFormatter.LegacyLocalCode;
        }

        // Lote 14C: fecha del cierre en la zona del comercio (fallback Venezuela), nunca ToLocalTime().
        string dateStr = ConvertClosureDate(closure.ClosureDate, timeZone).ToString("dd/MM/yyyy HH:mm:ss");
        string userName = !string.IsNullOrWhiteSpace(closure.CashierName)
            ? closure.CashierName.Trim()
            : (string.IsNullOrWhiteSpace(closure.UserId) ? "Cajero Activo" : closure.UserId);
        string userCedula = !string.IsNullOrWhiteSpace(closure.CashierCedula)
            ? closure.CashierCedula.Trim()
            : "V-00000000";

        var contentSb = new StringBuilder();

        // 1. Top Header Box (Dark Indigo Background)
        contentSb.AppendLine("0.12 0.11 0.29 rg"); // Dark indigo fill
        contentSb.AppendLine("40 700 532 55 re f");

        // Fixed title with standard hyphen (never renders '?')
        WriteTextLeft(contentSb, isBlind ? "COMPROBANTE DE ARQUEO A CIEGAS" : "REPORTE Z - CIERRE DE CAJA", 55, 732, "/F2 16 Tf", "1 1 1 rg");
        WriteTextLeft(contentSb, isBlind ? "Resumen Oficial de Montos Declarados por Cajero" : "Comprobante Oficial de Arqueo y Descuadre de Caja", 55, 712, "/F1 9 Tf", "0.65 0.71 0.99 rg");

        // 2. Metadata Card Box
        contentSb.AppendLine("0.97 0.98 0.99 rg"); // Slate background fill
        contentSb.AppendLine("40 625 532 60 re f");
        contentSb.AppendLine("0.8 0.84 0.88 RG 1 w"); // Border
        contentSb.AppendLine("40 625 532 60 re S");

        string generalStatus = Math.Abs(closure.TotalDifferenceBsS) <= bsSTolerance ? "Cuadrado" : (closure.TotalDifferenceBsS > 0 ? "Sobrante" : "Faltante");

        WriteTextLeft(contentSb, $"N° de Turno: #Z-{closure.Id}", 52, 667, "/F2 9 Tf", "0.2 0.25 0.33 rg");
        WriteTextLeft(contentSb, $"Cajero: {userName}", 52, 653, "/F2 9 Tf", "0.2 0.25 0.33 rg");
        WriteTextLeft(contentSb, $"Cédula: {userCedula}", 52, 639, "/F2 9 Tf", "0.2 0.25 0.33 rg");

        WriteTextLeft(contentSb, $"Fecha: {dateStr}", 360, 667, "/F2 9 Tf", "0.2 0.25 0.33 rg");
        WriteTextLeft(contentSb, $"Estado: {(isBlind ? "Declarado" : generalStatus)}", 360, 653, "/F2 9 Tf", "0.2 0.25 0.33 rg");

        // 3. Table Headers (Strict Accounting Alignment)
        int yPos = 590;
        contentSb.AppendLine("0.2 0.25 0.33 rg"); // Dark header fill
        contentSb.AppendLine($"40 {yPos} 532 22 re f");

        WriteTextLeft(contentSb, "MÉTODO DE PAGO", 48, yPos + 7, "/F2 8.5 Tf", "1 1 1 rg");
        WriteTextCenter(contentSb, "MONEDA", 185, yPos + 7, "/F2 8.5 Tf", "1 1 1 rg");
        WriteTextRight(contentSb, $"MONTO DECLARADO ({currencyLabel})", 315, yPos + 7, "/F2 8.5 Tf", "1 1 1 rg", true);

        if (!isBlind)
        {
            WriteTextRight(contentSb, $"MONTO SISTEMA ({currencyLabel})", 440, yPos + 7, "/F2 8.5 Tf", "1 1 1 rg", true);
            WriteTextRight(contentSb, $"DIFERENCIA ({currencyLabel})", 565, yPos + 7, "/F2 8.5 Tf", "1 1 1 rg", true);
        }

        // 4. Table Rows
        yPos -= 22;
        int rowIdx = 0;
        foreach (var detail in closure.Details)
        {
            if (yPos < 140) break; // Page boundary safeguard

            if (rowIdx % 2 == 1)
            {
                contentSb.AppendLine($"0.95 0.96 0.97 rg 40 {yPos} 532 20 re f");
            }

            // 8.211-T3b2 (S8/S10): misma clasificación que el mapper y el recibo de texto.
            string currency = string.IsNullOrWhiteSpace(detail.PaymentMethodCurrency)
                ? PaymentMethodCurrencyResolver.Resolve(detail.PaymentMethodName)
                : detail.PaymentMethodCurrency;
            string declaredValStr = MoneyFormat.Number(detail.ActualAmountBsS, format);
            string systemValStr = isBlind ? "-" : MoneyFormat.Number(detail.ExpectedAmountBsS, format);
            
            string diffValStr;
            string diffColor;

            if (isBlind)
            {
                diffValStr = "-";
                diffColor = "0.1 0.1 0.1 rg";
            }
            else
            {
                decimal diff = detail.DifferenceBsS;
                decimal rowTolerance = ClosureTolerancePolicy.IsUsdCurrency(currency)
                    ? (closure.ExchangeRate > 0m ? usdTolerance * closure.ExchangeRate : usdTolerance)
                    : bsSTolerance;
                if (Math.Abs(diff) <= rowTolerance)
                {
                    // 8.143: sin literal fijo — la diff balanceada sigue el ajuste activo.
                    diffValStr = MoneyFormat.Number(0m, format);
                    diffColor = "0.09 0.64 0.29 rg"; // Green for Cuadrado
                }
                else if (diff > 0)
                {
                    diffValStr = $"+ {MoneyFormat.Number(diff, format)} (Sobrante)";
                    diffColor = "0.15 0.39 0.92 rg"; // Blue for Sobrante
                }
                else
                {
                    diffValStr = $"- {MoneyFormat.Number(Math.Abs(diff), format)} (Faltante)";
                    diffColor = "0.86 0.15 0.15 rg"; // Dark Red for Faltante
                }
            }

            WriteTextLeft(contentSb, detail.PaymentMethodName, 48, yPos + 6, "/F1 8.5 Tf", "0.1 0.1 0.1 rg");
            WriteTextCenter(contentSb, currency, 185, yPos + 6, "/F2 8.5 Tf", "0.2 0.25 0.33 rg");
            WriteTextRight(contentSb, declaredValStr, 315, yPos + 6, "/F1 8.5 Tf", "0.1 0.1 0.1 rg");

            if (!isBlind)
            {
                WriteTextRight(contentSb, systemValStr, 440, yPos + 6, "/F1 8.5 Tf", "0.3 0.3 0.3 rg");
                WriteTextRight(contentSb, diffValStr, 565, yPos + 6, "/F2 8.5 Tf", diffColor, true);
            }

            // Row Bottom Line
            contentSb.AppendLine($"0.88 0.9 0.92 RG 0.5 w 40 {yPos} 532 0 m 572 {yPos} l S");

            yPos -= 20;
            rowIdx++;
        }

        // 5. Table Totals Row (Accounting Rule)
        contentSb.AppendLine($"0.86 0.9 0.94 rg 40 {yPos - 2} 532 22 re f");
        contentSb.AppendLine($"0.7 0.75 0.8 RG 1 w 40 {yPos - 2} 532 22 re S");

        string totalDiffStr;
        string totalDiffColor;
        if (isBlind)
        {
            totalDiffStr = "-";
            totalDiffColor = "0.1 0.15 0.25 rg";
        }
        else
        {
            decimal totalDiff = closure.TotalDifferenceBsS;
            if (Math.Abs(totalDiff) <= bsSTolerance)
            {
                // 8.143: sin literal fijo — la diff balanceada sigue el ajuste activo.
                totalDiffStr = MoneyFormat.Number(0m, format);
                totalDiffColor = "0.09 0.64 0.29 rg"; // Green
            }
            else if (totalDiff > 0)
            {
                totalDiffStr = $"+ {MoneyFormat.Number(totalDiff, format)} (Sobrante)";
                totalDiffColor = "0.15 0.39 0.92 rg"; // Blue
            }
            else
            {
                totalDiffStr = $"- {MoneyFormat.Number(Math.Abs(totalDiff), format)} (Faltante)";
                totalDiffColor = "0.86 0.15 0.15 rg"; // Red
            }
        }

        WriteTextLeft(contentSb, "TOTALES", 48, yPos + 4, "/F2 9 Tf", "0.1 0.15 0.25 rg");
        WriteTextCenter(contentSb, "-", 185, yPos + 4, "/F2 9 Tf", "0.1 0.15 0.25 rg");
        WriteTextRight(contentSb, MoneyFormat.Number(closure.TotalActualBsS, format), 315, yPos + 4, "/F2 9 Tf", "0.1 0.15 0.25 rg", true);

        if (!isBlind)
        {
            WriteTextRight(contentSb, MoneyFormat.Number(closure.TotalExpectedBsS, format), 440, yPos + 4, "/F2 9 Tf", "0.1 0.15 0.25 rg", true);
            WriteTextRight(contentSb, totalDiffStr, 565, yPos + 4, "/F2 9 Tf", totalDiffColor, true);
        }

        yPos -= 36;

        // 6. Structured Account Statement Box (Clean Executive Right-Aligned Statement)
        bool hasRoundingSummary = !isBlind
            && closure.GrossInvoiceSalesBsS.HasValue
            && closure.NetRoundingAdjustmentBsS.HasValue;
        int statementHeight = hasRoundingSummary ? 92 : 60;
        contentSb.AppendLine($"0.96 0.97 0.98 rg 40 {yPos - statementHeight} 532 {statementHeight} re f");
        contentSb.AppendLine($"0.8 0.84 0.88 RG 1 w 40 {yPos - statementHeight} 532 {statementHeight} re S");

        WriteTextRight(contentSb, $"TOTAL DECLARADO:   {currencyLabel} {MoneyFormat.Number(closure.TotalActualBsS, format)}", 555, yPos - 18, "/F2 9.5 Tf", "0.15 0.2 0.3 rg", true);
        int statementBottomY = yPos - 60;
        if (!isBlind)
        {
            WriteTextRight(contentSb, $"TOTAL ESPERADO:    {currencyLabel} {MoneyFormat.Number(closure.TotalExpectedBsS, format)}", 555, yPos - 32, "/F2 9.5 Tf", "0.15 0.2 0.3 rg", true);
            WriteTextRight(contentSb, $"DIFERENCIA TOTAL:  {currencyLabel} {totalDiffStr}", 555, yPos - 46, "/F2 9.5 Tf", totalDiffColor, true);

            if (hasRoundingSummary)
            {
                decimal grossInvoiced = closure.GrossInvoiceSalesBsS!.Value;
                decimal netRounding = closure.NetRoundingAdjustmentBsS!.Value;
                decimal roundingGain = closure.RoundingGainBsS ?? 0m;
                decimal roundingShortfall = closure.RoundingShortfallBsS ?? 0m;
                string netRoundingText = (netRounding < 0m ? "-" : (netRounding > 0m ? "+" : string.Empty))
                    + MoneyFormat.Number(Math.Abs(netRounding), format);
                WriteTextRight(contentSb, $"FACTURADO NOMINAL:  {currencyLabel} {MoneyFormat.Number(grossInvoiced, format)}", 555, yPos - 62, "/F2 9 Tf", "0.15 0.2 0.3 rg", true);
                WriteTextRight(contentSb, $"AJUSTE REDONDEO:    {netRoundingText} (Ganancia +{MoneyFormat.Number(roundingGain, format)} / Faltante -{MoneyFormat.Number(roundingShortfall, format)})", 555, yPos - 76, "/F1 8.5 Tf", "0.25 0.3 0.4 rg");
                WriteTextRight(contentSb, $"COBRADO:            {currencyLabel} {MoneyFormat.Number(grossInvoiced + netRounding, format)}", 555, yPos - 90, "/F2 9 Tf", "0.15 0.2 0.3 rg", true);
                statementBottomY = yPos - 92;
            }

            if (closure.CustomerCreditSummary is { } ccs && yPos > 160)
            {
                int infoY = statementBottomY - 18;
                WriteTextLeft(contentSb, $"Anticipos de Clientes: {currencyLabel} {MoneyFormat.Number(ccs.AdvancesLocal, format)} / $ {MoneyFormat.Number(ccs.AdvancesUsd, format)}", 44, infoY, "/F1 8 Tf", "0.25 0.3 0.4 rg");
                WriteTextLeft(contentSb, $"Cobros POS con Saldo a Favor: {currencyLabel} {MoneyFormat.Number(ccs.PosConsumedLocal, format)} / $ {MoneyFormat.Number(ccs.PosConsumedUsd, format)}", 44, infoY - 12, "/F1 8 Tf", "0.25 0.3 0.4 rg");
                WriteTextLeft(contentSb, $"Abonos CxC con Saldo a Favor: {currencyLabel} {MoneyFormat.Number(ccs.CxcConsumedLocal, format)} / $ {MoneyFormat.Number(ccs.CxcConsumedUsd, format)}", 44, infoY - 24, "/F1 8 Tf", "0.25 0.3 0.4 rg");
                WriteTextLeft(contentSb, $"Anulaciones / Retiros Anticipo: {currencyLabel} {MoneyFormat.Number(ccs.VoidsAndRefundsLocal, format)} / $ {MoneyFormat.Number(ccs.VoidsAndRefundsUsd, format)}", 44, infoY - 36, "/F1 8 Tf", "0.25 0.3 0.4 rg");
                if (ccs.ReturnCreditNotesLocal > 0m)
                {
                    WriteTextLeft(contentSb, $"Notas de Credito Emitidas por Devolucion: {currencyLabel} {MoneyFormat.Number(ccs.ReturnCreditNotesLocal, format)}", 44, infoY - 48, "/F1 8 Tf", "0.25 0.3 0.4 rg");
                }
            }
        }

        int cursorY = (!isBlind && closure.CustomerCreditSummary is { } creditSummary && yPos > 160)
            ? (statementBottomY - 18 - (creditSummary.ReturnCreditNotesLocal > 0m ? 62 : 50))
            : (statementBottomY - 18);

        if (!isBlind)
        {
            cursorY = WriteRefundSection(contentSb, closure, currencyLabel, format, cursorY);
        }

        if (!string.IsNullOrWhiteSpace(closure.Observation))
        {
            int notesY = cursorY;

            foreach (string line in WrapObservationLines(closure.Observation, maxCharsPerLine: 95))
            {
                if (notesY < 52) break;
                WriteTextLeft(contentSb, line, 44, notesY, "/F1 8 Tf", "0.25 0.3 0.4 rg");
                notesY -= 12;
            }
        }

        // 7. Footer Signature Box
        WriteTextLeft(contentSb, "Sistema de Administración y Punto de Venta — Comprobante Generado Automáticamente", 40, 35, "/F1 8 Tf", "0.5 0.5 0.5 rg");
        WriteTextRight(contentSb, $"Fecha Impr: {dateStr}", 572, 35, "/F1 8 Tf", "0.5 0.5 0.5 rg");

        string streamText = contentSb.ToString();
        byte[] streamBytes = Encoding.ASCII.GetBytes(streamText);

        // Build PDF Structure
        var objects = new List<string>
        {
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj",
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj",
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R /F2 5 0 R >> >> /Contents 6 0 R >>\nendobj",
            "4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\nendobj",
            "5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>\nendobj",
            $"6 0 obj\n<< /Length {streamBytes.Length} >>\nstream\n{streamText}\nendstream\nendobj"
        };

        // S7 (22C): contenedor compartido (objetos, offsets, xref y trailer).
        return PdfDocumentWriter.Write(objects);
    }

    private static int WriteRefundSection(
        StringBuilder sb,
        DailyClosureResponseDto closure,
        string currencyLabel,
        MoneyDisplayFormat format,
        int y)
    {
        if (closure.RefundsSummary is not { } summary || y < 60)
        {
            return y;
        }

        WriteTextLeft(sb, "DEVOLUCIONES / REEMBOLSOS (INCLUYE DEVOLUCIONES ELECTRÓNICAS):", 44, y, "/F2 8.5 Tf", "0.2 0.25 0.33 rg");
        y -= 12;
        if (y < 48) return y;

        WriteTextLeft(sb, $"Total devoluciones: {currencyLabel} {MoneyFormat.Number(summary.TotalRefundsBsS, format)} / USD {MoneyFormat.Number(summary.TotalRefundsUsd, format)}", 44, y, "/F1 8 Tf", "0.25 0.3 0.4 rg");
        y -= 10;
        if (y < 48) return y;

        WriteTextLeft(sb, $"Físico: {currencyLabel} {MoneyFormat.Number(summary.PhysicalRefundsBsS, format)} / USD {MoneyFormat.Number(summary.PhysicalRefundsUsd, format)}", 44, y, "/F1 8 Tf", "0.25 0.3 0.4 rg");
        y -= 10;
        if (y < 48) return y;

        WriteTextLeft(sb, $"Electrónico: {currencyLabel} {MoneyFormat.Number(summary.ElectronicRefundsBsS, format)} / USD {MoneyFormat.Number(summary.ElectronicRefundsUsd, format)}", 44, y, "/F1 8 Tf", "0.25 0.3 0.4 rg");
        y -= 10;
        if (y < 48) return y;

        if (summary.ByMethod.Count > 0)
        {
            WriteTextLeft(sb, "Por método:", 44, y, "/F2 8 Tf", "0.2 0.25 0.33 rg");
            y -= 10;
            foreach (var refundMethod in summary.ByMethod)
            {
                if (y < 48) break;
                bool isUsdMethod = string.Equals(
                    refundMethod.CurrencyCode,
                    PaymentMethodCurrencyResolver.Usd,
                    StringComparison.OrdinalIgnoreCase);
                string displayCurrency = isUsdMethod ? PaymentMethodCurrencyResolver.Usd : currencyLabel;
                decimal displayAmount = isUsdMethod ? refundMethod.TotalUsd : refundMethod.TotalBsS;
                string classLabel = refundMethod.IsPhysicalCash ? "Físico" : "Electrónico";
                WriteTextLeft(sb, $"{refundMethod.PaymentMethodName}  {displayCurrency} {MoneyFormat.Number(displayAmount, format)}  {classLabel}", 52, y, "/F1 8 Tf", "0.2 0.25 0.33 rg");
                y -= 10;
            }
        }

        if (summary.Items.Count > 0)
        {
            if (y < 48) return y;
            WriteTextLeft(sb, "Detalle:", 44, y, "/F2 8 Tf", "0.2 0.25 0.33 rg");
            y -= 10;
            foreach (var refundItem in summary.Items)
            {
                if (y < 48) break;
                string classLabel = refundItem.IsPhysicalCash ? "Físico" : "Electrónico";
                string reference = string.IsNullOrWhiteSpace(refundItem.ReferenceNumber)
                    ? "-"
                    : refundItem.ReferenceNumber!;
                string invoice = refundItem.InvoiceNumber?.ToString() ?? refundItem.SaleId.ToString();
                WriteTextLeft(
                    sb,
                    $"{refundItem.ReturnNumber}  Factura {invoice}  {refundItem.PaymentMethodName}  {currencyLabel} {MoneyFormat.Number(refundItem.AmountBsS, format)} / USD {MoneyFormat.Number(refundItem.AmountUsd, format)}  {classLabel}  Ref: {reference}  Cajero: {refundItem.CashierName}  Autorizador: {refundItem.AuthorizedByUserName ?? "-"}",
                    52,
                    y,
                    "/F1 7 Tf",
                    "0.25 0.3 0.4 rg");
                y -= 10;
            }
        }
        else
        {
            WriteTextLeft(sb, "Sin devoluciones registradas en el turno.", 44, y, "/F1 8 Tf", "0.35 0.4 0.5 rg");
            y -= 10;
        }

        return y;
    }

    private static IReadOnlyList<string> WrapObservationLines(string observation, int maxCharsPerLine)
    {
        string sanitized = string.Join(" ", observation
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return Array.Empty<string>();
        }

        string fullText = $"Notas: {sanitized}";
        var lines = new List<string>();
        int start = 0;
        while (start < fullText.Length)
        {
            int remaining = fullText.Length - start;
            if (remaining <= maxCharsPerLine)
            {
                lines.Add(fullText[start..]);
                break;
            }

            int splitAt = fullText.LastIndexOf(' ', start + maxCharsPerLine, maxCharsPerLine);
            if (splitAt <= start)
            {
                splitAt = start + maxCharsPerLine;
            }

            lines.Add(fullText[start..splitAt].TrimEnd());
            start = splitAt;
            while (start < fullText.Length && fullText[start] == ' ')
            {
                start++;
            }
        }

        return lines;
    }

    /// <summary>
    /// Hora local del cierre en la zona del comercio (fallback Venezuela). Un ClosureDate con
    /// Kind distinto de Utc se interpreta como UTC, igual que el valor persistido por Npgsql.
    /// </summary>
    private static DateTime ConvertClosureDate(DateTime closureDate, TimeZoneInfo? timeZone)
    {
        var utc = closureDate.Kind == DateTimeKind.Utc
            ? closureDate
            : DateTime.SpecifyKind(closureDate, DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeFromUtc(utc, timeZone ?? TimeZoneHelper.GetVenezuelaTimeZone());
    }

    private static void WriteTextLeft(StringBuilder sb, string text, float x, float y, string font, string color)
    {
        sb.AppendLine("BT");
        sb.AppendLine($"{font}");
        sb.AppendLine($"{color}");
        sb.AppendLine($"{x:0.##} {y:0.##} Td");
        sb.AppendLine($"({PdfTextEscape.Escape(text)}) Tj");
        sb.AppendLine("ET");
    }

    private static void WriteTextCenter(StringBuilder sb, string text, float centerX, float y, string font, string color, bool isBold = false)
    {
        float fontSize = GetFontSizeFromFont(font);
        float width = MeasureTextWidth(text, fontSize, isBold);
        float leftX = centerX - (width / 2f);

        sb.AppendLine("BT");
        sb.AppendLine($"{font}");
        sb.AppendLine($"{color}");
        sb.AppendLine($"{leftX:0.##} {y:0.##} Td");
        sb.AppendLine($"({PdfTextEscape.Escape(text)}) Tj");
        sb.AppendLine("ET");
    }

    private static void WriteTextRight(StringBuilder sb, string text, float rightX, float y, string font, string color, bool isBold = false)
    {
        float fontSize = GetFontSizeFromFont(font);
        float width = MeasureTextWidth(text, fontSize, isBold);
        float leftX = rightX - width;

        sb.AppendLine("BT");
        sb.AppendLine($"{font}");
        sb.AppendLine($"{color}");
        sb.AppendLine($"{leftX:0.##} {y:0.##} Td");
        sb.AppendLine($"({PdfTextEscape.Escape(text)}) Tj");
        sb.AppendLine("ET");
    }

    private static float GetFontSizeFromFont(string font)
    {
        if (font.Contains("16 Tf")) return 16f;
        if (font.Contains("10 Tf")) return 10f;
        if (font.Contains("9.5 Tf")) return 9.5f;
        if (font.Contains("9 Tf")) return 9f;
        if (font.Contains("8.5 Tf")) return 8.5f;
        if (font.Contains("8 Tf")) return 8f;
        return 9f;
    }

    private static float MeasureTextWidth(string text, float fontSize, bool isBold)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        float total = 0f;
        float scale = fontSize / 1000f;

        foreach (char c in text)
        {
            float w;
            if (c >= '0' && c <= '9') w = 556f;
            else switch (c)
            {
                case ' ': w = 278f; break;
                case '.': case ',': case ':': case ';': w = 278f; break;
                case '-': case '+': w = 556f; break;
                case '(': case ')': w = 333f; break;
                case 'M': case 'W': w = 833f; break;
                case 'I': case 'i': case 'l': case 't': case '1': w = 278f; break;
                default:
                    if (char.IsUpper(c)) w = 667f;
                    else w = 500f;
                    break;
            }
            total += w * scale;
        }
        return total;
    }
}

