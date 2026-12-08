using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.EventHandlers;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public sealed class Lote8StockIntegrityUnitTests
{
    private static Mock<ICurrentUserService> CreateAdminUser(string userId = "admin-lote8")
    {
        var mock = new Mock<ICurrentUserService>();
        mock.Setup(u => u.CanMutateCatalog).Returns(true);
        mock.Setup(u => u.UserId).Returns(userId);
        return mock;
    }

    private static Product CreateFractionalProduct(string sku, decimal stock, bool isFractional = false, decimal cost = 5m) => new()
    {
        SKU = sku,
        Name = $"Prod {sku}",
        StockQuantity = stock,
        CostPriceUSD = cost,
        Cost = cost,
        ProfitMarginRetail = 25m,
        PriceRetailUSD = Math.Round(cost * 1.25m, 2, MidpointRounding.AwayFromZero),
        PriceUSD = Math.Round(cost * 1.25m, 2, MidpointRounding.AwayFromZero),
        IsFractional = isFractional,
        UnitOfMeasure = isFractional ? UnitOfMeasureType.Kg : UnitOfMeasureType.Und,
        IsActive = true
    };

    [Fact]
    public async Task StockCount_ApplyAsync_PostCloseSale_ComputesDeltaAgainstFrozenTheoretical()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        await using var connScope = connection;
        await using var ctxScope = context;

        var admin = CreateAdminUser();
        var inventory = new InventoryService(context, admin.Object);
        var stockCount = new StockCountService(context, inventory, admin.Object);

        var product = CreateFractionalProduct("L8-CNT-1", stock: 10m);
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var session = await stockCount.CreateAsync(new CreateStockCountRequestDto("Lote 8 Conteo"));
        await stockCount.ScanAsync(session.Id, new ScanStockCountRequestDto("L8-CNT-1", 8m));
        await stockCount.CloseAsync(session.Id);

        // Venta ocurrida entre CloseAsync y ApplyAsync: 10 - 3 = 7.
        await inventory.UpdateStockBatchAsync(new[]
        {
            new StockDeductionRequest(product.Id, -3m, "Sale #901", SaleId: 901)
        });

        await stockCount.ApplyAsync(session.Id);

        var saved = await context.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        var adjustment = await context.StockMovements.AsNoTracking()
            .SingleAsync(m => m.StockCountSessionId == session.Id);

        Assert.Equal(5m, saved.StockQuantity);
        Assert.Equal(-2m, adjustment.QuantityChange);
        Assert.Equal(5m, adjustment.NewStockLevel);
    }

    [Fact]
    public async Task StockCount_ApplyAsync_FailsClosedListingAffectedSkus_WhenResultingStockIsNegative()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        await using var connScope = connection;
        await using var ctxScope = context;

        var admin = CreateAdminUser();
        var inventory = new InventoryService(context, admin.Object);
        var stockCount = new StockCountService(context, inventory, admin.Object);

        var product = CreateFractionalProduct("L8-NEG-SKU", stock: 10m);
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var session = await stockCount.CreateAsync(new CreateStockCountRequestDto("Conteo Negativo"));
        await stockCount.ScanAsync(session.Id, new ScanStockCountRequestDto("L8-NEG-SKU", 4m)); // diff -6
        await stockCount.CloseAsync(session.Id);

        // Venta posterior de 6 deja stock live en 4 -> aplicar -6 daria -2 (< 0).
        await inventory.UpdateStockBatchAsync(new[]
        {
            new StockDeductionRequest(product.Id, -6m, "Sale #902", SaleId: 902)
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => stockCount.ApplyAsync(session.Id));
        Assert.Contains("L8-NEG-SKU", ex.Message, StringComparison.Ordinal);

        var saved = await context.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        var savedSession = await context.StockCountSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id);
        Assert.Equal(4m, saved.StockQuantity);
        Assert.Equal(StockCountStatus.Closed, savedSession.Status);
    }

    [Fact]
    public async Task BulkImport_ControllerRetryWithIdempotencyKey_ReplaysResponseWithoutDuplicatingStock()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        await using var connScope = connection;
        await using var ctxScope = context;

        var admin = CreateAdminUser();
        var inventory = new InventoryService(context, admin.Object);

        string? storedBody = null;
        byte[]? storedHash = null;
        var idempotencyMock = new Mock<IIdempotencyService>();
        idempotencyMock.Setup(s => s.ValidateKeyFormat(It.IsAny<string?>(), out It.Ref<string?>.IsAny))
            .Returns((string? key, out string? err) =>
            {
                err = null;
                return !string.IsNullOrWhiteSpace(key);
            });
        idempotencyMock.Setup(s => s.ComputePayloadHash(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>()))
            .Returns((string method, string path, byte[] bytes) =>
                System.Security.Cryptography.SHA256.HashData(bytes));
        idempotencyMock.Setup(s => s.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, string path, byte[] hash, int? uid, CancellationToken _) =>
                storedBody is not null && storedHash is not null && hash.SequenceEqual(storedHash)
                    ? IdempotencyCheckResult.Replay(200, storedBody)
                    : IdempotencyCheckResult.New());
        idempotencyMock.Setup(s => s.RegisterSuccessAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, byte[], int, string, int?, CancellationToken>((_, _, hash, _, body, _, _) =>
            {
                storedHash = hash;
                storedBody = body;
            })
            .Returns(Task.CompletedTask);

        var controller = new ProductsController(inventory, inventory, admin.Object, idempotencyMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Method = "POST";
        controller.Request.Headers["Idempotency-Key"] = "import-retry-key-1";

        var request = new BulkImportRequestDto
        {
            OverwriteMerge = true,
            Products = new List<ProductImportDto>
            {
                new()
                {
                    SKU = "L8-IDEMP-1",
                    Name = "Producto Idempotente",
                    CostPriceUSD = 4m,
                    ProfitMarginRetail = 50m,
                    StockQuantity = 10m,
                    UnitOfMeasure = "Und"
                }
            }
        };

        var first = await controller.BulkImportAsync(request, CancellationToken.None);
        Assert.IsType<OkObjectResult>(first);

        var second = await controller.BulkImportAsync(request, CancellationToken.None);
        var replayResult = Assert.IsType<ContentResult>(second);
        Assert.Equal("HIT", controller.Response.Headers["X-Cache-Lookup"].ToString());
        Assert.Contains("\"Added\":1", replayResult.Content);

        var product = await context.Products.AsNoTracking().SingleAsync(p => p.SKU == "L8-IDEMP-1");
        Assert.Equal(10m, product.StockQuantity);
        Assert.Equal(1, await context.StockMovements.CountAsync(m => m.ProductId == product.Id));
    }

    [Fact]
    public async Task BulkImport_MergeZeroCostPreservesPriorCostUpdatesBsSHandlesDuplicateGroupsAndIgnoresDeletedSkus()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        await using var connScope = connection;
        await using var ctxScope = context;

        context.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = TimeZoneHelper.GetVenezuelaDate(),
            Rate = 50m
        });

        var catOld = new Category { Name = "Vieja", NormalizedName = "VIEJA" };
        context.Categories.Add(catOld);

        // Dos cabeceras con el mismo GroupKey (el import previo habria lanzado ArgumentException).
        context.Products.AddRange(
            new Product { SKU = "GRP-DUP-1", Name = "Grupo 1", IsGroupHeader = true, GroupKey = "DUPKEY", IsActive = true },
            new Product { SKU = "GRP-DUP-2", Name = "Grupo 2", IsGroupHeader = true, GroupKey = "DUPKEY", IsActive = true });

        var deletedProd = CreateFractionalProduct("L8-DEL-SKU", stock: 3m, cost: 2m);
        deletedProd.IsDeleted = true;
        deletedProd.IsActive = false;

        var mergeProd = CreateFractionalProduct("L8-MERGE-COST", stock: 5m, cost: 8m);
        context.Products.AddRange(deletedProd, mergeProd);
        await context.SaveChangesAsync();

        context.ProductCategories.Add(new ProductCategory { ProductId = mergeProd.Id, CategoryId = catOld.Id });
        await context.SaveChangesAsync();

        var service = new InventoryService(context, CreateAdminUser().Object);
        var (added, updated) = await service.BulkImportProductsAsync(
            new List<ProductImportDto>
            {
                new()
                {
                    SKU = "L8-DEL-SKU",
                    Name = "SKU Reactivado Nuevo",
                    CostPriceUSD = 3m,
                    ProfitMarginRetail = 50m,
                    StockQuantity = 6m,
                    UnitOfMeasure = "Und"
                },
                new()
                {
                    SKU = "L8-MERGE-COST",
                    Name = "Producto Merge Costo",
                    CostPriceUSD = 0m,
                    ProfitMarginRetail = 25m,
                    PriceRetailUSD = 0m,
                    StockQuantity = 2m,
                    UnitOfMeasure = "Und",
                    CategoryPath = "NuevaCat"
                }
            },
            overwriteMerge: true);

        Assert.Equal(1, added);
        Assert.Equal(1, updated);

        var archivedRow = await context.Products.AsNoTracking().SingleAsync(p => p.Id == deletedProd.Id);
        var recreatedRow = await context.Products.AsNoTracking().SingleAsync(p => p.SKU == "L8-DEL-SKU" && !p.IsDeleted);
        Assert.Equal(3m, archivedRow.StockQuantity);
        Assert.Equal(6m, recreatedRow.StockQuantity);

        var savedMerge = await context.Products.AsNoTracking().SingleAsync(p => p.Id == mergeProd.Id);
        Assert.Equal(8m, savedMerge.CostPriceUSD);
        Assert.Equal(8m, savedMerge.Cost);
        Assert.Equal(10m, savedMerge.PriceRetailUSD);
        Assert.Equal(500m, savedMerge.PriceBsS);
        Assert.Equal(7m, savedMerge.StockQuantity);

        var assignedCats = await context.ProductCategories.Include(pc => pc.Category)
            .Where(pc => pc.ProductId == mergeProd.Id)
            .ToListAsync();
        Assert.Single(assignedCats);
        Assert.Equal("NUEVACAT", assignedCats[0].Category.NormalizedName);
    }

    [Fact]
    public async Task LinkingVariantOrConvertingHeaderWithOwnStockOrReservation_ThrowsInvalidOperationException()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        await using var connScope = connection;
        await using var ctxScope = context;

        var admin = CreateAdminUser();
        var service = new InventoryService(context, admin.Object);

        var sharedParent = CreateFractionalProduct("L8-SH-PARENT", stock: 10m);
        sharedParent.IsGroupHeader = true;
        sharedParent.IsStockShared = true;

        var stockedCandidate = CreateFractionalProduct("L8-LINK-STK", stock: 4m);
        var reservedCandidate = CreateFractionalProduct("L8-LINK-RSV", stock: 0m);
        reservedCandidate.ReservedQuantity = 2m;
        var headerCandidate = CreateFractionalProduct("L8-HDR-STK", stock: 5m);
        var updateToSharedCandidate = CreateFractionalProduct("L8-UPD-RES", stock: 0m);
        updateToSharedCandidate.ReservedQuantity = 1m;

        context.Products.AddRange(sharedParent, stockedCandidate, reservedCandidate, headerCandidate, updateToSharedCandidate);
        await context.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.LinkVariantsBatchAsync(sharedParent.Id, new List<int> { stockedCandidate.Id }));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.LinkVariantsBatchAsync(sharedParent.Id, new List<int> { reservedCandidate.Id }));

        var headerUpdateDto = new UpdateProductDto
        {
            Id = headerCandidate.Id,
            Name = headerCandidate.Name,
            SKU = headerCandidate.SKU,
            CostPriceUSD = 5m,
            ProfitMarginRetail = 25m,
            PriceRetailUSD = 6.25m,
            PriceUSD = 6.25m,
            IsActive = true,
            IsGroupHeader = true,
            IsStockShared = false
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.UpdateProductFromDtoAsync(headerCandidate.Id, headerUpdateDto));

        var linkViaUpdateDto = new UpdateProductDto
        {
            Id = updateToSharedCandidate.Id,
            Name = updateToSharedCandidate.Name,
            SKU = updateToSharedCandidate.SKU,
            CostPriceUSD = 5m,
            ProfitMarginRetail = 25m,
            PriceRetailUSD = 6.25m,
            PriceUSD = 6.25m,
            IsActive = true,
            ParentProductId = sharedParent.Id,
            ConversionFactor = 1m
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.UpdateProductFromDtoAsync(updateToSharedCandidate.Id, linkViaUpdateDto));
    }

    [Fact]
    public async Task InventorySaleMadeEventHandler_RetryRequeriesExistingMovements_PreventingDoubleDeduction()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();

        var product = CreateFractionalProduct("L8-EVT-1", stock: 10m);
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var inventoryMock = new Mock<IInventoryService>();
        int calls = 0;
        inventoryMock.Setup(s => s.UpdateStockBatchAsync(
                It.IsAny<IEnumerable<StockDeductionRequest>>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (IEnumerable<StockDeductionRequest> items, string? _, bool _, CancellationToken ct) =>
            {
                calls++;
                foreach (var req in items)
                {
                    context.StockMovements.Add(new StockMovement
                    {
                        ProductId = req.ProductId,
                        QuantityChange = req.QuantityChange,
                        NewStockLevel = 8m,
                        Reason = req.Reason,
                        SaleId = req.SaleId,
                        MovementDate = DateTime.UtcNow
                    });
                }
                await context.SaveChangesAsync(ct);
                throw new InvalidOperationException("Simulated transient post-commit network interruption");
            });

        var handler = new InventorySaleMadeEventHandler(inventoryMock.Object, context);
        await handler.HandleAsync(
            new SaleMadeEvent(777, DateTime.UtcNow, new[] { new SaleItemSnapshot(product.Id, 2m) }),
            CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Equal(1, await context.StockMovements.CountAsync(m => m.SaleId == 777));
    }

    [Fact]
    public async Task ConversionFactorAndNonFractionalAndReservationGuards_EnforceExactInvariants()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        await using var connScope = connection;
        await using var ctxScope = context;

        var admin = CreateAdminUser("cashier-res-1");
        var inventory = new InventoryService(context, admin.Object);
        var stockCount = new StockCountService(context, inventory, admin.Object);

        var parent = CreateFractionalProduct("L8-FRAC-P", stock: 10m, isFractional: true, cost: 10m);
        parent.IsGroupHeader = true;
        parent.IsStockShared = true;
        var smallVariant = CreateFractionalProduct("L8-SMALL-V", stock: 0m, isFractional: false, cost: 1m);
        smallVariant.ParentProduct = parent;
        smallVariant.ConversionFactor = 0.0004m;

        var integerProd = CreateFractionalProduct("L8-INT-ONLY", stock: 10m, isFractional: false, cost: 4.50m);
        context.Products.AddRange(parent, smallVariant, integerProd);
        await context.SaveChangesAsync();

        // Variante 0.0004 descuenta exactamente -0.0004 sin truncarse a 0.
        await inventory.UpdateStockBatchAsync(new[]
        {
            new StockDeductionRequest(smallVariant.Id, -1m, "Sale #888", SaleId: 888)
        });
        var savedParent = await context.Products.AsNoTracking().SingleAsync(p => p.Id == parent.Id);
        Assert.Equal(9.9996m, savedParent.StockQuantity);

        // Redondeo a 0 desde cantidad distinta de 0 debe fallar cerrado.
        Assert.Throws<InvalidOperationException>(() =>
            InventoryService.ApplyConversion(0.0001m, 0.0001m, isDeduction: true));

        // !IsFractional rechaza decimales en AdjustStockAsync, StockCount y ReserveStockAsync.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            inventory.AdjustStockAsync(integerProd.Id, 1.5m, "Fraccional indebido"));

        var countSession = await stockCount.CreateAsync(new CreateStockCountRequestDto("Enteros"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            stockCount.ScanAsync(countSession.Id, new ScanStockCountRequestDto("L8-INT-ONLY", 1.5m)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            stockCount.SetCountedQuantityAsync(countSession.Id, integerProd.Id, new SetCountedQuantityRequestDto(2.5m)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            inventory.ReserveStockAsync(integerProd.Id, 1.5m, TimeSpan.FromMinutes(10)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            inventory.BulkImportProductsAsync(new[]
            {
                new ProductImportDto
                {
                    SKU = "L8-INT-IMP",
                    Name = "Entero Import",
                    StockQuantity = 1.5m,
                    UnitOfMeasure = "Und"
                }
            }, overwriteMerge: false));

        // ReserveStockAsync rechaza qty <= 0.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            inventory.ReserveStockAsync(integerProd.Id, 0m, TimeSpan.FromMinutes(10)));

        // Reserva expirada es rechazada.
        int expiredId = await inventory.ReserveStockAsync(integerProd.Id, 2m, TimeSpan.FromMinutes(10));
        var expiredEntity = await context.StockReservations.SingleAsync(r => r.Id == expiredId);
        expiredEntity.ExpiryDate = DateTime.UtcNow.AddMinutes(-1);
        await context.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            inventory.ConfirmReservationAsync(expiredId, "Expired pickup"));

        // Reserva vigente confirma con UnitCostUSD, OriginType, ReasonCode y UserId.
        int validId = await inventory.ReserveStockAsync(integerProd.Id, 2m, TimeSpan.FromMinutes(10));
        await inventory.ConfirmReservationAsync(validId, "Valid pickup");

        var movement = await context.StockMovements.AsNoTracking()
            .SingleAsync(m => m.ProductId == integerProd.Id);
        Assert.Equal(-2m, movement.QuantityChange);
        Assert.Equal(4.50m, movement.UnitCostUSD);
        Assert.Equal(StockMovementOriginType.System, movement.OriginType);
        Assert.Equal(StockMovementReason.Sale, movement.ReasonCode);
        Assert.Equal("cashier-res-1", movement.UserId);
    }
}
