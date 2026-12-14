using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClosedXML.Excel;
using Core.Constants;
using Core.DTOs;
using Core.Helpers;
using Core.Interfaces;
using Sales.Module.Interfaces;
using Sales.Module.Receipts;

namespace Sales.Module.Services;

/// <summary>
/// Exportacion server-side del historial de Deudas Pagadas (CSV, XLSX, PDF) y de la constancia
/// por obligacion. Todos los montos salen de los snapshots historicos; no se reproyecta la tasa.
/// El CSV se escribe pagina a pagina y neutraliza formulas para que Excel no las ejecute.
/// </summary>
public sealed class ReceivablesExportService : IReceivablesExportService
{
    private const int PageSize = 200;
    private const string InvoiceMode = "invoice";
    private const string PaymentMode = "payment";
    private const string CsvFormat = "csv";
    private const string XlsxFormat = "xlsx";
    private const string PdfFormat = "pdf";
    private const string CsvContentType = "text/csv; charset=utf-8";
    private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string PdfContentType = "application/pdf";

    private static readonly string[] DebtHeaders =
    {
        "Documento", "Cliente", "Documento cliente", "Emision", "Pagada", "Dias", "A tiempo",
        "Total pagado USD", "Pagado Bs.S historico", "Abonos", "Metodos"
    };

    private static readonly string[] PaymentHeaders =
    {
        "Fecha", "Cajero", "Cliente", "Documento cliente", "Facturas", "Metodo", "Moneda",
        "Monto cobrado", "Tasa", "Acreditado USD", "Referencia", "Imputacion", "Estado"
    };

    private readonly ICreditService _creditService;
    private readonly ITimeZoneProvider? _timeZoneProvider;

    public ReceivablesExportService(ICreditService creditService, ITimeZoneProvider? timeZoneProvider = null)
    {
        _creditService = creditService ?? throw new ArgumentNullException(nameof(creditService));
        _timeZoneProvider = timeZoneProvider;
    }

    public async Task<ReceivablesExportFile> ExportPaidAsync(
        PaidReceivablesFilterDto filter,
        string mode,
        string format,
        CancellationToken cancellationToken = default)
    {
        filter ??= new PaidReceivablesFilterDto();
        string normalizedMode = NormalizeMode(mode);
        string normalizedFormat = NormalizeFormat(format);
        TimeZoneInfo timeZone = await ResolveTimeZoneAsync(cancellationToken);
        string fileName = BuildFileName(normalizedMode, normalizedFormat, FormatStamp(DateTime.UtcNow, timeZone));

        if (normalizedFormat == CsvFormat)
        {
            // The streaming path never materializes the full history; memory holds one page only.
            using var buffer = new MemoryStream();
            await WritePaidCsvAsync(filter, normalizedMode, buffer, timeZone, cancellationToken);
            return new ReceivablesExportFile(buffer.ToArray(), CsvContentType, fileName);
        }

        if (normalizedMode == PaymentMode)
        {
            var (payments, summary) = await LoadAllPaymentsAsync(filter, cancellationToken);
            var rows = BuildPaymentRows(payments, timeZone);
            byte[] content = normalizedFormat == XlsxFormat
                ? BuildXlsx(rows, "Abonos")
                : BuildPaymentPdf(rows, summary);
            return new ReceivablesExportFile(content, ContentTypeFor(normalizedFormat), fileName);
        }

        var (debts, debtSummary) = await LoadAllDebtsAsync(filter, cancellationToken);
        var debtRows = BuildDebtRows(debts, timeZone);
        byte[] debtContent = normalizedFormat == XlsxFormat
            ? BuildXlsx(debtRows, "Deudas Pagadas")
            : BuildDebtPdf(debtRows, debtSummary);
        return new ReceivablesExportFile(debtContent, ContentTypeFor(normalizedFormat), fileName);
    }

    public async Task ExportPaidCsvAsync(
        PaidReceivablesFilterDto filter,
        string mode,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        filter ??= new PaidReceivablesFilterDto();
        string normalizedMode = NormalizeMode(mode);
        ArgumentNullException.ThrowIfNull(destination);

        TimeZoneInfo timeZone = await ResolveTimeZoneAsync(cancellationToken);
        await WritePaidCsvAsync(filter, normalizedMode, destination, timeZone, cancellationToken);
    }

