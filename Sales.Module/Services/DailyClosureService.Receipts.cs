using Core.Entities;
using Core.Helpers;
using Sales.Module.DTOs;
using Sales.Module.Receipts;

// #2: seam interno para fijar los directorios de comprobantes en pruebas sin depender del host.
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CommandCenter.Tests")]

namespace Sales.Module.Services;

public partial class DailyClosureService
{
    /// <summary>
    /// #2: seam de pruebas para reemplazar los directorios destino; null usa las rutas del host.
    /// </summary>
    internal Func<IReadOnlyList<string>>? ReceiptDirectoriesProvider { get; set; }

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

    public static string GenerateReceiptContent(
        DailyClosureResponseDto closure,
        bool isBlind = false,
        MoneyDisplayFormat format = MoneyDisplayFormat.Venezuelan,
        string localCurrencyLabel = ReceiptCurrencyFormatter.LegacyLocalCode,
        TimeZoneInfo? timeZone = null,
        decimal usdTolerance = ClosureTolerancePolicy.DefaultUsdTolerance,
        decimal bsSTolerance = ClosureTolerancePolicy.DefaultBsSTolerance)
    {
        // 8.211-T4a (S10/F4a): rótulos con la moneda local del perfil (COP en Dual USD/COP);
        // el default conserva Bs.S para composiciones legacy sin perfil.
        string currencyLabel = ReceiptCurrencyFormatter.PresentationCode(localCurrencyLabel);
        if (string.IsNullOrEmpty(currencyLabel))
        {
            currencyLabel = ReceiptCurrencyFormatter.LegacyLocalCode;
        }

        // Lote 14C: la hora impresa es la del cierre en la zona del comercio, no la del SO ni UTC.
        var dateStr = ConvertClosureDate(closure.ClosureDate, timeZone).ToString("yyyy-MM-dd HH:mm:ss");
        var userName = !string.IsNullOrWhiteSpace(closure.CashierName)
            ? closure.CashierName.Trim()
            : (string.IsNullOrWhiteSpace(closure.UserId) ? "Usuario" : closure.UserId);
        var userCedula = !string.IsNullOrWhiteSpace(closure.CashierCedula)
            ? closure.CashierCedula.Trim()
            : null;
        var sb = new System.Text.StringBuilder();

        if (isBlind)
        {
            sb.AppendLine("==========================================================================================");
            sb.AppendLine("                             COMPROBANTE DE ARQUEO A CIEGAS                               ");
            sb.AppendLine("==========================================================================================");
            sb.AppendLine($"Fecha/Hora: {dateStr}");
            sb.AppendLine($"Cajero:     {userName}");
            if (!string.IsNullOrWhiteSpace(userCedula))
            {
                sb.AppendLine($"Cédula:     {userCedula}");
            }
            sb.AppendLine("------------------------------------------------------------------------------------------");
            sb.AppendLine(string.Format("{0,-25} {1,-8} {2,22}", "MÉTODO DE PAGO", "MONEDA", $"MONTO DECLARADO ({currencyLabel})"));
            sb.AppendLine("------------------------------------------------------------------------------------------");
            foreach (var detail in closure.Details)
            {
                // 8.211-T3b2 (S8/S10): misma clasificación que el mapper; el nombre es solo fallback.
                string curr = string.IsNullOrWhiteSpace(detail.PaymentMethodCurrency)
                    ? PaymentMethodCurrencyResolver.Resolve(detail.PaymentMethodName)
                    : detail.PaymentMethodCurrency;
                sb.AppendLine(string.Format(MoneyFormat.CultureFor(format), "{0,-25} {1,-8} {2,22:N2}", detail.PaymentMethodName, curr, detail.ActualAmountBsS));
            }
            sb.AppendLine("------------------------------------------------------------------------------------------");
            sb.AppendLine(string.Format(MoneyFormat.CultureFor(format), "{0,-25} {1,-8} {2,22:N2}", "TOTALES", "-", closure.TotalActualBsS));
            if (!string.IsNullOrWhiteSpace(closure.Observation))
            {
                sb.AppendLine($"Notas: {closure.Observation}");
            }
            sb.AppendLine("==========================================================================================");
        }
        else
        {
            string diffStatus = Math.Abs(closure.TotalDifferenceBsS) <= bsSTolerance ? "Cuadrado" : (closure.TotalDifferenceBsS > 0 ? "Sobrante" : "Faltante");
            sb.AppendLine("==========================================================================================");
            sb.AppendLine("                       COMPROBANTE DE CIERRE Y AUDITORÍA DE CAJA                          ");
            sb.AppendLine("==========================================================================================");
            sb.AppendLine($"Fecha/Hora:    {dateStr}");
            sb.AppendLine($"Administrador: {userName}");
            if (!string.IsNullOrWhiteSpace(userCedula))
            {
                sb.AppendLine($"Cédula:        {userCedula}");
            }
            sb.AppendLine("------------------------------------------------------------------------------------------");
            sb.AppendLine(string.Format("{0,-22} {1,-8} {2,22} {3,20} {4,18}", "MÉTODO DE PAGO", "MONEDA", $"MONTO DECLARADO ({currencyLabel})", $"MONTO SISTEMA ({currencyLabel})", $"DIFERENCIA ({currencyLabel})"));
            sb.AppendLine("------------------------------------------------------------------------------------------");
            foreach (var detail in closure.Details)
            {
                // 8.211-T3b2 (S8/S10): misma clasificación que el mapper; el nombre es solo fallback.
                string curr = string.IsNullOrWhiteSpace(detail.PaymentMethodCurrency)
                    ? PaymentMethodCurrencyResolver.Resolve(detail.PaymentMethodName)
                    : detail.PaymentMethodCurrency;
                sb.AppendLine(string.Format(MoneyFormat.CultureFor(format), "{0,-22} {1,-8} {2,22:N2} {3,20:N2} {4,18:N2}",
                    detail.PaymentMethodName,
                    curr,
                    detail.ActualAmountBsS,
                    detail.ExpectedAmountBsS,
                    detail.DifferenceBsS));
            }
            sb.AppendLine("------------------------------------------------------------------------------------------");
            sb.AppendLine(string.Format(MoneyFormat.CultureFor(format), "{0,-22} {1,-8} {2,22:N2} {3,20:N2} {4,18:N2}",
                "TOTALES",
                "-",
                closure.TotalActualBsS,
                closure.TotalExpectedBsS,
                closure.TotalDifferenceBsS));
            sb.AppendLine("------------------------------------------------------------------------------------------");
            sb.AppendLine($"TOTAL DECLARADO:  {currencyLabel} {MoneyFormat.Number(closure.TotalActualBsS, format),10}");
            sb.AppendLine($"TOTAL ESPERADO:   {currencyLabel} {MoneyFormat.Number(closure.TotalExpectedBsS, format),10}");
            sb.AppendLine($"DIFERENCIA TOTAL: {currencyLabel} {MoneyFormat.Number(closure.TotalDifferenceBsS, format),10}");
            sb.AppendLine($"ESTADO DE CAJA:   {diffStatus}");
            if (closure.GrossInvoiceSalesBsS is decimal grossInvoiced
                && closure.NetRoundingAdjustmentBsS is decimal netRounding)
            {
                decimal roundingGain = closure.RoundingGainBsS ?? 0m;
                decimal roundingShortfall = closure.RoundingShortfallBsS ?? 0m;
                string signedNet = (netRounding < 0m ? "-" : (netRounding > 0m ? "+" : string.Empty))
                    + MoneyFormat.Number(Math.Abs(netRounding), format);
                sb.AppendLine("------------------------------------------------------------------------------------------");
                sb.AppendLine("RESUMEN DE FACTURACIÓN Y REDONDEO (INFORMATIVO):");
                sb.AppendLine($"  Facturado nominal:   {currencyLabel} {MoneyFormat.Number(grossInvoiced, format)}");
                sb.AppendLine($"  Ajustes de redondeo: {signedNet} (Ganancia: +{MoneyFormat.Number(roundingGain, format)} / Faltante: -{MoneyFormat.Number(roundingShortfall, format)})");
                sb.AppendLine($"  Cobrado:             {currencyLabel} {MoneyFormat.Number(grossInvoiced + netRounding, format)}");
            }
            if (!string.IsNullOrWhiteSpace(closure.Observation))
            {
                sb.AppendLine($"Notas: {closure.Observation}");
            }
            if (!isBlind && closure.CustomerCreditSummary is { } ccs)
            {
                sb.AppendLine("------------------------------------------------------------------------------------------");
                sb.AppendLine("SALDO A FAVOR Y ANTICIPOS DE CLIENTES (INFORMATIVO):");
                sb.AppendLine($"  Anticipos recibidos:      {currencyLabel} {MoneyFormat.Number(ccs.AdvancesLocal, format)} / USD {MoneyFormat.Number(ccs.AdvancesUsd, format)}");
                sb.AppendLine($"  Cobros POS Saldo a Favor: {currencyLabel} {MoneyFormat.Number(ccs.PosConsumedLocal, format)} / USD {MoneyFormat.Number(ccs.PosConsumedUsd, format)}");
                sb.AppendLine($"  Abonos CxC Saldo a Favor: {currencyLabel} {MoneyFormat.Number(ccs.CxcConsumedLocal, format)} / USD {MoneyFormat.Number(ccs.CxcConsumedUsd, format)}");
                sb.AppendLine($"  Anulaciones/Retiros:      {currencyLabel} {MoneyFormat.Number(ccs.VoidsAndRefundsLocal, format)} / USD {MoneyFormat.Number(ccs.VoidsAndRefundsUsd, format)}");
                if (ccs.ReturnCreditNotesLocal > 0m)
                {
                    sb.AppendLine($"  Notas de Crédito Emitidas por Devolución: {currencyLabel} {MoneyFormat.Number(ccs.ReturnCreditNotesLocal, format)}");
                }
                if (ccs.ReturnMerchandiseAppliedLocal > 0m)
                {
                    sb.AppendLine($"  Cobros por Cambio Mercancía: {currencyLabel} {MoneyFormat.Number(ccs.ReturnMerchandiseAppliedLocal, format)}");
                }
                if (ccs.ReturnCxcReducedUsd > 0m)
                {
                    sb.AppendLine($"  Reducción CxC por Devolución: USD {MoneyFormat.Number(ccs.ReturnCxcReducedUsd, format)}");
                }
            }
            if (closure.RefundsSummary is { } refundsSummary)
            {
                sb.AppendLine("------------------------------------------------------------------------------------------");
                sb.AppendLine("DEVOLUCIONES / REEMBOLSOS (INCLUYE DEVOLUCIONES ELECTRÓNICAS):");
                sb.AppendLine($"  Total devoluciones:  {currencyLabel} {MoneyFormat.Number(refundsSummary.TotalRefundsBsS, format)} / USD {MoneyFormat.Number(refundsSummary.TotalRefundsUsd, format)}");
                sb.AppendLine($"  Físico:              {currencyLabel} {MoneyFormat.Number(refundsSummary.PhysicalRefundsBsS, format)} / USD {MoneyFormat.Number(refundsSummary.PhysicalRefundsUsd, format)}");
                sb.AppendLine($"  Electrónico:         {currencyLabel} {MoneyFormat.Number(refundsSummary.ElectronicRefundsBsS, format)} / USD {MoneyFormat.Number(refundsSummary.ElectronicRefundsUsd, format)}");
                if (refundsSummary.ByMethod.Count > 0)
                {
                    sb.AppendLine("  Por método:");
                    foreach (var refundMethod in refundsSummary.ByMethod)
                    {
                        bool isUsdMethod = string.Equals(
                            refundMethod.CurrencyCode,
                            PaymentMethodCurrencyResolver.Usd,
                            StringComparison.OrdinalIgnoreCase);
                        string displayCurrency = isUsdMethod ? PaymentMethodCurrencyResolver.Usd : currencyLabel;
                        decimal displayAmount = isUsdMethod ? refundMethod.TotalUsd : refundMethod.TotalBsS;
                        string classLabel = refundMethod.IsPhysicalCash ? "Físico" : "Electrónico";
                        sb.AppendLine($"    {refundMethod.PaymentMethodName}  {displayCurrency} {MoneyFormat.Number(displayAmount, format)}  {classLabel}");
                    }
                }
                if (refundsSummary.Items.Count > 0)
                {
                    sb.AppendLine("  Detalle:");
                    foreach (var refundItem in refundsSummary.Items)
                    {
                        string classLabel = refundItem.IsPhysicalCash ? "Físico" : "Electrónico";
                        string reference = string.IsNullOrWhiteSpace(refundItem.ReferenceNumber)
                            ? "-"
                            : refundItem.ReferenceNumber!;
                        sb.AppendLine(
                            $"    {refundItem.ReturnNumber}  Factura {(refundItem.InvoiceNumber?.ToString() ?? refundItem.SaleId.ToString())} "
                            + $"{refundItem.PaymentMethodName}  {currencyLabel} {MoneyFormat.Number(refundItem.AmountBsS, format)} / USD {MoneyFormat.Number(refundItem.AmountUsd, format)} "
                            + $"{classLabel}  Ref: {reference}  Cajero: {refundItem.CashierName}  Autorizador: {refundItem.AuthorizedByUserName ?? "-"}");
                    }
                }
                else
                {
                    sb.AppendLine("  Sin devoluciones registradas en el turno.");
                }
            }
            else if (closure.ElectronicRefunds is { Count: > 0 } electronicRefunds)
            {
                sb.AppendLine("------------------------------------------------------------------------------------------");
                sb.AppendLine("DEVOLUCIONES ELECTRÓNICAS (INFORMATIVO):");
                foreach (var refund in electronicRefunds)
                {
                    string reference = string.IsNullOrWhiteSpace(refund.RefundReferenceNumber)
                        ? string.Empty
                        : $" Ref: {refund.RefundReferenceNumber}";
                    sb.AppendLine(
                        $"  {refund.ReturnNumber} Factura {(refund.InvoiceNumber?.ToString() ?? refund.SaleId.ToString())} "
                        + $"{refund.RefundPayoutMethodName} {refund.RefundCurrencyCode} {MoneyFormat.Number(refund.RefundedLocal, format)}"
                        + $" (USD {MoneyFormat.Number(refund.RefundedUsd, format)}){reference}"
                        + $" Cajero: {refund.CashierName} Autorizador: {refund.AuthorizedByUserName ?? "-"}");
                }
            }
            sb.AppendLine("==========================================================================================");
        }

        return sb.ToString();
    }

