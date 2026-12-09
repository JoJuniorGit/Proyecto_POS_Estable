using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Backend.API.Services.Sync;
using CommandCenter.Tests.Builders;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Handoff 03: la aplicación de una venta offline debe funcionar contra PostgreSQL real
/// (transacción cruzada Sales/Inventory, nextval de factura y ExecuteUpdate de stock).
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class OfflineSalesPostgresTests
{
    [Fact]
    public async Task OfflineSale_AppliesOnce_OnPostgres_WithInternalInvoiceSequence()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: true,
            seedStandardSalesData: true,
            applyInventoryMigrations: true);

        await using var sales = database.CreateSalesDbContextWithRetry();
        await using var inventory = database.CreateInventoryDbContext();

        var device = new SyncDevice
        {
            Name = "Offline PG Device",
            Platform = "Test",
            UserId = 1,
            Status = SyncDeviceStatus.Active
        };
        inventory.SyncDevices.Add(device);

        var product = new Product
        {
            Name = "Producto PG",
            SKU = "PG-SALE-1",
            StockQuantity = 10m,
            CostPriceUSD = 5m,
            PriceUSD = 10m,
            PriceRetailUSD = 10m,
            PriceWholesaleUSD = 9m,
            ProfitMarginRetail = 100m,
            ProfitMarginWholesale = 80m,
            ProfitPercentage = 100m,
            IsActive = true
        };
        inventory.Products.Add(product);
        await inventory.SaveChangesAsync();

        var priceVersion = new ProductPriceVersion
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
            EffectiveAtUtc = DateTime.UtcNow.AddDays(-2),
            CreatedAtUtc = DateTime.UtcNow.AddDays(-2)
        };
        inventory.ProductPriceVersions.Add(priceVersion);
        product.ActivePriceVersion = priceVersion;
        product.PriceVersionCounter = 1;
        await inventory.SaveChangesAsync();

        var user = new Mock<ICurrentUserService>();
        user.SetupGet(candidate => candidate.UserId).Returns("1");
        user.SetupGet(candidate => candidate.UserRole).Returns(UserRole.Admin);

        var inventoryService = new InventoryService(inventory, user.Object);
        var sync = new SyncService(
            inventory,
            new ISyncEntityHandler[] { new SaleSyncHandler(sales, inventory, inventoryService) },
            user.Object);

        const decimal rate = 50m;
        var quantity = 2m;
        var unitPrice = 10m;
        var subtotal = quantity * unitPrice;
        var unitPriceBsS = unitPrice * rate;
        var subtotalBsS = PricingCalculator.RoundToDigital(quantity * unitPriceBsS);
        var totalBsS = PricingCalculator.RoundToDigital(subtotalBsS);
        var occurredAt = DateTime.UtcNow.AddHours(-1);
        var saleSyncId = Guid.CreateVersion7();

        var payload = new
        {
            saleSyncId,
            occurredAt,
            businessDay = TimeZoneHelper.GetVenezuelaDate(occurredAt).ToString("yyyy-MM-dd"),
            priceListType = "Retail",
            saleType = "Merchandise",
            appliedRate = rate,
            subtotal,
            totalUsd = subtotal,
            totalBsS,
            subtotalBsS,
            roundingAdjustment = 0m,
            finalPaidAmountBsS = totalBsS,
            primaryCurrencyCode = "USD",
            secondaryCurrencyCode = "VES",
            monetaryMode = "Dual",
            items = new[]
            {
                new
                {
                    productSyncId = product.SyncId,
                    productName = product.Name,
                    quantity,
                    unitPrice,
                    subtotal,
                    unitPriceBsS,
                    subtotalBsS,
                    unitCostUsd = 5m,
                    roundingRuleCashBs = "ExactMath",
                    isCustomPrice = false,
                    priceVersionSyncId = priceVersion.SyncId
                }
            },
            payments = new[]
            {
                new
                {
                    paymentMethodName = "Efectivo Bs.S",
                    amount = subtotal,
                    amountBsS = totalBsS,
                    exchangeRate = rate,
                    currencyCode = "Bs.S"
                }
            },
            movements = new[]
            {
                new
                {
                    syncId = Guid.CreateVersion7(),
                    productSyncId = product.SyncId,
                    quantityChange = -quantity,
                    reason = "Sale PG",
                    movementDate = occurredAt
                }
            }
        };

        var item = new SyncPushItem
        {
            ClientChangeId = Guid.CreateVersion7(),
            EntityType = SyncEntityTypes.Sale,
            EntitySyncId = saleSyncId,
            Operation = "Append",
            Payload = JsonSerializer.SerializeToElement(payload)
        };

        var request = new SyncPushRequest
        {
            DeviceId = device.Id,
            Changes = new List<SyncPushItem> { item }
        };

        var first = await sync.PushAsync(request);
        Assert.Equal(SyncPushStatuses.Applied, Assert.Single(first.Items).Status);

        var replay = await sync.PushAsync(request);
        Assert.Equal(SyncPushStatuses.Duplicate, Assert.Single(replay.Items).Status);

        var sale = await sales.Sales.AsNoTracking().SingleAsync(candidate => candidate.SyncId == saleSyncId);
        Assert.NotNull(sale.InvoiceNumber);
        Assert.Equal(SaleSyncStatus.Applied, sale.SyncStatus);

        var storedProduct = await inventory.Products.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal(8m, storedProduct.StockQuantity);

        var movement = await inventory.StockMovements.AsNoTracking().SingleAsync();
        Assert.Equal(-2m, movement.QuantityChange);
        Assert.Equal(saleSyncId, movement.SaleSyncId);
        Assert.NotEqual(Guid.Empty, movement.SyncId);
    }
}
