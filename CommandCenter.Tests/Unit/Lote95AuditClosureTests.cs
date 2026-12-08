using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Helpers;
using Core.Interfaces;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Inventory.Module.Data;
using Inventory.Module.EventHandlers;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

using InventoryRotationSvc = Sales.Module.Services.InventoryRotationService;
using SupplierInvoiceSvc = Inventory.Module.Services.SupplierInvoiceService;

namespace CommandCenter.Tests.Unit;

public sealed class Lote95AuditClosureTests
{
    private static Mock<ICurrentUserService> CreateCatalogUser(bool canMutate = true, string userId = "lote95-admin")
    {
        var mock = new Mock<ICurrentUserService>();
        mock.Setup(u => u.CanMutateCatalog).Returns(canMutate);
        mock.Setup(u => u.UserId).Returns(userId);
        return mock;
    }

    private static Product NewSaleableProduct(string sku, decimal cost = 5m, decimal price = 10m, decimal stock = 10m) => new()
    {
        SKU = sku,
        Name = $"Prod {sku}",
        CostPriceUSD = cost,
        Cost = cost,
        ProfitMarginRetail = cost > 0m ? Math.Round(((price / cost) - 1m) * 100m, 2, MidpointRounding.AwayFromZero) : 0m,
        ProfitPercentage = cost > 0m ? Math.Round(((price / cost) - 1m) * 100m, 2, MidpointRounding.AwayFromZero) : 0m,
        PriceRetailUSD = price,
        PriceUSD = price,
        StockQuantity = stock,
        IsActive = true
    };

    [Fact]
    public async Task InventoryRotation_SharedStockParent_RollsUpVariantSalesAndExcludesFromDeadStock()
    {
        var nowUtc = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var (invDb, invConn) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        using var _inv = invDb;
        using var _invConn = invConn;

        var parent = new Product
        {
            SKU = "ROT95-PAR",
            Name = "Refresco 2L Pool",
            IsGroupHeader = true,
            IsStockShared = true,
            StockQuantity = 50m,
            CostPriceUSD = 2m,
            PriceRetailUSD = 3m,
            PriceUSD = 3m,
            IsActive = true,
            CreatedAt = nowUtc.AddDays(-120)
        };
        var pack6 = new Product
        {
            SKU = "ROT95-P6",
            Name = "Refresco Pack 6",
            ParentProduct = parent,
            ConversionFactor = 6m,
            PriceRetailUSD = 18m,
            PriceUSD = 18m,
            IsActive = true,
            CreatedAt = nowUtc.AddDays(-120)
        };
        var slowSolo = new Product
        {
            SKU = "ROT95-DEAD",
            Name = "Adorno Sin Ventas",
            StockQuantity = 8m,
            CostPriceUSD = 4m,
            PriceRetailUSD = 8m,
            PriceUSD = 8m,
            IsActive = true,
            CreatedAt = nowUtc.AddDays(-120)
        };
        invDb.Products.AddRange(parent, pack6, slowSolo);
        await invDb.SaveChangesAsync();

        var inventoryService = new InventoryService(invDb, CreateCatalogUser().Object);
        var snapshots = await inventoryService.GetInventoryRotationProductsAsync(null, null);

        var parentSnap = Assert.Single(snapshots, p => p.ProductId == parent.Id);
        Assert.DoesNotContain(snapshots, p => p.ProductId == pack6.Id);
        var mappedVariant = Assert.Single(parentSnap.SharedStockVariants);
        Assert.Equal(pack6.Id, mappedVariant.VariantProductId);
        Assert.Equal(6m, mappedVariant.ConversionFactor);

        var (salesDb, salesConn) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using var _sales = salesDb;
        using var _salesConn = salesConn;

        var saleDate = nowUtc.AddDays(-5);
        var sale = new Sale
        {
            InvoiceNumber = 9501,
            SaleType = SaleType.Merchandise,
            Status = SaleStatus.Completed,
            Date = saleDate,
            TotalUSD = 30m,
            Items = new List<SaleItem>
            {
                new()
                {
                    ProductId = pack6.Id,
                    ProductName = pack6.Name,
                    Quantity = 2m,
                    UnitPrice = 15m,
                    Subtotal = 30m
                }
            }
        };
        salesDb.Sales.Add(sale);
        await salesDb.SaveChangesAsync();

        var rotationService = new InventoryRotationSvc(salesDb, inventoryService, new FixedTimeProvider(nowUtc));
        var filter = new InventoryRotationFilterDto
        {
            SalesWindowDays = 90,
            DeadStockDays = 60,
            PageSize = 50
        };

        var report = await rotationService.GetReportAsync(filter);
        var parentRow = Assert.Single(report.Products, r => r.ProductId == parent.Id);
        Assert.Equal(12m, parentRow.UnitsSold);
        Assert.Equal(30m, parentRow.SalesRevenueUsd);
        Assert.Equal(saleDate.Date, parentRow.LastSaleDateUtc?.Date);
        Assert.NotEqual(InventoryRotationClass.DeadStock, parentRow.RotationClass);

        var deadSelection = await rotationService.GetDeadStockProductIdsAsync(filter);
        Assert.DoesNotContain(parent.Id, deadSelection.ProductIds);
        Assert.Contains(slowSolo.Id, deadSelection.ProductIds);
    }

