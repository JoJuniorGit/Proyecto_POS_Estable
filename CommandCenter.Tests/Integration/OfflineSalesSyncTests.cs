using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Backend.API.Services.Sync;
using CommandCenter.Tests.Builders;
using Core.Common;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using MediatR;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Handoff 03: contrato del hub para ventas offline. SQLite en memoria con ambos contextos sobre
/// la misma conexión para ejercitar transacciones, FKs e idempotencia reales.
/// </summary>
public class OfflineSalesSyncTests
{
    private const decimal Rate = 50m;

    private static (SalesDbContext Sales, InventoryDbContext Inventory, SqliteConnection Connection) CreateDb()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var salesOptions = new DbContextOptionsBuilder<SalesDbContext>().UseSqlite(connection).Options;
        var sales = new SalesDbContext(salesOptions);
        sales.Database.EnsureCreated();

        var inventoryOptions = new DbContextOptionsBuilder<InventoryDbContext>().UseSqlite(connection).Options;
        var inventory = new InventoryDbContext(inventoryOptions);
        inventory.Database.GetService<IRelationalDatabaseCreator>().CreateTables();

        return (sales, inventory, connection);
    }

    private static Mock<ICurrentUserService> CreateUser(int userId = 1, UserRole role = UserRole.Admin)
    {
        var user = new Mock<ICurrentUserService>();
        user.SetupGet(candidate => candidate.UserId).Returns(userId.ToString());
        user.SetupGet(candidate => candidate.UserRole).Returns(role);
        user.SetupGet(candidate => candidate.CanMutateCatalog).Returns(role is UserRole.Admin or UserRole.Manager);
        return user;
    }

    private static async Task<SyncDevice> SeedDeviceAsync(InventoryDbContext inventory, int userId = 1)
    {
        var device = new SyncDevice
        {
            Name = "Offline Sale Device",
            Platform = "Test",
            UserId = userId,
            Status = SyncDeviceStatus.Active
        };
        inventory.SyncDevices.Add(device);
        await inventory.SaveChangesAsync();
        return device;
    }

    private static async Task<Product> SeedProductAsync(
        InventoryDbContext inventory,
        decimal stock,
        decimal cost = 5m,
        string sku = "SALE-1",
        bool hasWholesale = false,
        decimal minWholesaleQuantity = 6m,
        decimal retail = 10m,
        decimal wholesale = 9m)
    {
        var product = new Product
        {
            Name = "Producto de venta",
            SKU = sku,
            StockQuantity = stock,
            CostPriceUSD = cost,
            PriceUSD = retail,
            PriceRetailUSD = retail,
            PriceWholesaleUSD = wholesale,
            ProfitMarginRetail = 100m,
            ProfitMarginWholesale = 80m,
            ProfitPercentage = 100m,
            HasWholesale = hasWholesale,
            MinWholesaleQuantity = minWholesaleQuantity,
            IsActive = true
        };
        inventory.Products.Add(product);
        await inventory.SaveChangesAsync();

        // 06-B: todo producto del hub tiene una versión Legacy (migración D5). La venta offline
        // declara la versión usada y el hub valida el precio contra ella. 06-C exige que sea la
        // última efectiva al occurredAt; la Legacy se ancla bien atrás para no chocar con los
        // occurredAt fijos de los tests de cierre/día de negocio.
        var version = new ProductPriceVersion
        {
            ProductId = product.Id,
            Product = product,
            VersionNumber = 1,
            PriceUsd = product.PriceUSD,
            PriceRetailUsd = product.PriceRetailUSD,
            PriceWholesaleUsd = product.PriceWholesaleUSD,
            ProfitMarginRetail = product.ProfitMarginRetail,
            ProfitMarginWholesale = product.ProfitMarginWholesale,
            Source = ProductPriceVersionSource.Legacy,
            EffectiveAtUtc = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            CreatedAtUtc = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        inventory.ProductPriceVersions.Add(version);
        product.ActivePriceVersion = version;
        product.PriceVersionCounter = 1;
        await inventory.SaveChangesAsync();
        return product;
    }

    private static async Task<ProductPriceVersion> SeedPriceVersionAsync(
        InventoryDbContext inventory,
        Product product,
        decimal retail,
        decimal wholesale,
        int versionNumber,
        DateTime? effectiveAtUtc = null,
        DateTime? createdAtUtc = null)
    {
        var effective = effectiveAtUtc ?? DateTime.UtcNow.AddDays(-1);
        var version = new ProductPriceVersion
        {
            ProductId = product.Id,
            VersionNumber = versionNumber,
            PriceUsd = retail,
            PriceRetailUsd = retail,
            PriceWholesaleUsd = wholesale,
            ProfitMarginRetail = product.ProfitMarginRetail,
            ProfitMarginWholesale = product.ProfitMarginWholesale,
            Source = ProductPriceVersionSource.Manual,
            EffectiveAtUtc = effective,
            CreatedAtUtc = createdAtUtc ?? effective
        };
        inventory.ProductPriceVersions.Add(version);
        await inventory.SaveChangesAsync();
        return version;
    }

    private static void SetSetting(InventoryDbContext inventory, string key, string value)
    {
        var existing = inventory.SystemSettings.FirstOrDefault(setting => setting.Key == key);
        if (existing is null)
        {
            inventory.SystemSettings.Add(new SystemSetting { Key = key, Value = value });
        }
        else
        {
            existing.Value = value;
        }

        inventory.SaveChanges();
    }

    private static async Task SeedClosureAsync(
        SalesDbContext sales,
        DateTime closureDateUtc,
        DateOnly businessDay)
    {
        sales.DailyClosures.Add(new DailyClosure
        {
            ClosureDate = closureDateUtc,
            BusinessDay = businessDay,
            UsedCutoff = true,
            ExchangeRate = Rate
        });
        await sales.SaveChangesAsync();
    }

    private static SyncService CreateSyncService(
        SalesDbContext sales,
        InventoryDbContext inventory,
        ICurrentUserService user)
    {
        var inventoryService = new InventoryService(inventory, user);
        return new SyncService(
            inventory,
            new ISyncEntityHandler[]
            {
                new SaleSyncHandler(sales, inventory, inventoryService)
            },
            user);
    }

    private static SalesService CreateHistoryService(SalesDbContext sales)
        => new(
            sales,
            new Mock<IInventoryService>().Object,
            new Mock<IMediator>().Object,
            new Mock<ICashDrawerService>().Object,
            new Mock<ISystemSettingsService>().Object);

    private static SyncPushItem BuildSalePushItem(
        Guid saleSyncId,
        Guid productSyncId,
        decimal quantity = 2m,
        decimal unitPrice = 10m,
        decimal rate = Rate,
        DateTime? occurredAt = null,
        DateOnly? businessDay = null,
        string paymentMethodName = "Cash",
        Guid? clientChangeId = null,
        Guid? movementSyncId = null,
        bool isCustomPrice = false,
        Guid? priceVersionSyncId = null,
        string priceListType = "Retail")
    {
        var effectiveOccurredAt = occurredAt ?? DateTime.UtcNow.AddHours(-1);
        var subtotal = Math.Round(quantity * unitPrice, 4, MidpointRounding.AwayFromZero);
        var unitPriceBsS = Math.Round(unitPrice * rate, 4, MidpointRounding.AwayFromZero);
        var subtotalBsS = PricingCalculator.RoundToDigital(quantity * unitPriceBsS);
        var totalUsd = Math.Round(subtotal, 2, MidpointRounding.AwayFromZero);
        var totalBsS = PricingCalculator.RoundToDigital(subtotalBsS);

        var payload = new
        {
            saleSyncId,
            occurredAt = effectiveOccurredAt,
            businessDay = (businessDay ?? Core.Helpers.TimeZoneHelper.GetVenezuelaDate(effectiveOccurredAt))
                .ToString("yyyy-MM-dd"),
            priceListType,
            saleType = "Merchandise",
            appliedRate = rate,
            subtotal,
            totalUsd,
            totalBsS,
            subtotalBsS,
            roundingAdjustment = 0m,
            finalPaidAmountBsS = totalBsS,
            primaryCurrencyCode = "USD",
            secondaryCurrencyCode = "VES",
            monetaryMode = "Dual",
            appliedRateSource = "Manual",
            items = new[]
            {
                new
                {
                    productSyncId,
                    productName = "Producto de venta",
                    quantity,
                    unitPrice,
                    subtotal,
                    unitPriceBsS,
                    subtotalBsS,
                    unitCostUsd = 5m,
                    roundingRuleCashBs = "ExactMath",
                    isCustomPrice = isCustomPrice,
                    priceVersionSyncId = priceVersionSyncId
                }
            },
            payments = new[]
            {
                new
                {
                    paymentMethodName,
                    amount = totalUsd,
                    amountBsS = totalBsS,
                    exchangeRate = rate,
                    currencyCode = "Bs.S"
                }
            },
            movements = new[]
            {
                new
                {
                    syncId = movementSyncId ?? Guid.CreateVersion7(),
                    productSyncId,
                    quantityChange = -quantity,
                    reason = "Sale offline",
                    movementDate = effectiveOccurredAt
                }
            }
        };

        return new SyncPushItem
        {
            ClientChangeId = clientChangeId ?? Guid.CreateVersion7(),
            EntityType = SyncEntityTypes.Sale,
            EntitySyncId = saleSyncId,
            Operation = "Append",
            Payload = JsonSerializer.SerializeToElement(payload)
        };
    }

    private static SyncPushRequest PushRequest(Guid deviceId, SyncPushItem item)
        => new() { DeviceId = deviceId, Changes = new List<SyncPushItem> { item } };

    private static DateOnly BusinessDayOf(DateTime utc)
        => Core.Helpers.TimeZoneHelper.GetVenezuelaDate(utc);

    private static DateTime Utc(int year, int month, int day, int hour, int minute)
        => new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    [Fact]
    public async Task OfflineSale_ProductMergedBySku_ResolvesGlobalIdentity()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var hubProduct = await SeedProductAsync(inventory, stock: 10m, sku: "MERGE-1");
            var user = CreateUser().Object;
            var inventoryService = new InventoryService(inventory, user);
            var sync = new SyncService(
                inventory,
                new ISyncEntityHandler[]
                {
                    new ProductSyncHandler(),
                    new SaleSyncHandler(sales, inventory, inventoryService)
                },
                user);

            var localProductSyncId = Guid.CreateVersion7();
            var productPush = new SyncPushItem
            {
                ClientChangeId = Guid.CreateVersion7(),
                EntityType = SyncEntityTypes.Product,
                EntitySyncId = localProductSyncId,
                Operation = "Upsert",
                Payload = JsonSerializer.SerializeToElement(new
                {
                    sku = "MERGE-1",
                    name = "Producto duplicado offline",
                    updatedAtUtc = DateTime.UtcNow
                })
            };

            var merged = await sync.PushAsync(PushRequest(device.Id, productPush));
            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(merged.Items).Status);

            var saleSyncId = Guid.CreateVersion7();
            var saleResponse = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(saleSyncId, localProductSyncId, quantity: 1m,
                    priceVersionSyncId: hubProduct.ActivePriceVersion!.SyncId)));

            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(saleResponse.Items).Status);

            var saleItem = await sales.SaleItems.AsNoTracking().SingleAsync();
            Assert.Equal(hubProduct.Id, saleItem.ProductId);
            Assert.Equal(9m, (await inventory.Products.AsNoTracking()
                .SingleAsync(candidate => candidate.Id == hubProduct.Id)).StockQuantity);
        }
    }

    [Fact]
    public async Task OfflineSale_CustomPrice_AsCashier_IsRejected()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);
            var sync = CreateSyncService(sales, inventory, CreateUser(role: UserRole.Cashier).Object);

            var saleSyncId = Guid.CreateVersion7();
            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(saleSyncId, product.SyncId, quantity: 1m, unitPrice: 8m, isCustomPrice: true)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Rejected, result.Status);
            Assert.Contains("Administrador o Gerente", result.Error);
            Assert.False(await sales.Sales.AsNoTracking().AnyAsync());
            Assert.Equal(10m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
        }
    }

    [Fact]
    public async Task OfflineSale_CustomPrice_AsManager_IsApplied()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);
            var sync = CreateSyncService(sales, inventory, CreateUser(role: UserRole.Manager).Object);

            var saleSyncId = Guid.CreateVersion7();
            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(saleSyncId, product.SyncId, quantity: 1m, unitPrice: 8m, isCustomPrice: true)));

            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(response.Items).Status);
            var sale = await sales.Sales.AsNoTracking().SingleAsync(candidate => candidate.SyncId == saleSyncId);
            Assert.Equal(SaleStatus.Completed, sale.Status);
            Assert.Equal(9m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
        }
    }

    [Fact]
    public async Task OfflineSale_PushOnce_AppearsOnceInHistory()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);
            var occurredAt = Utc(2026, 12, 4, 14, 0);
            var businessDay = BusinessDayOf(occurredAt);
            var sync = CreateSyncService(sales, inventory, CreateUser().Object);

            var saleSyncId = Guid.CreateVersion7();
            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(saleSyncId, product.SyncId, occurredAt: occurredAt, businessDay: businessDay,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Applied, result.Status);

            var sale = await sales.Sales.AsNoTracking().SingleAsync(candidate => candidate.SyncId == saleSyncId);
            Assert.Equal(SaleStatus.Completed, sale.Status);
            Assert.Equal(SaleSyncStatus.Applied, sale.SyncStatus);
            Assert.NotNull(sale.InvoiceNumber);
            Assert.Equal(businessDay, sale.BusinessDay);

            var history = CreateHistoryService(sales);
            var (items, total) = await history.GetSalesHistoryAsync(
                1,
                20,
                businessDay.ToDateTime(TimeOnly.MinValue),
                businessDay.ToDateTime(TimeOnly.MinValue));

            Assert.Equal(1, total);
            var historyItem = Assert.Single(items);
            Assert.Equal(saleSyncId, historyItem.SyncId);
        }
    }

    [Fact]
    public async Task OfflineSale_ReplaySamePayload_NoDuplicate()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);
            var sync = CreateSyncService(sales, inventory, CreateUser().Object);

            var item = BuildSalePushItem(Guid.CreateVersion7(), product.SyncId,
                priceVersionSyncId: product.ActivePriceVersion!.SyncId);
            var first = await sync.PushAsync(PushRequest(device.Id, item));
            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(first.Items).Status);

            // 06-B/06-C: el replay no revalida contra el catálogo actual. Aunque el producto cambie
            // de precio/versión después de aplicar (la versión nueva ya sería la vigente), el mismo
            // payload sigue devolviendo duplicate.
            product.PriceRetailUSD = 20m;
            product.PriceUSD = 20m;
            product.PriceWholesaleUSD = 18m;
            var newer = await SeedPriceVersionAsync(inventory, product, retail: 20m, wholesale: 18m, versionNumber: 2);
            product.ActivePriceVersion = newer;
            await inventory.SaveChangesAsync();

            var replay = await sync.PushAsync(PushRequest(device.Id, item));
            Assert.Equal(SyncPushStatuses.Duplicate, Assert.Single(replay.Items).Status);

            Assert.Equal(1, await sales.Sales.CountAsync());
            Assert.Equal(1, await inventory.SyncChanges.CountAsync(change => change.EntityType == SyncEntityTypes.Sale));
        }
    }

    [Fact]
    public async Task OfflineSale_SameSyncIdDifferentPayload_Rejected()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);
            var sync = CreateSyncService(sales, inventory, CreateUser().Object);

            var saleSyncId = Guid.CreateVersion7();
            var first = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(saleSyncId, product.SyncId, quantity: 2m,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));
            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(first.Items).Status);

            var tampered = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(saleSyncId, product.SyncId, quantity: 3m,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));

            var result = Assert.Single(tampered.Items);
            Assert.Equal(SyncPushStatuses.Rejected, result.Status);
            Assert.Contains("payload distinto", result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, await sales.Sales.CountAsync());
            Assert.Equal(8m, (await inventory.Products.AsNoTracking().SingleAsync(candidate => candidate.Id == product.Id)).StockQuantity);
        }
    }

    [Fact]
    public async Task OfflineSale_DeductsStockOnce_WhenRetried()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);
            var sync = CreateSyncService(sales, inventory, CreateUser().Object);

            var item = BuildSalePushItem(Guid.CreateVersion7(), product.SyncId, quantity: 3m,
                priceVersionSyncId: product.ActivePriceVersion!.SyncId);
            await sync.PushAsync(PushRequest(device.Id, item));
            await sync.PushAsync(PushRequest(device.Id, item));

            var storedProduct = await inventory.Products.AsNoTracking().SingleAsync(candidate => candidate.Id == product.Id);
            Assert.Equal(7m, storedProduct.StockQuantity);

            var movement = await inventory.StockMovements.AsNoTracking().SingleAsync();
            Assert.Equal(-3m, movement.QuantityChange);
            Assert.Equal(7m, movement.NewStockLevel);
            Assert.NotEqual(Guid.Empty, movement.SyncId);
        }
    }

    [Fact]
    public async Task OfflineSale_TamperedUnitPrice_IsRejected()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);
            var sync = CreateSyncService(sales, inventory, CreateUser(role: UserRole.Cashier).Object);

            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    Guid.CreateVersion7(),
                    product.SyncId,
                    quantity: 1m,
                    unitPrice: 5m,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Rejected, result.Status);
            Assert.Contains("no coincide", result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("recibido 5", result.Error);
            Assert.Contains("esperado 10", result.Error);
            Assert.False(await sales.Sales.AnyAsync());
            Assert.Equal(10m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
        }
    }

    [Fact]
    public async Task OfflineSale_WholesalePrice_MatchesRule()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(
                inventory,
                stock: 20m,
                hasWholesale: true,
                minWholesaleQuantity: 6m,
                wholesale: 9m);
            var sync = CreateSyncService(sales, inventory, CreateUser(role: UserRole.Cashier).Object);
            var versionSyncId = product.ActivePriceVersion!.SyncId;

            // Bajo el mínimo el precio mayorista no aplica: se espera retail (10) y se rechaza.
            var belowThreshold = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    Guid.CreateVersion7(),
                    product.SyncId,
                    quantity: 5m,
                    unitPrice: 9m,
                    priceVersionSyncId: versionSyncId,
                    priceListType: "Wholesale")));

            var rejected = Assert.Single(belowThreshold.Items);
            Assert.Equal(SyncPushStatuses.Rejected, rejected.Status);
            Assert.Contains("no coincide", rejected.Error, StringComparison.OrdinalIgnoreCase);

            // Con la cantidad mínima el precio mayorista de la versión coincide y se aplica.
            var wholesaleId = Guid.CreateVersion7();
            var atThreshold = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    wholesaleId,
                    product.SyncId,
                    quantity: 6m,
                    unitPrice: 9m,
                    priceVersionSyncId: versionSyncId,
                    priceListType: "Wholesale")));

            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(atThreshold.Items).Status);
            var stored = await sales.SaleItems.AsNoTracking().SingleAsync();
            Assert.Equal(9m, stored.UnitPrice);
            Assert.Equal(14m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
        }
    }

    [Fact]
    public async Task OfflineSale_OldPriceVersion_IsRejected()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m, retail: 10m);
            var oldVersionSyncId = product.ActivePriceVersion!.SyncId;

            // 06-C (A): el hub cambió el precio a 12 antes de la venta (ocurredAt = ahora - 1h).
            // La versión vieja (10) ya no era la última efectiva al vender: reutilizarla es tamper.
            var newer = await SeedPriceVersionAsync(inventory, product, retail: 12m, wholesale: 10m,
                versionNumber: 2, effectiveAtUtc: DateTime.UtcNow.AddHours(-2));
            product.PriceRetailUSD = 12m;
            product.PriceUSD = 12m;
            product.PriceWholesaleUSD = 10m;
            product.ActivePriceVersion = newer;
            await inventory.SaveChangesAsync();

            var sync = CreateSyncService(sales, inventory, CreateUser(role: UserRole.Cashier).Object);
            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    Guid.CreateVersion7(),
                    product.SyncId,
                    quantity: 1m,
                    unitPrice: 10m,
                    occurredAt: DateTime.UtcNow.AddHours(-1),
                    priceVersionSyncId: oldVersionSyncId)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Rejected, result.Status);
            Assert.Contains("no está vigente", result.Error);
            Assert.Contains(newer.SyncId.ToString(), result.Error);
            Assert.False(await sales.Sales.AnyAsync());
            Assert.Equal(10m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
        }
    }

    [Fact]
    public async Task OfflineSale_FuturePriceVersion_IsRejected()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m, retail: 10m);
            var expectedVersionSyncId = product.ActivePriceVersion!.SyncId;

            // La versión entra en vigencia después de la venta: no puede probar el precio usado.
            var future = await SeedPriceVersionAsync(inventory, product, retail: 12m, wholesale: 10m,
                versionNumber: 2, effectiveAtUtc: DateTime.UtcNow.AddHours(1));
            product.PriceRetailUSD = 12m;
            product.PriceUSD = 12m;
            product.ActivePriceVersion = future;
            await inventory.SaveChangesAsync();

            var sync = CreateSyncService(sales, inventory, CreateUser(role: UserRole.Cashier).Object);
            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    Guid.CreateVersion7(),
                    product.SyncId,
                    quantity: 1m,
                    unitPrice: 12m,
                    occurredAt: DateTime.UtcNow.AddHours(-1),
                    priceVersionSyncId: future.SyncId)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Rejected, result.Status);
            Assert.Contains("posterior a la venta", result.Error);
            Assert.Contains(expectedVersionSyncId.ToString(), result.Error);
            Assert.False(await sales.Sales.AnyAsync());
            Assert.Equal(10m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
        }
    }

    [Fact]
    public async Task OfflineSale_StaleButLatestAtOccurredAt_IsAccepted()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m, retail: 10m);
            var snapshotVersionSyncId = product.ActivePriceVersion!.SyncId;

            // El hub programó el precio 12 para después de la venta: la versión 10 seguía siendo la
            // última efectiva al occurredAt, así que el snapshot viejo es legítimo y se acepta.
            var scheduled = await SeedPriceVersionAsync(inventory, product, retail: 12m, wholesale: 10m,
                versionNumber: 2, effectiveAtUtc: DateTime.UtcNow.AddHours(1));
            product.PriceRetailUSD = 12m;
            product.PriceUSD = 12m;
            product.ActivePriceVersion = scheduled;
            await inventory.SaveChangesAsync();

            var sync = CreateSyncService(sales, inventory, CreateUser(role: UserRole.Cashier).Object);
            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    Guid.CreateVersion7(),
                    product.SyncId,
                    quantity: 1m,
                    unitPrice: 10m,
                    occurredAt: DateTime.UtcNow.AddHours(-1),
                    priceVersionSyncId: snapshotVersionSyncId)));

            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(response.Items).Status);
            var item = await sales.SaleItems.AsNoTracking().SingleAsync();
            Assert.Equal(10m, item.UnitPrice);
        }
    }

    [Fact]
    public async Task OfflineSale_VersionEffectiveExactlyAtOccurredAt_IsAccepted()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m, retail: 10m);
            var occurredAt = DateTime.UtcNow.AddHours(-1);

            // El límite es inclusivo: EffectiveAtUtc == occurredAt ya está vigente al vender.
            var boundary = await SeedPriceVersionAsync(inventory, product, retail: 11m, wholesale: 10m,
                versionNumber: 2, effectiveAtUtc: occurredAt);

            var sync = CreateSyncService(sales, inventory, CreateUser(role: UserRole.Cashier).Object);
            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    Guid.CreateVersion7(),
                    product.SyncId,
                    quantity: 1m,
                    unitPrice: 11m,
                    occurredAt: occurredAt,
                    priceVersionSyncId: boundary.SyncId)));

            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(response.Items).Status);
        }
    }

    [Fact]
    public async Task OfflineSale_SameEffectiveAt_NewerCreatedAtWins()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m, retail: 10m);
            var now = DateTime.UtcNow;
            var sameEffective = now.AddHours(-2);

            // Empate de EffectiveAtUtc: CreatedAtUtc decide cuál es la última efectiva (LWW).
            var olderCreated = await SeedPriceVersionAsync(inventory, product, retail: 11m, wholesale: 10m,
                versionNumber: 2, effectiveAtUtc: sameEffective, createdAtUtc: sameEffective);
            var newerCreated = await SeedPriceVersionAsync(inventory, product, retail: 12m, wholesale: 10m,
                versionNumber: 3, effectiveAtUtc: sameEffective, createdAtUtc: sameEffective.AddMinutes(1));

            var sync = CreateSyncService(sales, inventory, CreateUser(role: UserRole.Cashier).Object);
            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    Guid.CreateVersion7(),
                    product.SyncId,
                    quantity: 1m,
                    unitPrice: 11m,
                    occurredAt: now.AddHours(-1),
                    priceVersionSyncId: olderCreated.SyncId)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Rejected, result.Status);
            Assert.Contains("no está vigente", result.Error);
            Assert.Contains(newerCreated.SyncId.ToString(), result.Error);
            Assert.False(await sales.Sales.AnyAsync());
            Assert.Equal(10m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
        }
    }

    [Fact]
    public async Task OfflineSale_PriceNotMatchingDeclaredVersion_IsRejected()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m, retail: 10m);

            var newer = await SeedPriceVersionAsync(inventory, product, retail: 12m, wholesale: 10m, versionNumber: 2);
            product.PriceRetailUSD = 12m;
            product.PriceUSD = 12m;
            product.ActivePriceVersion = newer;
            await inventory.SaveChangesAsync();

            var sync = CreateSyncService(sales, inventory, CreateUser(role: UserRole.Cashier).Object);
            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    Guid.CreateVersion7(),
                    product.SyncId,
                    quantity: 1m,
                    unitPrice: 10m,
                    priceVersionSyncId: newer.SyncId)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Rejected, result.Status);
            Assert.Contains("esperado 12", result.Error);
            Assert.False(await sales.Sales.AnyAsync());
        }
    }

    [Fact]
    public async Task OfflineSale_MissingPriceVersion_IsRejected()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);
            var sync = CreateSyncService(sales, inventory, CreateUser(role: UserRole.Cashier).Object);

            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(Guid.CreateVersion7(), product.SyncId, quantity: 1m)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Rejected, result.Status);
            Assert.Contains("priceVersionSyncId es obligatorio", result.Error);
            Assert.False(await sales.Sales.AnyAsync());
            Assert.Equal(10m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
        }
    }

    [Fact]
    public async Task OfflineSale_PriceVersionFromOtherProduct_IsRejected()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);
            var other = await SeedProductAsync(inventory, stock: 10m, sku: "SALE-2");
            var sync = CreateSyncService(sales, inventory, CreateUser(role: UserRole.Cashier).Object);

            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    Guid.CreateVersion7(),
                    product.SyncId,
                    quantity: 1m,
                    priceVersionSyncId: other.ActivePriceVersion!.SyncId)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Rejected, result.Status);
            Assert.Contains("no pertenece", result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.False(await sales.Sales.AnyAsync());
        }
    }

    [Fact]
    public async Task NegativeStock_AllowedWhenSettingOn()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 1m);
            SetSetting(inventory, SettingKeys.AllowNegativeStock, "True");
            var sync = CreateSyncService(sales, inventory, CreateUser().Object);

            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(Guid.CreateVersion7(), product.SyncId, quantity: 2m,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));

            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(response.Items).Status);
            var storedProduct = await inventory.Products.AsNoTracking().SingleAsync(candidate => candidate.Id == product.Id);
            Assert.Equal(-1m, storedProduct.StockQuantity);
            Assert.Equal(1, await inventory.StockMovements.CountAsync());
        }
    }

    [Fact]
    public async Task NegativeStock_QuarantinedWhenSettingOff()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 1m);
            var sync = CreateSyncService(sales, inventory, CreateUser().Object);

            var saleSyncId = Guid.CreateVersion7();
            var item = BuildSalePushItem(saleSyncId, product.SyncId, quantity: 2m,
                priceVersionSyncId: product.ActivePriceVersion!.SyncId);
            var response = await sync.PushAsync(PushRequest(device.Id, item));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Conflict, result.Status);

            var sale = await sales.Sales.AsNoTracking().SingleAsync(candidate => candidate.SyncId == saleSyncId);
            Assert.Equal(SaleStatus.Quarantined, sale.Status);
            Assert.Equal(SaleSyncStatus.Conflict, sale.SyncStatus);
            Assert.Null(sale.InvoiceNumber);
            Assert.Equal(1m, (await inventory.Products.AsNoTracking().SingleAsync(candidate => candidate.Id == product.Id)).StockQuantity);
            Assert.Equal(0, await inventory.StockMovements.CountAsync());

            var reconciliation = await new SyncReconciliationService(sales, inventory).GetAsync();
            Assert.Equal(1, reconciliation.ConflictSales);
            Assert.Single(reconciliation.QuarantinedSales);

            // La cuarentena es reversible: con el setting de negativos habilitado, el reintento
            // del MISMO payload (mismo movement SyncId) aplica la venta.
            SetSetting(inventory, SettingKeys.AllowNegativeStock, "True");
            var retry = await sync.PushAsync(PushRequest(device.Id, item));
            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(retry.Items).Status);

            var applied = await sales.Sales.AsNoTracking().SingleAsync(candidate => candidate.SyncId == saleSyncId);
            Assert.Equal(SaleStatus.Completed, applied.Status);
            Assert.Equal(SaleSyncStatus.Applied, applied.SyncStatus);
            Assert.Equal(-1m, (await inventory.Products.AsNoTracking().SingleAsync(candidate => candidate.Id == product.Id)).StockQuantity);
        }
    }

    [Fact]
    public async Task BusinessDay_AssignedLocally_ReconciledByHub()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);

            // Cierre con corte 2026-12-04 03:00 VET (07:00 UTC) que clausura el día 2026-12-03.
            var closureBusinessDay = new DateOnly(2026, 12, 3);
            await SeedClosureAsync(sales, Utc(2026, 12, 4, 7, 0), closureBusinessDay);

            var sync = CreateSyncService(sales, inventory, CreateUser().Object);
            var occurredAt = Utc(2026, 12, 4, 8, 0); // después del corte: día abierto 2026-12-04
            var openBusinessDay = closureBusinessDay.AddDays(1);
            var saleSyncId = Guid.CreateVersion7();

            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    saleSyncId,
                    product.SyncId,
                    occurredAt: occurredAt,
                    businessDay: closureBusinessDay,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId))); // el dispositivo se equivoca

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Applied, result.Status);
            Assert.True(result.Result!.Value.GetProperty("businessDayCorrected").GetBoolean());
            Assert.Equal("2026-12-04", result.Result.Value.GetProperty("businessDay").GetString());

            var sale = await sales.Sales.AsNoTracking().SingleAsync(candidate => candidate.SyncId == saleSyncId);
            Assert.Equal(openBusinessDay, sale.BusinessDay);

            var correction = await inventory.SyncChanges.AsNoTracking()
                .SingleAsync(change => change.EntityType == SyncEntityTypes.SaleBusinessDayCorrected);
            Assert.Equal(saleSyncId, correction.EntitySyncId);
            Assert.Contains("2026-12-04", correction.PayloadJson);
        }
    }

    [Fact]
    public async Task ClosureCutoff_SaleBeforeAfterCutoff_LandsInCorrectDay()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 20m);

            var closureBusinessDay = new DateOnly(2026, 12, 3);
            await SeedClosureAsync(sales, Utc(2026, 12, 4, 7, 0), closureBusinessDay);

            var sync = CreateSyncService(sales, inventory, CreateUser().Object);
            var beforeId = Guid.CreateVersion7();
            var afterId = Guid.CreateVersion7();

            // 06-D: antes del corte solo se acepta dentro de la tolerancia de skew (5 min); esa
            // venta pertenece al día que se cierra. Después del corte pertenece al día siguiente.
            var before = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    beforeId,
                    product.SyncId,
                    occurredAt: Utc(2026, 12, 4, 6, 58),
                    businessDay: closureBusinessDay,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));
            var after = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    afterId,
                    product.SyncId,
                    occurredAt: Utc(2026, 12, 4, 7, 30),
                    businessDay: closureBusinessDay.AddDays(1),
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));

            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(before.Items).Status);
            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(after.Items).Status);

            var storedBefore = await sales.Sales.AsNoTracking().SingleAsync(candidate => candidate.SyncId == beforeId);
            var storedAfter = await sales.Sales.AsNoTracking().SingleAsync(candidate => candidate.SyncId == afterId);
            Assert.Equal(closureBusinessDay, storedBefore.BusinessDay);
            Assert.Equal(closureBusinessDay.AddDays(1), storedAfter.BusinessDay);
        }
    }

    [Fact]
    public async Task OfflineSale_BackdatedOccurredAt_IsRejected()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);
            await SeedClosureAsync(sales, Utc(2026, 12, 4, 7, 0), new DateOnly(2026, 12, 3));

            var sync = CreateSyncService(sales, inventory, CreateUser().Object);
            var occurredAt = Utc(2026, 11, 20, 15, 0); // día de negocio ya cerrado
            var businessDay = new DateOnly(2026, 11, 20);
            var saleSyncId = Guid.CreateVersion7();

            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    saleSyncId,
                    product.SyncId,
                    occurredAt: occurredAt,
                    businessDay: businessDay,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Rejected, result.Status);
            Assert.Contains(occurredAt.ToString("O"), result.Error);
            Assert.Contains("día de negocio cerrado", result.Error);
            Assert.Contains("2026-12-04T07:00", result.Error);
            Assert.Contains("2026-12-03", result.Error);
            Assert.False(await sales.Sales.AnyAsync());
            Assert.Equal(10m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
            Assert.Equal(0, await inventory.StockMovements.CountAsync());
        }
    }

    [Fact]
    public async Task OfflineSale_BackdatedClosureInsertedLast_DoesNotReopenNewerClosedDay()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);

            // Cierre del día más nuevo (Id 1) y luego un cierre retroactivo del día anterior (Id 2).
            await SeedClosureAsync(sales, Utc(2026, 12, 8, 20, 0), new DateOnly(2026, 12, 8));
            await SeedClosureAsync(sales, Utc(2026, 12, 7, 20, 0), new DateOnly(2026, 12, 7));

            var sync = CreateSyncService(sales, inventory, CreateUser().Object);
            var occurredAt = Utc(2026, 12, 8, 19, 0); // antes del corte del 8, día ya cerrado
            var saleSyncId = Guid.CreateVersion7();

            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    saleSyncId,
                    product.SyncId,
                    occurredAt: occurredAt,
                    businessDay: new DateOnly(2026, 12, 8),
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Rejected, result.Status);
            Assert.Contains("día de negocio cerrado", result.Error);
            Assert.Contains("2026-12-08T20:00", result.Error);
            Assert.False(await sales.Sales.AnyAsync());
            Assert.Equal(10m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
        }
    }

    [Fact]
    public async Task OfflineSale_OccurredAtBeforeFirstClosure_IsAllowed()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);

            // Instalación nueva: sin cierres no hay día cerrado contra el cual acotar.
            var sync = CreateSyncService(sales, inventory, CreateUser().Object);
            var occurredAt = Utc(2026, 12, 1, 15, 0);
            var saleSyncId = Guid.CreateVersion7();

            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    saleSyncId,
                    product.SyncId,
                    occurredAt: occurredAt,
                    businessDay: new DateOnly(2026, 12, 1),
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));

            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(response.Items).Status);

            var sale = await sales.Sales.AsNoTracking().SingleAsync(candidate => candidate.SyncId == saleSyncId);
            Assert.Equal(new DateOnly(2026, 12, 1), sale.BusinessDay);
            Assert.Equal(8m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
            Assert.Equal(1, await inventory.StockMovements.CountAsync());
        }
    }

    [Fact]
    public async Task OfflineSale_OccurredAtAtOpenDayBoundary_IsAccepted()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 20m);

            var closureBusinessDay = new DateOnly(2026, 12, 3);
            await SeedClosureAsync(sales, Utc(2026, 12, 4, 7, 0), closureBusinessDay);

            var sync = CreateSyncService(sales, inventory, CreateUser().Object);
            var atCutoffId = Guid.CreateVersion7();
            var insideSkewId = Guid.CreateVersion7();
            var outsideSkewId = Guid.CreateVersion7();

            // Frontera inclusiva del día abierto: el corte exacto ya es día siguiente.
            var atCutoff = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    atCutoffId,
                    product.SyncId,
                    quantity: 1m,
                    occurredAt: Utc(2026, 12, 4, 7, 0),
                    businessDay: closureBusinessDay.AddDays(1),
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));
            // Dentro del skew (límite inferior exacto, 5 min antes del corte): se acepta.
            var insideSkew = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    insideSkewId,
                    product.SyncId,
                    quantity: 1m,
                    occurredAt: Utc(2026, 12, 4, 6, 55),
                    businessDay: closureBusinessDay,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));
            // Un segundo después del límite: retrodatada a un día cerrado.
            var outsideSkew = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    outsideSkewId,
                    product.SyncId,
                    quantity: 1m,
                    occurredAt: Utc(2026, 12, 4, 6, 54),
                    businessDay: closureBusinessDay,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));
            // Frontera al segundo: 06:54:59 también queda fuera del skew.
            var oneSecondEarlierId = Guid.CreateVersion7();
            var oneSecondEarlier = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    oneSecondEarlierId,
                    product.SyncId,
                    quantity: 1m,
                    occurredAt: new DateTime(2026, 12, 4, 6, 54, 59, DateTimeKind.Utc),
                    businessDay: closureBusinessDay,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));

            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(atCutoff.Items).Status);
            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(insideSkew.Items).Status);
            var rejected = Assert.Single(outsideSkew.Items);
            Assert.Equal(SyncPushStatuses.Rejected, rejected.Status);
            Assert.Contains("día de negocio cerrado", rejected.Error);
            Assert.Equal(SyncPushStatuses.Rejected, Assert.Single(oneSecondEarlier.Items).Status);

            var storedAtCutoff = await sales.Sales.AsNoTracking().SingleAsync(candidate => candidate.SyncId == atCutoffId);
            var storedInsideSkew = await sales.Sales.AsNoTracking().SingleAsync(candidate => candidate.SyncId == insideSkewId);
            Assert.Equal(closureBusinessDay.AddDays(1), storedAtCutoff.BusinessDay);
            Assert.Equal(closureBusinessDay, storedInsideSkew.BusinessDay);
            Assert.False(await sales.Sales.AnyAsync(candidate => candidate.SyncId == outsideSkewId));
            Assert.False(await sales.Sales.AnyAsync(candidate => candidate.SyncId == oneSecondEarlierId));
            Assert.Equal(18m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
        }
    }

    [Fact]
    public async Task OfflineSale_BackdatedTamperedPriceAndNoStock_RejectsForDate()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 1m);
            await SeedClosureAsync(sales, Utc(2026, 12, 4, 7, 0), new DateOnly(2026, 12, 3));

            // Venta retrodatada, con precio manipulado (5 vs versión 10) y stock insuficiente:
            // la cota de fecha se valida antes del precio y de la cuarentena.
            var sync = CreateSyncService(sales, inventory, CreateUser().Object);
            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    Guid.CreateVersion7(),
                    product.SyncId,
                    unitPrice: 5m,
                    occurredAt: Utc(2026, 12, 3, 15, 0),
                    businessDay: new DateOnly(2026, 12, 3),
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Rejected, result.Status);
            Assert.Contains("día de negocio cerrado", result.Error);
            Assert.DoesNotContain("no coincide con la versión", result.Error);
            Assert.DoesNotContain("Stock insuficiente", result.Error);
            Assert.False(await sales.Sales.AnyAsync());
            Assert.Equal(1m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
            Assert.Equal(0, await inventory.StockMovements.CountAsync());
        }
    }

    [Fact]
    public async Task OfflineSale_OccurredAtInClosedDay_IsRejectedOrQuarantined()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 1m);
            await SeedClosureAsync(sales, Utc(2026, 12, 3, 7, 0), new DateOnly(2026, 12, 2));
            await SeedClosureAsync(sales, Utc(2026, 12, 4, 7, 0), new DateOnly(2026, 12, 3));

            // Venta del día que cerró el último cierre y con stock insuficiente: el rechazo por
            // fecha ocurre antes de la cuarentena, así que no se persiste venta ni se toca stock.
            var sync = CreateSyncService(sales, inventory, CreateUser().Object);
            var businessDay = new DateOnly(2026, 12, 3);
            var saleSyncId = Guid.CreateVersion7();

            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    saleSyncId,
                    product.SyncId,
                    occurredAt: Utc(2026, 12, 3, 15, 0),
                    businessDay: businessDay,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Rejected, result.Status);
            Assert.Contains("día de negocio cerrado", result.Error);
            Assert.False(await sales.Sales.AnyAsync());
            Assert.Equal(1m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
            Assert.Equal(0, await inventory.StockMovements.CountAsync());
            Assert.Equal(0, await inventory.SyncChanges.CountAsync(change => change.EntitySyncId == saleSyncId));
        }
    }

    [Fact]
    public async Task OfflineSale_Replay_AfterBackdate_StillDuplicate()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);

            var sync = CreateSyncService(sales, inventory, CreateUser().Object);
            var saleSyncId = Guid.CreateVersion7();
            var item = BuildSalePushItem(
                saleSyncId,
                product.SyncId,
                occurredAt: Utc(2026, 12, 4, 6, 30),
                businessDay: new DateOnly(2026, 12, 4),
                priceVersionSyncId: product.ActivePriceVersion!.SyncId);

            Assert.Equal(SyncPushStatuses.Applied, Assert.Single((await sync.PushAsync(PushRequest(device.Id, item))).Items).Status);

            // El cierre posterior vuelve "retrodatada" la venta, pero el replay ya aplicado no se
            // revalida: sigue siendo duplicate y no vuelve a tocar stock.
            await SeedClosureAsync(sales, Utc(2026, 12, 4, 7, 0), new DateOnly(2026, 12, 3));

            var replay = await sync.PushAsync(PushRequest(device.Id, item));
            Assert.Equal(SyncPushStatuses.Duplicate, Assert.Single(replay.Items).Status);
            Assert.Equal(1, await sales.Sales.CountAsync());
            Assert.Equal(1, await inventory.StockMovements.CountAsync());
            Assert.Equal(8m, (await inventory.Products.AsNoTracking().SingleAsync()).StockQuantity);
        }
    }

    [Fact]
    public async Task ReceiptOff_NoPrint_NoInvoiceDisplay_HistoryOnly()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);
            SetSetting(inventory, SettingKeys.Invoicing.Enabled, "False");
            var sync = CreateSyncService(sales, inventory, CreateUser().Object);

            var saleSyncId = Guid.CreateVersion7();
            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(saleSyncId, product.SyncId,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));

            var result = Assert.Single(response.Items);
            Assert.Equal(SyncPushStatuses.Applied, result.Status);
            Assert.Equal(JsonValueKind.Null, result.Result!.Value.GetProperty("invoiceNumber").ValueKind);

            var sale = await sales.Sales.AsNoTracking().SingleAsync(candidate => candidate.SyncId == saleSyncId);
            Assert.NotNull(sale.InvoiceNumber); // consecutivo interno invisible, sin comprobante

            SetSetting(inventory, SettingKeys.Invoicing.Enabled, "True");
            var second = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(Guid.CreateVersion7(), product.SyncId,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));
            var secondResult = Assert.Single(second.Items);
            Assert.Equal(JsonValueKind.Number, secondResult.Result!.Value.GetProperty("invoiceNumber").ValueKind);
        }
    }

    [Fact]
    public async Task History_FiltersByBusinessDay_NotByRawDate()
    {
        var (sales, inventory, connection) = CreateDb();
        using (connection)
        using (sales)
        using (inventory)
        {
            await TestDatabaseFactory.SeedStandardSalesDataAsync(sales);
            var device = await SeedDeviceAsync(inventory);
            var product = await SeedProductAsync(inventory, stock: 10m);

            var closureBusinessDay = new DateOnly(2026, 12, 3);
            await SeedClosureAsync(sales, Utc(2026, 12, 4, 7, 0), closureBusinessDay);
            var openBusinessDay = closureBusinessDay.AddDays(1);

            var sync = CreateSyncService(sales, inventory, CreateUser().Object);
            var saleSyncId = Guid.CreateVersion7();
            var calendarDay = new DateOnly(2026, 12, 5);

            // Venta posterior al corte (día calendario 2026-12-05) que el hub asigna al día de
            // negocio abierto 2026-12-04: el historial filtra por BusinessDay, no por Date.
            var response = await sync.PushAsync(PushRequest(
                device.Id,
                BuildSalePushItem(
                    saleSyncId,
                    product.SyncId,
                    occurredAt: Utc(2026, 12, 5, 15, 0),
                    businessDay: calendarDay,
                    priceVersionSyncId: product.ActivePriceVersion!.SyncId)));

            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(response.Items).Status);

            var history = CreateHistoryService(sales);
            var (openDayItems, openDayCount) = await history.GetSalesHistoryAsync(
                1,
                20,
                new DateTime(2026, 12, 4),
                new DateTime(2026, 12, 4));
            var (calendarDayItems, calendarDayCount) = await history.GetSalesHistoryAsync(
                1,
                20,
                new DateTime(2026, 12, 5),
                new DateTime(2026, 12, 5));

            Assert.Equal(1, openDayCount);
            var openDaySale = Assert.Single(openDayItems);
            Assert.Equal(openBusinessDay, openDaySale.BusinessDay);
            Assert.Equal(0, calendarDayCount);
            Assert.Empty(calendarDayItems);
        }
    }
}