    public async Task<bool> WriteClosedClosureReceiptsAsync(
        DailyClosureResponseDto closure,
        UserRole? closingUserRole = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(closure);
        IReadOnlyList<string> targetDirs = Array.Empty<string>();

        try
        {
            // El comprobante se escribe después del cierre: publica monto sistema y diferencia
            // para cualquier rol, igual que el Reporte Z web. El cierre ciego es solo el
            // formulario previo, nunca el comprobante oficial ya registrado.
            bool isBlind = false;

            // 8.143: los comprobantes de cierre honran el ajuste CurrencyFormat; best-effort con default Venezuelan.
            var format = MoneyDisplayFormat.Venezuelan;
            if (_systemSettingsService != null)
            {
                try { format = MoneyFormat.ParseFormat(await _systemSettingsService.GetSettingAsync("CurrencyFormat")); }
                catch (Exception ex)
                {
                    Core.Logging.AppLogger.LogStart($"[DailyClosureReceipts] Error al leer CurrencyFormat ({ex.Message}); usando formato por defecto.");
                    format = MoneyDisplayFormat.Venezuelan;
                }
            }

            string localCurrencyLabel = await ResolveClosureCurrencyLabelAsync(cancellationToken);
            TimeZoneInfo timeZone = await ResolveClosureTimeZoneAsync(cancellationToken);
            var tolerances = await ClosureTolerancePolicy.ResolveAsync(_systemSettingsService, cancellationToken);
            closure = await EnrichMissingCashierIdentityAsync(closure, cancellationToken);
            string txtContent = GenerateReceiptContent(
                closure,
                isBlind,
                format,
                localCurrencyLabel,
                timeZone,
                tolerances.UsdTolerance,
                tolerances.BsSTolerance);
            byte[] pdfBytes = ClosurePdfGenerator.GeneratePdf(
                closure,
                isBlind,
                format,
                localCurrencyLabel,
                timeZone,
                tolerances.UsdTolerance,
                tolerances.BsSTolerance);

            string dateStamp = ConvertClosureDate(closure.ClosureDate, timeZone).ToString("yyyy-MM-dd_HH-mm-ss");
            string uniqueSuffix = Guid.NewGuid().ToString("N")[..8];
            string pdfFileName = $"Cierre_{dateStamp}_{closure.Id}_{uniqueSuffix}.pdf";
            string txtFileName = $"Cierre_{dateStamp}_{closure.Id}_{uniqueSuffix}.txt";

            targetDirs = ReceiptDirectoriesProvider?.Invoke() ?? BuildReceiptDirectories();

            int savedDirectories = 0;
            foreach (var dir in targetDirs)
            {
                bool pdfSaved = false;
                bool txtSaved = false;
                try
                {
                    if (!System.IO.Directory.Exists(dir))
                    {
                        System.IO.Directory.CreateDirectory(dir);
                    }

                    pdfSaved = await TryWriteFileWithRetryAsync(System.IO.Path.Combine(dir, pdfFileName), pdfBytes, cancellationToken);
                    txtSaved = await TryWriteTextWithRetryAsync(System.IO.Path.Combine(dir, txtFileName), txtContent, cancellationToken);
                }
                catch (Exception ex)
                {
                    Core.Logging.AppLogger.LogWarn($"[DailyClosureService] Aviso al escribir comprobantes en '{dir}': {ex.Message}");
                }

                // El comprobante es el par PDF+TXT: un directorio solo cuenta como guardado si
                // ambos archivos quedaron escritos, para no reportar un comprobante incompleto.
                if (pdfSaved && txtSaved)
                {
                    savedDirectories++;
                    PruneExpiredReceiptsBestEffort(dir, ReceiptRetentionDays);
                }
            }

            if (savedDirectories == 0)
            {
                LogReceiptsWriteFailure(closure.Id, targetDirs);
            }

            return savedDirectories > 0;
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"[DailyClosureService] Advertencia general al auto-guardar comprobantes de cierre #{closure.Id}: {ex.Message}");
            // #2 follow-up: un fallo antes de asignar targetDirs (p. ej. al generar el PDF)
            // también es un fallo total de escritura: se registra como ERROR aunque la lista
            // de directorios intentados esté vacía.
            LogReceiptsWriteFailure(closure.Id, targetDirs);

            return false;
        }
    }

    internal const int DefaultReceiptRetentionDays = 365;
    internal int ReceiptRetentionDays { get; set; } = DefaultReceiptRetentionDays;

    internal static IReadOnlyList<string> BuildReceiptDirectories()
    {
        string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string primaryDir = System.IO.Path.Combine(commonAppData, "CommandCenterPOS", "Closures");
        return new[] { primaryDir };
    }

    internal static void PruneExpiredReceiptsBestEffort(string directory, int retentionDays)
    {
        if (retentionDays <= 0 || !System.IO.Directory.Exists(directory))
        {
            return;
        }

        try
        {
            var cutoffUtc = DateTime.UtcNow.AddDays(-retentionDays);
            foreach (var file in System.IO.Directory.EnumerateFiles(directory, "Cierre_*"))
            {
                var ext = System.IO.Path.GetExtension(file);
                if (!string.Equals(ext, ".pdf", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var info = new System.IO.FileInfo(file);
                if (info.LastWriteTimeUtc < cutoffUtc)
                {
                    info.Delete();
                }
            }
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"[DailyClosureService] Aviso al podar comprobantes antiguos en '{directory}': {ex.Message}");
        }
    }

    private static void LogReceiptsWriteFailure(int closureId, IReadOnlyList<string> attemptedDirectories)
    {
        Core.Logging.AppLogger.LogStructured(
            Core.Logging.AppLogger.CrashLogPath,
            "ERROR",
            $"No se pudo guardar ningún comprobante del cierre #{closureId}.",
            new { ClosureId = closureId, AttemptedDirectories = attemptedDirectories });
    }

    /// <summary>
    /// 8.211-T4a (S10/F4a): moneda local presentada en los rótulos del cierre. Best-effort: el
    /// cierre ya está persistido y sus comprobantes no deben dejar de escribirse por un fallo de
    /// lectura de settings; sin perfil se conserva la presentación histórica Bs.S.
    /// </summary>
    private async Task<string> ResolveClosureCurrencyLabelAsync(CancellationToken cancellationToken)
    {
        if (_monetaryProfileService is null)
        {
            return ReceiptCurrencyFormatter.LegacyLocalCode;
        }

        try
        {
            var profile = await _monetaryProfileService.GetAsync(cancellationToken);
            string label = ReceiptCurrencyFormatter.PresentationCode(MonetaryRateResolver.ResolveLocalCurrency(profile));
            return string.IsNullOrEmpty(label) ? ReceiptCurrencyFormatter.LegacyLocalCode : label;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"[DailyClosureReceipts] No se pudo leer el perfil monetario ({ex.Message}); se usa Bs.S en los rótulos del cierre.");
            return ReceiptCurrencyFormatter.LegacyLocalCode;
        }
    }

    private static async Task<bool> TryWriteFileWithRetryAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await System.IO.File.WriteAllBytesAsync(path, bytes, cancellationToken);
                return true;
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogWarn($"[DailyClosureService] Intento {attempt + 1}/2 falló al escribir '{path}': {ex.Message}", "ReceiptWrite");
                if (attempt == 0) await Task.Delay(200, cancellationToken);
            }
        }

        return false;
    }

    private static async Task<bool> TryWriteTextWithRetryAsync(string path, string text, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await System.IO.File.WriteAllTextAsync(path, text, cancellationToken);
                return true;
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogWarn($"[DailyClosureService] Intento {attempt + 1}/2 falló al escribir '{path}': {ex.Message}", "ReceiptWrite");
                if (attempt == 0) await Task.Delay(200, cancellationToken);
            }
        }

        return false;
    }
}
