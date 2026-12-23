using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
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

public sealed class SupplierInvoicePreviewProductLinkTests
{
    private const string OcrFilePath = "C:\\facturas\\factura-escaneada.png";

    [Fact]
    public async Task ScanOcrFileAsync_AppliesPreviewMatches_ShowsLinkedProductOrCreateProduct()
    {
        var service = new FakeSupplierInvoiceService
        {
            OcrResult = new OcrExtractionResultDto(
                new[]
                {
                    new OcrExtractedLineDto(null, null, "Café", 2m, 10m, 90m, 80m, 70m),
                    new OcrExtractedLineDto(null, null, "Harina nueva", 1m, 5m, 85m, 75m, 65m),
                    new OcrExtractedLineDto(null, null, "Azúcar", 3m, 4m, 80m, 70m, 60m)
                },
                "J-12345678-9",
                "Proveedor Uno",
                null),
            PreviewMatches = new[]
            {
                new SupplierInvoiceLineMatchPreviewDto(0, 10, "Café Molido", "SKU-10", 8m, 5m, "Barcode", 32m, 26m, 6m),
                new SupplierInvoiceLineMatchPreviewDto(1, null, null, null, null, null, "None"),
                new SupplierInvoiceLineMatchPreviewDto(2, 12, "Azúcar Refinada", "SKU-12", 3.5m, 7m, "Fuzzy", 25m, 25m)
            }
        };
        var viewModel = CreateViewModel(service);
        viewModel.Suppliers.Add(new SupplierSummaryDto(5, "J-12345678-9", "Proveedor Uno", null));

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.Equal(3, viewModel.Lines.Count);
        Assert.Equal(5, service.LastPreviewRequest!.SupplierId);
        Assert.Equal(3, service.LastPreviewRequest.Lines.Count);

        var matched = viewModel.Lines[0];
        Assert.False(matched.CreateProduct);
        Assert.True(matched.ShowProductLink);
        Assert.Equal(10, matched.LinkedProductId);
        Assert.Equal("Café Molido", matched.LinkedProductName);
        Assert.Equal("SKU-10", matched.LinkedProductSku);
        Assert.Equal(8m, matched.OldCostPriceUSD);
        Assert.Contains("Café Molido", matched.LinkedProductSummary);
        Assert.Contains("SKU-10", matched.LinkedProductSummary);
        Assert.Contains("Stock", matched.LinkedProductSummary);
        Assert.Equal(32m, matched.MarginRetailOverride);
        Assert.Equal(26m, matched.MarginWholesaleOverride);
        Assert.Equal("32", matched.MarginRetailText);
        Assert.Equal("26", matched.MarginWholesaleText);
        Assert.Equal(6m, matched.ConversionFactor);
        Assert.False(matched.HasExplicitConversionFactor);

        var unmatched = viewModel.Lines[1];
        Assert.True(unmatched.CreateProduct);
        Assert.False(unmatched.ShowProductLink);
        Assert.Null(unmatched.LinkedProductId);

        var fuzzy = viewModel.Lines[2];
        Assert.False(fuzzy.CreateProduct);
        Assert.Equal(12, fuzzy.LinkedProductId);
        Assert.Equal("Fuzzy", fuzzy.LinkedProductMatchMethod);

        matched.CreateProduct = true;
        Assert.False(matched.ShowProductLink);
        matched.CreateProduct = false;
        Assert.True(matched.ShowProductLink);
    }