    [Fact]
    public async Task BulkImportController_IdempotencyReplayAndMismatch_AndViewModelKeyReuseAndRenewal()
    {
        var mockInventory = new Mock<IInventoryService>();
        mockInventory
            .Setup(s => s.BulkImportProductsAsync(
                It.IsAny<IEnumerable<ProductImportDto>>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<BulkImportIdempotency?>()))
            .ReturnsAsync((1, 2));

        var mockUser = CreateCatalogUser();
        var stored = new Dictionary<(string Key, string Path), (byte[] Hash, string Body, int? UserId)>();
        var mockIdempotency = new Mock<IIdempotencyService>();
        mockIdempotency.Setup(s => s.ValidateKeyFormat(It.IsAny<string?>(), out It.Ref<string?>.IsAny))
            .Returns((string? key, out string? error) =>
            {
                error = null;
                return !string.IsNullOrWhiteSpace(key);
            });
        mockIdempotency.Setup(s => s.ComputePayloadHash(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>()))
            .Returns((string method, string path, byte[] body) =>
                SHA256.HashData(Encoding.UTF8.GetBytes($"{method}:{path}:").Concat(body).ToArray()));
        mockIdempotency.Setup(s => s.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, string path, byte[] hash, int? uid, CancellationToken _) =>
            {
                if (!stored.TryGetValue((key, path), out var entry))
                {
                    return IdempotencyCheckResult.New();
                }

                return entry.UserId == uid && CryptographicOperations.FixedTimeEquals(entry.Hash, hash)
                    ? IdempotencyCheckResult.Replay(200, entry.Body)
                    : IdempotencyCheckResult.Mismatch();
            });
        mockIdempotency.Setup(s => s.RegisterSuccessAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback((string key, string path, byte[] hash, int _, string body, int? uid, CancellationToken _) =>
                stored[(key, path)] = (hash, body, uid))
            .Returns(Task.CompletedTask);

        var controller = new ProductsController(
            mockInventory.Object,
            Mock.Of<IProductManagementService>(),
            mockUser.Object,
            mockIdempotency.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Method = "POST";
        controller.Request.Headers["Idempotency-Key"] = "imp-key-95";

        var req = new BulkImportRequestDto
        {
            OverwriteMerge = true,
            Products = new List<ProductImportDto>
            {
                new() { SKU = "IMP-1", Name = "Item 1", PriceRetailUSD = 5m, StockQuantity = 2m }
            }
        };

        var first = await controller.BulkImportAsync(req);
        Assert.IsType<OkObjectResult>(first);

        var replayCtx = new DefaultHttpContext();
        replayCtx.Request.Method = "POST";
        replayCtx.Request.Headers["Idempotency-Key"] = "imp-key-95";
        controller.ControllerContext = new ControllerContext { HttpContext = replayCtx };
        var replay = await controller.BulkImportAsync(req);
        var content = Assert.IsType<ContentResult>(replay);
        Assert.Equal("application/json", content.ContentType);
        Assert.Equal("HIT", controller.Response.Headers["X-Cache-Lookup"].ToString());
        mockInventory.Verify(s => s.BulkImportProductsAsync(
            It.IsAny<IEnumerable<ProductImportDto>>(),
            It.IsAny<bool>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<BulkImportIdempotency?>()), Times.Once);

        var mismatchCtx = new DefaultHttpContext();
        mismatchCtx.Request.Method = "POST";
        mismatchCtx.Request.Headers["Idempotency-Key"] = "imp-key-95";
        controller.ControllerContext = new ControllerContext { HttpContext = mismatchCtx };
        var mismatchReq = new BulkImportRequestDto
        {
            OverwriteMerge = false,
            Products = req.Products
        };
        var mismatch = await controller.BulkImportAsync(mismatchReq);
        var mismatchResult = Assert.IsType<ObjectResult>(mismatch);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, mismatchResult.StatusCode);

        // ViewModel: failed commit followed by retry reuses key; successful commit renews key on next commit.
        var recordingImportService = new RecordingImportService();
        var exchangeMock = new Mock<IExchangeRateService>();
        var userSession = new UserSession
        {
            CurrentUser = new UserDto { Cedula = "V-1", Name = "Admin", Role = UserRole.Admin, IsActive = true }
        };
        using var vm = new ImportProductsViewModel(recordingImportService, exchangeMock.Object, userSession);
        vm.ImportedProducts.Add(new ProductImportDto
        {
            SKU = "VM-IMP-1",
            Name = "VM Product",
            IsValid = true,
            PriceRetailUSD = 5m,
            StockQuantity = 3m
        });

        recordingImportService.ShouldThrowOnce = true;
        await vm.CommitImportCommand.ExecuteAsync(null);
        await vm.CommitImportCommand.ExecuteAsync(null);
        Assert.Equal(2, recordingImportService.CapturedKeys.Count);
        Assert.False(string.IsNullOrWhiteSpace(recordingImportService.CapturedKeys[0]));
        Assert.Equal(recordingImportService.CapturedKeys[0], recordingImportService.CapturedKeys[1]);

        vm.ImportedProducts.Add(new ProductImportDto
        {
            SKU = "VM-IMP-2",
            Name = "VM Product 2",
            IsValid = true,
            PriceRetailUSD = 6m,
            StockQuantity = 1m
        });
        await vm.CommitImportCommand.ExecuteAsync(null);
        Assert.Equal(3, recordingImportService.CapturedKeys.Count);
        Assert.NotEqual(recordingImportService.CapturedKeys[1], recordingImportService.CapturedKeys[2]);
    }