    /// <summary>
    /// Validates mode/format and the shared row cap before the controller commits response
    /// headers, and returns the export file name stamped with the store time zone.
    /// </summary>
    public async Task<string> ValidatePaidExportAsync(
        PaidReceivablesFilterDto filter,
        string mode,
        string format,
        CancellationToken cancellationToken = default)
    {
        filter ??= new PaidReceivablesFilterDto();
        string normalizedMode = NormalizeMode(mode);
        string normalizedFormat = NormalizeFormat(format);

        int totalCount = normalizedMode == PaymentMode
            ? (await _creditService.GetPaidReceivablePaymentsAsync(ToPageFilter(filter, 1, 1), cancellationToken)).TotalCount
            : (await _creditService.GetPaidReceivablesAsync(ToPageFilter(filter, 1, 1), cancellationToken)).TotalCount;
        EnsureWithinCap(totalCount);

        TimeZoneInfo timeZone = await ResolveTimeZoneAsync(cancellationToken);
        return BuildFileName(normalizedMode, normalizedFormat, FormatStamp(DateTime.UtcNow, timeZone));
    }

    public async Task<ReceivablesExportFile> ExportStatementAsync(
        int obligationId,
        CancellationToken cancellationToken = default)
    {
        var timeline = await _creditService.GetReceivablePaymentTimelineAsync(obligationId, cancellationToken);
        string invoice = timeline.InvoiceNumber.HasValue
            ? $"F{timeline.InvoiceNumber.Value:D5}"
            : $"V{timeline.SaleId}";
        TimeZoneInfo timeZone = await ResolveTimeZoneAsync(cancellationToken);
        byte[] content = ReceivablesPdfGenerator.BuildStatement(timeline, timeZone);
        return new ReceivablesExportFile(content, PdfContentType, $"Constancia_Cancelacion_{invoice}.pdf");
    }

    private async Task<(List<PaidReceivableItemDto> Items, PaidReceivablesSummaryDto Summary)> LoadAllDebtsAsync(
        PaidReceivablesFilterDto filter,
        CancellationToken cancellationToken)
    {
        var items = new List<PaidReceivableItemDto>();
        PaidReceivablesSummaryDto summary = new();
        int page = 1;

        while (true)
        {
            var result = await _creditService.GetPaidReceivablesAsync(
                ToPageFilter(filter, page, PageSize),
                cancellationToken);

            if (page == 1)
            {
                summary = result.Summary;
                EnsureWithinCap(result.TotalCount);
            }

            if (result.Items.Count == 0)
            {
                break;
            }

            items.AddRange(result.Items);
            if (items.Count > ExportLimits.MaxRows)
            {
                throw BuildCapException();
            }

            if (!result.HasMore)
            {
                break;
            }

            page++;
        }

        return (items, summary);
    }

    private async Task<(List<PaidReceivablePaymentItemDto> Items, PaidReceivablesSummaryDto Summary)> LoadAllPaymentsAsync(
        PaidReceivablesFilterDto filter,
        CancellationToken cancellationToken)
    {
        var items = new List<PaidReceivablePaymentItemDto>();
        PaidReceivablesSummaryDto summary = new();
        int page = 1;

        while (true)
        {
            var result = await _creditService.GetPaidReceivablePaymentsAsync(
                ToPageFilter(filter, page, PageSize),
                cancellationToken);

            if (page == 1)
            {
                summary = result.Summary;
                EnsureWithinCap(result.TotalCount);
            }

            if (result.Items.Count == 0)
            {
                break;
            }

            items.AddRange(result.Items);
            if (items.Count > ExportLimits.MaxRows)
            {
                throw BuildCapException();
            }

            if (!result.HasMore)
            {
                break;
            }

            page++;
        }

        return (items, summary);
    }

