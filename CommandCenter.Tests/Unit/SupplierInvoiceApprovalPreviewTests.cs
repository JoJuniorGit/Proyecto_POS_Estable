using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using ClientSupplierInvoiceService = Desktop.Client.Services.ISupplierInvoiceService;

namespace CommandCenter.Tests.Unit;

public sealed class SupplierInvoiceApprovalPreviewTests
{
    private const string OcrFilePath = "C:\\facturas\\factura-escaneada.png";

    [Fact]
    public async Task OcrPreview_MasterApprovalCheckbox_SelectsAndClearsAllPreviewLines()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrExtractionResultDto(
                new[]
                {
                    new OcrExtractedLineDto("SUP-1", null, "Café", 2m, 4.25m, 90m, 80m, 70m),
                    new OcrExtractedLineDto("SUP-2", null, "Harina", 3m, 1.50m, 85m, 75m, 65m),
                    new OcrExtractedLineDto("SUP-3", null, "Azúcar", 1m, 2.00m, 80m, 70m, 60m)
                },
                "J-12345678-9",
                "Proveedor Uno",
                null));
        var viewModel = CreateViewModel(service.Object);
        viewModel.Suppliers.Add(new SupplierSummaryDto(5, "J-12345678-9", "Proveedor Uno", null));

        var changedProperties = new List<string>();
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is not null)
            {
                changedProperties.Add(args.PropertyName);
            }
        };

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.Null(viewModel.StagedInvoice);
        Assert.Equal(3, viewModel.Lines.Count);
        Assert.True(viewModel.HasApprovableLines);
        Assert.Equal(false, viewModel.AreAllApprovableLinesApproved);
        Assert.Contains(nameof(SupplierInvoiceViewModel.HasApprovableLines), changedProperties);
        Assert.Contains(nameof(SupplierInvoiceViewModel.AreAllApprovableLinesApproved), changedProperties);

        viewModel.AreAllApprovableLinesApproved = true;

        Assert.All(viewModel.Lines, line => Assert.True(line.IsApproved));
        Assert.Equal(true, viewModel.AreAllApprovableLinesApproved);
        Assert.Contains(nameof(SupplierInvoiceViewModel.AreAllApprovableLinesApproved), changedProperties);

        viewModel.AreAllApprovableLinesApproved = false;

        Assert.All(viewModel.Lines, line => Assert.False(line.IsApproved));
        Assert.Equal(false, viewModel.AreAllApprovableLinesApproved);
    }

    [Fact]
    public async Task OcrPreview_MasterApproval_StagedInvoice_PreservesApprovalOnResolvedLinesOnly()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrExtractionResultDto(
                new[]
                {
                    new OcrExtractedLineDto("SUP-1", null, "Café", 2m, 4.25m, 90m, 80m, 70m),
                    new OcrExtractedLineDto("SUP-2", null, "Harina nueva", 3m, 1.50m, 85m, 75m, 65m)
                },
                "J-12345678-9",
                "Proveedor Uno",
                null));
        service.Setup(client => client.StageAsync(
                It.IsAny<StageSupplierInvoiceRequestDto>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SupplierInvoiceDetailDto(
                42,
                5,
                "Draft",
                CurrencyCodes.Usd,
                1m,
                new[]
                {
                    CreateStagedLine(1, resolvedProductId: 9, status: "Update"),
                    CreateStagedLine(2, resolvedProductId: null, status: "New")
                }));
        var viewModel = CreateViewModel(service.Object);
        viewModel.Suppliers.Add(new SupplierSummaryDto(5, "J-12345678-9", "Proveedor Uno", null));
        viewModel.SelectedSupplier = null;

        await viewModel.ScanOcrFileAsync(OcrFilePath);
        viewModel.AreAllApprovableLinesApproved = true;
        Assert.All(viewModel.Lines, line => Assert.True(line.IsApproved));

        await viewModel.StageInvoiceCommand.ExecuteAsync(null);

        Assert.NotNull(viewModel.StagedInvoice);
        Assert.Equal(2, viewModel.Lines.Count);
        Assert.True(viewModel.Lines[0].CanApprove);
        Assert.True(viewModel.Lines[0].IsApproved);
        Assert.False(viewModel.Lines[1].CanApprove);
        Assert.False(viewModel.Lines[1].IsApproved);
        Assert.True(viewModel.CanConfirmInvoice);
    }

    private static SupplierInvoiceLineDto CreateStagedLine(int id, int? resolvedProductId, string status) => new(
        id,
        "SUP-1",
        "12345",
        "Café",
        2m,
        4.25m,
        4.25m,
        status,
        resolvedProductId,
        null,
        null,
        null,
        null,
        null,
        null,
        null,
        null,
        false,
        "None",
        null,
        null,
        null);

    private static SupplierInvoiceViewModel CreateViewModel(ClientSupplierInvoiceService invoiceService)
    {
        var userSession = new UserSession();
        userSession.SetUser(new UserDto { Id = 1, Name = "Manager", Role = UserRole.Manager });
        var exchangeRates = new Mock<IExchangeRateService>();
        exchangeRates.Setup(service => service.GetCurrentRateAsync()).ReturnsAsync((1m, (DateTime?)null));
        return new SupplierInvoiceViewModel(
            invoiceService,
            userSession,
            Mock.Of<IDialogService>(),
            Mock.Of<IFilePickerDialog>(),
            exchangeRates.Object);
    }
}