    [Fact]
    public async Task BulkImport_BlocksStockWipeZeroPriceAndAmbiguousGroupKey()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = new InventoryService(context, CreateCatalogUser().Object);

        var stocked = NewSaleableProduct("IMP-STK-1", cost: 4m, price: 8m, stock: 12m);
        var reserved = NewSaleableProduct("IMP-RES-1", cost: 4m, price: 8m, stock: 5m);
        reserved.ReservedQuantity = 2m;
        var sharedParent = new Product
        {
            SKU = "IMP-SHARED-P",
            Name = "Padre Compartido",
            IsGroupHeader = true,
            IsStockShared = true,
            HasIndependentPricing = false,
            CostPriceUSD = 4m,
            Cost = 4m,
            ProfitMarginRetail = 50m,
            ProfitPercentage = 50m,
            PriceRetailUSD = 6m,
            PriceUSD = 6m,
            StockQuantity = 20m,
            IsActive = true
        };
        var dupGroup1 = new Product
        {
            SKU = "GRP-DUP-1",
            Name = "Dup 1",
            IsGroupHeader = true,
            GroupKey = "AMBIG",
            PriceRetailUSD = 10m,
            PriceUSD = 10m,
            IsActive = true
        };
        var dupGroup2 = new Product
        {
            SKU = "GRP-DUP-2",
            Name = "Dup 2",
            IsGroupHeader = true,
            GroupKey = "AMBIG",
            PriceRetailUSD = 12m,
            PriceUSD = 12m,
            IsActive = true
        };
        context.Products.AddRange(stocked, reserved, sharedParent, dupGroup1, dupGroup2);
        await context.SaveChangesAsync();

