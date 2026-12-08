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
using Core.Interfaces;
using Inventory.Module.Data;
using Microsoft.Data.Sqlite;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Handoff 04-A (S10): un cambio de producto o de versión de precio creado por el push de un
/// dispositivo debe quedar en el journal con su payload aplicable completo. Antes se persistía un
/// resumen canónico sin precios y un segundo dispositivo no podía reconstruirlos al pullear.
/// </summary>
public class CatalogJournalPayloadTests
{
    private static Mock<ICurrentUserService> CreateUser()
    {
        var user = new Mock<ICurrentUserService>();
        user.SetupGet(candidate => candidate.UserId).Returns("1");
        user.SetupGet(candidate => candidate.UserRole).Returns(UserRole.Admin);
        user.SetupGet(candidate => candidate.CanMutateCatalog).Returns(true);
        user.SetupGet(candidate => candidate.CanMutateSettings).Returns(true);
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
            Name = "Journal Test Device",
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
        string operation = "Upsert")
        => new()
        {
            ClientChangeId = Guid.CreateVersion7(),
            EntityType = entityType,
            EntitySyncId = entitySyncId,
            Operation = operation,
            Payload = JsonSerializer.SerializeToElement(payload)
        };

    [Fact]
    public async Task CatalogPush_Roundtrip_PreservesPricesForOtherDevices()
    {
        var (db, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        using (connection)
        using (db)
        {
            var user = CreateUser().Object;
            var service = CreateSyncService(db, user);
            var origin = await SeedDeviceAsync(db);
            var consumer = await SeedDeviceAsync(db);

            var now = DateTime.UtcNow;
            var productSyncId = Guid.CreateVersion7();
            var initialVersionSyncId = Guid.CreateVersion7();
            var productResponse = await service.PushAsync(new SyncPushRequest
            {
                DeviceId = origin.Id,
                Changes = new List<SyncPushItem>
                {
                    PushItem(
                        SyncEntityTypes.Product,
                        productSyncId,
                        new
                        {
                            sku = "RT-PRICE-1",
                            name = "Roundtrip",
                            description = "Producto de prueba",
                            isActive = true,
                            hasWholesale = false,
                            isGroupHeader = false,
                            unitOfMeasure = "Und",
                            conversionFactor = 1,
                            minWholesaleQuantity = 6,
                            lowStockThreshold = 0,
                            updatedAtUtc = now,
                            prices = new
                            {
                                versionSyncId = initialVersionSyncId,
                                priceUsd = 14m,
                                priceRetailUsd = 14m,
                                priceWholesaleUsd = 14m,
                                profitMarginRetail = 100m,
                                profitMarginWholesale = 100m,
                                source = "Manual",
                                effectiveAtUtc = now,
                                createdAtUtc = now
                            }
                        })
                }
            });

            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(productResponse.Items).Status);

            var newVersionSyncId = Guid.CreateVersion7();
            var versionResponse = await service.PushAsync(new SyncPushRequest
            {
                DeviceId = origin.Id,
                Changes = new List<SyncPushItem>
                {
                    PushItem(
                        SyncEntityTypes.ProductPriceVersion,
                        newVersionSyncId,
                        new
                        {
                            productSyncId,
                            versionSyncId = newVersionSyncId,
                            versionNumber = 2,
                            priceUsd = 21m,
                            priceRetailUsd = 21m,
                            priceWholesaleUsd = 21m,
                            profitMarginRetail = 120m,
                            profitMarginWholesale = 120m,
                            source = "Manual",
                            effectiveAtUtc = now.AddMinutes(1),
                            createdAtUtc = now.AddMinutes(1),
                            hasWholesale = false,
                            minWholesaleQuantity = 6
                        },
                        operation: "Append")
                }
            });

            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(versionResponse.Items).Status);

            var pull = await service.PullAsync(consumer.Id, afterSequence: 0, limit: 100);

            var productChange = pull.Changes.Single(change =>
                change.EntityType == SyncEntityTypes.Product && change.EntitySyncId == productSyncId);
            var productPayload = productChange.Payload!.Value;
            Assert.True(productPayload.TryGetProperty("prices", out var prices));
            Assert.Equal(14m, prices.GetProperty("priceRetailUsd").GetDecimal());
            Assert.Equal(initialVersionSyncId, prices.GetProperty("versionSyncId").GetGuid());

            var versionChange = pull.Changes.Single(change =>
                change.EntityType == SyncEntityTypes.ProductPriceVersion && change.EntitySyncId == newVersionSyncId);
            var versionPayload = versionChange.Payload!.Value;
            Assert.Equal(productSyncId, versionPayload.GetProperty("productSyncId").GetGuid());
            Assert.Equal(21m, versionPayload.GetProperty("priceRetailUsd").GetDecimal());
            Assert.Equal(120m, versionPayload.GetProperty("profitMarginRetail").GetDecimal());
            Assert.Equal("Manual", versionPayload.GetProperty("source").GetString());
            Assert.True(versionPayload.TryGetProperty("effectiveAtUtc", out _));
        }
    }
}
