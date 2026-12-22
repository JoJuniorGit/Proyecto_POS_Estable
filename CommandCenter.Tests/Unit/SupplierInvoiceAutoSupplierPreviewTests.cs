using System;
using System.Collections.Generic;
using System.Net.Http;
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

/// <summary>
/// Facturas de proveedor (camino A): el OCR corre sin proveedor, el proveedor se resuelve/crea
/// desde las pistas detectadas y las líneas quedan en una vista previa editable/manual antes del
/// staging. El código de barras es opcional al crear producto desde una línea.
/// </summary>
public sealed class SupplierInvoiceAutoSupplierPreviewTests
{
    private const string OcrFilePath = "C:\\facturas\\factura-escaneada.png";

    [Fact]
    public async Task ScanOcrFileAsync_WithoutSupplier_MatchesSupplierByNormalizedRif()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateOcrResult(
                new OcrExtractedLineDto("SUP-1", "12345", "Coffee", 2m, 4.25m, 90m, 80m, 70m),
                "j-12345678-9",
                "Nombre Distinto"));
        var viewModel = CreateViewModel(service.Object);
        viewModel.Suppliers.Add(new SupplierSummaryDto(5, "J-12345678-9", "Proveedor Uno", null));
        viewModel.SelectedSupplier = null;

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.Equal(5, viewModel.SelectedSupplier?.Id);
        Assert.Equal("J-12345678-9", viewModel.SupplierRifOrNit);
        Assert.Equal("Proveedor Uno", viewModel.SupplierCommercialName);
        Assert.True(viewModel.IsOcrSource);
        Assert.Equal(OcrFilePath, viewModel.SelectedFilePath);
        Assert.Single(viewModel.Lines);
        Assert.Null(viewModel.StagedInvoice);
        service.Verify(client => client.ExtractOcrAsync(
            OcrFilePath, null, null, It.IsAny<CancellationToken>()), Times.Once);
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ScanOcrFileAsync_WithoutRifMatch_MatchesSupplierByNormalizedName()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateOcrResult(
                new OcrExtractedLineDto("SUP-1", "12345", "Coffee", 2m, 4.25m, 90m, 80m, 70m),
                "J-999",
                "distribuidora  polar"));
        var viewModel = CreateViewModel(service.Object);
        viewModel.Suppliers.Add(new SupplierSummaryDto(6, "J-000", "Distribuidora Polar", null));
        viewModel.SelectedSupplier = null;

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.Equal(6, viewModel.SelectedSupplier?.Id);
        service.Verify(client => client.ExtractOcrAsync(
            OcrFilePath, null, null, It.IsAny<CancellationToken>()), Times.Once);
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ScanOcrFileAsync_WithReadableOcrAndNoMatch_PrefillsEditableFieldsAndCreatesAtStaging()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateOcrResult(
                new OcrExtractedLineDto("SUP-1", "12345", "Coffee", 2m, 4.25m, 90m, 80m, 70m),
                "J-777",
                "Nuevo Proveedor"));
        CreateSupplierRequestDto? capturedCreate = null;
        service.Setup(client => client.CreateSupplierAsync(
                It.IsAny<CreateSupplierRequestDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<CreateSupplierRequestDto, CancellationToken>((request, _) => capturedCreate = request)
            .ReturnsAsync(new SupplierSummaryDto(77, "J-777", "Nuevo Proveedor", null));
        StageSupplierInvoiceRequestDto? capturedStage = null;
        service.Setup(client => client.StageAsync(
                It.IsAny<StageSupplierInvoiceRequestDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<StageSupplierInvoiceRequestDto, CancellationToken>((request, _) => capturedStage = request)
            .ReturnsAsync(CreateInvoice(CreateLine(1)));
        var viewModel = CreateViewModel(service.Object);

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.Null(capturedCreate);
        Assert.Null(viewModel.SelectedSupplier);
        Assert.Equal("J-777", viewModel.SupplierRifOrNit);
        Assert.Equal("Nuevo Proveedor", viewModel.SupplierCommercialName);
        Assert.True(viewModel.HasUsableSupplierFields);
        Assert.True(viewModel.CanStageInvoice);

        await viewModel.StageInvoiceCommand.ExecuteAsync(null);

        Assert.NotNull(capturedCreate);
        Assert.Equal("J-777", capturedCreate!.RifOrNit);
        Assert.Equal("Nuevo Proveedor", capturedCreate.CommercialName);
        Assert.NotNull(capturedStage);
        Assert.Equal(77, capturedStage!.SupplierId);
        Assert.Equal("J-777", capturedStage.SupplierRifOrNit);
        Assert.Equal("Nuevo Proveedor", capturedStage.SupplierCommercialName);
        Assert.True(capturedStage.OcrSourced);
        Assert.Equal(77, viewModel.SelectedSupplier?.Id);
        Assert.Contains(viewModel.Suppliers, supplier => supplier.Id == 77);
    }

    [Fact]
    public async Task ScanOcrFileAsync_WithDetectedRifOnly_CreatesAtStagingWithFallbackName()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateOcrResult(
                new OcrExtractedLineDto("SUP-1", "12345", "Coffee", 2m, 4.25m, 90m, 80m, 70m),
                "J-555",
                null));
        CreateSupplierRequestDto? capturedCreate = null;
        service.Setup(client => client.CreateSupplierAsync(
                It.IsAny<CreateSupplierRequestDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<CreateSupplierRequestDto, CancellationToken>((request, _) => capturedCreate = request)
            .ReturnsAsync(new SupplierSummaryDto(55, "J-555", "Proveedor detectado", null));
        StageSupplierInvoiceRequestDto? capturedStage = null;
        service.Setup(client => client.StageAsync(
                It.IsAny<StageSupplierInvoiceRequestDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<StageSupplierInvoiceRequestDto, CancellationToken>((request, _) => capturedStage = request)
            .ReturnsAsync(CreateInvoice(CreateLine(1)));
        var viewModel = CreateViewModel(service.Object);

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.Null(capturedCreate);
        Assert.Equal("J-555", viewModel.SupplierRifOrNit);
        Assert.Equal(string.Empty, viewModel.SupplierCommercialName);
        Assert.True(viewModel.CanStageInvoice);

        await viewModel.StageInvoiceCommand.ExecuteAsync(null);

        Assert.NotNull(capturedCreate);
        Assert.Equal("J-555", capturedCreate!.RifOrNit);
        Assert.Equal("Proveedor detectado", capturedCreate.CommercialName);
        Assert.NotNull(capturedStage);
        Assert.Equal(55, capturedStage!.SupplierId);
        Assert.Equal("Proveedor detectado", capturedStage.SupplierCommercialName);
    }

    [Fact]
    public async Task ScanOcrFileAsync_WithZeroLinesAndGarbageHints_DoesNotCreateSupplierAndPrefillsEditableFields()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrExtractionResultDto(
                Array.Empty<OcrExtractedLineDto>(),
                "J-WRONG",
                "Nombre Distorsionado",
                null));
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowWarning("Sin líneas OCR", It.IsAny<string>()));
        var viewModel = CreateViewModel(service.Object, dialog.Object);
        viewModel.SelectedSupplier = null;

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.Null(viewModel.SelectedSupplier);
        Assert.Equal("J-WRONG", viewModel.SupplierRifOrNit);
        Assert.Equal("Nombre Distorsionado", viewModel.SupplierCommercialName);
        Assert.True(viewModel.HasUsableSupplierFields);
        Assert.True(viewModel.IsOcrSource);
        Assert.Empty(viewModel.Lines);
        Assert.Null(viewModel.StagedInvoice);
        Assert.True(viewModel.CanAddManualLine);
        Assert.False(viewModel.CanStageInvoice);
        service.Verify(client => client.ExtractOcrAsync(
            OcrFilePath, null, null, It.IsAny<CancellationToken>()), Times.Once);
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ScanOcrFileAsync_WithZeroLinesEditingDetectedFields_StagesWithEditedSupplier()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrExtractionResultDto(
                Array.Empty<OcrExtractedLineDto>(),
                "J-WRONG",
                "Nombre Distorsionado",
                null));
        CreateSupplierRequestDto? capturedCreate = null;
        service.Setup(client => client.CreateSupplierAsync(
                It.IsAny<CreateSupplierRequestDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<CreateSupplierRequestDto, CancellationToken>((request, _) => capturedCreate = request)
            .ReturnsAsync(new SupplierSummaryDto(99, "J-REAL", "Nombre Real", null));
        StageSupplierInvoiceRequestDto? capturedStage = null;
        service.Setup(client => client.StageAsync(
                It.IsAny<StageSupplierInvoiceRequestDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<StageSupplierInvoiceRequestDto, CancellationToken>((request, _) => capturedStage = request)
            .ReturnsAsync(CreateInvoice(CreateLine(1)));
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowWarning("Sin líneas OCR", It.IsAny<string>()));
        var viewModel = CreateViewModel(service.Object, dialog.Object);
        viewModel.SelectedSupplier = null;

        await viewModel.ScanOcrFileAsync(OcrFilePath);
        Assert.Null(capturedCreate);

        viewModel.AddManualLineCommand.Execute(null);
        var line = Assert.Single(viewModel.Lines);
        line.EditName = "Producto manual";
        line.EditQuantityText = "2";
        line.EditUnitCostDocumentText = "3,50";

        viewModel.SupplierRifOrNit = "J-REAL";
        viewModel.SupplierCommercialName = "Nombre Real";
        Assert.True(viewModel.CanStageInvoice);

        await viewModel.StageInvoiceCommand.ExecuteAsync(null);

        Assert.NotNull(capturedCreate);
        Assert.Equal("J-REAL", capturedCreate!.RifOrNit);
        Assert.Equal("Nombre Real", capturedCreate.CommercialName);
        Assert.NotNull(capturedStage);
        Assert.Equal(99, capturedStage!.SupplierId);
        Assert.Equal("J-REAL", capturedStage.SupplierRifOrNit);
        Assert.Equal("Nombre Real", capturedStage.SupplierCommercialName);
        Assert.True(capturedStage.OcrSourced);
        Assert.Equal(99, viewModel.SelectedSupplier?.Id);
    }

    [Fact]
    public async Task ScanOcrFileAsync_WithZeroLinesAndHintsMatchingExisting_SelectsExistingWithoutCreating()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrExtractionResultDto(
                Array.Empty<OcrExtractedLineDto>(),
                "j-12345678-9",
                "Otro Nombre",
                null));
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowWarning("Sin líneas OCR", It.IsAny<string>()));
        var viewModel = CreateViewModel(service.Object, dialog.Object);
        viewModel.Suppliers.Add(new SupplierSummaryDto(5, "J-12345678-9", "Proveedor Uno", null));
        viewModel.SelectedSupplier = null;

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.Equal(5, viewModel.SelectedSupplier?.Id);
        Assert.Equal("J-12345678-9", viewModel.SupplierRifOrNit);
        Assert.Equal("Proveedor Uno", viewModel.SupplierCommercialName);
        Assert.Empty(viewModel.Lines);
        service.Verify(client => client.ExtractOcrAsync(
            OcrFilePath, null, null, It.IsAny<CancellationToken>()), Times.Once);
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ScanOcrFileAsync_WithoutSupplierHints_DoesNotCreateGarbageSupplier()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateOcrResult(
                new OcrExtractedLineDto("SUP-1", "12345", "Coffee", 2m, 4.25m, 90m, 80m, 70m),
                null,
                null));
        var viewModel = CreateViewModel(service.Object);

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.Null(viewModel.SelectedSupplier);
        Assert.Single(viewModel.Lines);
        Assert.True(viewModel.IsOcrSource);
        Assert.False(viewModel.CanStageInvoice);
        service.Verify(client => client.ExtractOcrAsync(
            OcrFilePath, null, null, It.IsAny<CancellationToken>()), Times.Once);
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ScanOcrFileAsync_WhenStagingDuplicateRifRejected_ResolvesExistingSupplier()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateOcrResult(
                new OcrExtractedLineDto("SUP-1", "12345", "Coffee", 2m, 4.25m, 90m, 80m, 70m),
                "J-777",
                "Duplicado"));
        service.Setup(client => client.CreateSupplierAsync(
                It.IsAny<CreateSupplierRequestDto>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("A supplier with this RIF/NIT already exists."));
        service.Setup(client => client.GetSuppliersAsync(
                "J-777",
                "Duplicado",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new SupplierSummaryDto(88, "J-777", "Duplicado", null) });
        StageSupplierInvoiceRequestDto? capturedStage = null;
        service.Setup(client => client.StageAsync(
                It.IsAny<StageSupplierInvoiceRequestDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<StageSupplierInvoiceRequestDto, CancellationToken>((request, _) => capturedStage = request)
            .ReturnsAsync(CreateInvoice(CreateLine(1)));
        var viewModel = CreateViewModel(service.Object);

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.Null(viewModel.SelectedSupplier);
        service.Verify(client => client.CreateSupplierAsync(
            It.IsAny<CreateSupplierRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);

        await viewModel.StageInvoiceCommand.ExecuteAsync(null);

        Assert.Equal(88, viewModel.SelectedSupplier?.Id);
        Assert.Contains(viewModel.Suppliers, supplier => supplier.Id == 88);
        Assert.NotNull(capturedStage);
        Assert.Equal(88, capturedStage!.SupplierId);
        Assert.Equal("J-777", capturedStage.SupplierRifOrNit);
        Assert.Equal("Duplicado", capturedStage.SupplierCommercialName);
        service.Verify(client => client.CreateSupplierAsync(
            It.IsAny<CreateSupplierRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
        service.Verify(client => client.GetSuppliersAsync(
            "J-777", "Duplicado", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ScanOcrFileAsync_ImageFile_ExposesImagePreviewPath()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrExtractionResultDto(Array.Empty<OcrExtractedLineDto>(), null, null, null));
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowWarning("Sin líneas OCR", It.IsAny<string>()));
        var viewModel = CreateViewModel(service.Object, dialog.Object);

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.True(viewModel.HasOcrImagePreview);
        Assert.Equal(OcrFilePath, viewModel.OcrImagePreviewPath);
        Assert.False(viewModel.ShowOcrImageUnavailableHint);
    }

    [Fact]
    public async Task ScanOcrFileAsync_WithZeroLines_KeepsPreviewAndStagesManualLine()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrExtractionResultDto(
                Array.Empty<OcrExtractedLineDto>(),
                "J-123",
                "Proveedor",
                "FAC-1"));
        StageSupplierInvoiceRequestDto? captured = null;
        var staged = CreateInvoice(CreateLine(1));
        service.Setup(client => client.StageAsync(
                It.IsAny<StageSupplierInvoiceRequestDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<StageSupplierInvoiceRequestDto, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(staged);
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowWarning("Sin líneas OCR", It.IsAny<string>()));
        var viewModel = CreateViewModel(service.Object, dialog.Object);
        viewModel.Suppliers.Add(new SupplierSummaryDto(7, "J-123", "Proveedor", null));

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.True(viewModel.IsOcrSource);
        Assert.Empty(viewModel.Lines);
        Assert.Null(viewModel.StagedInvoice);
        Assert.True(viewModel.CanAddManualLine);
        Assert.False(viewModel.CanStageInvoice);

        await viewModel.StageInvoiceCommand.ExecuteAsync(null);
        Assert.Null(captured);

        viewModel.AddManualLineCommand.Execute(null);
        var line = Assert.Single(viewModel.Lines);
        Assert.True(line.IsEditorEnabled);
        Assert.True(line.CanEditIdentifiers);
        Assert.True(viewModel.CanStageInvoice);

        line.EditName = "Harina P.A.N.";
        line.EditQuantityText = "3";
        line.EditUnitCostDocumentText = "4,50";
        line.EditSupplierCode = "POL-1";
        line.EditBarcode = "7591234567890";

        await viewModel.StageInvoiceCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.True(captured!.OcrSourced);
        Assert.Null(captured.ColumnMapping);
        Assert.Equal(7, captured.SupplierId);
        var sent = Assert.Single(captured.Lines);
        Assert.Equal("Harina P.A.N.", sent.Name);
        Assert.Equal(3m, sent.Quantity);
        Assert.Equal(4.50m, sent.UnitCostDocument);
        Assert.Equal("POL-1", sent.SupplierCode);
        Assert.Equal("7591234567890", sent.Barcode);
        Assert.NotNull(viewModel.StagedInvoice);
        Assert.False(viewModel.CanStageInvoice);
        Assert.False(viewModel.CanAddManualLine);
    }

    [Fact]
    public async Task ScanOcrFileAsync_WithIncompleteRows_ShowsWarningButAllowsManualCorrectionBeforeStage()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrExtractionResultDto(
                new[]
                {
                    new OcrExtractedLineDto("SUP-1", "12345", "Coffee", 2m, 4.25m, 90m, 80m, 70m),
                    new OcrExtractedLineDto(null, null, null, 1m, 1m, 0m, 0m, 0m)
                },
                null,
                null,
                null));
        StageSupplierInvoiceRequestDto? captured = null;
        service.Setup(client => client.StageAsync(
                It.IsAny<StageSupplierInvoiceRequestDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<StageSupplierInvoiceRequestDto, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(CreateInvoice(CreateLine(1)));
        var dialog = new Mock<IDialogService>();
        var viewModel = CreateViewModel(service.Object, dialog.Object);
        viewModel.SelectedSupplier = new SupplierSummaryDto(7, "J-123", "Proveedor", null);

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.True(viewModel.IsOcrSource);
        Assert.Equal(2, viewModel.Lines.Count);
        Assert.Null(viewModel.StagedInvoice);
        Assert.Equal(SupplierInvoiceViewModel.OcrMissingIdentifierMessage, viewModel.StatusMessage);
        dialog.Verify(
            d => d.ShowWarning("Filas OCR incompletas", SupplierInvoiceViewModel.OcrMissingIdentifierMessage),
            Times.Once);

        await viewModel.StageInvoiceCommand.ExecuteAsync(null);
        Assert.Null(captured);

        viewModel.Lines[1].EditName = "Sugar";
        await viewModel.StageInvoiceCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(2, captured!.Lines.Count);
        Assert.Equal("Sugar", captured.Lines[1].Name);
        dialog.Verify(
            d => d.ShowWarning("Filas OCR incompletas", SupplierInvoiceViewModel.OcrMissingIdentifierMessage),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ScanOcrFileAsync_WhenExtractionFails_KeepsLoadedFileForManualLines()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        service.Setup(client => client.ExtractOcrAsync(OcrFilePath, null, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("hub caído"));
        var dialog = new Mock<IDialogService>();
        var viewModel = CreateViewModel(service.Object, dialog.Object);

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.True(viewModel.IsOcrSource);
        Assert.Equal(OcrFilePath, viewModel.SelectedFilePath);
        Assert.Empty(viewModel.Lines);
        Assert.Null(viewModel.StagedInvoice);
        Assert.True(viewModel.CanAddManualLine);
        Assert.Contains("No se pudo leer", viewModel.StatusMessage);
        dialog.Verify(d => d.ShowError("Error al escanear la factura", It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task CreateProductCommand_WithEmptyBarcode_AllowsCreationWithFallbackSku()
    {
        var service = new Mock<ClientSupplierInvoiceService>(MockBehavior.Strict);
        var invoice = CreateInvoice(CreateLine(1, resolvedProductId: null, status: "New"));
        var refreshed = CreateInvoice(CreateLine(1));
        CreateInvoiceProductRequestDto? captured = null;
        service.Setup(client => client.CreateProductFromLineAsync(
                invoice.Id,
                1,
                It.IsAny<CreateInvoiceProductRequestDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, int, CreateInvoiceProductRequestDto, CancellationToken>((_, _, request, _) => captured = request)
            .ReturnsAsync(refreshed);
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowCreateInvoiceProductDialog(It.IsAny<CreateInvoiceProductDialogViewModel>()))
            .Callback<CreateInvoiceProductDialogViewModel>(dialogViewModel =>
            {
                dialogViewModel.Name = "Harina P.A.N. 1kg";
            })
            .Returns(true);
        var viewModel = CreateViewModel(service.Object, dialog.Object);
        viewModel.LoadStagedInvoice(invoice);

        await viewModel.CreateProductCommand.ExecuteAsync(Assert.Single(viewModel.Lines));

        Assert.NotNull(captured);
        Assert.True(string.IsNullOrEmpty(captured!.Barcode));
        Assert.Equal("Harina P.A.N. 1kg", captured.Name);
        Assert.True(Assert.Single(viewModel.Lines).CanApprove);
    }

    private static OcrExtractionResultDto CreateOcrResult(
        OcrExtractedLineDto line,
        string? detectedRif,
        string? detectedSupplierName) =>
        new(new[] { line }, detectedRif, detectedSupplierName, null);

    private static SupplierInvoiceViewModel CreateViewModel(
        ClientSupplierInvoiceService invoiceService,
        IDialogService? dialogService = null)
    {
        var userSession = new UserSession();
        userSession.SetUser(new UserDto { Id = 1, Name = "Manager", Role = UserRole.Manager });
        var exchangeRates = new Mock<IExchangeRateService>();
        exchangeRates.Setup(service => service.GetCurrentRateAsync()).ReturnsAsync((36.5m, (DateTime?)null));
        return new SupplierInvoiceViewModel(
            invoiceService,
            userSession,
            dialogService ?? Mock.Of<IDialogService>(),
            Mock.Of<IFilePickerDialog>(),
            exchangeRates.Object);
    }

    private static SupplierInvoiceDetailDto CreateInvoice(params SupplierInvoiceLineDto[] lines) =>
        new(42, 7, "Draft", CurrencyCodes.Usd, 1m, lines);

    private static SupplierInvoiceLineDto CreateLine(
        int id,
        int? resolvedProductId = 9,
        string status = "Update") => new(
            id,
            "SUP-1",
            "12345",
            "Coffee",
            2m,
            10m,
            10m,
            status,
            resolvedProductId,
            8m,
            20m,
            10m,
            5m,
            20m,
            10m,
            12m,
            11m,
            true,
            "Barcode",
            null,
            null,
            null);
}
