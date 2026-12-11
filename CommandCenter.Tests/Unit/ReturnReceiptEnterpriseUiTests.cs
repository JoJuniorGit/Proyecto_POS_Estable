using System;
using System.IO;
using System.Threading.Tasks;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Enterprise UI contract for the return receipt (30-ticket-devolucion): fixed header band,
/// canvas body, anchored footer and accented Spanish labels in the thermal preview.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public sealed class ReturnReceiptEnterpriseUiTests
{
    [Fact]
    public void ThermalPreviewText_UsesAccentedSpanishPolicyLabels()
    {
        var viewModel = CreateViewModel();

        var text = viewModel.ThermalPreviewText;

        Assert.Contains("COMPROBANTE DE DEVOLUCIÓN: DEV-00055", text, StringComparison.Ordinal);
        Assert.Contains("Resolución: Nota de Crédito", text, StringComparison.Ordinal);
        Assert.Contains("Política: Cero reembolso en efectivo.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("DEVOLUCION", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Resolucion:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Politica:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Dialog_DeclaresEnterpriseBandsAndPreservesExistingBindings()
    {
        var source = File.ReadAllText(ResolveFile("ReturnReceiptDialog.xaml"));

        Assert.Contains("Width=\"520\"", source, StringComparison.Ordinal);
        Assert.Contains("SizeToContent=\"Height\"", source, StringComparison.Ordinal);
        Assert.Contains("ResizeMode=\"NoResize\"", source, StringComparison.Ordinal);
        Assert.Contains("WindowStartupLocation=\"CenterOwner\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"20,14\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"20,12\"", source, StringComparison.Ordinal);
        Assert.Contains("MaxHeight=\"280\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"Comprobante de devolución\"", source, StringComparison.Ordinal);
        Assert.Contains("Nota de crédito / respaldo de devolución registrada.", source, StringComparison.Ordinal);
        Assert.Contains("Content=\"Cerrar\"", source, StringComparison.Ordinal);
        Assert.Contains("Content=\"Descargar / Abrir PDF\"", source, StringComparison.Ordinal);

        // Los bindings y comandos existentes se conservan tras el rediseño.
        Assert.Contains("{Binding ReturnNumberDisplay}", source, StringComparison.Ordinal);
        Assert.Contains("{Binding InvoiceReferenceDisplay}", source, StringComparison.Ordinal);
        Assert.Contains("{Binding TotalReturnedDisplay}", source, StringComparison.Ordinal);
        Assert.Contains("{Binding ExchangeInvoiceDisplay}", source, StringComparison.Ordinal);
        Assert.Contains("{Binding ThermalPreviewText", source, StringComparison.Ordinal);
        Assert.Contains("{Binding OpenPdfCommand}", source, StringComparison.Ordinal);
        Assert.Contains("{Binding CloseCommand}", source, StringComparison.Ordinal);

        Assert.Contains("Typography.NumeralAlignment=\"Tabular\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DropShadowEffect", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PdfCommand_StillDownloadsAndOpensTheReceipt()
    {
        var returns = new Mock<ISalesReturnClientService>();
        returns.Setup(r => r.DownloadReturnReceiptPdfAsync(55, It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new byte[] { 1, 2, 3 });

        byte[]? openedBytes = null;
        string? openedName = null;
        var viewModel = new ReturnReceiptViewModel(
            CreateTicket(),
            returns.Object,
            new Mock<IDialogService>().Object,
            (bytes, name) =>
            {
                openedBytes = bytes;
                openedName = name;
                return Task.CompletedTask;
            });

        await viewModel.OpenPdfCommand.ExecuteAsync(null);

        Assert.Equal("Devolucion_DEV-00055.pdf", openedName);
        Assert.Equal(3, openedBytes!.Length);
        Assert.False(viewModel.IsDownloadingPdf);
    }

    private static ReturnReceiptViewModel CreateViewModel() =>
        new(
            CreateTicket(),
            new Mock<ISalesReturnClientService>().Object,
            new Mock<IDialogService>().Object,
            (_, _) => Task.CompletedTask);

    private static SalesReturnTicketDto CreateTicket() => new()
    {
        ReturnId = 55,
        ReturnNumber = "DEV-00055",
        OriginalOrderId = 12,
        OriginalInvoiceNumber = 42,
        CustomerName = "Ana",
        CustomerCedula = "V-12345678",
        CashierName = "Admin",
        ReasonLabel = "Producto defectuoso",
        ResolutionLabel = "Nota de Crédito",
        TotalReturnedBsS = 215m,
        CreditNoteGeneratedBsS = 215m,
        Items =
        {
            new SalesReturnTicketItemDto
            {
                ProductName = "Harina",
                GoodConditionQty = 1m,
                LineTotalBsS = 215m
            }
        }
    };

    private static string ResolveFile(string fileName)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró Desktop.Client/Views/{fileName}.");
    }
}
