using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Attributes;
using Core.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sales.Module.Receipts;

namespace Backend.API.Controllers;

[RequireSecurityStampValidation]
[Authorize]
[ApiController]
[Route("api/sales")]
public class ReceiptsController : ControllerBase
{
    private readonly ISalesReceiptService _receiptService;
    private readonly Core.Interfaces.ICurrentUserService _currentUserService;
    private readonly Core.Interfaces.ISystemSettingsService _settingsService;

    public ReceiptsController(ISalesReceiptService receiptService, Core.Interfaces.ICurrentUserService currentUserService, Core.Interfaces.ISystemSettingsService settingsService)
    {
        _receiptService = receiptService;
        _currentUserService = currentUserService;
        _settingsService = settingsService;
    }

    [HttpGet("{saleId:int}/receipt")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<IActionResult> GetReceiptAsync(int saleId, CancellationToken cancellationToken = default)
    {
        var data = await _receiptService.GetReceiptDataAsync(saleId, cancellationToken);
        if (data == null)
        {
            return this.ApiNotFound("La venta solicitada no existe.");
        }

        var (context, cashierId, hasInvoice) = data;

        bool isElevated = User.IsInRole("Admin") || User.IsInRole("Manager");
        if (!isElevated)
        {
            if (string.IsNullOrEmpty(_currentUserService.UserId) || !int.TryParse(_currentUserService.UserId, out int uid) || cashierId != uid)
            {
                return this.ApiForbidden("Acceso denegado: no tiene permisos para descargar el recibo de esta venta.");
            }
        }

        if (!hasInvoice)
        {
            return this.ApiBadRequest("La venta aún no está completada y no tiene recibo.");
        }

        if (context == null)
        {
            return this.ApiNotFound("No se pudo generar el contexto de comprobante.");
        }

        // 8.143: el recibo honra el ajuste de formato de moneda; best-effort (si falla, Venezuelan).
        string? currencyFormat = null;
        try
        {
            currencyFormat = await _settingsService.GetSettingAsync("CurrencyFormat");
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"No se pudo leer CurrencyFormat al generar recibo #{saleId}: {ex.Message}", nameof(ReceiptsController));
        }

        // S8 (22C): el recibo se arma directo con el generador; el renderer solo delegaba en el.
        var invoice = context.InvoiceNumber.HasValue ? context.InvoiceNumber.Value.ToString("D5") : "PENDIENTE";
        string fileName = $"Recibo_{invoice}_{context.SaleId}_{context.Date.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}.pdf";
        var bytes = SaleReceiptPdfGenerator.BuildPdf(
            context,
            ReceiptDocumentKind.NonFiscalSaleReceipt,
            MoneyFormat.ParseFormat(currencyFormat));
        return File(bytes, "application/pdf", fileName);
    }