    [Fact]
    public async Task ScanOcrFileAsync_UnmatchedAndManualLines_DefaultMarginTo30Percent()
    {
        var service = new FakeSupplierInvoiceService
        {
            OcrResult = new OcrExtractionResultDto(
                new[]
                {
                    new OcrExtractedLineDto(null, null, "Producto sin match 1", 1m, 5m, 90m, 80m, 70m),
                    new OcrExtractedLineDto(null, null, "Producto sin match 2", 2m, 6m, 90m, 80m, 70m)
                },
                "J-12345678-9",
                "Proveedor Uno",
                null),
            PreviewMatches = new[]
            {
                new SupplierInvoiceLineMatchPreviewDto(0, null, null, null, null, null, "None"),
                new SupplierInvoiceLineMatchPreviewDto(1, null, null, null, null, null, "None")
            }
        };
        var viewModel = CreateViewModel(service);
        viewModel.Suppliers.Add(new SupplierSummaryDto(5, "J-12345678-9", "Proveedor Uno", null));

        await viewModel.ScanOcrFileAsync(OcrFilePath);
        viewModel.AddManualLineCommand.Execute(null);

        Assert.Equal(3, viewModel.Lines.Count);
        Assert.All(viewModel.Lines, line =>
        {
            Assert.Equal(30m, line.MarginRetailOverride);
            Assert.Equal(30m, line.MarginWholesaleOverride);
            Assert.Equal("30", line.MarginRetailText);
            Assert.Equal("30", line.MarginWholesaleText);
        });
    }

    [Fact]
    public async Task ScanOcrFileAsync_UsesConfiguredDefaultMargin_AndMatchedProductKeepsItsMargins()
    {
        var service = new FakeSupplierInvoiceService
        {
            OcrResult = new OcrExtractionResultDto(
                new[]
                {
                    new OcrExtractedLineDto(null, null, "Café", 1m, 8m, 90m, 80m, 70m),
                    new OcrExtractedLineDto(null, null, "Nuevo", 1m, 5m, 90m, 80m, 70m)
                },
                "J-12345678-9",
                "Proveedor Uno",
                null),
            PreviewMatches = new[]
            {
                new SupplierInvoiceLineMatchPreviewDto(0, 10, "Café Molido", "SKU-10", 8m, 5m, "Barcode", 32m, 26m),
                new SupplierInvoiceLineMatchPreviewDto(1, null, null, null, null, null, "None")
            }
        };
        var settings = new Mock<ISettingsService>();
        settings.Setup(item => item.GetPricingPoliciesAsync())
            .ReturnsAsync(new PricingPoliciesDto { DefaultProfitMarginPercent = 27.5m });
        var viewModel = CreateViewModel(service, settingsService: settings.Object);
        await viewModel.PricingPoliciesLoadTask;
        viewModel.Suppliers.Add(new SupplierSummaryDto(5, "J-12345678-9", "Proveedor Uno", null));

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.Equal(32m, viewModel.Lines[0].MarginRetailOverride);
        Assert.Equal(26m, viewModel.Lines[0].MarginWholesaleOverride);
        Assert.Equal(27.5m, viewModel.Lines[1].MarginRetailOverride);
        Assert.Equal(27.5m, viewModel.Lines[1].MarginWholesaleOverride);
        Assert.Equal("27.5", viewModel.Lines[1].MarginRetailText);
    }

    [Fact]
    public void VatCheckbox_MultipliesFinalCostBy116_ForDisplayStageAndConfirm()
    {
        var line = new SupplierInvoiceLineViewModel(
            CreateLine(101, "Café", resolvedProductId: 10, status: "Update", isApproved: true),
            CurrencyCodes.Usd,
            1m)
        {
            EditUnitCostDocument = 100m
        };

        Assert.False(line.HasVat);
        Assert.Equal(100m, line.UnitCostUSD);
        Assert.Equal(100m, line.ToStageLine().UnitCostDocument);
        Assert.Null(line.ToConfirmLine().UnitCostDocument);

        line.HasVat = true;

        Assert.Equal(116m, line.EffectiveUnitCostDocument);
        Assert.Equal(116m, line.UnitCostUSD);
        Assert.Equal(116m, line.ToStageLine().UnitCostDocument);
        Assert.Equal(116m, line.ToConfirmLine().UnitCostDocument);

        line.HasVat = false;

        Assert.Equal(100m, line.EffectiveUnitCostDocument);
        Assert.Equal(100m, line.UnitCostUSD);
        Assert.Equal(100m, line.ToStageLine().UnitCostDocument);
    }

