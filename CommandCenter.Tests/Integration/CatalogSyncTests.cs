using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Backend.API.Services;
using Backend.API.Services.Sync;
using CommandCenter.Tests.Builders;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Xunit;
using Xunit.Abstractions;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Handoff 02: contrato de catálogo/precios/tasa. SQLite en memoria para ejercitar índices
/// únicos y FKs reales del modelo; los backfills de migración se validan en el carril PostgreSQL.
/// </summary>
public class CatalogSyncTests
{
    private readonly ITestOutputHelper _output;

    public CatalogSyncTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static (InventoryDbContext Context, SqliteConnection Connection) CreateDb()
        => TestDatabaseFactory.CreateSqliteInventoryDbContext();

    private static Mock<ICurrentUserService> CreateUser(int userId = 1, UserRole role = UserRole.Admin)
    {
        var user = new Mock<ICurrentUserService>();
        user.SetupGet(candidate => candidate.UserId).Returns(userId.ToString());
        user.SetupGet(candidate => candidate.UserRole).Returns(role);
        user.SetupGet(candidate => candidate.CanMutateCatalog).Returns(role is UserRole.Admin or UserRole.Manager);
        user.SetupGet(candidate => candidate.CanMutateSettings).Returns(role == UserRole.Admin);
        return user;
    }

    private static SyncService CreateSyncService(InventoryDbContext db, ICurrentUserService user)
        => new(
            db,
            new ISyncEntityHandler[]
            {
                new SystemSettingSyncHandler(),
                new ProductSyncHandler(),
                new CategorySyncHandler(),
                new ProductPriceVersionSyncHandler()
            },
            user);

    private static async Task<SyncDevice> SeedDeviceAsync(InventoryDbContext db, int userId = 1)
    {
        var device = new SyncDevice
        {
            Name = "Catalog Test Device",
            Platform = "Test",
            UserId = userId,
            Status = SyncDeviceStatus.Active
        };
        db.SyncDevices.Add(device);
        await db.SaveChangesAsync();
        return device;
    }

    private static SyncPushItem PushItem(
        string entityType,
        Guid entitySyncId,
        object payload,
        Guid? clientChangeId = null,
        string operation = "Upsert")
        => new()
        {
            ClientChangeId = clientChangeId ?? Guid.CreateVersion7(),
            EntityType = entityType,
            EntitySyncId = entitySyncId,
            Operation = operation,
            Payload = JsonSerializer.SerializeToElement(payload)
        };

