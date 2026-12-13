using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// Fase 2 (Devoluciones): visor de ticket térmico e impresión/descarga PDF del comprobante DEV-XXXXX.
/// </summary>
public partial class ReturnReceiptViewModel : ObservableObject
{
    private readonly ISalesReturnClientService _salesReturnService;
    private readonly IDialogService _dialogService;
    private readonly Func<byte[], string, Task> _receiptOpener;

    public event EventHandler<bool>? RequestClose;

    public ReturnReceiptViewModel(
        SalesReturnTicketDto ticket,
        ISalesReturnClientService salesReturnService,
        IDialogService dialogService,
        Func<byte[], string, Task> receiptOpener)
    {
        Ticket = ticket ?? throw new ArgumentNullException(nameof(ticket));
        _salesReturnService = salesReturnService ?? throw new ArgumentNullException(nameof(salesReturnService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _receiptOpener = receiptOpener ?? throw new ArgumentNullException(nameof(receiptOpener));
    }

    public SalesReturnTicketDto Ticket { get; }

    [ObservableProperty]
    private bool _isDownloadingPdf;

    public string ReturnNumberDisplay => Ticket.ReturnNumber;
    public string InvoiceReferenceDisplay => Ticket.OriginalInvoiceNumber.HasValue
        ? $"Factura origen N° {Ticket.OriginalInvoiceNumber.Value:D6}"
        : $"Venta origen #{Ticket.OriginalOrderId}";
    public string TotalReturnedDisplay => $"Bs.S {Ticket.TotalReturnedBsS:N2}";
    public string CreditGeneratedDisplay => $"Bs.S {Ticket.CreditNoteGeneratedBsS:N2}";
    public bool HasCxcReduction => Ticket.CxcDebtReducedUsd > 0m;

    /// <summary>
    /// Abono a CxC con Bs.S principal y equivalencia USD. La tasa se deriva de los totales
    /// congelados del ticket (local / USD), nunca de la tasa del día.
    /// </summary>
    public string CxcReductionDisplay
    {
        get
        {
            decimal usd = Ticket.CxcDebtReducedUsd;
            decimal rate = Ticket.TotalReturnedUsd > 0m
                ? Ticket.TotalReturnedBsS / Ticket.TotalReturnedUsd
                : 0m;
            if (rate <= 0m) return $"$ {usd:N2}";

            decimal local = Math.Round(usd * rate, 2, MidpointRounding.AwayFromZero);
            return $"{Ticket.LocalCurrencySymbol} {local:N2} ($ {usd:N2})";
        }
    }
    public bool HasCreditLot => !string.IsNullOrWhiteSpace(Ticket.CreditLotReceiptNumber);
    public bool HasExchangeInvoice => Ticket.ExchangeInvoiceNumber.HasValue;
    public string ExchangeInvoiceDisplay => Ticket.ExchangeInvoiceNumber.HasValue
        ? $"Factura Cambio N° {Ticket.ExchangeInvoiceNumber.Value:D6}"
        : string.Empty;

    public string ThermalPreviewText
    {
        get
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(string.IsNullOrWhiteSpace(Ticket.CompanyName) ? "COMMANDCENTER POS" : Ticket.CompanyName);
            if (!string.IsNullOrWhiteSpace(Ticket.CompanyRif)) sb.AppendLine($"RIF: {Ticket.CompanyRif}");
            sb.AppendLine("========================================");
            sb.AppendLine($"COMPROBANTE DE DEVOLUCIÓN: {Ticket.ReturnNumber}");
            sb.AppendLine(InvoiceReferenceDisplay);
            sb.AppendLine($"Fecha: {Core.Helpers.TimeZoneHelper.ToVenezuelaTime(Ticket.CreatedAtUtc):dd/MM/yyyy hh:mm tt}");
            sb.AppendLine($"Cliente: {Ticket.CustomerName} ({Ticket.CustomerCedula})");
            sb.AppendLine($"Operador: {Ticket.CashierName}");
            if (!string.IsNullOrWhiteSpace(Ticket.AuthorizerName)) sb.AppendLine($"Autorizado por: {Ticket.AuthorizerName}");
            sb.AppendLine($"Motivo: {Ticket.ReasonLabel}");
            if (!string.IsNullOrWhiteSpace(Ticket.Notes)) sb.AppendLine($"Obs.: {Ticket.Notes}");
            sb.AppendLine("----------------------------------------");
            foreach (var item in Ticket.Items)
            {
                string qtyDetail = string.Join(", ", new[]
                {
                    item.GoodConditionQty > 0m ? $"Reing:{item.GoodConditionQty:0.###}" : null,
                    item.DamagedMermaQty > 0m ? $"Merma:{item.DamagedMermaQty:0.###}" : null,
                    item.CustodyReleasedQty > 0m ? $"Cust:{item.CustodyReleasedQty:0.###}" : null
                }.Where(s => s != null));
                sb.AppendLine($"{item.ProductName} ({qtyDetail})");
                sb.AppendLine($"  Subtotal: Bs.S {item.LineTotalBsS:N2}");
            }
            sb.AppendLine("----------------------------------------");
            sb.AppendLine($"TOTAL DEVUELTO: {TotalReturnedDisplay}");
            if (HasCxcReduction) sb.AppendLine($"Abonado a deuda CxC: {CxcReductionDisplay}");
            if (Ticket.CreditNoteGeneratedBsS > 0m)
            {
                sb.AppendLine($"Nota de Credito VES: {CreditGeneratedDisplay}");
                if (!string.IsNullOrWhiteSpace(Ticket.CreditLotReceiptNumber))
                    sb.AppendLine($"Recibo Billetera: {Ticket.CreditLotReceiptNumber}");
            }
            if (Ticket.ExchangeInvoiceNumber.HasValue)
            {
                sb.AppendLine($"Cambio Factura: N° {Ticket.ExchangeInvoiceNumber.Value:D6}");
            }
            sb.AppendLine($"Resolución: {Ticket.ResolutionLabel}");
            sb.AppendLine("========================================");
            sb.AppendLine("Política: Cero reembolso en efectivo.");
            return sb.ToString().TrimEnd();
        }
    }

    [RelayCommand]
    private async Task OpenPdfAsync()
    {
        if (IsDownloadingPdf) return;
        IsDownloadingPdf = true;
        try
        {
            var bytes = await _salesReturnService.DownloadReturnReceiptPdfAsync(Ticket.ReturnId);
            if (bytes == null || bytes.Length == 0)
            {
                _dialogService.ShowWarning("Comprobante de Devolución", "El comprobante PDF no está disponible.");
                return;
            }

            await _receiptOpener(bytes, $"Devolucion_{Ticket.ReturnNumber}.pdf");
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Comprobante de Devolución", $"No se pudo abrir el PDF: {ex.Message}");
        }
        finally
        {
            IsDownloadingPdf = false;
        }
    }

    [RelayCommand]
    private void Close() => RequestClose?.Invoke(this, false);
}
