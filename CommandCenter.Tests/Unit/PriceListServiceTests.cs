using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClosedXML.Excel;
using CommandCenter.Tests.Builders;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

// 06-E: comparación por SKU/código de barras, piso del precio activo y versiones append-only.
public class PriceListServiceTests
{
    [Fact]
    public async Task Preview_MatchesBySkuBarcodeAndSupplierCode_AndKeepsCurrentAsFloor()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var bySku = AddProduct(context, "011264", 10m, 5m);
        var byBarcode = AddProduct(context, "7795380043091", 8m, 4m);
        var supplierCode = AddProduct(context, "INT-1", 7m, 3.5m);
        context.SupplierProductCodes.Add(new SupplierProductCode
        {
            SupplierId = 9,
            ProductId = supplierCode.Id,
            Code = "SUP-9"
        });
        await context.SaveChangesAsync();
        var service = CreateService(context);

        var file = BuildWorkbook(sheet =>
        {
            sheet.Cell("A1").Value = "CODIGO";
            sheet.Cell("B1").Value = "DESCRIPCION";
            sheet.Cell("C1").Value = "CODIGO DE BARRAS";
            sheet.Cell("D1").Value = "PRECIO";
            sheet.Cell("A2").Value = "011264";
            sheet.Cell("B2").Value = "PRODUCTO SKU";
            sheet.Cell("D2").Value = 20d;
            sheet.Cell("C3").Value = "7795380043091";
            sheet.Cell("B3").Value = "PRODUCTO BARRAS";
            sheet.Cell("D3").Value = 9d;
            sheet.Cell("A4").Value = "SUP-9";
            sheet.Cell("B4").Value = "PRODUCTO PROVEEDOR";
            sheet.Cell("D4").Value = 6d;
            sheet.Cell("A5").Value = "NO-EXISTE";
            sheet.Cell("B5").Value = "PRODUCTO DESCONOCIDO";
            sheet.Cell("D5").Value = 50d;
        });

        var preview = await service.PreviewAsync(file, "lista.xlsx", supplierId: 9);