    private static async Task<Product> SeedProductAsync(
        InventoryDbContext db,
        string sku,
        decimal retail = 10m,
        decimal wholesale = 9m,
        string name = "Seeded",
        bool isDeleted = false,
        Guid? syncId = null)
    {
        var product = new Product
        {
            SyncId = syncId ?? Guid.CreateVersion7(),
            Name = name,
            SKU = sku,
            PriceUSD = retail,
            PriceRetailUSD = retail,
            PriceWholesaleUSD = wholesale,
            ProfitMarginRetail = 100m,
            ProfitMarginWholesale = 80m,
            ProfitPercentage = 100m,
            CostPriceUSD = 5m,
            IsActive = !isDeleted,
            IsDeleted = isDeleted
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        if (!isDeleted)
        {
            await ProductPriceVersionWriter.AppendAsync(db, product, ProductPriceVersionSource.Manual);
            await db.SaveChangesAsync();
        }

        return product;
    }

    [Fact]
    public async Task Snapshot_Roundtrip_ReconstructsCatalogAndPricesExactly()
    {
        var (db, connection) = CreateDb();
        using (connection)
        using (db)
        {
            var device = await SeedDeviceAsync(db);
            var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
            db.ExchangeRateHistory.Add(new ExchangeRateHistory
            {
                Date = today,
                Rate = 50m,
                Source = "Bcv",
                EffectiveAtUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow
            });
            var root = new Category { Name = "Alimentos", NormalizedName = "ALIMENTOS" };
            var child = new Category { Name = "Lácteos", NormalizedName = "LÁCTEOS", ParentCategory = root };
            db.Categories.AddRange(root, child);
            db.SystemSettings.AddRange(
                new SystemSetting { Key = Core.Constants.SettingKeys.AllowNegativeStock, Value = "True" },
                new SystemSetting { Key = Core.Constants.SettingKeys.Invoicing.Enabled, Value = "False" },
                new SystemSetting { Key = Core.Constants.SettingKeys.ExchangeRate, Value = "50" });
            await db.SaveChangesAsync();

            var withPrice = await SeedProductAsync(db, "SNAP-1", retail: 12m, wholesale: 10m, name: "Con precio");
            db.ProductCategories.Add(new ProductCategory { ProductId = withPrice.Id, CategoryId = child.Id });
            var group = new Product
            {
                Name = "Grupo",
                SKU = "SNAP-GRP",
                IsGroupHeader = true,
                HasIndependentPricing = true,
                SyncId = Guid.CreateVersion7()
            };
            db.Products.Add(group);
            await db.SaveChangesAsync();
            await ProductPriceVersionWriter.AppendAsync(db, group, ProductPriceVersionSource.Manual);
            await db.SaveChangesAsync();

            var service = CreateSyncService(db, CreateUser().Object);
            var snapshot = await service.SnapshotAsync(device.Id, page: 1, pageSize: 100);

            Assert.Equal(2, snapshot.TotalProducts);
            Assert.False(snapshot.HasMore);
            Assert.Equal(2, snapshot.TotalCategories);
            Assert.Equal("True", snapshot.Settings[Core.Constants.SettingKeys.AllowNegativeStock]);
            Assert.Equal("False", snapshot.Settings[Core.Constants.SettingKeys.Invoicing.Enabled]);
            Assert.False(snapshot.Settings.ContainsKey(Core.Constants.SettingKeys.ExchangeRate));
            Assert.NotNull(snapshot.ExchangeRate);
            Assert.Equal(50m, snapshot.ExchangeRate!.Rate);
            Assert.Equal("Bcv", snapshot.ExchangeRate.Source);

            var product = Assert.Single(snapshot.Products, candidate => candidate.SyncId == withPrice.SyncId);
            Assert.Equal("SNAP-1", product.SKU);
            Assert.Equal("Con precio", product.Name);
            Assert.Equal(12m, product.PriceRetailUsd);
            Assert.Equal(10m, product.PriceWholesaleUsd);
            Assert.NotNull(product.ActivePriceVersion);
            Assert.Equal(12m, product.ActivePriceVersion!.PriceRetailUsd);
            Assert.Equal(1, product.ActivePriceVersion.VersionNumber);
            Assert.Equal(ProductPriceVersionSource.Manual.ToString(), product.ActivePriceVersion.Source);
            Assert.Contains(product.CategorySyncIds, categoryId => categoryId == child.SyncId);

            var category = Assert.Single(snapshot.Categories, candidate => candidate.SyncId == child.SyncId);
            Assert.Equal(root.SyncId, category.ParentCategorySyncId);

            var expectedChecksum = SyncSnapshotChecksum.Compute(snapshot.Products, snapshot.Categories);
            Assert.Equal(expectedChecksum, snapshot.Checksum);
        }
    }

    [Fact]
    public async Task Snapshot_Pagination_NoMissingOrDuplicatedProducts()
    {
        var (db, connection) = CreateDb();
        using (connection)
        using (db)
        {
            var device = await SeedDeviceAsync(db);
            for (var index = 1; index <= 5; index++)
            {
                await SeedProductAsync(db, $"PAGE-{index}", name: $"Producto {index}");
            }

            var service = CreateSyncService(db, CreateUser().Object);
            var seen = new HashSet<Guid>();
            var page = 1;
            SyncSnapshotDto snapshot;
            do
            {
                snapshot = await service.SnapshotAsync(device.Id, page, pageSize: 2);
                Assert.Equal(page, snapshot.Page);
                foreach (var product in snapshot.Products)
                {
                    Assert.True(seen.Add(product.SyncId), $"Producto duplicado en la página {page}: {product.SyncId}");
                }

                page++;
            } while (snapshot.HasMore);

            Assert.Equal(5, seen.Count);
            Assert.Equal(3, page - 1);
        }
    }

    [Fact]
    public async Task SnapshotChecksum_DetectsCorruption()
    {
        var category = new SyncSnapshotCategoryDto
        {
            SyncId = Guid.CreateVersion7(),
            Name = "Bebidas",
            NormalizedName = "BEBIDAS"
        };
        var product = new SyncSnapshotProductDto
        {
            SyncId = Guid.CreateVersion7(),
            SKU = "CHK-1",
            Name = "Checksum",
            PriceRetailUsd = 10m,
            PriceWholesaleUsd = 9m,
            ActivePriceVersion = new SyncSnapshotPriceVersionDto
            {
                SyncId = Guid.CreateVersion7(),
                VersionNumber = 1
            }
        };

        var clean = SyncSnapshotChecksum.Compute(new[] { product }, new[] { category });
        var repeated = SyncSnapshotChecksum.Compute(new[] { product }, new[] { category });
        Assert.Equal(clean, repeated);

        product.PriceRetailUsd = 11m;
        var corrupted = SyncSnapshotChecksum.Compute(new[] { product }, new[] { category });
        Assert.NotEqual(clean, corrupted);
    }

    [Fact]
    public async Task PriceChange_CreatesNewVersion_WithoutModifyingPrevious()
    {
        var (db, connection) = CreateDb();
        using (connection)
        using (db)
        {
            var user = CreateUser().Object;
            var service = new InventoryService(db, user);
            var created = await service.CreateProductFromDtoAsync(new CreateProductDto
            {
                Name = "Versión manual",
                SKU = "VER-1",
                PriceUSD = 10m,
                PriceRetailUSD = 10m,
                PriceWholesaleUSD = 9m,
                CostPriceUSD = 5m,
                ProfitMarginRetail = 100m,
                ProfitMarginWholesale = 80m,
                StockQuantity = 5m
            });

            var originalVersion = await db.ProductPriceVersions.AsNoTracking()
                .SingleAsync(version => version.ProductId == created.Id && version.VersionNumber == 1);

            await service.UpdateProductFromDtoAsync(created.Id, new UpdateProductDto
            {
                Id = created.Id,
                Name = "Versión manual",
                SKU = "VER-1",
                PriceUSD = 12m,
                PriceRetailUSD = 12m,
                PriceWholesaleUSD = 9m,
                CostPriceUSD = 5m,
                ProfitMarginRetail = 100m,
                ProfitMarginWholesale = 80m,
                IsActive = true
            });

            db.ChangeTracker.Clear();
            var versions = await db.ProductPriceVersions.AsNoTracking()
                .Where(version => version.ProductId == created.Id)
                .OrderBy(version => version.VersionNumber)
                .ToListAsync();
            var product = await db.Products.AsNoTracking().SingleAsync(candidate => candidate.Id == created.Id);

            Assert.Equal(2, versions.Count);
            Assert.Equal(10m, versions[0].PriceRetailUsd);
            Assert.Equal(12m, versions[1].PriceRetailUsd);
            Assert.Equal(originalVersion.Id, versions[0].Id);
            Assert.Equal(originalVersion.PriceRetailUsd, versions[0].PriceRetailUsd);
            Assert.Equal(versions[1].Id, product.ActivePriceVersionId);
        }
    }

    [Fact]
    public async Task LocalPriceChange_EmitsPullableProductAndVersionChanges()
    {
        var (db, connection) = CreateDb();
        using (connection)
        using (db)
        {
            db.ExchangeRateHistory.Add(new ExchangeRateHistory
            {
                Date = Core.Helpers.TimeZoneHelper.GetVenezuelaDate(),
                Rate = 50m,
                Source = "Bcv",
                EffectiveAtUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var service = new InventoryService(db, CreateUser().Object);
            var created = await service.CreateProductFromDtoAsync(new CreateProductDto
            {
                Name = "Delta local",
                SKU = "DELTA-1",
                PriceUSD = 10m,
                PriceRetailUSD = 10m,
                ProfitMarginRetail = 100m,
                CostPriceUSD = 5m
            });

            await service.UpdateProductFromDtoAsync(created.Id, new UpdateProductDto
            {
                Id = created.Id,
                Name = "Delta local editado",
                SKU = "DELTA-1",
                PriceUSD = 14m,
                PriceRetailUSD = 14m,
                ProfitMarginRetail = 100m,
                CostPriceUSD = 5m,
                IsActive = true
            });

            var changes = await db.SyncChanges.AsNoTracking()
                .OrderBy(change => change.Sequence)
                .ToListAsync();

            var productChanges = changes.Where(change => change.EntityType == SyncEntityTypes.Product).ToList();
            Assert.Equal(2, productChanges.Count);
            Assert.Contains(productChanges, change => change.PayloadJson.Contains("\"prices\":{", StringComparison.Ordinal));
            Assert.Contains(productChanges, change => !change.PayloadJson.Contains("\"prices\":{", StringComparison.Ordinal));

            var versionChanges = changes.Where(change => change.EntityType == SyncEntityTypes.ProductPriceVersion).ToList();
            Assert.Single(versionChanges);
            var payload = JsonDocument.Parse(versionChanges[0].PayloadJson).RootElement;
            Assert.Equal(14m, payload.GetProperty("priceRetailUsd").GetDecimal());
            var product = await db.Products.AsNoTracking().SingleAsync(candidate => candidate.Id == created.Id);
            Assert.NotNull(product.ActivePriceVersionId);
            Assert.NotEqual(Guid.Empty, versionChanges[0].EntitySyncId);
        }
    }

    [Fact]
    public async Task SupplierInvoicePriceUpdate_CreatesVersionPinnedToInvoice()
    {
        var (db, connection) = CreateDb();
        using (connection)
        using (db)
        {
            var product = await SeedProductAsync(db, "INV-VER", retail: 20m, name: "Factura");
            var invoice = await AddInvoiceAsync(db, CreateLine(product, quantity: 2m, unitCost: 4m));
            var line = invoice.Lines.Single();
            var service = CreateSupplierInvoiceService(db);

            await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(line.Id, true, null, null)
            }));

            db.ChangeTracker.Clear();
            var versions = await db.ProductPriceVersions.AsNoTracking()
                .Where(version => version.ProductId == product.Id)
                .OrderBy(version => version.VersionNumber)
                .ToListAsync();

            Assert.Equal(2, versions.Count);
            Assert.Equal(20m, versions[0].PriceRetailUsd);
            Assert.Equal(ProductPriceVersionSource.SupplierInvoice, versions[1].Source);
            Assert.Equal(invoice.SyncId, versions[1].SourceRefSyncId);
            Assert.Equal(invoice.SyncId, versions[1].BatchSyncId);
            Assert.NotEqual(versions[0].PriceRetailUsd, versions[1].PriceRetailUsd);
        }
    }

