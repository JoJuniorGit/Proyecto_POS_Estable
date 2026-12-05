using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public partial class CustomerAdvanceTicketViewModel : ObservableObject
{
    private readonly ICustomerCreditClientService _customerCreditService;
    private readonly IDialogService _dialogService;
    private readonly Func<byte[], string, Task> _receiptOpener;

    public event EventHandler<bool>? RequestClose;

    public CustomerAdvanceTicketViewModel(
        CustomerAdvanceTicketDto ticket,
        ICustomerCreditClientService customerCreditService,
        IDialogService dialogService,
        Func<byte[], string, Task> receiptOpener)
    {
        Ticket = ticket ?? throw new ArgumentNullException(nameof(ticket));
        _customerCreditService = customerCreditService ?? throw new ArgumentNullException(nameof(customerCreditService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _receiptOpener = receiptOpener ?? throw new ArgumentNullException(nameof(receiptOpener));
    }

    public CustomerAdvanceTicketDto Ticket { get; }

    [ObservableProperty] private bool _isDownloadingPdf;

    public string AmountDisplay => $"{Ticket.CurrencySymbol} {Ticket.AmountReceived:N2}";
    public string BalanceBeforeDisplay => $"{Ticket.CurrencySymbol} {Ticket.BalanceBefore:N2}";
    public string BalanceAfterDisplay => $"{Ticket.CurrencySymbol} {Ticket.BalanceAfter:N2}";
    public string ThermalPreviewText => string.Join(Environment.NewLine, Ticket.ThermalLines);

    [RelayCommand]
    private async Task OpenPdfAsync()
    {
        if (IsDownloadingPdf) return;
        IsDownloadingPdf = true;
        try
        {
            var bytes = await _customerCreditService.DownloadAdvanceReceiptPdfAsync(Ticket.LotId);
            if (bytes == null || bytes.Length == 0)
            {
                _dialogService.ShowWarning("Comprobante de Anticipo", "El comprobante PDF no está disponible.");
                return;
            }

            await _receiptOpener(bytes, $"Comprobante_Anticipo_{Ticket.ReceiptNumber}.pdf");
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Comprobante de Anticipo", $"No se pudo abrir el PDF: {ex.Message}");
        }
        finally
        {
            IsDownloadingPdf = false;
        }
    }

    [RelayCommand]
    private void Close()
    {
        RequestClose?.Invoke(this, false);
    }
}