    private async Task WritePaidCsvAsync(
        PaidReceivablesFilterDto filter,
        string normalizedMode,
        Stream destination,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken)
    {
        byte[] bom = Encoding.UTF8.GetPreamble();
        await destination.WriteAsync(bom.AsMemory(), cancellationToken);
        await using var writer = new StreamWriter(
            destination,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            bufferSize: 16 * 1024,
            leaveOpen: true);

        if (normalizedMode == PaymentMode)
        {
            await writer.WriteLineAsync(BuildCsvLine(PaymentHeaders));
            int written = 0;
            int page = 1;
            while (true)
            {
                var result = await _creditService.GetPaidReceivablePaymentsAsync(
                    ToPageFilter(filter, page, PageSize),
                    cancellationToken);

                if (page == 1)
                {
                    EnsureWithinCap(result.TotalCount);
                }

                // A broken HasMore must never spin forever on an empty page.
                if (result.Items.Count == 0)
                {
                    break;
                }

                foreach (var item in result.Items)
                {
                    await writer.WriteLineAsync(BuildCsvLine(BuildPaymentRow(item, timeZone)));
                }

                written += result.Items.Count;
                if (written > ExportLimits.MaxRows)
                {
                    throw BuildCapException();
                }

                if (!result.HasMore)
                {
                    break;
                }

                page++;
            }

            return;
        }

        await writer.WriteLineAsync(BuildCsvLine(DebtHeaders));
        int writtenDebts = 0;
        int debtPage = 1;
        while (true)
        {
            var result = await _creditService.GetPaidReceivablesAsync(
                ToPageFilter(filter, debtPage, PageSize),
                cancellationToken);

            if (debtPage == 1)
            {
                EnsureWithinCap(result.TotalCount);
            }

            if (result.Items.Count == 0)
            {
                break;
            }

            foreach (var item in result.Items)
            {
                await writer.WriteLineAsync(BuildCsvLine(BuildDebtRow(item, timeZone)));
            }

            writtenDebts += result.Items.Count;
            if (writtenDebts > ExportLimits.MaxRows)
            {
                throw BuildCapException();
            }

            if (!result.HasMore)
            {
                break;
            }

            debtPage++;
        }
    }

    private static string BuildCsvLine(IReadOnlyList<string> fields) =>
        string.Join(';', fields.Select(CsvSanitizer.EscapeField));

    private static string[] BuildDebtRow(PaidReceivableItemDto item, TimeZoneInfo timeZone) => new[]
    {
        item.InvoiceNumber.HasValue ? $"F{item.InvoiceNumber.Value:D5}" : $"V{item.SaleId}",
        item.CustomerName,
        item.CustomerDocument,
        LocalDate(item.IssuedAt, timeZone),
        LocalDate(item.PaidAt, timeZone),
        item.DaysToSettle.ToString(CultureInfo.InvariantCulture),
        item.SettledOnTime ? "A tiempo" : "Tras mora",
        Number(item.TotalPaidUsd),
        Number(item.TotalPaidLocalHistorical),
        item.PaymentsCount.ToString(CultureInfo.InvariantCulture),
        item.PaymentMethodsSummary
    };

    private static string[] BuildPaymentRow(PaidReceivablePaymentItemDto item, TimeZoneInfo timeZone) => new[]
    {
        LocalDateTime(item.PaidAt, timeZone),
        item.CashierName,
        item.CustomerName,
        item.CustomerDocument,
        item.InvoiceSummary,
        item.PaymentMethodName,
        item.PaymentCurrency,
        Number(item.AmountPaidInCurrency),
        Number(item.ExchangeRateApplied),
        Number(item.AmountCreditedUsd),
        item.Reference ?? string.Empty,
        item.ImputationMode,
        item.Status
    };

    private static List<string[]> BuildDebtRows(IReadOnlyList<PaidReceivableItemDto> debts, TimeZoneInfo timeZone)
    {
        var rows = new List<string[]>(debts.Count + 1) { DebtHeaders };
        rows.AddRange(debts.Select(item => BuildDebtRow(item, timeZone)));
        return rows;
    }

    private static List<string[]> BuildPaymentRows(IReadOnlyList<PaidReceivablePaymentItemDto> payments, TimeZoneInfo timeZone)
    {
        var rows = new List<string[]>(payments.Count + 1) { PaymentHeaders };
        rows.AddRange(payments.Select(item => BuildPaymentRow(item, timeZone)));
        return rows;
    }