    [Fact]
    public async Task VatMasterCheckbox_ChecksAndUnchecksAllPreviewLines_AndTracksPartialState()
    {
        var service = new FakeSupplierInvoiceService
        {
            OcrResult = new OcrExtractionResultDto(
                new[]
                {
                    new OcrExtractedLineDto(null, null, "Café", 1m, 100m, 90m, 80m, 70m),
                    new OcrExtractedLineDto(null, null, "Harina", 2m, 100m, 90m, 80m, 70m)
                },
                "J-12345678-9",
                "Proveedor Uno",
                null),
            PreviewMatches = new[]
            {
                new SupplierInvoiceLineMatchPreviewDto(0, 10, "Café Molido", "SKU-10", 8m, 5m, "Barcode", 20m, 20m),
                new SupplierInvoiceLineMatchPreviewDto(1, null, null, null, null, null, "None")
            }
        };
        var viewModel = CreateViewModel(service);
        viewModel.Suppliers.Add(new SupplierSummaryDto(5, "J-12345678-9", "Proveedor Uno", null));

        await viewModel.ScanOcrFileAsync(OcrFilePath);

        Assert.True(viewModel.HasVatLines);
        Assert.False(viewModel.AreAllLinesVat);
        Assert.All(viewModel.Lines, line => Assert.False(line.HasVat));

        viewModel.AreAllLinesVat = true;

        Assert.Equal(true, viewModel.AreAllLinesVat);
        Assert.All(viewModel.Lines, line => Assert.True(line.HasVat));
        Assert.All(viewModel.Lines, line => Assert.Equal(116m, Math.Round(line.UnitCostUSD, 4)));

        viewModel.Lines[0].HasVat = false;

        Assert.Null(viewModel.AreAllLinesVat);

        viewModel.AreAllLinesVat = false;

        Assert.Equal(false, viewModel.AreAllLinesVat);
        Assert.All(viewModel.Lines, line => Assert.False(line.HasVat));
    }

    [Fact]
    public async Task ChangeLinkedProductCommand_UsesSimplePickerAndAppliesProductFactor()
    {
        var service = new FakeSupplierInvoiceService
        {
            OcrResult = new OcrExtractionResultDto(
                new[] { new OcrExtractedLineDto(null, null, "Harina", 1m, 5m, 90m, 80m, 70m) },
                "J-12345678-9",
                "Proveedor Uno",
                null),
            PreviewMatches = new[]
            {
                new SupplierInvoiceLineMatchPreviewDto(0, null, null, null, null, null, "None")
            }
        };
        var selectedProduct = new ProductDto
        {
            Id = 77,
            Name = "Harina P.A.N. 1kg",
            SKU = "SKU-77",
            CostPriceUSD = 6.5m,
            StockQuantity = 12m,
            ProfitMarginRetail = 35m,
            ProfitMarginWholesale = 28m,
            HasWholesale = true
        };
        service.CatalogProducts = [selectedProduct];
        var dialog = new Mock<IDialogService>();
        dialog.Setup(serviceDialog => serviceDialog.ShowProductPickerDialog(It.IsAny<ProductPickerDialogViewModel>()))
            .Callback<ProductPickerDialogViewModel>(picker =>
            {
                picker.SelectedProducts.Clear();
                picker.SelectedProducts.Add(new ProductPickerSelection(77, "SKU-77", "Harina P.A.N. 1kg"));
            })
            .Returns(true);
        var viewModel = CreateViewModel(service, dialog.Object, productService: Mock.Of<IProductService>());
        viewModel.Suppliers.Add(new SupplierSummaryDto(5, "J-12345678-9", "Proveedor Uno", null));

        await viewModel.ScanOcrFileAsync(OcrFilePath);
        var line = Assert.Single(viewModel.Lines);
        Assert.True(line.CreateProduct);
        line.CreateProduct = false;
        line.ConversionFactorText = "4";
        service.PreviewMatches = new[]
        {
            new SupplierInvoiceLineMatchPreviewDto(0, 77, "Harina P.A.N. 1kg", "SKU-77", 6.5m, 12m, "Manual", 35m, 28m, 12m)
        };

        await viewModel.ChangeLinkedProductCommand.ExecuteAsync(line);

        Assert.False(line.CreateProduct);
        Assert.Equal(77, line.LinkedProductId);
        Assert.Equal("Harina P.A.N. 1kg", line.LinkedProductName);
        Assert.Equal("SKU-77", line.LinkedProductSku);
        Assert.Equal(6.5m, line.LinkedProductOldCostUsd);
        Assert.Equal(12m, line.LinkedProductOldStockQuantity);
        Assert.Equal("Manual", line.LinkedProductMatchMethod);
        Assert.True(line.ShowProductLink);
        Assert.Equal(35m, line.MarginRetailOverride);
        Assert.Equal(28m, line.MarginWholesaleOverride);
        Assert.Equal(12m, line.ConversionFactor);
        Assert.False(line.HasExplicitConversionFactor);
        dialog.Verify(
            serviceDialog => serviceDialog.ShowCreateInvoiceProductDialog(It.IsAny<CreateInvoiceProductDialogViewModel>()),
            Times.Never);
    }