    [Fact]
    public async Task BulkPriceUpdate_CreatesSingleBatch_AllOrNothing()
    {
        var (db, connection) = CreateDb();
        using (connection)
        using (db)
        {
            var first = await SeedProductAsync(db, "BULK-A", retail: 10m);
            var second = await SeedProductAsync(db, "BULK-B", retail: 20m);
            var service = new InventoryService(db, CreateUser().Object);

            var result = await service.BulkUpdatePricesAsync(new BulkPriceUpdateRequestDto
            {
                ProductIds = new List<int> { first.Id, second.Id },
                Operations = new List<BulkPriceOperationDto>
                {
                    new() { Field = BulkPriceField.RetailPrice, Mode = BulkPriceMode.SetFixed, Value = 30m }
                }
            });

            Assert.Equal(2, result.UpdatedCount);
            var versions = await db.ProductPriceVersions.AsNoTracking()
                .Where(version => version.ProductId == first.Id || version.ProductId == second.Id)
                .ToListAsync();
            var batchVersions = versions.Where(version => version.Source == ProductPriceVersionSource.BulkImport).ToList();
            Assert.Equal(2, batchVersions.Count);
            Assert.Single(batchVersions.Select(version => version.BatchSyncId).Distinct());
            Assert.NotNull(batchVersions[0].BatchSyncId);

            var beforeInvalid = await db.ProductPriceVersions.CountAsync();
            await Assert.ThrowsAsync<ArgumentException>(() => service.BulkUpdatePricesAsync(new BulkPriceUpdateRequestDto
            {
                ProductIds = new List<int> { first.Id, second.Id },
                Operations = new List<BulkPriceOperationDto>
                {
                    new() { Field = BulkPriceField.RetailPrice, Mode = BulkPriceMode.SetFixed, Value = -5m }
                }
            }));
            Assert.Equal(beforeInvalid, await db.ProductPriceVersions.CountAsync());
        }
    }

