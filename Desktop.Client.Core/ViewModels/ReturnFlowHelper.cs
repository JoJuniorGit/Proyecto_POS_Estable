using System;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Desktop.Client.Messages;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// Helper compartido para abrir el flujo completo de registro de devolución y visor DEV-XXXXX
/// desde Historial de Ventas, Retiros Pendientes y Cuentas por Cobrar sin duplicar código.
/// </summary>
public static class ReturnFlowHelper
{
    public static async Task<SalesReturnResultDto?> OpenRegisterReturnFlowAsync(
        int saleId,
        ISalesReturnClientService? salesReturnService,
        IDialogService? dialogService,
        UserSession? userSession,
        SalesReturnClaimClientContext? claimContext = null,
        Func<Task>? onCompletedAsync = null,
        Func<byte[], string, Task>? receiptOpener = null)
    {
        if (saleId <= 0 || salesReturnService == null || dialogService == null)
        {
            return null;
        }

        using var vm = new RegisterReturnViewModel(
            saleId,
            salesReturnService,
            dialogService,
            userSession,
            claimContext);

        await vm.InitializeAsync();
        var result = await dialogService.ShowRegisterReturnDialogAsync(vm);
        if (result == null)
        {
            return null;
        }

        if (result.ExchangeContext != null)
        {
            WeakReferenceMessenger.Default.Send(new StartMerchandiseExchangeMessage(result.ExchangeContext));
            return null;
        }

        if (result.CompletedReturn != null)
        {
            WeakReferenceMessenger.Default.Send(new SalesReturnCompletedMessage(result.CompletedReturn));
            if (onCompletedAsync != null)
            {
                await onCompletedAsync();
            }

            await OpenReturnTicketByIdAsync(
                result.CompletedReturn.Id,
                salesReturnService,
                dialogService,
                receiptOpener ?? OpenPdfToTempFileAsync);
            return result.CompletedReturn;
        }

        return null;
    }

    public static async Task OpenReturnTicketByIdAsync(
        int returnId,
        ISalesReturnClientService? salesReturnService,
        IDialogService? dialogService,
        Func<byte[], string, Task>? receiptOpener = null)
    {
        if (returnId <= 0 || salesReturnService == null || dialogService == null)
        {
            return;
        }

        try
        {
            var ticket = await salesReturnService.GetReturnTicketAsync(returnId);
            if (ticket == null)
            {
                dialogService.ShowWarning("Comprobante de Devolución", "No se encontró el comprobante DEV solicitado.");
                return;
            }

            var ticketVm = new ReturnReceiptViewModel(
                ticket,
                salesReturnService,
                dialogService,
                receiptOpener ?? OpenPdfToTempFileAsync);
            await dialogService.ShowReturnReceiptDialogAsync(ticketVm);
        }
        catch (Exception ex)
        {
            dialogService.ShowError("Comprobante de Devolución", $"No se pudo abrir el comprobante: {ex.Message}");
        }
    }

    public static async Task OpenPdfToTempFileAsync(byte[] bytes, string fileName)
    {
        await Task.Yield();
        string dir = Path.Combine(Path.GetTempPath(), "CommandCenterReceipts");
        Directory.CreateDirectory(dir);
        string safeName = string.IsNullOrWhiteSpace(fileName) ? "Comprobante_Devolucion.pdf" : fileName;
        string path = Path.Combine(dir, safeName);
        await File.WriteAllBytesAsync(path, bytes);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
        {
            UseShellExecute = true
        });
    }
}