        Assert.Equal(4, preview.TotalRows);
        Assert.Equal(3, preview.MatchedRows);
        Assert.Equal(1, preview.UnmatchedRows);
        Assert.Equal(64, preview.FileHash.Length);
        var skuRow = preview.Rows.Single(row => row.Code == "011264");
        Assert.Equal(bySku.Id, skuRow.ProductId);
        Assert.Equal(10m, skuRow.CurrentPriceUsd);
        Assert.Equal(20m, skuRow.SelectedPriceUsd);
        Assert.Null(skuRow.SkipReason);
        Assert.Equal(300m, skuRow.MarginPct);
        var barcodeRow = preview.Rows.Single(row => row.Barcode == "7795380043091");
        Assert.Equal(byBarcode.Id, barcodeRow.ProductId);
        Assert.Equal("Barcode", barcodeRow.MatchMethod);
        var supplierRow = preview.Rows.Single(row => row.Code == "SUP-9");
        Assert.Equal(supplierCode.Id, supplierRow.ProductId);
        Assert.Equal("SupplierCode", supplierRow.MatchMethod);
        Assert.Equal("Sin producto para el código o código de barras.",
            preview.Rows.Single(row => row.Code == "NO-EXISTE").SkipReason);
    }

    [Fact]
    public async Task Preview_CurrentHigherOrEqual_IsNoOpAndNeverLowers()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        AddProduct(context, "HIGH", 30m, 10m);
        AddProduct(context, "EQUAL", 20m, 10m);
        await context.SaveChangesAsync();
        var service = CreateService(context);

        var file = BuildCsv(
            "CODIGO,DESCRIPCION,PRECIO\n" +
            "HIGH,PRODUCTO ALTO,10\n" +
            "EQUAL,PRODUCTO IGUAL,20\n");

        var preview = await service.PreviewAsync(file, "lista.csv", supplierId: null);

        Assert.Equal("El precio actual es mayor; no se baja.",
            preview.Rows.Single(row => row.Code == "HIGH").SkipReason);
        Assert.Equal("El precio actual ya es el máximo.",
            preview.Rows.Single(row => row.Code == "EQUAL").SkipReason);
        Assert.All(preview.Rows, row => Assert.Equal(row.CurrentPriceUsd, row.SelectedPriceUsd));
    }

    [Fact]
    public async Task Preview_DuplicateSku_KeepsHighestPriceAndWarns()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        AddProduct(context, "DUP", 1m, 0.5m);
        await context.SaveChangesAsync();
        var service = CreateService(context);

        var file = BuildCsv(
            "CODIGO,DESCRIPCION,PRECIO\n" +
            "DUP,PRODUCTO A,5\n" +
            "DUP,PRODUCTO A,8\n" +
            "DUP,PRODUCTO A,6\n");

        var preview = await service.PreviewAsync(file, "lista.csv", supplierId: null);

        var row = Assert.Single(preview.Rows);
        Assert.Equal(8m, row.PriceUsd);
        Assert.Single(preview.Warnings);
        Assert.Contains("duplicadas", preview.Warnings[0]);
    }

    [Fact]
    public async Task Preview_VesFile_NormalizesWithEffectiveRate()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var product = AddProduct(context, "VES-1", 8m, 4m);
        await context.SaveChangesAsync();
        var service = CreateService(context, rate: 100m);

        var file = BuildCsv(
            "CODIGO;DESCRIPCION;PRECIO BS\n" +
            "VES-1;PRODUCTO VES;1.000,00\n");

        var preview = await service.PreviewAsync(file, "lista.csv", supplierId: null);

        var row = Assert.Single(preview.Rows);
        Assert.Equal("VES", preview.SourceCurrency);
        Assert.Equal(100m, preview.AppliedRate);
        Assert.Equal(10m, row.PriceUsd);
        Assert.Equal(product.Id, row.ProductId);
        Assert.Equal(10m, row.SelectedPriceUsd);
    }

    [Fact]
    public async Task Apply_CreatesNewVersionAndNeverLowers()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var raises = AddProduct(context, "RAISE", 10m, 5m);
        var keeps = AddProduct(context, "KEEP", 30m, 10m);
        var equal = AddProduct(context, "EQUAL", 20m, 10m);
        await context.SaveChangesAsync();
        var service = CreateService(context);
        var batchId = Guid.CreateVersion7();

        var result = await service.ApplyAsync(new PriceListApplyRequestDto(
            batchId,
            new[]
            {
                new PriceListApplyItemDto(raises.Id, 20m),
                new PriceListApplyItemDto(keeps.Id, 10m),
                new PriceListApplyItemDto(equal.Id, 20m),
                new PriceListApplyItemDto(9999, 15m)
            },
            "lista.xlsx"));

        Assert.False(result.Replayed);
        Assert.Equal(1, result.AppliedCount);
        Assert.Equal(3, result.SkippedCount);
        var saved = await context.Products.SingleAsync(product => product.Id == raises.Id);
        Assert.Equal(20m, saved.PriceRetailUSD);
        Assert.Equal(20m, saved.PriceUSD);
        var version = await context.ProductPriceVersions.SingleAsync();
        Assert.Equal(ProductPriceVersionSource.PriceList, version.Source);
        Assert.Equal(batchId, version.BatchSyncId);
        Assert.Equal(20m, version.PriceRetailUsd);
        Assert.Equal(version.Id, saved.ActivePriceVersionId);
        Assert.Equal(1, await context.SyncChanges.CountAsync());
    }

    [Fact]
    public async Task Apply_ReplaySameBatch_DoesNotCreateVersionsAgain()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var product = AddProduct(context, "REPLAY", 10m, 5m);
        await context.SaveChangesAsync();
        var service = CreateService(context);
        var batchId = Guid.CreateVersion7();
        var request = new PriceListApplyRequestDto(
            batchId,
            new[] { new PriceListApplyItemDto(product.Id, 15m) });

        var first = await service.ApplyAsync(request);
        var second = await service.ApplyAsync(request);

        Assert.False(first.Replayed);
        Assert.True(second.Replayed);
        Assert.Equal(1, first.AppliedCount);
        Assert.Equal(1, await context.ProductPriceVersions.CountAsync());
        Assert.Equal(15m, (await context.Products.SingleAsync()).PriceRetailUSD);
    }

    [Fact]
    public async Task Apply_RejectsInvalidPriceOrEmptyBatch()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var product = AddProduct(context, "INVALID", 10m, 5m);
        await context.SaveChangesAsync();
        var service = CreateService(context);

        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyAsync(
            new PriceListApplyRequestDto(Guid.CreateVersion7(), Array.Empty<PriceListApplyItemDto>())));
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyAsync(
            new PriceListApplyRequestDto(
                Guid.CreateVersion7(),
                new[] { new PriceListApplyItemDto(product.Id, 0m) })));
    }

    [Fact]
    public async Task Apply_WithoutCatalogPermission_Throws()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context, canMutateCatalog: false);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ApplyAsync(
            new PriceListApplyRequestDto(
                Guid.CreateVersion7(),
                new[] { new PriceListApplyItemDto(1, 10m) })));
    }

    [Fact]
    public async Task Preview_AutoCreateMissing_UnknownBarcodeRow_IsMarkedForCreation()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var file = BuildWorkbook(sheet =>
        {
            sheet.Cell("A1").Value = "CODIGO";
            sheet.Cell("B1").Value = "DESCRIPCION";
            sheet.Cell("C1").Value = "CODIGO DE BARRAS";
            sheet.Cell("D1").Value = "PRECIOUSD";
            sheet.Cell("A2").Value = "011264";
            sheet.Cell("B2").Value = "5-HTP CAP X 60 NOW";
            sheet.Cell("C2").Value = 733739001054d;
            sheet.Cell("D2").Value = 20.96d;
        });

        var withoutCreate = await service.PreviewAsync(file, "DROMEGA.xlsx", supplierId: null);
        var rowWithoutCreate = Assert.Single(withoutCreate.Rows);
        Assert.False(rowWithoutCreate.WillCreateProduct);
        Assert.Equal(0, withoutCreate.WillCreateRows);
        Assert.Equal("Sin producto para el código o código de barras.", rowWithoutCreate.SkipReason);
        Assert.Null(rowWithoutCreate.SelectedPriceUsd);

        var withCreate = await service.PreviewAsync(file, "DROMEGA.xlsx", supplierId: null, autoCreateMissing: true);
        var row = Assert.Single(withCreate.Rows);
        Assert.Equal(1, withCreate.WillCreateRows);
        Assert.Equal(1, withCreate.UnmatchedRows);
        Assert.True(row.WillCreateProduct);
        Assert.Equal("Create", row.MatchMethod);
        Assert.Null(row.ProductId);
        Assert.Null(row.CurrentPriceUsd);
        Assert.Equal(20.96m, row.SelectedPriceUsd);
        Assert.Null(row.SkipReason);
        Assert.Equal("733739001054", row.Barcode);
        Assert.Equal("011264", row.Code);
    }

    [Fact]
    public async Task Preview_AutoCreateMissing_WithoutBarcode_FallsBackToCode_AndSkipsMissingIdentityOrName()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var file = BuildCsv(
            "Codigo,Nombre,Precio\n" +
            "PHS260,ACEITE CHICCO C/VIT E x 110cc,3\n" +
            ",SOLO NOMBRE,5\n" +
            "SOLO-CODIGO,,7\n");

        var preview = await service.PreviewAsync(file, "LLANOS.csv", supplierId: null, autoCreateMissing: true);

        Assert.Equal(1, preview.WillCreateRows);
        Assert.Equal(3, preview.UnmatchedRows);
        var llanos = preview.Rows.Single(row => row.Code == "PHS260");
        Assert.True(llanos.WillCreateProduct);
        Assert.Equal("Create", llanos.MatchMethod);
        Assert.Equal(3m, llanos.SelectedPriceUsd);
        Assert.Null(llanos.SkipReason);
        var missingIdentity = preview.Rows.Single(row => row.Code is null);
        Assert.False(missingIdentity.WillCreateProduct);
        Assert.Equal("Sin producto para el código o código de barras.", missingIdentity.SkipReason);
        var missingName = preview.Rows.Single(row => row.Code == "SOLO-CODIGO");
        Assert.False(missingName.WillCreateProduct);
        Assert.Equal("Sin nombre en la lista para crear el producto.", missingName.SkipReason);
    }

    [Fact]
    public async Task Apply_AutoCreateMissing_CreatesProductWithPriceListVersionAndJournal()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context, rate: 100m);
        var batchId = Guid.CreateVersion7();

        var result = await service.ApplyAsync(new PriceListApplyRequestDto(
            batchId,
            new[]
            {
                new PriceListApplyItemDto(
                    ProductId: 0,
                    PriceUsd: 20.96m,
                    Barcode: "733739001054",
                    Code: "011264",
                    Name: "5-HTP CAP X 60 NOW",
                    CreateIfMissing: true)
            },
            "DROMEGA.xlsx"));

        Assert.False(result.Replayed);
        Assert.Equal(1, result.AppliedCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.Equal(1, result.CreatedCount);
        var row = Assert.Single(result.Rows);
        Assert.True(row.Created);
        Assert.Equal("733739001054", row.Sku);
        Assert.Equal("5-HTP CAP X 60 NOW", row.Name);
        Assert.Equal(0m, row.PreviousPriceUsd);
        Assert.Equal(20.96m, row.AppliedPriceUsd);
        Assert.Equal(1, row.VersionNumber);

        var product = await context.Products.SingleAsync();
        Assert.Equal(row.ProductId, product.Id);
        Assert.Equal("733739001054", product.SKU);
        Assert.Equal("5-HTP CAP X 60 NOW", product.Name);
        Assert.Equal(20.96m, product.PriceUSD);
        Assert.Equal(20.96m, product.PriceRetailUSD);
        Assert.Equal(0m, product.PriceWholesaleUSD);
        Assert.Equal(0m, product.CostPriceUSD);
        Assert.Equal(0m, product.Cost);
        Assert.Equal(0m, product.ProfitMarginRetail);
        Assert.Equal(0m, product.ProfitMarginWholesale);
        Assert.Equal(0m, product.ProfitPercentage);
        Assert.Equal(2096m, product.PriceBsS);
        Assert.Equal(0m, product.StockQuantity);
        Assert.Equal(0m, product.LowStockThreshold);
        Assert.Equal(1m, product.ConversionFactor);
        Assert.True(product.IsActive);
        Assert.NotNull(product.UpdatedAt);

        var version = await context.ProductPriceVersions.SingleAsync();
        Assert.Equal(product.Id, version.ProductId);
        Assert.Equal(ProductPriceVersionSource.PriceList, version.Source);
        Assert.Equal(batchId, version.BatchSyncId);
        Assert.Equal(1, version.VersionNumber);
        Assert.Equal(20.96m, version.PriceRetailUsd);
        Assert.Equal(version.Id, product.ActivePriceVersionId);

        var journal = await context.SyncChanges.SingleAsync();
        Assert.Equal(SyncEntityTypes.Product, journal.EntityType);
        Assert.Equal(SyncOperation.Upsert, journal.Operation);
        Assert.Contains("733739001054", journal.PayloadJson);
        Assert.Contains("PriceList", journal.PayloadJson);
    }

    [Fact]
    public async Task Apply_AutoCreateMissing_MatchesCreatedProductByBarcode_AndKeepsHighestPrice()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var createItem = new PriceListApplyItemDto(
            ProductId: 0,
            PriceUsd: 20.96m,
            Barcode: "733739001054",
            Code: "011264",
            Name: "5-HTP CAP X 60 NOW",
            CreateIfMissing: true);

        var first = await service.ApplyAsync(new PriceListApplyRequestDto(
            Guid.CreateVersion7(), new[] { createItem }, "DROMEGA.xlsx"));
        Assert.Equal(1, first.CreatedCount);

        var lower = await service.ApplyAsync(new PriceListApplyRequestDto(
            Guid.CreateVersion7(),
            new[] { createItem with { PriceUsd = 12m, Name = "OTRO NOMBRE" } },
            "OTRA.xlsx"));
        Assert.Equal(0, lower.AppliedCount);
        Assert.Equal(0, lower.CreatedCount);
        Assert.Equal(1, lower.SkippedCount);
        var lowerRow = Assert.Single(lower.Rows);
        Assert.False(lowerRow.Created);
        Assert.Equal(first.Rows[0].ProductId, lowerRow.ProductId);
        Assert.Equal("El precio actual es mayor; no se baja.", lowerRow.SkipReason);

        var higher = await service.ApplyAsync(new PriceListApplyRequestDto(
            Guid.CreateVersion7(),
            new[] { createItem with { PriceUsd = 25.5m, Name = "OTRO NOMBRE" } },
            "TERCERA.xlsx"));
        Assert.Equal(1, higher.AppliedCount);
        Assert.Equal(0, higher.CreatedCount);
        Assert.Equal(0, higher.SkippedCount);
        var higherRow = Assert.Single(higher.Rows);
        Assert.False(higherRow.Created);
        Assert.Equal(2, higherRow.VersionNumber);

        var product = await context.Products.SingleAsync();
        Assert.Equal(first.Rows[0].ProductId, product.Id);
        Assert.Equal(25.5m, product.PriceRetailUSD);
        Assert.Equal("5-HTP CAP X 60 NOW", product.Name);
        Assert.Equal(2, await context.ProductPriceVersions.CountAsync());
        Assert.Equal(2, await context.SyncChanges.CountAsync());
    }

    [Fact]
    public async Task Apply_AutoCreateMissing_SameBarcodeTwice_CreatesOnceWithHighestPrice()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);

        var result = await service.ApplyAsync(new PriceListApplyRequestDto(
            Guid.CreateVersion7(),
            new[]
            {
                new PriceListApplyItemDto(0, 10m, "7795380043091", "060103111012", "ACEMUK 100ML JARABE", true),
                new PriceListApplyItemDto(0, 24.6446m, "7795380043091", "060103111012", "ACEMUK 100ML JARABE", true)
            },
            "TRUJILLO.xlsx"));

        Assert.Equal(1, result.CreatedCount);
        Assert.Equal(1, result.AppliedCount);
        var product = await context.Products.SingleAsync();
        Assert.Equal("7795380043091", product.SKU);
        Assert.Equal(24.6446m, product.PriceRetailUSD);
        Assert.Equal(1, await context.ProductPriceVersions.CountAsync());
    }

    [Fact]
    public async Task Apply_AutoCreateMissing_WithoutBarcode_CreatesWithCodeAsSku()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);

        var result = await service.ApplyAsync(new PriceListApplyRequestDto(
            Guid.CreateVersion7(),
            new[]
            {
                new PriceListApplyItemDto(
                    ProductId: 0,
                    PriceUsd: 3m,
                    Barcode: null,
                    Code: "PHS260",
                    Name: "ACEITE CHICCO C/VIT E x 110cc",
                    CreateIfMissing: true)
            },
            "LLANOS.xlsx"));

        Assert.Equal(1, result.CreatedCount);
        var product = await context.Products.SingleAsync();
        Assert.Equal("PHS260", product.SKU);
        Assert.Equal(3m, product.PriceRetailUSD);
    }

    [Fact]
    public async Task Apply_AutoCreateMissing_TruncatesSkuTo50AndNameTo100()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var longCode = new string('9', 60);
        var longName = new string('N', 120);

        var result = await service.ApplyAsync(new PriceListApplyRequestDto(
            Guid.CreateVersion7(),
            new[]
            {
                new PriceListApplyItemDto(0, 5m, Barcode: null, Code: longCode, Name: longName, CreateIfMissing: true)
            },
            "LARGO.csv"));

        Assert.Equal(1, result.CreatedCount);
        var product = await context.Products.SingleAsync();
        Assert.Equal(new string('9', 50), product.SKU);
        Assert.Equal(new string('N', 100), product.Name);
    }

    [Fact]
    public async Task Apply_AutoCreateMissing_RejectsInvalidCreateItems()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);

        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyAsync(
            new PriceListApplyRequestDto(
                Guid.CreateVersion7(),
                new[] { new PriceListApplyItemDto(0, 10m, Barcode: null, Code: null, Name: "PRODUCTO", CreateIfMissing: true) })));
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyAsync(
            new PriceListApplyRequestDto(
                Guid.CreateVersion7(),
                new[] { new PriceListApplyItemDto(0, 10m, Barcode: "123", Code: null, Name: " ", CreateIfMissing: true) })));
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyAsync(
            new PriceListApplyRequestDto(
                Guid.CreateVersion7(),
                new[] { new PriceListApplyItemDto(0, 10m, Barcode: "123", Code: null, Name: "PRODUCTO", CreateIfMissing: false) })));
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyAsync(
            new PriceListApplyRequestDto(
                Guid.CreateVersion7(),
                new[] { new PriceListApplyItemDto(0, 0m, Barcode: "123", Code: null, Name: "PRODUCTO", CreateIfMissing: true) })));

        Assert.Empty(await context.Products.ToListAsync());
    }

    [Fact]
    public async Task Apply_AutoCreateMissing_Replay_ReturnsCreatedRowsWithoutDuplicating()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var batchId = Guid.CreateVersion7();
        var request = new PriceListApplyRequestDto(
            batchId,
            new[]
            {
                new PriceListApplyItemDto(0, 20.96m, "733739001054", "011264", "5-HTP CAP X 60 NOW", true)
            },
            "DROMEGA.xlsx");

        var first = await service.ApplyAsync(request);
        var replay = await service.ApplyAsync(request);

        Assert.False(first.Replayed);
        Assert.True(replay.Replayed);
        Assert.Equal(1, first.CreatedCount);
        Assert.Equal(1, replay.CreatedCount);
        var replayRow = Assert.Single(replay.Rows);
        Assert.True(replayRow.Created);
        Assert.Equal(first.Rows[0].ProductId, replayRow.ProductId);
        Assert.Equal(1, await context.Products.CountAsync());
        Assert.Equal(1, await context.ProductPriceVersions.CountAsync());
    }

    private static Product AddProduct(InventoryDbContext context, string sku, decimal retail, decimal cost)
    {
        var product = new Product
        {
            SKU = sku,
            Name = $"PRODUCTO {sku}",
            PriceRetailUSD = retail,
            PriceUSD = retail,
            PriceWholesaleUSD = retail,
            CostPriceUSD = cost
        };
        context.Products.Add(product);
        return product;
    }

    private static PriceListService CreateService(
        InventoryDbContext context,
        decimal rate = 1m,
        bool canMutateCatalog = true)
    {
        var user = new Mock<ICurrentUserService>();
        user.SetupGet(service => service.CanMutateCatalog).Returns(canMutateCatalog);
        user.SetupGet(service => service.UserId).Returns("7");
        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(provider => provider.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(rate);
        return new PriceListService(context, user.Object, rateProvider.Object);
    }

    private static byte[] BuildWorkbook(Action<IXLWorksheet> build)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Precios");
        build(sheet);
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static byte[] BuildCsv(string content) => Encoding.UTF8.GetBytes(content);
}