    [Fact]
    public async Task DuplicateSku_IsMerged_AliasCreated_NoSecondProduct()
    {
        var (db, connection) = CreateDb();
        using (connection)
        using (db)
        {
            var device = await SeedDeviceAsync(db);
            var global = await SeedProductAsync(db, "ABC", retail: 10m, name: "Original");
            var user = CreateUser().Object;
            var service = CreateSyncService(db, user);

            var incomingSyncId = Guid.CreateVersion7();
            var response = await service.PushAsync(new SyncPushRequest
            {
                DeviceId = device.Id,
                Changes = new List<SyncPushItem>
                {
                    PushItem(SyncEntityTypes.Product, incomingSyncId, new
                    {
                        localId = 42,
                        sku = " abc ",
                        name = "Renombrado por duplicado",
                        isActive = true,
                        prices = new
                        {
                            priceRetailUsd = 12m,
                            priceWholesaleUsd = 9m,
                            profitMarginRetail = 100m,
                            profitMarginWholesale = 80m,
                            source = "Manual",
                            effectiveAtUtc = DateTime.UtcNow
                        }
                    })
                }
            });

            var itemResult = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Applied, itemResult.Status);
            Assert.True(itemResult.Result!.Value.GetProperty("merged").GetBoolean());
            Assert.Equal(global.SyncId, itemResult.Result.Value.GetProperty("globalSyncId").GetGuid());

            Assert.Equal(1, await db.Products.CountAsync());
            var persisted = await db.Products.AsNoTracking().SingleAsync(product => product.Id == global.Id);
            Assert.Equal("Original", persisted.Name);
            Assert.NotEqual(incomingSyncId, persisted.SyncId);

            var alias = await db.SyncEntityAliases.AsNoTracking().SingleAsync(candidate => candidate.LocalId == 42);
            Assert.Equal(global.SyncId, alias.GlobalSyncId);
            Assert.Equal(device.Id, alias.DeviceId);

            var mergeChange = await db.SyncChanges.AsNoTracking().SingleAsync(change => change.EntityType == SyncEntityTypes.ProductMerge);
            Assert.Equal(global.SyncId, mergeChange.EntitySyncId);

            var versions = await db.ProductPriceVersions.AsNoTracking()
                .Where(version => version.ProductId == global.Id)
                .OrderBy(version => version.VersionNumber)
                .ToListAsync();
            Assert.Equal(2, versions.Count);
            Assert.Equal(12m, versions[1].PriceRetailUsd);
        }
    }

    [Fact]
    public async Task DuplicateSku_DeletedProduct_PolicyDocumented()
    {
        var (db, connection) = CreateDb();
        using (connection)
        using (db)
        {
            var device = await SeedDeviceAsync(db);
            var deleted = await SeedProductAsync(db, "DEL-1", name: "Eliminado", isDeleted: true);
            var service = CreateSyncService(db, CreateUser().Object);

            var response = await service.PushAsync(new SyncPushRequest
            {
                DeviceId = device.Id,
                Changes = new List<SyncPushItem>
                {
                    PushItem(SyncEntityTypes.Product, Guid.CreateVersion7(), new
                    {
                        sku = "DEL-1",
                        name = "Intento de resurrección",
                        isActive = true,
                        prices = new
                        {
                            priceRetailUsd = 10m,
                            profitMarginRetail = 100m
                        }
                    })
                }
            });

            var itemResult = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Rejected, itemResult.Status);
            Assert.Contains("duplicate_sku_deleted", itemResult.Error, StringComparison.Ordinal);

            var persisted = await db.Products.AsNoTracking().SingleAsync(product => product.Id == deleted.Id);
            Assert.True(persisted.IsDeleted);
            Assert.Equal(1, await db.Products.CountAsync());
        }
    }

    [Fact]
    public async Task ProductPriceVersionPush_KeepsBothVersions_AndActiveIsDeterministic()
    {
        var (db, connection) = CreateDb();
        using (connection)
        using (db)
        {
            var device = await SeedDeviceAsync(db);
            var product = await SeedProductAsync(db, "LWW-1", retail: 10m);
            var service = CreateSyncService(db, CreateUser().Object);

            var older = DateTime.UtcNow.AddMinutes(-10);
            var medium = DateTime.UtcNow.AddMinutes(-5);
            var newest = DateTime.UtcNow;

            async Task PushVersionAsync(Guid versionSyncId, decimal price, DateTime effective)
            {
                var response = await service.PushAsync(new SyncPushRequest
                {
                    DeviceId = device.Id,
                    Changes = new List<SyncPushItem>
                    {
                        PushItem(SyncEntityTypes.ProductPriceVersion, versionSyncId, new
                        {
                            productSyncId = product.SyncId,
                            priceUsd = price,
                            priceRetailUsd = price,
                            priceWholesaleUsd = price,
                            profitMarginRetail = 100m,
                            profitMarginWholesale = 100m,
                            source = "Manual",
                            effectiveAtUtc = effective,
                            createdAtUtc = effective
                        }, operation: "Append")
                    }
                });
                Assert.Equal(SyncPushStatuses.Applied, Assert.Single(response.Items).Status);
            }

            var firstVersion = Guid.CreateVersion7();
            await PushVersionAsync(firstVersion, 11m, medium);
            await PushVersionAsync(Guid.CreateVersion7(), 12m, newest);
            // Una versión más vieja llega tarde: se conserva pero no mueve el puntero.
            await PushVersionAsync(Guid.CreateVersion7(), 13m, older);

            db.ChangeTracker.Clear();
            var versions = await db.ProductPriceVersions.AsNoTracking()
                .Where(version => version.ProductId == product.Id)
                .OrderBy(version => version.VersionNumber)
                .ToListAsync();
            var persisted = await db.Products.AsNoTracking().SingleAsync(candidate => candidate.Id == product.Id);

            Assert.Equal(4, versions.Count);
            Assert.Equal(4, versions.Select(version => version.VersionNumber).Distinct().Count());
            Assert.Equal(12m, persisted.PriceRetailUSD);
            var active = versions.Single(version => version.Id == persisted.ActivePriceVersionId);
            Assert.Equal(12m, active.PriceRetailUsd);
        }
    }

    [Fact]
    public async Task RateChange_ReplicatesWithEffectiveTimestamp_SaleKeepsSnapshot()
    {
        var (db, connection) = CreateDb();
        using (connection)
        using (db)
        {
            var salesDbName = Guid.NewGuid().ToString();
            var salesDb = TestDatabaseFactory.CreateSalesDbContext(salesDbName);
            await using (salesDb)
            {
                salesDb.Sales.Add(new Sale
                {
                    InvoiceNumber = 7001,
                    Date = DateTime.UtcNow.AddDays(-1),
                    Status = SaleStatus.Completed,
                    PriceListType = "Retail",
                    Subtotal = 10m,
                    TotalUSD = 10m,
                    TotalBsS = 730m,
                    SubtotalBsS = 730m,
                    AppliedRate = 73m,
                    RoundingAdjustment = 0m,
                    FinalPaidAmountBsS = 730m
                });
                await salesDb.SaveChangesAsync();
            }

            var inventory = Mock.Of<IInventoryService>();
            var writeService = new ExchangeRateWriteService(db, inventory);
            await writeService.UpsertTodayRateAsync(50m, "Bcv");
            await writeService.UpsertTodayRateAsync(55m, "Bcv");

            var changes = await db.SyncChanges.AsNoTracking()
                .Where(change => change.EntityType == SyncEntityTypes.ExchangeRate)
                .OrderBy(change => change.Sequence)
                .ToListAsync();
            Assert.Equal(2, changes.Count);
            Assert.All(changes, change => Assert.Equal(SyncOperation.Append, change.Operation));
            Assert.All(changes, change => Assert.NotEqual(default, change.EntitySyncId));

            var history = new ExchangeRateHistoryService(db);
            var (currentRate, _, _) = await history.GetTodayRateWithMetadataAsync();
            Assert.Equal(55m, currentRate);

            // Empate de EffectiveAtUtc: CreatedAtUtc posterior gana (ambas filas permanecen).
            var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
            var tieEffective = DateTime.UtcNow.AddHours(1);
            db.ExchangeRateHistory.AddRange(
                new ExchangeRateHistory
                {
                    Date = today,
                    Rate = 60m,
                    EffectiveAtUtc = tieEffective,
                    CreatedAtUtc = tieEffective.AddSeconds(1),
                    UpdatedAt = tieEffective.AddSeconds(1),
                    Source = "Manual"
                },
                new ExchangeRateHistory
                {
                    Date = today,
                    Rate = 57m,
                    EffectiveAtUtc = tieEffective,
                    CreatedAtUtc = tieEffective.AddSeconds(2),
                    UpdatedAt = tieEffective.AddSeconds(2),
                    Source = "Manual"
                });
            await db.SaveChangesAsync();

            var (tiedRate, _, _) = await history.GetTodayRateWithMetadataAsync();
            Assert.Equal(57m, tiedRate);
            Assert.Equal(4, await db.ExchangeRateHistory.CountAsync());

            await using var salesRead = TestDatabaseFactory.CreateSalesDbContext(salesDbName);
            var sale = await salesRead.Sales.AsNoTracking().SingleAsync(candidate => candidate.InvoiceNumber == 7001);
            Assert.Equal(73m, sale.AppliedRate);
            Assert.Equal(730m, sale.TotalBsS);
        }
    }

    [Fact]
    public async Task Snapshot_Performance_OneThousandProducts()
    {
        var (db, connection) = CreateDb();
        using (connection)
        using (db)
        {
            var device = await SeedDeviceAsync(db);
            var products = new List<Product>(1100);
            for (var index = 0; index < 1100; index++)
            {
                products.Add(new Product
                {
                    SyncId = Guid.CreateVersion7(),
                    Name = $"Producto {index}",
                    SKU = $"PERF-{index:D4}",
                    PriceUSD = 10m + index,
                    PriceRetailUSD = 10m + index,
                    PriceWholesaleUSD = 9m + index,
                    ProfitMarginRetail = 100m,
                    ProfitMarginWholesale = 80m,
                    ProfitPercentage = 100m,
                    CostPriceUSD = 5m,
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                });
            }

            db.Products.AddRange(products);
            await db.SaveChangesAsync();
            foreach (var product in products)
            {
                await ProductPriceVersionWriter.AppendAsync(db, product, ProductPriceVersionSource.Manual);
            }

            await db.SaveChangesAsync();

            var service = CreateSyncService(db, CreateUser().Object);
            var stopwatch = Stopwatch.StartNew();
            var seen = new HashSet<Guid>();
            var page = 1;
            long bytes = 0;
            SyncSnapshotDto snapshot;
            do
            {
                snapshot = await service.SnapshotAsync(device.Id, page, pageSize: 100);
                bytes += JsonSerializer.SerializeToUtf8Bytes(snapshot).LongLength;
                foreach (var product in snapshot.Products)
                {
                    seen.Add(product.SyncId);
                }

                page++;
            } while (snapshot.HasMore);

            stopwatch.Stop();
            _output.WriteLine(
                "Snapshot 1100 productos: {0} páginas, {1} bytes serializados, {2} ms.",
                page - 1,
                bytes,
                stopwatch.ElapsedMilliseconds);

            Assert.Equal(1100, seen.Count);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), $"Snapshot demasiado lento: {stopwatch.Elapsed}.");
        }
    }

    private static SupplierInvoiceService CreateSupplierInvoiceService(InventoryDbContext context)
        => new(
            context,
            Mock.Of<ISystemSettingsService>(),
            Mock.Of<ISupplierProductSimilaritySearch>(),
            Mock.Of<ICurrentUserService>(),
            Mock.Of<IProductManagementService>(),
            memoryCache: null);

    private static async Task<SupplierInvoice> AddInvoiceAsync(
        InventoryDbContext context,
        params SupplierInvoiceLine[] lines)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var invoice = new SupplierInvoice
        {
            Supplier = new Supplier
            {
                CommercialName = $"Handoff 02 Supplier {suffix}",
                NormalizedCommercialName = $"HANDOFF 02 SUPPLIER {suffix}"
            },
            Status = SupplierInvoiceStatus.Draft,
            Currency = "USD",
            AppliedRate = 1m,
            Lines = new List<SupplierInvoiceLine>(lines)
        };

        context.SupplierInvoices.Add(invoice);
        await context.SaveChangesAsync();
        return invoice;
    }

    private static SupplierInvoiceLine CreateLine(Product product, decimal quantity, decimal unitCost) => new()
    {
        Quantity = quantity,
        UnitCostUSD = unitCost,
        UnitCostDocument = unitCost,
        Status = SupplierInvoiceLineStatus.Update,
        ResolvedProduct = product,
        MatchMethod = MatchMethod.Barcode
    };
}
