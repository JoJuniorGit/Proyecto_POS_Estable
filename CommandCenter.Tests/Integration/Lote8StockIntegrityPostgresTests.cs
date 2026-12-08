using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.EventHandlers;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Lote 8 contra PostgreSQL 18 real: carrera de conteo físico, idempotencia de import/handler,
/// escala numeric(18,4), constraints CHECK >= 0 y expiración de reservas.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class Lote8StockIntegrityPostgresTests
{
    private static Mock<ICurrentUserService> CreateAdminUser(string userId = "pg8-admin")
    {
        var mock = new Mock<ICurrentUserService>();
        mock.Setup(u => u.CanMutateCatalog).Returns(true);
        mock.Setup(u => u.UserId).Returns(userId);
        return mock;
    }

    private static Product NewProduct(string sku, decimal stock = 10m, decimal cost = 5m, bool isFractional = false) => new()
    {
        SKU = sku,
        Name = $"PG8 {sku}",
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
    public async Task StockCount_PostCloseSaleAndConcurrentApply_PreservesSaleAndSerializesApplyOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        int productId;
        int sessionId;

        await using (var seed = database.CreateInventoryDbContext())
        {
            var admin = CreateAdminUser();
            var product = NewProduct("PG8-CNT-1", stock: 10m, cost: 3m);
            seed.Products.Add(product);
            await seed.SaveChangesAsync();
            productId = product.Id;

            var stockCount = new StockCountService(seed, new InventoryService(seed, admin.Object), admin.Object);
            var created = await stockCount.CreateAsync(new CreateStockCountRequestDto("PG Conteo"));
            await stockCount.ScanAsync(created.Id, new ScanStockCountRequestDto("PG8-CNT-1", 8m));
            await stockCount.CloseAsync(created.Id);
            sessionId = created.Id;
        }

        // Venta intermedia: 10 - 3 = 7.
        await using (var saleCtx = database.CreateInventoryDbContext())
        {
            await new InventoryService(saleCtx, CreateAdminUser().Object).UpdateStockBatchAsync(new[]
            {
                new StockDeductionRequest(productId, -3m, "Sale #501", SaleId: 501)
            });
        }

        // Dos ApplyAsync concurrentes: solo uno puede ganar.
        var results = await Task.WhenAll(
            Task.Run(async () =>
            {
                await using var ctx = database.CreateInventoryDbContext();
                var svc = new StockCountService(ctx, new InventoryService(ctx, CreateAdminUser("u1").Object), CreateAdminUser("u1").Object);
                try { await svc.ApplyAsync(sessionId); return (Exception?)null; }
                catch (Exception ex) { return ex; }
            }),
            Task.Run(async () =>
            {
                await using var ctx = database.CreateInventoryDbContext();
                var svc = new StockCountService(ctx, new InventoryService(ctx, CreateAdminUser("u2").Object), CreateAdminUser("u2").Object);
                try { await svc.ApplyAsync(sessionId); return (Exception?)null; }
                catch (Exception ex) { return ex; }
            }));

        Assert.Single(results, r => r is null);
        var failure = Assert.Single(results, r => r is not null);
        Assert.IsType<InvalidOperationException>(failure);

        await using var verify = database.CreateInventoryDbContext();
        var saved = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
        var countMovement = await verify.StockMovements.AsNoTracking()
            .SingleAsync(m => m.StockCountSessionId == sessionId);
        Assert.Equal(5m, saved.StockQuantity);
        Assert.Equal(-2m, countMovement.QuantityChange);
        Assert.Equal(5m, countMovement.NewStockLevel);
    }

    [Fact]
    public async Task InventorySaleMadeEventHandler_ConcurrentSameSaleId_DeductsOnceOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        int productId;
        await using (var seed = database.CreateInventoryDbContext())
        {
            var product = NewProduct("PG8-EVT-1", stock: 10m);
            seed.Products.Add(product);
            await seed.SaveChangesAsync();
            productId = product.Id;
        }

        var saleEvent = new SaleMadeEvent(8001, DateTime.UtcNow, new[] { new SaleItemSnapshot(productId, 2m) });
        await Task.WhenAll(
            Task.Run(async () =>
            {
                await using var ctx = database.CreateInventoryDbContext();
                var handler = new InventorySaleMadeEventHandler(new InventoryService(ctx, CreateAdminUser().Object), ctx);
                await handler.HandleAsync(saleEvent, CancellationToken.None);
            }),
            Task.Run(async () =>
            {
                await using var ctx = database.CreateInventoryDbContext();
                var handler = new InventorySaleMadeEventHandler(new InventoryService(ctx, CreateAdminUser().Object), ctx);
                await handler.HandleAsync(saleEvent, CancellationToken.None);
            }));

        await using var verify = database.CreateInventoryDbContext();
        var saved = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
        Assert.Equal(8m, saved.StockQuantity);
        Assert.Equal(1, await verify.StockMovements.CountAsync(m => m.SaleId == 8001));
    }

    [Fact]
    public async Task Schema_FourDecimalConversionAndCheckConstraints_EnforcedOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        int variantId;
        int parentId;

        await using (var seed = database.CreateInventoryDbContext())
        {
            var parent = NewProduct("PG8-4DP-P", stock: 10m, cost: 10m, isFractional: true);
            parent.IsGroupHeader = true;
            parent.IsStockShared = true;
            var variant = NewProduct("PG8-4DP-V", stock: 0m, cost: 1m, isFractional: false);
            variant.ParentProduct = parent;
            variant.ConversionFactor = 0.0004m;
            seed.Products.AddRange(parent, variant);
            await seed.SaveChangesAsync();
            parentId = parent.Id;
            variantId = variant.Id;
        }

        await using (var deduct = database.CreateInventoryDbContext())
        {
            await new InventoryService(deduct, CreateAdminUser().Object).UpdateStockBatchAsync(new[]
            {
                new StockDeductionRequest(variantId, -1m, "Sale #889", SaleId: 889)
            });
        }

        await using (var checkNegativeConstraint = database.CreateInventoryDbContext())
        {
            checkNegativeConstraint.Products.Add(new Product
            {
                SKU = "PG8-BAD-COST",
                Name = "Costo Negativo",
                CostPriceUSD = -0.01m,
                IsActive = true
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => checkNegativeConstraint.SaveChangesAsync());
        }

        await using var verify = database.CreateInventoryDbContext();
        var savedParent = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == parentId);
        var movement = await verify.StockMovements.AsNoTracking().SingleAsync(m => m.SaleId == 889);
        Assert.Equal(9.9996m, savedParent.StockQuantity);
        Assert.Equal(-0.0004m, movement.QuantityChange);
        Assert.Equal(9.9996m, movement.NewStockLevel);
    }

    [Fact]
    public async Task Reservations_ExpiredRejectedAndConfirmedRecordsAuditSnapshotOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        int productId;

        await using (var seed = database.CreateInventoryDbContext())
        {
            var product = NewProduct("PG8-RES-1", stock: 10m, cost: 4.25m);
            seed.Products.Add(product);
            await seed.SaveChangesAsync();
            productId = product.Id;
        }

        await using (var run = database.CreateInventoryDbContext())
        {
            var service = new InventoryService(run, CreateAdminUser("pg8-cashier").Object);
            int expiredId = await service.ReserveStockAsync(productId, 2m, TimeSpan.FromMinutes(10));
            await run.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE \"StockReservations\" SET \"ExpiryDate\" = {DateTime.UtcNow.AddMinutes(-5)} WHERE \"Id\" = {expiredId}");

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ConfirmReservationAsync(expiredId, "Expired"));

            int validId = await service.ReserveStockAsync(productId, 2m, TimeSpan.FromMinutes(10));
            await service.ConfirmReservationAsync(validId, "Valid");
        }

        await using var verify = database.CreateInventoryDbContext();
        var movement = await verify.StockMovements.AsNoTracking().SingleAsync(m => m.ProductId == productId);
        Assert.Equal(4.25m, movement.UnitCostUSD);
        Assert.Equal(StockMovementOriginType.System, movement.OriginType);
        Assert.Equal(StockMovementReason.Sale, movement.ReasonCode);
    }

    [Fact]
    public async Task BulkImport_DuplicateGroupKeySoftDeletedSkuAndZeroCostMerge_OnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        int deletedId;
        int mergeId;

        await using (var seed = database.CreateInventoryDbContext())
        {
            seed.ExchangeRateHistory.Add(new ExchangeRateHistory
            {
                Date = TimeZoneHelper.GetVenezuelaDate(),
                Rate = 50m
            });
            seed.Products.AddRange(
                new Product { SKU = "PG8-GRP-1", Name = "Grupo 1", IsGroupHeader = true, GroupKey = "PG8DUP", IsActive = true },
                new Product { SKU = "PG8-GRP-2", Name = "Grupo 2", IsGroupHeader = true, GroupKey = "PG8DUP", IsActive = true });

            var deleted = NewProduct("PG8-DEL-1", stock: 3m, cost: 2m);
            deleted.IsDeleted = true;
            deleted.IsActive = false;
            var merge = NewProduct("PG8-MERGE-1", stock: 5m, cost: 8m);
            seed.Products.AddRange(deleted, merge);
            await seed.SaveChangesAsync();
            deletedId = deleted.Id;
            mergeId = merge.Id;
        }

        await using (var run = database.CreateInventoryDbContext())
        {
            var service = new InventoryService(run, CreateAdminUser().Object);
            var (added, updated) = await service.BulkImportProductsAsync(
                new List<ProductImportDto>
                {
                    new()
                    {
                        SKU = "PG8-DEL-1",
                        Name = "Reactivado Nuevo",
                        CostPriceUSD = 3m,
                        ProfitMarginRetail = 50m,
                        StockQuantity = 6m,
                        UnitOfMeasure = "Und"
                    },
                    new()
                    {
                        SKU = "PG8-MERGE-1",
                        Name = "Merge Conserva Costo",
                        CostPriceUSD = 0m,
                        ProfitMarginRetail = 25m,
                        PriceRetailUSD = 0m,
                        StockQuantity = 2m,
                        UnitOfMeasure = "Und",
                        CategoryPath = "Bebidas>Frias"
                    }
                },
                overwriteMerge: true);

            Assert.Equal(1, added);
            Assert.Equal(1, updated);
        }

        await using var verify = database.CreateInventoryDbContext();
        var savedDeleted = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == deletedId);
        var recreated = await verify.Products.AsNoTracking().SingleAsync(p => p.SKU == "PG8-DEL-1" && !p.IsDeleted);
        var savedMerge = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == mergeId);

        Assert.Equal(3m, savedDeleted.StockQuantity);
        Assert.Equal(6m, recreated.StockQuantity);
        Assert.Equal(8m, savedMerge.CostPriceUSD);
        Assert.Equal(10m, savedMerge.PriceRetailUSD);
        Assert.Equal(500m, savedMerge.PriceBsS);
        Assert.Equal(7m, savedMerge.StockQuantity);
    }

    [Fact]
    public async Task BulkImport_ConcurrentSameIdempotencyKey_AddsStockOnceOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        int productId;

        await using (var seed = database.CreateInventoryDbContext())
        {
            var product = NewProduct("PG8-IDEM-IMP", stock: 10m, cost: 5m);
            seed.Products.Add(product);
            await seed.SaveChangesAsync();
            productId = product.Id;
        }

        var importItems = new List<ProductImportDto>
        {
            new()
            {
                SKU = "PG8-IDEM-IMP",
                Name = "PG8-IDEM-IMP Updated",
                CostPriceUSD = 5m,
                ProfitMarginRetail = 25m,
                PriceRetailUSD = 6.25m,
                StockQuantity = 4m,
                UnitOfMeasure = "Und"
            }
        };
        var payloadHash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("PG8-IDEM-IMP:4"));

        var results = await Task.WhenAll(
            Task.Run(async () =>
            {
                await using var ctx = database.CreateInventoryDbContext();
                var idem = new BulkImportIdempotency("pg8-imp-key", "/api/products/bulk-import", payloadHash, 1, TimeSpan.FromHours(1));
                var res = await new InventoryService(ctx, CreateAdminUser("u1").Object)
                    .BulkImportProductsAsync(importItems, overwriteMerge: true, idempotency: idem);
                return (res, idem.WasReplay);
            }),
            Task.Run(async () =>
            {
                await using var ctx = database.CreateInventoryDbContext();
                var idem = new BulkImportIdempotency("pg8-imp-key", "/api/products/bulk-import", payloadHash, 1, TimeSpan.FromHours(1));
                var res = await new InventoryService(ctx, CreateAdminUser("u2").Object)
                    .BulkImportProductsAsync(importItems, overwriteMerge: true, idempotency: idem);
                return (res, idem.WasReplay);
            }));

        Assert.Single(results, r => !r.WasReplay);
        Assert.Single(results, r => r.WasReplay);
        Assert.All(results, r => Assert.Equal((0, 1), r.res));

        await using var verify = database.CreateInventoryDbContext();
        var saved = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
        Assert.Equal(14m, saved.StockQuantity);
        Assert.Equal(1, await verify.StockMovements.CountAsync(m => m.ProductId == productId));
    }

    [Fact]
    public async Task StockCount_BelowReservedQuantity_ThrowsReportingReservedUnitsOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        int productId;
        int sessionId;

        await using (var seed = database.CreateInventoryDbContext())
        {
            var admin = CreateAdminUser();
            var product = NewProduct("PG8-CNT-RES", stock: 10m, cost: 3m);
            product.ReservedQuantity = 4m;
            seed.Products.Add(product);
            await seed.SaveChangesAsync();
            productId = product.Id;

            var stockCount = new StockCountService(seed, new InventoryService(seed, admin.Object), admin.Object);
            var created = await stockCount.CreateAsync(new CreateStockCountRequestDto("PG Conteo Reserva"));
            await stockCount.ScanAsync(created.Id, new ScanStockCountRequestDto("PG8-CNT-RES", 3m));
            await stockCount.CloseAsync(created.Id);
            sessionId = created.Id;
        }

        await using var apply = database.CreateInventoryDbContext();
        var svc = new StockCountService(apply, new InventoryService(apply, CreateAdminUser().Object), CreateAdminUser().Object);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.ApplyAsync(sessionId));
        Assert.Contains("reservado 4", ex.Message, StringComparison.OrdinalIgnoreCase);

        await using var verify = database.CreateInventoryDbContext();
        var saved = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
        Assert.Equal(10m, saved.StockQuantity);
        Assert.Equal(StockCountStatus.Closed, (await verify.StockCountSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId)).Status);
    }
}