        // 1. Converting product with stock to non-shared Group rejected.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.BulkImportProductsAsync(new[]
        {
            new ProductImportDto
            {
                SKU = "IMP-STK-1",
                Name = "Now NonShared Group",
                ProductType = "Grupo",
                PriceRetailUSD = 8m
            }
        }, overwriteMerge: true));

        // 2. Converting product with active reservations to shared-stock Variant rejected.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.BulkImportProductsAsync(new[]
        {
            new ProductImportDto
            {
                SKU = "IMP-RES-1",
                Name = "Now Shared Variant",
                ProductType = "Variante",
                GroupNameOrKey = "Padre Compartido",
                ConversionFactor = 6m,
                PriceRetailUSD = 8m
            }
        }, overwriteMerge: true));

        // 3. Zero retail price on active product or active shared-pricing header rejected.
        await Assert.ThrowsAsync<ArgumentException>(() => service.BulkImportProductsAsync(new[]
        {
            new ProductImportDto
            {
                SKU = "IMP-ZERO-ACT",
                Name = "Activo Precio Cero",
                CostPriceUSD = 0m,
                PriceRetailUSD = 0m,
                StockQuantity = 3m
            }
        }, overwriteMerge: false));

        await Assert.ThrowsAsync<ArgumentException>(() => service.BulkImportProductsAsync(new[]
        {
            new ProductImportDto
            {
                SKU = "IMP-ZERO-GRP",
                Name = "Grupo Precio Compartido Cero",
                ProductType = "Grupo",
                IsStockShared = true,
                HasIndependentPricing = false,
                CostPriceUSD = 0m,
                PriceRetailUSD = 0m
            }
        }, overwriteMerge: false));

        // 4. Ambiguous GroupKey allows unrelated import, rejects variant referencing ambiguous key.
        var (addedUnrelated, _) = await service.BulkImportProductsAsync(new[]
        {
            new ProductImportDto
            {
                SKU = "IMP-UNRELATED",
                Name = "Unrelated Valid",
                CostPriceUSD = 2m,
                PriceRetailUSD = 4m,
                StockQuantity = 5m
            }
        }, overwriteMerge: false);
        Assert.Equal(1, addedUnrelated);

        await Assert.ThrowsAsync<ArgumentException>(() => service.BulkImportProductsAsync(new[]
        {
            new ProductImportDto
            {
                SKU = "IMP-AMB-VAR",
                Name = "Variante Ambigua",
                ProductType = "Variante",
                GroupNameOrKey = "AMBIG",
                PriceRetailUSD = 10m
            }
        }, overwriteMerge: false));
    }

    [Fact]
    public async Task UpdateAndBulkPrices_BlockZeroRetailOnSharedPricingHeader_WhileAllowingIndependentHeader()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = new InventoryService(context, CreateCatalogUser().Object);

        var sharedPricingHeader = new Product
        {
            SKU = "HDR-SHP",
            Name = "Cabecera Precio Compartido",
            IsGroupHeader = true,
            IsStockShared = false,
            HasIndependentPricing = false,
            CostPriceUSD = 0m,
            PriceRetailUSD = 10m,
            PriceUSD = 10m,
            IsActive = true
        };
        var independentHeader = new Product
        {
            SKU = "HDR-IND",
            Name = "Cabecera Independiente",
            IsGroupHeader = true,
            IsStockShared = false,
            HasIndependentPricing = true,
            CostPriceUSD = 0m,
            PriceRetailUSD = 0m,
            PriceUSD = 0m,
            IsActive = true
        };
        context.Products.AddRange(sharedPricingHeader, independentHeader);
        await context.SaveChangesAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateProductFromDtoAsync(sharedPricingHeader.Id, new UpdateProductDto
        {
            Id = sharedPricingHeader.Id,
            Name = sharedPricingHeader.Name,
            SKU = sharedPricingHeader.SKU,
            IsGroupHeader = true,
            IsStockShared = false,
            HasIndependentPricing = false,
            CostPriceUSD = 0m,
            ProfitMarginRetail = 0m,
            PriceRetailUSD = 0m,
            PriceUSD = 0m,
            IsActive = true
        }));

        await Assert.ThrowsAsync<ArgumentException>(() => service.BulkUpdatePricesAsync(new BulkPriceUpdateRequestDto
        {
            ProductIds = new List<int> { sharedPricingHeader.Id },
            Operations = new List<BulkPriceOperationDto>
            {
                new() { Field = BulkPriceField.RetailPrice, Mode = BulkPriceMode.SetFixed, Value = 0m }
            }
        }));

        await Assert.ThrowsAsync<ArgumentException>(() => service.BulkUpdatePricesAsync(new BulkPriceUpdateRequestDto
        {
            ProductIds = new List<int> { sharedPricingHeader.Id },
            Operations = new List<BulkPriceOperationDto>
            {
                new() { Field = BulkPriceField.RetailPrice, Mode = BulkPriceMode.DecreasePercent, Value = 100m }
            }
        }));

        var indPreview = await service.PreviewBulkPriceUpdateAsync(new BulkPriceUpdateRequestDto
        {
            ProductIds = new List<int> { independentHeader.Id },
            Operations = new List<BulkPriceOperationDto>
            {
                new() { Field = BulkPriceField.RetailPrice, Mode = BulkPriceMode.SetFixed, Value = 0m }
            }
        });
        var indRow = Assert.Single(indPreview.Rows);
        Assert.False(indRow.IsError);
        Assert.False(string.IsNullOrWhiteSpace(indRow.SkipReason));
    }

    [Fact]
    public async Task StockCountAndInMemoryUpdateStock_RejectBreachingReservedQuantity()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var user = CreateCatalogUser().Object;
        var inventoryService = new InventoryService(context, user);
        var stockCountService = new StockCountService(context, inventoryService, user);

        var product = NewSaleableProduct("CNT-RES-1", cost: 3m, price: 6m, stock: 10m);
        product.ReservedQuantity = 4m;
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var session = await stockCountService.CreateAsync(new CreateStockCountRequestDto("Conteo Con Reservas"));
        await stockCountService.ScanAsync(session.Id, new ScanStockCountRequestDto("CNT-RES-1", 3m));
        await stockCountService.CloseAsync(session.Id);

        var countEx = await Assert.ThrowsAsync<InvalidOperationException>(() => stockCountService.ApplyAsync(session.Id));
        Assert.Contains("reservado 4", countEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(StockCountStatus.Closed, (await context.StockCountSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id)).Status);

        var stockEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            inventoryService.UpdateStockBatchAsync(new[] { new StockDeductionRequest(product.Id, -7m, "Sale #950") }));
        Assert.Contains("reservado: 4", stockEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(10m, (await context.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).StockQuantity);
    }

    [Fact]
    public async Task SupplierInvoiceConfirm_ActivatesOnlyPlaceholders_NeverAdminDeactivatedProducts()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var user = CreateCatalogUser().Object;
        var inventoryService = new InventoryService(context, user);
        var settingsMock = new Mock<ISystemSettingsService>();
        settingsMock.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync("30");

        var invoiceService = new SupplierInvoiceSvc(
            context,
            settingsMock.Object,
            Mock.Of<ISupplierProductSimilaritySearch>(),
            user,
            inventoryService);

        var retiredProduct = new Product
        {
            SKU = "RETIRED-95",
            Name = "Desactivado Manual",
            CostPriceUSD = 0m,
            Cost = 0m,
            PriceRetailUSD = 0m,
            PriceUSD = 0m,
            StockQuantity = 0m,
            IsActive = false
        };
        var supplier = new Supplier
        {
            RifOrNit = "J-95000001",
            NormalizedRifOrNit = "J95000001",
            CommercialName = "Prov 95",
            NormalizedCommercialName = "PROV 95"
        };
        context.Products.Add(retiredProduct);
        context.Suppliers.Add(supplier);
        await context.SaveChangesAsync();

        var invoice = new SupplierInvoice
        {
            SupplierId = supplier.Id,
            Status = SupplierInvoiceStatus.Draft,
            Currency = CurrencyCodes.Usd,
            AppliedRate = 1m,
            Lines = new List<SupplierInvoiceLine>
            {
                new()
                {
                    Barcode = "RETIRED-95",
                    Name = "Desactivado Manual",
                    Quantity = 5m,
                    UnitCostDocument = 4m,
                    UnitCostUSD = 4m,
                    Status = SupplierInvoiceLineStatus.Update,
                    ResolvedProductId = retiredProduct.Id,
                    MatchMethod = MatchMethod.Barcode,
                    OldCostPriceUSD = 0m,
                    OldStockQuantity = 0m
                },
                new()
                {
                    Name = "Nuevo Desde Factura",
                    SupplierCode = "SUP-PH-95",
                    Quantity = 5m,
                    UnitCostDocument = 4m,
                    UnitCostUSD = 4m,
                    Status = SupplierInvoiceLineStatus.New,
                    MatchMethod = MatchMethod.None
                }
            }
        };
        context.SupplierInvoices.Add(invoice);
        await context.SaveChangesAsync();

        var retiredLine = invoice.Lines.Single(l => l.ResolvedProductId == retiredProduct.Id);
        var newLine = invoice.Lines.Single(l => l.ResolvedProductId == null);

        await invoiceService.CreateProductFromLineAsync(
            invoice.Id,
            newLine.Id,
            new CreateInvoiceProductRequestDto("7591234567890", "Placeholder Creado"));

        var reloaded = await context.SupplierInvoices.Include(i => i.Lines).SingleAsync(i => i.Id == invoice.Id);
        var placeholderId = reloaded.Lines.Single(l => l.Id == newLine.Id).ResolvedProductId!.Value;
        Assert.False((await context.Products.AsNoTracking().SingleAsync(p => p.Id == placeholderId)).IsActive);

        await invoiceService.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(retiredLine.Id, true, 25m, null),
            new ConfirmLineDto(newLine.Id, true, 25m, null)
        }));

        var retiredAfter = await context.Products.AsNoTracking().SingleAsync(p => p.Id == retiredProduct.Id);
        var placeholderAfter = await context.Products.AsNoTracking().SingleAsync(p => p.Id == placeholderId);
        Assert.False(retiredAfter.IsActive);
        Assert.True(placeholderAfter.IsActive);
    }

    [Fact]
    public async Task ZeroCostMovements_WriteNullUnitCost_CountedAsUnvaluedAndExportedAtFourDecimals()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        using var _db = context;
        using var _conn = connection;
        var user = CreateCatalogUser().Object;
        var inventory = new InventoryService(context, user);

        await inventory.BulkImportProductsAsync(new[]
        {
            new ProductImportDto
            {
                SKU = "KDX95-IMP",
                Name = "Import Costo Cero",
                CostPriceUSD = 0m,
                PriceRetailUSD = 5m,
                StockQuantity = 3m,
                UnitOfMeasure = "Und"
            }
        }, overwriteMerge: false);

        var parent = new Product
        {
            SKU = "KDX95-PAR",
            Name = "Padre Fractional 4dp",
            IsGroupHeader = true,
            IsStockShared = true,
            IsFractional = true,
            CostPriceUSD = 0m,
            PriceRetailUSD = 10m,
            PriceUSD = 10m,
            StockQuantity = 10m,
            IsActive = true
        };
        var variant = new Product
        {
            SKU = "KDX95-VAR",
            Name = "Variante 0.0004",
            ParentProduct = parent,
            ConversionFactor = 0.0004m,
            PriceRetailUSD = 1m,
            PriceUSD = 1m,
            IsActive = true
        };
        context.Products.AddRange(parent, variant);
        await context.SaveChangesAsync();

        await inventory.UpdateStockBatchAsync(new[]
        {
            new StockDeductionRequest(variant.Id, -1m, "Sale #9504", SaleId: 9504)
        });

        var movements = await context.StockMovements.AsNoTracking().OrderBy(m => m.Id).ToListAsync();
        Assert.Equal(2, movements.Count);
        Assert.All(movements, m => Assert.Null(m.UnitCostUSD));
        Assert.Equal(-0.0004m, movements[1].QuantityChange);
        Assert.Equal(9.9996m, movements[1].NewStockLevel);

        var settingsMock = new Mock<ISystemSettingsService>();
        var kardex = new StockKardexService(context, settingsMock.Object);
        var summary = await kardex.GetSummaryAsync(new StockKardexFilterDto());
        Assert.Equal(2, summary.TotalMovements);
        Assert.Equal(2, summary.UnvaluedMovements);

        var csvBytes = await kardex.ExportAsync(new StockKardexFilterDto(), "csv");
        var csvText = Encoding.UTF8.GetString(csvBytes);
        Assert.Contains("9.9996", csvText);
        Assert.Contains("-0.0004", csvText);

        var pdfBytes = await kardex.ExportAsync(new StockKardexFilterDto(), "pdf");
        var pdfText = Encoding.ASCII.GetString(pdfBytes);
        Assert.Contains("9.9996", pdfText);
        Assert.Contains("-0.0004", pdfText);
    }

    [Fact]
    public async Task InventorySaleMadeEventHandler_RethrowsAfterExhaustingRetries()
    {
        using var db = TestDatabaseFactory.CreateInventoryDbContext();
        var mockInventory = new Mock<IInventoryService>();
        mockInventory
            .Setup(s => s.UpdateStockBatchAsync(
                It.IsAny<IEnumerable<StockDeductionRequest>>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("DB transient failure"));

        var handler = new InventorySaleMadeEventHandler(mockInventory.Object, db);
        var evt = new SaleMadeEvent(9595, DateTime.UtcNow, new[] { new SaleItemSnapshot(1, 2m) });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(evt, CancellationToken.None));
        Assert.Equal("DB transient failure", ex.Message);
        mockInventory.Verify(s => s.UpdateStockBatchAsync(
            It.IsAny<IEnumerable<StockDeductionRequest>>(),
            It.IsAny<string?>(),
            It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Exactly(4));
    }

    [Fact]
    public void InventoryService_ScopedForwarding_ResolvesSingleInstanceWithoutCast()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => TestDatabaseFactory.CreateInventoryDbContext());
        services.AddScoped<InventoryService>();
        services.AddScoped<IInventoryService>(sp => sp.GetRequiredService<InventoryService>());
        services.AddScoped<IProductManagementService>(sp => sp.GetRequiredService<InventoryService>());
        services.AddScoped<IReservationService>(sp => sp.GetRequiredService<InventoryService>());

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var inv = scope.ServiceProvider.GetRequiredService<IInventoryService>();
        var mgmt = scope.ServiceProvider.GetRequiredService<IProductManagementService>();
        var res = scope.ServiceProvider.GetRequiredService<IReservationService>();

        Assert.Same(inv, mgmt);
        Assert.Same(inv, res);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class RecordingImportService : IProductImportService
    {
        public bool ShouldThrowOnce { get; set; }
        public List<string?> CapturedKeys { get; } = new();

        public Task<string> GenerateTemplateAsync(string destinationPath) => Task.FromResult(destinationPath);
        public Task<List<string>> ReadHeadersAsync(string filePath) => Task.FromResult(new List<string>());
        public Task<List<ProductImportDto>> ParseFileWithMappingAsync(string filePath, Dictionary<string, string> columnMapping, decimal currentExchangeRate)
            => Task.FromResult(new List<ProductImportDto>());
        public Task<string> ExportProductsToFileAsync(string destinationPath, bool activeOnly = true, string? filter = null)
            => Task.FromResult(destinationPath);

        public Task<(int added, int updated)> CommitImportAsync(
            IEnumerable<ProductImportDto> products,
            bool overwriteMerge,
            string? idempotencyKey = null)
        {
            CapturedKeys.Add(idempotencyKey);
            if (ShouldThrowOnce)
            {
                ShouldThrowOnce = false;
                throw new InvalidOperationException("Network timeout");
            }

            return Task.FromResult((products.Count(), 0));
        }
    }
}