    private static byte[] BuildXlsx(IReadOnlyList<string[]> rows, string sheetName)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add(sheetName);
        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            string[] row = rows[rowIndex];
            for (int columnIndex = 0; columnIndex < row.Length; columnIndex++)
            {
                sheet.Cell(rowIndex + 1, columnIndex + 1).Value = row[columnIndex];
            }
        }

        if (rows.Count > 0)
        {
            sheet.Row(1).Style.Font.Bold = true;
            sheet.Row(1).Style.Fill.BackgroundColor = XLColor.FromHtml("#F8FAFC");
        }

        sheet.Columns().AdjustToContents();
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static byte[] BuildDebtPdf(IReadOnlyList<string[]> rows, PaidReceivablesSummaryDto summary)
    {
        var summaryLines = new List<string>
        {
            $"Deudas pagadas: {summary.PaidDebtsCount}   Cobrado USD: {Number(summary.TotalCollectedUsd)}   "
                + $"Cobrado Bs.S historico: {Number(summary.TotalCollectedLocalHistorical)}",
            $"Abonos registrados: {summary.TotalPaymentsCount}   Tiempo promedio: {Number(summary.AverageDaysToSettle, 1)} dias"
        };
        var body = rows.Skip(1)
            .Select(row => string.Join("  |  ", row))
            .ToList();
        return ReceivablesPdfGenerator.BuildPaidHistory(
            "HISTORIAL DE DEUDAS PAGADAS (RECAUDACION REALIZADA)",
            summaryLines,
            rows.Count > 0 ? string.Join("  |  ", rows[0]) : string.Empty,
            body);
    }

    private static byte[] BuildPaymentPdf(IReadOnlyList<string[]> rows, PaidReceivablesSummaryDto summary)
    {
        var summaryLines = new List<string>
        {
            $"Deudas pagadas: {summary.PaidDebtsCount}   Cobrado USD: {Number(summary.TotalCollectedUsd)}   "
                + $"Abonos registrados: {summary.TotalPaymentsCount}",
            "Bitacora plana: cada abono FIFO cuenta una sola vez; las facturas imputadas se listan en la columna Facturas."
        };
        var body = rows.Skip(1)
            .Select(row => string.Join("  |  ", row))
            .ToList();
        return ReceivablesPdfGenerator.BuildPaidHistory(
            "HISTORIAL DE ABONOS DE DEUDAS PAGADAS",
            summaryLines,
            rows.Count > 0 ? string.Join("  |  ", rows[0]) : string.Empty,
            body);
    }

    private static PaidReceivablesFilterDto ToPageFilter(PaidReceivablesFilterDto filter, int page, int pageSize) => new()
    {
        Search = filter.Search,
        PaidFrom = filter.PaidFrom,
        PaidTo = filter.PaidTo,
        PaymentMethodId = filter.PaymentMethodId,
        Page = page,
        PageSize = pageSize
    };

    private static string NormalizeMode(string? mode)
    {
        string normalized = (mode ?? string.Empty).Trim().ToLowerInvariant();
        return normalized is InvoiceMode or PaymentMode
            ? normalized
            : throw new ArgumentException(
                $"Modo de exportacion no soportado: '{mode}'. Modos validos: invoice, payment.",
                nameof(mode));
    }

    private static string NormalizeFormat(string? format)
    {
        string normalized = (format ?? string.Empty).Trim().ToLowerInvariant();
        return normalized is CsvFormat or XlsxFormat or PdfFormat
            ? normalized
            : throw new ArgumentException(
                $"Formato de exportacion no soportado: '{format}'. Formatos validos: csv, xlsx, pdf.",
                nameof(format));
    }

    private async Task<TimeZoneInfo> ResolveTimeZoneAsync(CancellationToken cancellationToken)
    {
        if (_timeZoneProvider is null)
        {
            return TimeZoneHelper.GetVenezuelaTimeZone();
        }

        try
        {
            return await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);
        }
        catch
        {
            // A corrupt setting must not abort the export: fall back to the documented store zone.
            return TimeZoneHelper.GetVenezuelaTimeZone();
        }
    }

    private static void EnsureWithinCap(int totalCount)
    {
        if (totalCount > ExportLimits.MaxRows)
        {
            throw BuildCapException();
        }
    }

    private static ArgumentException BuildCapException() =>
        new($"La exportación excede el máximo permitido ({ExportLimits.MaxRows:N0} filas). Acote el rango de fechas.");

    private static string BuildFileName(string mode, string format, string stamp) =>
        mode == PaymentMode
            ? $"Abonos_DeudasPagadas_{stamp}.{format}"
            : $"DeudasPagadas_{stamp}.{format}";

    private static string FormatStamp(DateTime utc, TimeZoneInfo timeZone) =>
        TimeZoneInfo.ConvertTimeFromUtc(AsUtc(utc), timeZone)
            .ToString("yyyyMMdd_HHmm", CultureInfo.InvariantCulture);

    private static string ContentTypeFor(string format) => format switch
    {
        XlsxFormat => XlsxContentType,
        PdfFormat => PdfContentType,
        _ => CsvContentType
    };

    private static string Number(decimal value, int decimals = 2) =>
        MoneyFormat.Number(value, MoneyDisplayFormat.Venezuelan, decimals);

    private static string LocalDate(DateTime value, TimeZoneInfo timeZone) =>
        TimeZoneInfo.ConvertTimeFromUtc(AsUtc(value), timeZone)
            .ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    private static string LocalDateTime(DateTime value, TimeZoneInfo timeZone) =>
        TimeZoneInfo.ConvertTimeFromUtc(AsUtc(value), timeZone)
            .ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    private static DateTime AsUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