    [Fact]
    public async Task ChangeLinkedProductCommand_WhenSelectedProductHasNoFactor_ResetsFactorToOne()
    {
        var service = new FakeSupplierInvoiceService
        {
            OcrResult = new OcrExtractionResultDto(
                new[] { new OcrExtractedLineDto(null, null, "Producto", 1m, 5m, 90m, 80m, 70m) },
                "J-12345678-9",
                "Proveedor Uno",
                null),
            PreviewMatches = new[]
            {
                new SupplierInvoiceLineMatchPreviewDto(0, 10, "Existente", "SKU-10", 5m, 1m, "Barcode", 20m, 20m, 6m)
            }
        };
        service.CatalogProducts = [new ProductDto { Id = 88, Name = "Nuevo destino", SKU = "SKU-88" }];
        var dialog = new Mock<IDialogService>();
        dialog.Setup(serviceDialog => serviceDialog.ShowProductPickerDialog(It.IsAny<ProductPickerDialogViewModel>()))
            .Callback<ProductPickerDialogViewModel>(picker =>
            {
                picker.SelectedProducts.Clear();
                picker.SelectedProducts.Add(new ProductPickerSelection(88, "SKU-88", "Nuevo destino"));
            })
            .Returns(true);
        var viewModel = CreateViewModel(service, dialog.Object, productService: Mock.Of<IProductService>());
        viewModel.Suppliers.Add(new SupplierSummaryDto(5, "J-12345678-9", "Proveedor Uno", null));

        await viewModel.ScanOcrFileAsync(OcrFilePath);
        var line = Assert.Single(viewModel.Lines);
        Assert.Equal(6m, line.ConversionFactor);
        service.PreviewMatches = new[]
        {
            new SupplierInvoiceLineMatchPreviewDto(0, 88, "Nuevo destino", "SKU-88", 0m, 0m, "Manual", 20m, 20m, null)
        };

        await viewModel.ChangeLinkedProductCommand.ExecuteAsync(line);

        Assert.Equal(88, line.LinkedProductId);
        Assert.Equal(1m, line.ConversionFactor);
        Assert.False(line.HasExplicitConversionFactor);
    }

    [Fact]
    public void ToStageLine_WhenUserEditsFactor_SendsExplicitFactor()
    {
        var line = new SupplierInvoiceLineViewModel(
            CreateLine(0, "Producto nuevo", resolvedProductId: null, status: "New", isApproved: false),
            CurrencyCodes.Usd,
            1m)
        {
            CreateProduct = true
        };

        var unedited = line.ToStageLine();
        Assert.Null(unedited.ConversionFactor);
        Assert.False(unedited.ExplicitConversionFactor);

        line.ConversionFactorText = "6";
        var edited = line.ToStageLine();
        Assert.Equal(6m, edited.ConversionFactor);
        Assert.True(edited.ExplicitConversionFactor);
    }

