using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClosedXML.Excel;
using CommandCenter.Tests.Builders;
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
