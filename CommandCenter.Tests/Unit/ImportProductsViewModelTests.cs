using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class ImportProductsViewModelTests
{
    [Fact]
    public void KpiFilters_ChangeVisibleRows_WithoutMutatingPreviewCollection()
    {
        var viewModel = CreateViewModel();
        var valid = CreateProduct("SKU-001", "Producto válido", isValid: true);
        var invalid = CreateProduct("SKU-002", "Producto con error", isValid: false);
        viewModel.ImportedProducts = new ObservableCollection<ProductImportDto> { valid, invalid };

        Assert.Equal(2, viewModel.TotalCount);
        Assert.Equal(1, viewModel.ValidCount);
        Assert.Equal(1, viewModel.ErrorCount);
        Assert.Equal(2, viewModel.FilteredProducts.Count);

        viewModel.SetFilterValidCommand.Execute(null);

        Assert.Single(viewModel.FilteredProducts);
        Assert.Same(valid, viewModel.FilteredProducts[0]);
        Assert.Equal(2, viewModel.ImportedProducts.Count);

        viewModel.SetFilterErrorsCommand.Execute(null);

        Assert.Single(viewModel.FilteredProducts);
        Assert.Same(invalid, viewModel.FilteredProducts[0]);

        viewModel.SetFilterAllCommand.Execute(null);

        Assert.Equal(2, viewModel.FilteredProducts.Count);
    }

    [Fact]
    public void Search_FiltersBySkuOrName_AndKeepsCurrentKpiFilter()
    {
        var viewModel = CreateViewModel();
        viewModel.ImportedProducts = new ObservableCollection<ProductImportDto>
        {
            CreateProduct("7591001", "Arroz Primor", isValid: true),
            CreateProduct("7591002", "Café Molido", isValid: true),
            CreateProduct("7591003", "Arroz con error", isValid: false)
        };

        viewModel.SearchQuery = "arroz";

        Assert.Equal(2, viewModel.FilteredProducts.Count);

        viewModel.SearchQuery = "7591002";

        Assert.Single(viewModel.FilteredProducts);
        Assert.Equal("7591002", viewModel.FilteredProducts[0].SKU);

        viewModel.SetFilterValidCommand.Execute(null);
        viewModel.SearchQuery = "arroz";

        Assert.Single(viewModel.FilteredProducts);
        Assert.True(viewModel.FilteredProducts[0].IsValid);
    }

    [Fact]
    public void ClearData_ResetsPreviewFiltersAndActiveFile()
    {
        var viewModel = CreateViewModel();
        viewModel.ImportedProducts = new ObservableCollection<ProductImportDto>
        {
            CreateProduct("SKU-001", "Producto", isValid: true)
        };
        viewModel.ActiveFileName = "productos.csv";
        viewModel.ActiveFilePath = @"C:\imports\productos.csv";
        viewModel.SearchQuery = "producto";
        viewModel.SelectedFilter = ImportFilterMode.Valid;

        viewModel.ClearDataCommand.Execute(null);

        Assert.Empty(viewModel.ImportedProducts);
        Assert.Empty(viewModel.FilteredProducts);
        Assert.False(viewModel.HasFileData);
        Assert.False(viewModel.HasActiveFile);
        Assert.Equal(string.Empty, viewModel.ActiveFileName);
        Assert.Equal(string.Empty, viewModel.ActiveFilePath);
        Assert.Equal(string.Empty, viewModel.SearchQuery);
        Assert.Equal(ImportFilterMode.All, viewModel.SelectedFilter);
        Assert.False(viewModel.IsImportCompleted);
    }

    [Fact]
    public void MergeToggle_UpdatesTheHumanReadableState()
    {
        var viewModel = CreateViewModel();

        Assert.False(viewModel.OverwriteMerge);
        Assert.Equal("Omitir SKUs existentes", viewModel.MergeStatusText);

        viewModel.OverwriteMerge = true;

        Assert.Equal("Actualizará productos con SKU coincidente", viewModel.MergeStatusText);
        Assert.Contains("SKU", viewModel.MergeTooltip);
    }

    [Fact]
    public void CanCommit_RequiresAtLeastOneValidRowAndCatalogPermission()
    {
        var viewModel = CreateViewModel();
        var invalid = CreateProduct("SKU-001", "Producto con error", isValid: false);

        viewModel.ImportedProducts = new ObservableCollection<ProductImportDto> { invalid };

        Assert.False(viewModel.CanCommit);
        Assert.Equal("Guardar en Base de Datos", viewModel.SaveButtonText);

        viewModel.ImportedProducts.Add(CreateProduct("SKU-002", "Producto válido", isValid: true));

        Assert.True(viewModel.CanCommit);
        Assert.Equal("Guardar en Base de Datos (1)", viewModel.SaveButtonText);

        var cashierViewModel = CreateViewModel(UserRole.Cashier);
        cashierViewModel.ImportedProducts = new ObservableCollection<ProductImportDto>
        {
            CreateProduct("SKU-003", "Producto válido", isValid: true)
        };

        Assert.False(cashierViewModel.CanMutateCatalog);
        Assert.False(cashierViewModel.CanCommit);
    }

    [Fact]
    public void Stepper_TracksLoadPreviewAndReadyToSaveStates()
    {
        var viewModel = CreateViewModel();

        Assert.True(viewModel.IsStep1Active);
        Assert.False(viewModel.IsStep2Active);
        Assert.False(viewModel.IsStep3Active);

        viewModel.ImportedProducts = new ObservableCollection<ProductImportDto>
        {
            CreateProduct("SKU-001", "Producto con error", isValid: false)
        };

        Assert.True(viewModel.IsStep1Complete);
        Assert.True(viewModel.IsStep2Active);
        Assert.False(viewModel.IsStep3Active);

        viewModel.ImportedProducts.Add(CreateProduct("SKU-002", "Producto válido", isValid: true));

        Assert.True(viewModel.IsStep2Active);
        Assert.False(viewModel.IsStep3Active);

        viewModel.ImportedProducts.RemoveAt(0);

        Assert.True(viewModel.IsStep2Complete);
        Assert.True(viewModel.IsStep3Active);

        viewModel.IsImportCompleted = true;

        Assert.True(viewModel.IsStep3Complete);
        Assert.False(viewModel.IsStep3Active);
    }

    [Fact]
    public void SelectedInvalidRow_ExposesErrorStripValues()
    {
        var viewModel = CreateViewModel();
        var invalid = CreateProduct("SKU-009", "Producto roto", isValid: false);
        invalid.ErrorMessage = "El SKU contiene caracteres no permitidos.";

        viewModel.SelectedProduct = invalid;

        Assert.True(viewModel.HasSelectedError);
        Assert.Equal("SKU-009", viewModel.SelectedErrorSku);
        Assert.Equal("El SKU contiene caracteres no permitidos.", viewModel.SelectedErrorDetail);

        viewModel.SelectedProduct = CreateProduct("SKU-010", "Producto válido", isValid: true);

        Assert.False(viewModel.HasSelectedError);
        Assert.Equal(string.Empty, viewModel.SelectedErrorDetail);
    }

    [Fact]
    public void ImportStatusText_ReflectsErrorsAndReadyState()
    {
        var viewModel = CreateViewModel();
        viewModel.ImportedProducts = new ObservableCollection<ProductImportDto>
        {
            CreateProduct("SKU-001", "Producto con error", isValid: false)
        };

        Assert.Contains("1 filas con errores", viewModel.ImportStatusText);

        viewModel.ImportedProducts.Add(CreateProduct("SKU-002", "Producto válido", isValid: true));

        Assert.Contains("1 filas con errores", viewModel.ImportStatusText);

        viewModel.ImportedProducts.RemoveAt(0);

        Assert.Contains("1 productos válidos", viewModel.ImportStatusText);
    }

    [Fact]
    public async Task ProcessPriceListFileAsync_LoadsPreviewAndCounts()
    {
        var service = new StubProductImportService
        {
            PriceListPreviewResult = CreatePriceListPreview(
                "DROMEGA.xlsx",
                CreatePriceListRow(1, "011264", "733739001054", "5-HTP CAP X 60 NOW", 20.96m,
                    productId: 5, productName: "5-HTP", currentPriceUsd: 10m, selectedPriceUsd: 20.96m,
                    matchMethod: "Sku"),
                CreatePriceListRow(2, "012062", null, "ACEITE DE COCO", 1.99m,
                    matchMethod: "Create", selectedPriceUsd: 1.99m, willCreateProduct: true),
                CreatePriceListRow(3, "KEEP", null, "PRODUCTO CARO", 10m,
                    productId: 6, productName: "CARO", currentPriceUsd: 30m, selectedPriceUsd: 30m,
                    matchMethod: "Sku", skipReason: "El precio actual es mayor; no se baja."))
        };
        var dialog = new StubDialogService();
        var viewModel = CreateViewModel(importService: service, dialogService: dialog);

        Assert.True(viewModel.CreateMissingProducts);

        await viewModel.ProcessPriceListFileAsync(@"C:\imports\DROMEGA.xlsx");

        var call = Assert.Single(service.PriceListPreviewCalls);
        Assert.Equal(@"C:\imports\DROMEGA.xlsx", call.FilePath);
        Assert.True(call.CreateMissingProducts);
        Assert.True(viewModel.HasPriceListPreview);
        Assert.Equal(3, viewModel.PriceListRows.Count);
        Assert.Equal("DROMEGA.xlsx", viewModel.PriceListFileName);
        Assert.Contains("2 con producto", viewModel.PriceListStatus);
        Assert.Contains("1 se crearán", viewModel.PriceListStatus);
        Assert.Contains("0 sin coincidencia", viewModel.PriceListStatus);
        Assert.Contains("2 para aplicar", viewModel.PriceListStatus);
        Assert.True(viewModel.CanApplyPriceList);
        Assert.False(viewModel.IsBusy);
        Assert.Equal(string.Empty, viewModel.PriceListError);
        Assert.False(dialog.ShowErrorCalled);
    }

    [Fact]
    public async Task SelectPriceListFile_WhenXls_ShowsErrorAndDoesNotPreview()
    {
        var service = new StubProductImportService();
        var dialog = new StubDialogService();
        var picker = new StubFilePicker { FilePathToReturn = @"C:\imports\lista.xls" };
        var viewModel = CreateViewModel(importService: service, dialogService: dialog, filePicker: picker);

        await viewModel.SelectPriceListFileCommand.ExecuteAsync(null);

        Assert.Empty(service.PriceListPreviewCalls);
        Assert.True(dialog.ShowErrorCalled);
        Assert.Contains("xls", viewModel.PriceListError);
        Assert.Contains("xlsx", viewModel.PriceListError);
        Assert.False(viewModel.HasPriceListPreview);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task SelectPriceListFile_WhenValidFile_PreviewsWithDefaultCreateMissing()
    {
        var service = new StubProductImportService
        {
            PriceListPreviewResult = CreatePriceListPreview("DROMEGA.xlsx")
        };
        var picker = new StubFilePicker { FilePathToReturn = @"C:\imports\DROMEGA.xlsx" };
        var viewModel = CreateViewModel(importService: service, filePicker: picker);

        await viewModel.SelectPriceListFileCommand.ExecuteAsync(null);

        Assert.Equal("Seleccionar Lista de Precios de Proveedor", picker.LastTitle);
        Assert.Contains("*.xlsx;*.csv", picker.LastFilter);
        var call = Assert.Single(service.PriceListPreviewCalls);
        Assert.Equal(@"C:\imports\DROMEGA.xlsx", call.FilePath);
        Assert.True(call.CreateMissingProducts);
        Assert.True(viewModel.HasPriceListPreview);
    }

    [Fact]
    public async Task ApplyPriceListCommand_BuildsExistingAndCreateItems_AndSendsCatalogUpdated()
    {
        var existingRow = CreatePriceListRow(1, "011264", null, "5-HTP CAP X 60 NOW", 20.96m,
            productId: 5, productName: "5-HTP", currentPriceUsd: 10m, selectedPriceUsd: 20.96m,
            matchMethod: "Sku");
        var createRow = CreatePriceListRow(2, "012062", "7594001450054", "ACEITE DE COCO X 30 ML", 1.99m,
            matchMethod: "Create", selectedPriceUsd: 1.99m, willCreateProduct: true);
        var skippedRow = CreatePriceListRow(3, "KEEP", null, "PRODUCTO CARO", 10m,
            productId: 6, productName: "CARO", currentPriceUsd: 30m, selectedPriceUsd: 30m,
            matchMethod: "Sku", skipReason: "El precio actual es mayor; no se baja.");
        var service = new StubProductImportService
        {
            PriceListPreviewResult = CreatePriceListPreview("DROMEGA.xlsx", existingRow, createRow, skippedRow)
        };
        var dialog = new StubDialogService();
        var viewModel = CreateViewModel(importService: service, dialogService: dialog);
        await viewModel.ProcessPriceListFileAsync(@"C:\imports\DROMEGA.xlsx");
        service.PriceListApplyResult = new PriceListApplyResultDto(
            Guid.NewGuid(),
            false,
            AppliedCount: 2,
            SkippedCount: 0,
            Rows: Array.Empty<PriceListAppliedRowDto>(),
            CreatedCount: 1);

        using var listener = new CatalogUpdatedListener();
        await viewModel.ApplyPriceListCommand.ExecuteAsync(null);

        var request = Assert.Single(service.PriceListApplyCalls);
        Assert.NotEqual(Guid.Empty, request.BatchId);
        Assert.Equal("DROMEGA.xlsx", request.FileName);
        Assert.Equal("HASH-DROMEGA.xlsx", request.FileHash);
        Assert.Equal(1m, request.AppliedRate);
        Assert.Equal("USD", request.SourceCurrency);
        Assert.Equal(2, request.Items.Count);

        var existingItem = request.Items.Single(item => item.ProductId == 5);
        Assert.Equal(20.96m, existingItem.PriceUsd);
        Assert.False(existingItem.CreateIfMissing);

        var createItem = request.Items.Single(item => item.CreateIfMissing);
        Assert.Equal(0, createItem.ProductId);
        Assert.Equal(1.99m, createItem.PriceUsd);
        Assert.Equal("7594001450054", createItem.Barcode);
        Assert.Equal("012062", createItem.Code);
        Assert.Equal("ACEITE DE COCO X 30 ML", createItem.Name);

        Assert.NotNull(viewModel.PriceListResult);
        Assert.Equal(1, viewModel.PriceListResult!.CreatedCount);
        Assert.Contains("2", viewModel.PriceListStatus);
        Assert.Contains("1", viewModel.PriceListStatus);
        Assert.Contains("creados", viewModel.PriceListStatus);
        Assert.Equal(1, listener.Received);
        Assert.True(dialog.ShowInfoCalled);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task CreateMissingProducts_Disabled_ExcludesCreateItemsAndRePreviews()
    {
        var existingRow = CreatePriceListRow(1, "011264", null, "5-HTP", 20.96m,
            productId: 5, productName: "5-HTP", currentPriceUsd: 10m, selectedPriceUsd: 20.96m,
            matchMethod: "Sku");
        var service = new StubProductImportService
        {
            PriceListPreviewHandler = (_, createMissing) => CreatePriceListPreview(
                "LLANOS.xlsx",
                existingRow,
                CreatePriceListRow(2, "PHS260", null, "ACEITE CHICCO", 3m,
                    matchMethod: createMissing ? "Create" : "None",
                    selectedPriceUsd: createMissing ? 3m : (decimal?)null,
                    skipReason: createMissing ? null : "Sin producto para el código o código de barras.",
                    willCreateProduct: createMissing))
        };
        var viewModel = CreateViewModel(importService: service);
        await viewModel.ProcessPriceListFileAsync(@"C:\imports\LLANOS.xlsx");

        viewModel.CreateMissingProducts = false;

        Assert.Equal(2, service.PriceListPreviewCalls.Count);
        Assert.True(service.PriceListPreviewCalls[0].CreateMissingProducts);
        Assert.False(service.PriceListPreviewCalls[1].CreateMissingProducts);
        var updatedCreateRow = viewModel.PriceListRows.Single(row => row.Code == "PHS260");
        Assert.False(updatedCreateRow.WillCreateProduct);
        Assert.NotNull(updatedCreateRow.SkipReason);

        await viewModel.ApplyPriceListCommand.ExecuteAsync(null);

        var request = Assert.Single(service.PriceListApplyCalls);
        var item = Assert.Single(request.Items);
        Assert.Equal(5, item.ProductId);
        Assert.Equal(20.96m, item.PriceUsd);
        Assert.False(item.CreateIfMissing);
        Assert.Equal(2, service.PriceListPreviewCalls.Count);
    }

    [Fact]
    public async Task ApplyPriceListCommand_WhenCreateMissingProductsFalse_SkipsCreateRowsEvenIfPreviewFlagsThem()
    {
        var service = new StubProductImportService
        {
            PriceListPreviewResult = CreatePriceListPreview(
                "LLANOS.xlsx",
                CreatePriceListRow(1, "011264", null, "5-HTP", 20.96m,
                    productId: 5, productName: "5-HTP", currentPriceUsd: 10m, selectedPriceUsd: 20.96m,
                    matchMethod: "Sku"),
                CreatePriceListRow(2, "PHS260", null, "ACEITE CHICCO", 3m,
                    matchMethod: "Create", selectedPriceUsd: 3m, willCreateProduct: true))
        };
        var viewModel = CreateViewModel(importService: service);
        viewModel.CreateMissingProducts = false;
        await viewModel.ProcessPriceListFileAsync(@"C:\imports\LLANOS.xlsx");

        await viewModel.ApplyPriceListCommand.ExecuteAsync(null);

        var request = Assert.Single(service.PriceListApplyCalls);
        var item = Assert.Single(request.Items);
        Assert.Equal(5, item.ProductId);
        Assert.False(item.CreateIfMissing);
    }

    [Fact]
    public async Task ApplyPriceListCommand_WhenNoApplicableRows_ShowsInfoAndDoesNotApply()
    {
        var service = new StubProductImportService
        {
            PriceListPreviewResult = CreatePriceListPreview(
                "DROMEGA.xlsx",
                CreatePriceListRow(1, "KEEP", null, "CARO", 10m,
                    productId: 5, productName: "CARO", currentPriceUsd: 30m, selectedPriceUsd: 30m,
                    matchMethod: "Sku", skipReason: "El precio actual es mayor; no se baja."))
        };
        var dialog = new StubDialogService();
        var viewModel = CreateViewModel(importService: service, dialogService: dialog);
        await viewModel.ProcessPriceListFileAsync(@"C:\imports\DROMEGA.xlsx");

        await viewModel.ApplyPriceListCommand.ExecuteAsync(null);

        Assert.Empty(service.PriceListApplyCalls);
        Assert.True(dialog.ShowInfoCalled);
        Assert.Contains("Nada que aplicar", viewModel.PriceListStatus);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task ProcessPriceListFileAsync_WhenPreviewFails_ShowsErrorAndResetsBusy()
    {
        var service = new StubProductImportService
        {
            PreviewPriceListException = new HttpRequestException("404 (Not Found)")
        };
        var dialog = new StubDialogService();
        var viewModel = CreateViewModel(importService: service, dialogService: dialog);

        await viewModel.ProcessPriceListFileAsync(@"C:\imports\DROMEGA.xlsx");

        Assert.False(viewModel.IsBusy);
        Assert.False(viewModel.IsProgressIndeterminate);
        Assert.True(dialog.ShowErrorCalled);
        Assert.Contains("404", viewModel.PriceListError);
        Assert.False(viewModel.HasPriceListPreview);
        Assert.Empty(viewModel.PriceListRows);
        Assert.False(viewModel.CanApplyPriceList);
    }

    [Fact]
    public async Task ApplyPriceListCommand_WhenApplyFails_ShowsErrorAndResetsBusy()
    {
        var service = new StubProductImportService
        {
            PriceListPreviewResult = CreatePriceListPreview(
                "DROMEGA.xlsx",
                CreatePriceListRow(1, "011264", null, "5-HTP", 20.96m,
                    productId: 5, productName: "5-HTP", currentPriceUsd: 10m, selectedPriceUsd: 20.96m,
                    matchMethod: "Sku"))
        };
        var dialog = new StubDialogService();
        var viewModel = CreateViewModel(importService: service, dialogService: dialog);
        await viewModel.ProcessPriceListFileAsync(@"C:\imports\DROMEGA.xlsx");
        service.ApplyPriceListException = new HttpRequestException("409 (Conflict)");

        using var listener = new CatalogUpdatedListener();
        await viewModel.ApplyPriceListCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsBusy);
        Assert.False(viewModel.IsProgressIndeterminate);
        Assert.True(dialog.ShowErrorCalled);
        Assert.Contains("409", viewModel.PriceListError);
        Assert.Null(viewModel.PriceListResult);
        Assert.Equal(0, listener.Received);
    }

    [Fact]
    public async Task ClearPriceListCommand_ResetsStateAndStopsRefresh()
    {
        var service = new StubProductImportService
        {
            PriceListPreviewResult = CreatePriceListPreview(
                "DROMEGA.xlsx",
                CreatePriceListRow(1, "011264", null, "5-HTP", 20.96m,
                    productId: 5, productName: "5-HTP", currentPriceUsd: 10m, selectedPriceUsd: 20.96m,
                    matchMethod: "Sku"))
        };
        var viewModel = CreateViewModel(importService: service);
        await viewModel.ProcessPriceListFileAsync(@"C:\imports\DROMEGA.xlsx");
        viewModel.PriceListStatus = "Lista aplicada";

        viewModel.ClearPriceListCommand.Execute(null);

        Assert.False(viewModel.HasPriceListPreview);
        Assert.Null(viewModel.PriceListPreview);
        Assert.Empty(viewModel.PriceListRows);
        Assert.Equal(string.Empty, viewModel.PriceListFileName);
        Assert.Equal(string.Empty, viewModel.PriceListError);
        Assert.Null(viewModel.PriceListResult);
        Assert.False(viewModel.CanApplyPriceList);
        Assert.NotEqual("Lista aplicada", viewModel.PriceListStatus);

        viewModel.CreateMissingProducts = false;

        Assert.Single(service.PriceListPreviewCalls);
    }

    [Fact]
    public async Task ProductImportService_PreviewPriceListAsync_PostsMultipartWithAutoCreateAndSupplier()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"price-list-{Guid.NewGuid():N}.xlsx");
        await File.WriteAllBytesAsync(tempFile, new byte[] { 1, 2, 3 });
        try
        {
            const string previewJson = """
                {"fileName":"lista.xlsx","fileHash":"HASH","sheetName":"Hoja1","headerRowNumber":1,"headers":["CODIGO","PRECIO"],"codeColumn":"CODIGO","nameColumn":null,"barcodeColumn":null,"priceColumn":"PRECIO","sourceCurrency":"USD","appliedRate":1,"totalRows":1,"validRows":1,"matchedRows":0,"unmatchedRows":1,"willCreateRows":1,"rows":[{"rowNumber":1,"code":"011264","barcode":"733739001054","name":"5-HTP","sourcePrice":20.96,"sourceCurrency":"USD","priceUsd":20.96,"productId":null,"productSku":null,"productName":null,"matchMethod":"Create","currentPriceUsd":null,"selectedPriceUsd":20.96,"marginPct":null,"skipReason":null,"willCreateProduct":true}],"warnings":[]}
                """;
            var handler = new RecordingHttpMessageHandler(_ => previewJson);
            using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/") };
            var service = new ProductImportService(client);

            var preview = await service.PreviewPriceListAsync(tempFile, createMissingProducts: true, supplierId: 9);

            var request = Assert.Single(handler.Requests);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/price-lists/preview", request.RequestUri!.AbsolutePath);
            Assert.IsType<MultipartFormDataContent>(request.Content);
            Assert.Equal("true", handler.FormFields["autoCreateMissing"]);
            Assert.Equal("9", handler.FormFields["supplierId"]);
            var file = Assert.Single(handler.FormFiles);
            Assert.Contains("price-list-", file.FileName);
            Assert.Equal(3, file.Length);
            Assert.Equal(1, preview.WillCreateRows);
            Assert.True(Assert.Single(preview.Rows).WillCreateProduct);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public async Task ProductImportService_ApplyPriceListAsync_PostsJsonWithCreateFieldsAndReadsCreatedCount()
    {
        const string resultJson = """
            {"batchId":"019d5e2e-0000-7000-8000-000000000001","replayed":false,"appliedCount":2,"skippedCount":0,"createdCount":1,"rows":[{"productId":10,"sku":"733739001054","name":"5-HTP","previousPriceUsd":0,"appliedPriceUsd":20.96,"versionSyncId":null,"versionNumber":1,"skipReason":null,"created":true}]}
            """;
        var handler = new RecordingHttpMessageHandler(_ => resultJson);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/") };
        var service = new ProductImportService(client);
        var requestDto = new PriceListApplyRequestDto(
            Guid.NewGuid(),
            new[] { new PriceListApplyItemDto(0, 20.96m, "733739001054", "011264", "5-HTP", true) },
            "DROMEGA.xlsx",
            "HASH",
            null,
            1m,
            "USD");

        var result = await service.ApplyPriceListAsync(requestDto);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/price-lists/apply", request.RequestUri!.AbsolutePath);
        Assert.Contains("\"createIfMissing\":true", handler.Body);
        Assert.Contains("\"barcode\":\"733739001054\"", handler.Body);
        Assert.Contains("\"productId\":0", handler.Body);
        Assert.Equal(1, result.CreatedCount);
        Assert.True(Assert.Single(result.Rows).Created);
    }

    private static PriceListPreviewDto CreatePriceListPreview(string fileName, params PriceListRowDto[] rows)
    {
        var matched = rows.Count(row => row.ProductId is > 0);
        var unmatched = rows.Length - matched;
        var willCreate = rows.Count(row => row.WillCreateProduct);
        return new PriceListPreviewDto(
            fileName,
            $"HASH-{fileName}",
            "Hoja1",
            1,
            new[] { "CODIGO", "DESCRIPCION", "PRECIO" },
            "CODIGO",
            "DESCRIPCION",
            null,
            "PRECIO",
            "USD",
            1m,
            rows.Length,
            rows.Length,
            matched,
            unmatched,
            rows,
            Array.Empty<string>(),
            willCreate);
    }

    private static PriceListRowDto CreatePriceListRow(
        int rowNumber,
        string? code,
        string? barcode,
        string? name,
        decimal priceUsd,
        int? productId = null,
        string? productName = null,
        decimal? currentPriceUsd = null,
        decimal? selectedPriceUsd = null,
        string matchMethod = "None",
        string? skipReason = null,
        bool willCreateProduct = false)
        => new(
            rowNumber,
            code,
            barcode,
            name,
            priceUsd,
            "USD",
            priceUsd,
            productId,
            productId.HasValue ? $"SKU-{productId}" : null,
            productName,
            matchMethod,
            currentPriceUsd,
            selectedPriceUsd ?? priceUsd,
            null,
            skipReason,
            willCreateProduct);

    private static ImportProductsViewModel CreateViewModel(
        UserRole role = UserRole.Admin,
        IProductImportService? importService = null,
        IDialogService? dialogService = null,
        IFilePickerDialog? filePicker = null)
    {
        var session = new UserSession
        {
            CurrentUser = new UserDto
            {
                Cedula = "V-12345678",
                Name = "Test User",
                Role = role,
                IsActive = true
            }
        };

        return new ImportProductsViewModel(
            importService ?? new StubProductImportService(),
            new StubExchangeRateService(),
            session,
            dialogService ?? new StubDialogService(),
            filePicker);
    }

    private static ProductImportDto CreateProduct(string sku, string name, bool isValid) => new()
    {
        SKU = sku,
        Name = name,
        IsValid = isValid,
        CostPriceUSD = 1.25m,
        ProfitMarginRetail = 30m,
        PriceRetailUSD = 1.63m,
        StockQuantity = 10m
    };

    private sealed class StubProductImportService : IProductImportService
    {
        public Func<string, bool, PriceListPreviewDto>? PriceListPreviewHandler { get; set; }
        public PriceListPreviewDto? PriceListPreviewResult { get; set; }
        public Func<PriceListApplyRequestDto, PriceListApplyResultDto>? PriceListApplyHandler { get; set; }
        public PriceListApplyResultDto? PriceListApplyResult { get; set; }
        public Exception? PreviewPriceListException { get; set; }
        public Exception? ApplyPriceListException { get; set; }
        public List<(string FilePath, bool CreateMissingProducts)> PriceListPreviewCalls { get; } = new();
        public List<PriceListApplyRequestDto> PriceListApplyCalls { get; } = new();

        public Task<string> GenerateTemplateAsync(string destinationPath) => Task.FromResult(destinationPath);

        public Task<List<string>> ReadHeadersAsync(string filePath) => Task.FromResult(new List<string> { "SKU", "Nombre" });

        public Task<List<ProductImportDto>> ParseFileWithMappingAsync(
            string filePath,
            Dictionary<string, string> columnMapping,
            decimal currentExchangeRate) => Task.FromResult(new List<ProductImportDto>());

        public Task<(int added, int updated)> CommitImportAsync(
            IEnumerable<ProductImportDto> products,
            bool overwriteMerge) => Task.FromResult((0, 0));

        public Task<string> ExportProductsToFileAsync(
            string destinationPath,
            bool activeOnly = true,
            string? filter = null) => Task.FromResult(destinationPath);

        public Task<PriceListPreviewDto> PreviewPriceListAsync(
            string filePath,
            bool createMissingProducts,
            int? supplierId = null)
        {
            PriceListPreviewCalls.Add((filePath, createMissingProducts));
            if (PreviewPriceListException is not null)
            {
                throw PreviewPriceListException;
            }

            var result = PriceListPreviewHandler is not null
                ? PriceListPreviewHandler(filePath, createMissingProducts)
                : PriceListPreviewResult ?? CreatePriceListPreview(Path.GetFileName(filePath));
            return Task.FromResult(result);
        }

        public Task<PriceListApplyResultDto> ApplyPriceListAsync(PriceListApplyRequestDto request)
        {
            PriceListApplyCalls.Add(request);
            if (ApplyPriceListException is not null)
            {
                throw ApplyPriceListException;
            }

            var result = PriceListApplyHandler is not null
                ? PriceListApplyHandler(request)
                : PriceListApplyResult ?? new PriceListApplyResultDto(
                    request.BatchId,
                    false,
                    0,
                    0,
                    Array.Empty<PriceListAppliedRowDto>());
            return Task.FromResult(result);
        }
    }

    private sealed class StubExchangeRateService : IExchangeRateService
    {
        public decimal CurrentRate { get; set; } = 36.5m;
        public DateTime? LastUpdated => DateTime.UtcNow;
        public bool IsRateOutdated => false;

        public Task<(decimal Rate, DateTime? LastUpdated)> GetCurrentRateAsync() =>
            Task.FromResult((CurrentRate, LastUpdated));

        public Task SaveRateAsync(decimal rate) => Task.CompletedTask;

        public Task<List<ExchangeRateHistoryDto>> GetHistoryAsync() =>
            Task.FromResult(new List<ExchangeRateHistoryDto>());

        public Task<(decimal Rate, DateTime? LastUpdated)> SyncBcvAsync() =>
            Task.FromResult((CurrentRate, LastUpdated));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubDialogService : IDialogService
    {
        public bool HasOpenModalDialog => false;

        public bool ShowErrorCalled { get; private set; }
        public bool ShowWarningCalled { get; private set; }
        public bool ShowInfoCalled { get; private set; }
        public string LastTitle { get; private set; } = string.Empty;
        public string LastMessage { get; private set; } = string.Empty;

        public bool ShowConfirm(string title, string message) => false;

        public void ShowError(string title, string message)
        {
            ShowErrorCalled = true;
            LastTitle = title;
            LastMessage = message;
        }

        public void ShowWarning(string title, string message)
        {
            ShowWarningCalled = true;
            LastTitle = title;
            LastMessage = message;
        }

        public void ShowInfo(string title, string message)
        {
            ShowInfoCalled = true;
            LastTitle = title;
            LastMessage = message;
        }

        public Task<string?> ShowTextInputAsync(string prompt, string hint) => Task.FromResult<string?>(null);

        public Task<(bool success, string currentPassword, string newPassword)?> ShowChangePasswordDialogAsync() =>
            Task.FromResult<(bool success, string currentPassword, string newPassword)?>(null);

        public decimal? ShowCashAdvanceDialog() => null;

        public bool ShowSuccessDialog(string message, string? secondaryActionLabel = null) => false;

        public Task<(bool success, decimal amount, string reason)?> ShowCashTransactionDialogAsync(string title) =>
            Task.FromResult<(bool success, decimal amount, string reason)?>(null);

        public bool? ShowProductDialog(ProductDialogViewModel dialogVm) => false;

        public (bool success, decimal quantityChange, string reason) ShowAdjustStockDialog(ProductDto product) =>
            (false, 0m, string.Empty);

        public void ShowInterruptedTransactionDialog(string title, string message) { }

        public Task<CustomerDto?> ShowCustomerPickerAsync() => Task.FromResult<CustomerDto?>(null);

        public Task<(bool success, decimal requestedAmount, decimal commissionAmount, int paymentMethodId, string paymentMethodName, bool isTransfer)?> ShowCashAdvanceRegisterDialogAsync(
            List<PaymentMethodDto> paymentMethods,
            decimal? availableCashLocal) =>
            Task.FromResult<(bool success, decimal requestedAmount, decimal commissionAmount, int paymentMethodId, string paymentMethodName, bool isTransfer)?>(null);

        public Task<(bool confirmed, IEnumerable<UpdateSaleItemDto>? modifiedItems)> ShowEditSaleDialogAsync(
            SaleDto sale,
            decimal exchangeRate) =>
            Task.FromResult<(bool confirmed, IEnumerable<UpdateSaleItemDto>? modifiedItems)>((false, null));

        public Task ShowPairingQrDialogAsync() => Task.CompletedTask;

        public Task<bool> ShowServerConnectionDialogAsync() => Task.FromResult(false);

        public Task<ProductDto?> ShowVariantSelectionDialogAsync(ProductQuickInfoDto parentProduct) =>
            Task.FromResult<ProductDto?>(null);

        public Task ShowVariantManagementDialogAsync(ProductDto parentProduct) => Task.CompletedTask;

        public Task<object?> ShowModalAsync(object content, string? dialogIdentifier = null) =>
            Task.FromResult<object?>(null);

        public void CloseCurrentModal(object? result = null) { }
    }

    private sealed class StubFilePicker : IFilePickerDialog
    {
        public string? FilePathToReturn { get; set; }
        public string? LastTitle { get; private set; }
        public string? LastFilter { get; private set; }

        public string? PickFilePath(string title, string filter)
        {
            LastTitle = title;
            LastFilter = filter;
            return FilePathToReturn;
        }

        public string? PickSaveFilePath(string title, string filter, string defaultFileName) => null;
    }

    private sealed class CatalogUpdatedListener : IDisposable
    {
        public int Received { get; private set; }

        public CatalogUpdatedListener()
        {
            WeakReferenceMessenger.Default.Register<CatalogUpdatedMessage>(this, (_, _) => Received++);
        }

        public void Dispose() => WeakReferenceMessenger.Default.UnregisterAll(this);
    }

    private sealed class RecordingHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string> _responder;

        public RecordingHttpMessageHandler(Func<HttpRequestMessage, string> responder) => _responder = responder;

        public List<HttpRequestMessage> Requests { get; } = new();
        public Dictionary<string, string> FormFields { get; } = new();
        public List<(string FileName, int Length)> FormFiles { get; } = new();
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.Content is MultipartFormDataContent multipart)
            {
                foreach (var part in multipart)
                {
                    var name = (part.Headers.ContentDisposition?.Name ?? string.Empty).Trim('"');
                    if (name == "file")
                    {
                        var fileName = (part.Headers.ContentDisposition?.FileName ?? string.Empty).Trim('"');
                        var bytes = await part.ReadAsByteArrayAsync(cancellationToken);
                        FormFiles.Add((fileName, bytes.Length));
                    }
                    else
                    {
                        FormFields[name] = (await part.ReadAsStringAsync(cancellationToken)).Trim();
                    }
                }
            }
            else if (request.Content is not null)
            {
                Body = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responder(request), Encoding.UTF8, "application/json")
            };
        }
    }
}