    [Fact]
    public async Task ConfirmInvoiceAsync_DirectFromPreview_StagesCreatesNewAndConfirmsApprovedLines()
    {
        var service = new FakeSupplierInvoiceService
        {
            OcrResult = new OcrExtractionResultDto(
                new[]
                {
                    new OcrExtractedLineDto(null, null, "Café", 2m, 10m, 90m, 80m, 70m),
                    new OcrExtractedLineDto(null, "7591234567890", "Harina nueva", 1m, 5m, 85m, 75m, 65m),
                    new OcrExtractedLineDto(null, null, "No aprobada", 1m, 2m, 80m, 70m, 60m)
                },
                "J-12345678-9",
                "Proveedor Uno",
                null),
            PreviewMatches = new[]
            {
                new SupplierInvoiceLineMatchPreviewDto(0, 10, "Café Molido", "SKU-10", 8m, 5m, "Barcode", 32m, 26m),
                new SupplierInvoiceLineMatchPreviewDto(1, null, null, null, null, null, "None"),
                new SupplierInvoiceLineMatchPreviewDto(2, 12, "Otro", "SKU-12", 2m, 3m, "Fuzzy", 20m, 20m)
            }
        };
        service.StageResult = request => CreateInvoice(
            "Draft",
            CreateLine(101, "Café", resolvedProductId: 10, status: "Update", isApproved: false),
            CreateLine(102, "Harina nueva", resolvedProductId: null, status: "New", isApproved: false));
        service.CreateProductResult = (_, _, _) => CreateInvoice(
            "Draft",
            CreateLine(101, "Café", resolvedProductId: 10, status: "Update", isApproved: false),
            CreateLine(102, "Harina nueva", resolvedProductId: 50, status: "Update", isApproved: false));
        service.ConfirmResult = (_, _) => CreateInvoice(
            "Applied",
            CreateLine(101, "Café", resolvedProductId: 10, status: "Update", isApproved: true),
            CreateLine(102, "Harina nueva", resolvedProductId: 50, status: "Update", isApproved: true));
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        var viewModel = CreateViewModel(service, dialog.Object);
        viewModel.Suppliers.Add(new SupplierSummaryDto(5, "J-12345678-9", "Proveedor Uno", null));

        await viewModel.ScanOcrFileAsync(OcrFilePath);
        viewModel.Lines[1].MarginRetailText = "40";
        viewModel.Lines[1].MarginWholesaleText = "35";
        viewModel.Lines[0].IsApproved = true;
        viewModel.Lines[1].IsApproved = true;
        Assert.True(viewModel.CanConfirmInvoice);

        await viewModel.ConfirmInvoiceAsync();

        var stageRequest = Assert.Single(service.StageRequests);
        Assert.True(stageRequest.OcrSourced);
        Assert.Equal(5, stageRequest.SupplierId);
        Assert.Equal(2, stageRequest.Lines.Count);
        Assert.Equal(10, stageRequest.Lines[0].LinkedProductId);
        Assert.False(stageRequest.Lines[0].CreateNewProduct);
        Assert.Null(stageRequest.Lines[1].LinkedProductId);
        Assert.True(stageRequest.Lines[1].CreateNewProduct);

        var createRequest = Assert.Single(service.CreateProductRequests);
        Assert.Equal(42, createRequest.InvoiceId);
        Assert.Equal(102, createRequest.LineId);
        Assert.Equal("Harina nueva", createRequest.Request.Name);
        Assert.Equal("7591234567890", createRequest.Request.Barcode);
        Assert.Equal(40m, createRequest.Request.ProfitMarginRetail);
        Assert.Equal(35m, createRequest.Request.ProfitMarginWholesale);

        var confirmRequest = Assert.Single(service.ConfirmRequests);
        Assert.Equal(42, confirmRequest.InvoiceId);
        Assert.Equal(new[] { 101, 102 }, confirmRequest.Request.Lines.Select(line => line.LineId).ToArray());
        Assert.All(confirmRequest.Request.Lines, line => Assert.True(line.IsApproved));
        Assert.Equal(32m, confirmRequest.Request.Lines[0].MarginRetailOverride);
        Assert.Equal(26m, confirmRequest.Request.Lines[0].MarginWholesaleOverride);
        Assert.Equal(40m, confirmRequest.Request.Lines[1].MarginRetailOverride);
        Assert.Equal(35m, confirmRequest.Request.Lines[1].MarginWholesaleOverride);
        Assert.Equal(CurrencyCodes.Usd, confirmRequest.Request.Currency);
        Assert.Equal(1m, confirmRequest.Request.AppliedRate);

        Assert.Equal("Applied", viewModel.StagedInvoice?.Status);
        Assert.False(viewModel.IsOcrSource);
        Assert.Equal("Factura #42 procesada correctamente.", viewModel.StatusMessage);
        dialog.Verify(d => d.ShowInfo("Factura procesada", viewModel.StatusMessage), Times.Once);
        dialog.Verify(d => d.ShowWarning(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task MarginText_AcceptsCommaDecimalAndMarksInvalidInputWithoutChangingValue()
    {
        var service = new FakeSupplierInvoiceService
        {
            OcrResult = new OcrExtractionResultDto(
                new[] { new OcrExtractedLineDto(null, null, "Café", 1m, 8m, 90m, 80m, 70m) },
                "J-12345678-9",
                "Proveedor Uno",
                null),
            PreviewMatches = new[]
            {
                new SupplierInvoiceLineMatchPreviewDto(0, 10, "Café Molido", "SKU-10", 8m, 5m, "Barcode", 30m, 25m)
            }
        };
        var viewModel = CreateViewModel(service);
        viewModel.Suppliers.Add(new SupplierSummaryDto(5, "J-12345678-9", "Proveedor Uno", null));

        await viewModel.ScanOcrFileAsync(OcrFilePath);
        var line = Assert.Single(viewModel.Lines);

        line.MarginRetailText = "32,5";
        line.MarginWholesaleText = "27.25";
        Assert.Equal(32.5m, line.MarginRetailOverride);
        Assert.Equal(27.25m, line.MarginWholesaleOverride);
        Assert.False(line.HasInvalidMarginRetailInput);
        Assert.False(line.HasInvalidMarginWholesaleInput);

        line.MarginRetailText = "-1";
        line.MarginWholesaleText = "abc";
        Assert.True(line.HasInvalidMarginRetailInput);
        Assert.True(line.HasInvalidMarginWholesaleInput);
        Assert.Equal(32.5m, line.MarginRetailOverride);
        Assert.Equal(27.25m, line.MarginWholesaleOverride);

        line.MarginRetailText = "40";
        line.MarginWholesaleText = "35";
        Assert.False(line.HasInvalidMarginRetailInput);
        Assert.False(line.HasInvalidMarginWholesaleInput);
        Assert.Equal(40m, line.MarginRetailOverride);
        Assert.Equal(35m, line.MarginWholesaleOverride);
    }

    [Fact]
    public async Task ConfirmInvoiceAsync_DirectFromPreview_BlocksUnlinkedNonCreateLine()
    {
        var service = new FakeSupplierInvoiceService
        {
            OcrResult = new OcrExtractionResultDto(
                new[] { new OcrExtractedLineDto(null, null, "Sin vínculo", 1m, 5m, 90m, 80m, 70m) },
                "J-12345678-9",
                "Proveedor Uno",
                null),
            PreviewMatches = new[]
            {
                new SupplierInvoiceLineMatchPreviewDto(0, null, null, null, null, null, "None")
            }
        };
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowWarning("Producto no vinculado", It.IsAny<string>()));
        var viewModel = CreateViewModel(service, dialog.Object);
        viewModel.Suppliers.Add(new SupplierSummaryDto(5, "J-12345678-9", "Proveedor Uno", null));

        await viewModel.ScanOcrFileAsync(OcrFilePath);
        var line = Assert.Single(viewModel.Lines);
        line.CreateProduct = false;
        line.IsApproved = true;

        await viewModel.ConfirmInvoiceAsync();

        Assert.Empty(service.StageRequests);
        Assert.Empty(service.CreateProductRequests);
        Assert.Empty(service.ConfirmRequests);
        dialog.Verify(d => d.ShowWarning("Producto no vinculado", It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task PreviewMatchesAsync_HttpClient_PostsToMatchPreviewAndParsesResponse()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHttpMessageHandler(request =>
        {
            captured = request;
            var payload = new[]
            {
                new SupplierInvoiceLineMatchPreviewDto(0, 10, "Café Molido", "SKU-10", 8m, 5m, "Barcode")
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(payload)
            };
        });
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://localhost:5001/") };
        var service = new SupplierInvoiceService(httpClient);
        var requestDto = new SupplierInvoiceMatchPreviewRequestDto(
            5,
            new[] { new StageLineDto(null, null, "Café", 1m, 8m) });

        var matches = await service.PreviewMatchesAsync(requestDto);

        var match = Assert.Single(matches);
        Assert.Equal(10, match.ProductId);
        Assert.NotNull(captured);
        Assert.Equal(HttpMethod.Post, captured!.Method);
        Assert.Equal("/api/supplier-invoices/match-preview", captured.RequestUri!.AbsolutePath);
    }

    private static SupplierInvoiceDetailDto CreateInvoice(string status, params SupplierInvoiceLineDto[] lines) =>
        new(42, 5, status, CurrencyCodes.Usd, 1m, lines);

    private static SupplierInvoiceLineDto CreateLine(
        int id,
        string name,
        int? resolvedProductId,
        string status,
        bool isApproved) => new(
        id,
        "SUP-1",
        "7591234567890",
        name,
        1m,
        5m,
        5m,
        status,
        resolvedProductId,
        4m,
        20m,
        10m,
        5m,
        20m,
        10m,
        6m,
        5.5m,
        isApproved,
        "Barcode",
        null,
        null,
        null);

    private static SupplierInvoiceViewModel CreateViewModel(
        ClientSupplierInvoiceService invoiceService,
        IDialogService? dialogService = null,
        ISettingsService? settingsService = null,
        IProductService? productService = null)
    {
        var userSession = new UserSession();
        userSession.SetUser(new UserDto { Id = 1, Name = "Manager", Role = UserRole.Manager });
        var exchangeRates = new Mock<IExchangeRateService>();
        exchangeRates.Setup(service => service.GetCurrentRateAsync()).ReturnsAsync((1m, (DateTime?)null));
        return new SupplierInvoiceViewModel(
            invoiceService,
            userSession,
            dialogService ?? Mock.Of<IDialogService>(),
            Mock.Of<IFilePickerDialog>(),
            exchangeRates.Object,
            settingsService,
            productService);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }

    private sealed class FakeSupplierInvoiceService : ClientSupplierInvoiceService, ISupplierInvoicePreviewMatcher
    {
        public OcrExtractionResultDto OcrResult { get; set; } =
            new(Array.Empty<OcrExtractedLineDto>(), null, null, null);

        public IReadOnlyList<SupplierInvoiceLineMatchPreviewDto> PreviewMatches { get; set; } =
            Array.Empty<SupplierInvoiceLineMatchPreviewDto>();

        public SupplierInvoiceMatchPreviewRequestDto? LastPreviewRequest { get; private set; }

        public Func<StageSupplierInvoiceRequestDto, SupplierInvoiceDetailDto> StageResult { get; set; } =
            _ => throw new InvalidOperationException("StageAsync not configured");

        public Func<int, int, CreateInvoiceProductRequestDto, SupplierInvoiceDetailDto> CreateProductResult { get; set; } =
            (_, _, _) => throw new InvalidOperationException("CreateProductFromLineAsync not configured");

        public Func<int, ConfirmSupplierInvoiceRequestDto, SupplierInvoiceDetailDto> ConfirmResult { get; set; } =
            (_, _) => throw new InvalidOperationException("ConfirmAsync not configured");

        public List<StageSupplierInvoiceRequestDto> StageRequests { get; } = [];

        public List<(int InvoiceId, int LineId, CreateInvoiceProductRequestDto Request)> CreateProductRequests { get; } = [];

        public List<(int InvoiceId, ConfirmSupplierInvoiceRequestDto Request)> ConfirmRequests { get; } = [];

        public IReadOnlyList<ProductDto> SearchResults { get; set; } = Array.Empty<ProductDto>();

        public IReadOnlyList<ProductDto> CatalogProducts { get; set; } = Array.Empty<ProductDto>();

        public Task<IReadOnlyList<ProductDto>> GetCatalogProductsByIdsAsync(
            IReadOnlyList<int> productIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProductDto>>(
                CatalogProducts.Where(product => productIds.Contains(product.Id)).ToArray());

        public Task<OcrExtractionResultDto> ExtractOcrAsync(
            string filePath,
            int? supplierId,
            SupplierColumnMappingDto? columnMapping,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(OcrResult);

        public Task<OcrExtractionResultDto> ExtractOcrAsync(
            string filePath,
            int? supplierId,
            SupplierColumnMappingDto? columnMapping,
            SupplierOcrTemplateDto? ocrTemplate,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(OcrResult);

        public async Task<IReadOnlyList<SupplierInvoiceLineMatchPreviewDto>> PreviewMatchesAsync(
            SupplierInvoiceMatchPreviewRequestDto request,
            CancellationToken cancellationToken = default)
        {
            LastPreviewRequest = request;
            await Task.CompletedTask;
            return PreviewMatches;
        }

        public Task<SupplierInvoiceDetailDto> StageAsync(
            StageSupplierInvoiceRequestDto request,
            CancellationToken cancellationToken = default)
        {
            StageRequests.Add(request);
            return Task.FromResult(StageResult(request));
        }

        public Task<SupplierInvoiceDetailDto> CreateProductFromLineAsync(
            int invoiceId,
            int lineId,
            CreateInvoiceProductRequestDto request,
            CancellationToken cancellationToken = default)
        {
            CreateProductRequests.Add((invoiceId, lineId, request));
            return Task.FromResult(CreateProductResult(invoiceId, lineId, request));
        }

        public Task<SupplierInvoiceDetailDto> ConfirmAsync(
            int invoiceId,
            ConfirmSupplierInvoiceRequestDto request,
            CancellationToken cancellationToken = default)
        {
            ConfirmRequests.Add((invoiceId, request));
            return Task.FromResult(ConfirmResult(invoiceId, request));
        }

        public Task<IReadOnlyList<ProductDto>> SearchCatalogProductsAsync(
            string? filter,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(SearchResults);

        public Task<SupplierInvoiceDetailDto?> GetInvoiceAsync(
            int invoiceId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<SupplierInvoiceDetailDto?>(null);

        public Task<List<string>> ReadHeadersAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new List<string>());

        public Task<List<StageLineDto>> ParseFileWithMappingAsync(
            string filePath,
            SupplierColumnMappingDto columnMapping,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new List<StageLineDto>());

        public Task<IReadOnlyList<SupplierSummaryDto>> GetSuppliersAsync(
            string? rifOrNit,
            string? commercialName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SupplierSummaryDto>>(Array.Empty<SupplierSummaryDto>());

        public Task<SupplierSummaryDto> CreateSupplierAsync(
            CreateSupplierRequestDto request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new SupplierSummaryDto(5, request.RifOrNit, request.CommercialName));

        public Task<SupplierInvoiceDetailDto> LinkProductToLineAsync(
            int invoiceId,
            int lineId,
            LinkInvoiceProductRequestDto request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateInvoice("Draft"));
    }
}