    /// <summary>
    /// T3a (F2b, S5): comprobante de abono CxC on-demand (PDF): saldo anterior/nuevo por factura,
    /// monto abonado en USD y Bs.S a la tasa del cobro, saldo pendiente del cliente en USD con
    /// equivalente Bs.S del día y tasa del abono. El cajero solo descarga sus propios comprobantes
    /// (ReceivedByUserId del cobro); Admin/Manager tienen bypass.
    /// </summary>
    [HttpGet("credit-payments/{paymentId:int}/receipt")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<IActionResult> GetCreditPaymentReceiptAsync(
        int paymentId,
        [FromServices] Core.Interfaces.ITodayExchangeRateProvider rateProvider,
        CancellationToken cancellationToken = default,
        [FromServices] Core.Interfaces.IMonetaryProfileService? monetaryProfileService = null,
        [FromServices] Core.Interfaces.ICurrencyRateService? currencyRateService = null)
    {
        // 8.211-T3c3e (S7): the receipt projection follows the active profile. Non-VES pairs use
        // the exact manual quote and fail closed; BCV remains the legacy USD/VES source.
        decimal todayRate;
        try
        {
            todayRate = await Sales.Module.Services.MonetaryRateResolver.ResolveTodayProjectionRateAsync(
                monetaryProfileService,
                currencyRateService,
                rateProvider,
                $"el comprobante de abono CxC #{paymentId}",
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"No se pudo leer la tasa efectiva del día al generar el comprobante de abono #{paymentId}: {ex.Message}", nameof(ReceiptsController));
            todayRate = 0m;
        }

        var data = await _receiptService.GetCreditPaymentReceiptDataAsync(paymentId, todayRate, cancellationToken);
        if (data == null)
        {
            return this.ApiNotFound("El abono solicitado no existe.");
        }

        bool isElevated = User.IsInRole("Admin") || User.IsInRole("Manager");
        if (!isElevated)
        {
            if (string.IsNullOrEmpty(_currentUserService.UserId) || !int.TryParse(_currentUserService.UserId, out int uid) || data.ReceivedByUserId != uid)
            {
                return this.ApiForbidden("Acceso denegado: no tiene permisos para descargar el comprobante de este abono.");
            }
        }

        // Mismo contrato del recibo de venta: el comprobante honra el ajuste de formato de moneda.
        string? currencyFormat = null;
        try
        {
            currencyFormat = await _settingsService.GetSettingAsync("CurrencyFormat");
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"No se pudo leer CurrencyFormat al generar el comprobante de abono #{paymentId}: {ex.Message}", nameof(ReceiptsController));
        }

        var context = data.Context;
        var bytes = CreditPaymentReceiptPdfGenerator.BuildPdf(context, MoneyFormat.ParseFormat(currencyFormat));
        string fileName = $"Comprobante_Abono_{context.PaymentId}_{context.ReceivedAtUtc:yyyyMMdd_HHmmss}.pdf";
        return File(bytes, "application/pdf", fileName);
    }

    /// <summary>
    /// T3b1 (F2b, S5): comprobante de venta a crédito (documento de entrega) on-demand (PDF):
    /// ítems, total de la factura, abono inicial si existió, saldo financiado en USD con su
    /// contravalor Bs.S a la tasa de emisión, vencimiento, cliente y línea de conformidad. Solo
    /// existe para ventas con obligación CxC (400 si la venta no es a crédito; 404 si no existe).
    /// El cajero solo descarga sus propias ventas (mismo contrato del recibo de venta);
    /// Admin/Manager tienen bypass.
    /// </summary>
    [HttpGet("{saleId:int}/credit-receipt")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<IActionResult> GetCreditSaleReceiptAsync(int saleId, CancellationToken cancellationToken = default)
    {
        var data = await _receiptService.GetCreditSaleReceiptDataAsync(saleId, cancellationToken);
        if (data == null)
        {
            return this.ApiNotFound("La venta solicitada no existe.");
        }

        bool isElevated = User.IsInRole("Admin") || User.IsInRole("Manager");
        if (!isElevated)
        {
            if (string.IsNullOrEmpty(_currentUserService.UserId) || !int.TryParse(_currentUserService.UserId, out int uid) || data.CashierId != uid)
            {
                return this.ApiForbidden("Acceso denegado: no tiene permisos para descargar el comprobante de esta venta.");
            }
        }

        if (!data.HasReceivable || data.Context == null)
        {
            return this.ApiBadRequest("La venta no posee una cuenta por cobrar asociada (no es una venta a crédito).");
        }

        // Mismo contrato del recibo de venta: el comprobante honra el ajuste de formato de moneda.
        string? currencyFormat = null;
        try
        {
            currencyFormat = await _settingsService.GetSettingAsync("CurrencyFormat");
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"No se pudo leer CurrencyFormat al generar el comprobante de venta a crédito #{saleId}: {ex.Message}", nameof(ReceiptsController));
        }

        var context = data.Context;
        var bytes = CreditSaleReceiptPdfGenerator.BuildPdf(context, MoneyFormat.ParseFormat(currencyFormat));
        string invoiceSegment = context.InvoiceNumber.HasValue ? $"F{context.InvoiceNumber.Value:D5}" : $"V{context.SaleId}";
        string fileName = $"Comprobante_Venta_Credito_{invoiceSegment}_{context.Date:yyyyMMdd_HHmmss}.pdf";
        return File(bytes, "application/pdf", fileName);
    }
}