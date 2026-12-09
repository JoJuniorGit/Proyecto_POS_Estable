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
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Integration;

// Handoff 01: contrato del núcleo de sync del hub. Estos tests usan InMemory/SQLite; la
// migración real y el backfill se validan en SyncCoreMigrationTests (carril PostgreSQL).
public class SyncCoreTests
{
    private static InventoryDbContext CreateInMemoryDb()
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new InventoryDbContext(options);
    }

    private static Mock<ICurrentUserService> CreateUser(UserRole role = UserRole.Admin, int userId = 1)
    {
        var user = new Mock<ICurrentUserService>();
        user.SetupGet(candidate => candidate.UserRole).Returns(role);
        user.SetupGet(candidate => candidate.UserId).Returns(userId.ToString());
        return user;
    }

    private static SyncService CreateService(InventoryDbContext db, ICurrentUserService user)
        => new(db, new ISyncEntityHandler[] { new SystemSettingSyncHandler() }, user);

    private static async Task<SyncDevice> SeedDeviceAsync(
        InventoryDbContext db,
        int userId = 1,
        SyncDeviceStatus status = SyncDeviceStatus.Active)
    {
        var device = new SyncDevice
        {
            Name = "Test Device",
            Platform = "Test",
            UserId = userId,
            Status = status
        };
        db.SyncDevices.Add(device);
        await db.SaveChangesAsync();
        return device;
    }

    private static SyncPushItem SettingItem(string key, string value, Guid clientChangeId)
        => new()
        {
            ClientChangeId = clientChangeId,
            EntityType = SyncEntityTypes.SystemSetting,
            EntitySyncId = SyncIdentity.ForSystemSetting(key),
            Operation = "Upsert",
            Payload = JsonSerializer.SerializeToElement(new { key, value })
        };

    private static SyncPushRequest SingleChangeRequest(Guid deviceId, SyncPushItem item)
        => new() { DeviceId = deviceId, Changes = new List<SyncPushItem> { item } };

    [Fact]
    public async Task SyncPush_Replay_ReturnsStoredResult_AndDoesNotDuplicate()
    {
        await using var db = CreateInMemoryDb();
        var device = await SeedDeviceAsync(db);
        var service = CreateService(db, CreateUser().Object);

        var item = SettingItem(SettingKeys.AllowNegativeStock, "True", Guid.CreateVersion7());
        var request = SingleChangeRequest(device.Id, item);

        var first = await service.PushAsync(request);
        var firstResult = Assert.Single(first.Items);
        Assert.Equal(SyncPushStatuses.Applied, firstResult.Status);
        Assert.NotNull(firstResult.Sequence);
        Assert.Equal("True", firstResult.Result!.Value.GetProperty("value").GetString());

        var replay = await service.PushAsync(request);
        var replayResult = Assert.Single(replay.Items);
        Assert.Equal(SyncPushStatuses.Duplicate, replayResult.Status);
        Assert.Equal(firstResult.Sequence, replayResult.Sequence);
        Assert.Equal("True", replayResult.Result!.Value.GetProperty("value").GetString());

        Assert.Equal(1, await db.SyncChanges.CountAsync());
        var setting = await db.SystemSettings.FindAsync(SettingKeys.AllowNegativeStock);
        Assert.Equal("True", setting!.Value);
        var duplicate = await db.SyncChanges.SingleAsync();
        Assert.Equal(device.Id, duplicate.DeviceId);
        Assert.Equal(item.ClientChangeId, duplicate.ClientChangeId);
        Assert.Equal(SyncEntityTypes.SystemSetting, duplicate.EntityType);
        Assert.Equal(SyncIdentity.ForSystemSetting(SettingKeys.AllowNegativeStock), duplicate.EntitySyncId);
        Assert.NotNull(duplicate.ResultJson);
    }

    [Fact]
    public async Task SyncPush_ConcurrentSameClientChange_OnlyOneApplies()
    {
        var (db, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        using (connection)
        using (db)
        {
            var device = await SeedDeviceAsync(db);

            // La garantía es el índice único: dos filas con el mismo (DeviceId, ClientChangeId)
            // no pueden coexistir aunque dos requests pasen el pre-check a la vez.
            var clientChangeId = Guid.CreateVersion7();
            db.SyncChanges.AddRange(
                NewChange(device.Id, clientChangeId, Guid.CreateVersion7()),
                NewChange(device.Id, clientChangeId, Guid.CreateVersion7()));

            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();
            Assert.Equal(0, await db.SyncChanges.CountAsync());

            var service = CreateService(db, CreateUser().Object);
            var item = SettingItem(SettingKeys.AllowNegativeStock, "False", clientChangeId);

            var applied = await service.PushAsync(SingleChangeRequest(device.Id, item));
            Assert.Equal(SyncPushStatuses.Applied, Assert.Single(applied.Items).Status);

            var replay = await service.PushAsync(SingleChangeRequest(device.Id, item));
            Assert.Equal(SyncPushStatuses.Duplicate, Assert.Single(replay.Items).Status);

            Assert.Equal(1, await db.SyncChanges.CountAsync());
        }
    }

    [Fact]
    public async Task SyncPull_OrdersBySequence_AndPaginates()
    {
        await using var db = CreateInMemoryDb();
        var device = await SeedDeviceAsync(db);
        var service = CreateService(db, CreateUser().Object);

        for (var index = 0; index < 3; index++)
        {
            db.SyncChanges.Add(NewChange(device.Id, Guid.CreateVersion7(), Guid.CreateVersion7(), "{\"n\":" + index + "}"));
            await db.SaveChangesAsync();
        }

        var firstPage = await service.PullAsync(device.Id, afterSequence: 0, limit: 2);
        Assert.Equal(2, firstPage.Changes.Count);
        Assert.True(firstPage.HasMore);
        Assert.True(firstPage.Changes[0].Sequence < firstPage.Changes[1].Sequence);
        Assert.Equal(firstPage.Changes[^1].Sequence, firstPage.NextSequence);

        var secondPage = await service.PullAsync(device.Id, firstPage.NextSequence, limit: 2);
        var lastChange = Assert.Single(secondPage.Changes);
        Assert.False(secondPage.HasMore);
        Assert.Equal(3, lastChange.Sequence);
        Assert.Equal(3, secondPage.NextSequence);

        var emptyPage = await service.PullAsync(device.Id, secondPage.NextSequence, limit: 2);
        Assert.Empty(emptyPage.Changes);
        Assert.Equal(3, emptyPage.NextSequence);

        var cursor = await db.SyncCursors.SingleAsync(existing => existing.DeviceId == device.Id);
        Assert.Equal(3, cursor.LastPulledSequence);
    }

    [Fact]
    public async Task SyncDeviceRevoked_RejectsPushAndPull()
    {
        await using var db = CreateInMemoryDb();
        var revoked = await SeedDeviceAsync(db, status: SyncDeviceStatus.Revoked);
        var foreign = await SeedDeviceAsync(db, userId: 2);
        var service = CreateService(db, CreateUser(userId: 1).Object);

        var push = await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => service.PushAsync(SingleChangeRequest(revoked.Id, SettingItem(SettingKeys.Invoicing.Enabled, "False", Guid.CreateVersion7()))));
        Assert.Contains("revocado", push.Message, StringComparison.OrdinalIgnoreCase);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PullAsync(revoked.Id, 0, 10));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PullAsync(foreign.Id, 0, 10));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.PullAsync(Guid.CreateVersion7(), 0, 10));
    }

    [Fact]
    public async Task SyncAlias_ResolvesLocalToGlobal()
    {
        await using var db = CreateInMemoryDb();
        var deviceId = Guid.CreateVersion7();
        var service = new SyncAliasService(db);

        Assert.Null(await service.ResolveAsync(deviceId, "Product", 42));

        var globalSyncId = Guid.CreateVersion7();
        await service.RegisterAsync(deviceId, "Product", 42, globalSyncId);
        Assert.Equal(globalSyncId, await service.ResolveAsync(deviceId, "Product", 42));

        var updatedSyncId = Guid.CreateVersion7();
        await service.RegisterAsync(deviceId, "Product", 42, updatedSyncId);
        Assert.Equal(updatedSyncId, await service.ResolveAsync(deviceId, "Product", 42));
        Assert.Equal(1, await db.SyncEntityAliases.CountAsync());
        Assert.Null(await service.ResolveAsync(Guid.CreateVersion7(), "Product", 42));
    }

    [Fact]
    public async Task SystemSettingChange_ReplicatesWithAudit()
    {
        await using var db = CreateInMemoryDb();
        var device = await SeedDeviceAsync(db, userId: 7);
        var user = CreateUser(UserRole.Admin, userId: 7);
        var settingsService = new SystemSettingsService(db, cache: null, currentUserService: user.Object);

        await settingsService.SetSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SettingKeys.AllowNegativeStock] = "True",
            [SettingKeys.Invoicing.Enabled] = "False",
            [SettingKeys.ExchangeRate] = "36.50"
        });

        var changes = await db.SyncChanges.AsNoTracking().OrderBy(change => change.Sequence).ToListAsync();
        Assert.Equal(2, changes.Count);
        Assert.All(changes, change =>
        {
            Assert.Equal(Guid.Empty, change.DeviceId);
            Assert.Equal(SyncEntityTypes.SystemSetting, change.EntityType);
            Assert.Equal(7, change.AppliedByUserId);
            Assert.NotEqual(default, change.AppliedAtUtc);
        });

        var payloads = changes
            .Select(change => JsonDocument.Parse(change.PayloadJson).RootElement)
            .ToList();
        Assert.Contains(payloads, payload => payload.GetProperty("key").GetString() == SettingKeys.AllowNegativeStock);
        Assert.Contains(payloads, payload => payload.GetProperty("key").GetString() == SettingKeys.Invoicing.Enabled);
        Assert.DoesNotContain(payloads, payload => payload.GetProperty("key").GetString() == SettingKeys.ExchangeRate);

        var negativeStockChange = changes.Single(change =>
            JsonDocument.Parse(change.PayloadJson).RootElement.GetProperty("key").GetString() == SettingKeys.AllowNegativeStock);
        Assert.Equal(
            SyncIdentity.ForSystemSetting(SettingKeys.AllowNegativeStock),
            negativeStockChange.EntitySyncId);

        // El cambio server-side llega por pull al dispositivo.
        var service = CreateService(db, user.Object);
        var pulled = await service.PullAsync(device.Id, afterSequence: 0, limit: 10);
        Assert.Equal(2, pulled.Changes.Count);
        Assert.All(pulled.Changes, change => Assert.Equal(SyncEntityTypes.SystemSetting, change.EntityType));
        Assert.Equal(changes[^1].Sequence, pulled.NextSequence);
    }

    [Fact]
    public async Task SyncDevices_List_ReturnsActiveAndRevoked()
    {
        await using var db = CreateInMemoryDb();
        var active = await SeedDeviceAsync(db);
        var revoked = await SeedDeviceAsync(db, userId: 2);

        var user = CreateUser();
        var service = CreateService(db, user.Object);
        await service.RevokeAsync(revoked.Id);

        var devices = await service.ListDevicesAsync();

        Assert.Equal(2, devices.Count);
        Assert.Contains(devices, device => device.Id == active.Id && device.Status == "Active");
        var revokedDto = Assert.Single(devices, device => device.Id == revoked.Id);
        Assert.Equal("Revoked", revokedDto.Status);
        Assert.NotNull(revokedDto.RevokedAtUtc);
        Assert.Equal(1, revokedDto.RevokedByUserId);
    }

    private static SyncChange NewChange(Guid deviceId, Guid clientChangeId, Guid entitySyncId, string payload = "{}")
        => new()
        {
            DeviceId = deviceId,
            ClientChangeId = clientChangeId,
            EntityType = SyncEntityTypes.SystemSetting,
            EntitySyncId = entitySyncId,
            Operation = SyncOperation.Upsert,
            PayloadJson = payload,
            AppliedAtUtc = DateTime.UtcNow
        };
}
