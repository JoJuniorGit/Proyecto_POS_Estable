using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.Sync;
using Xunit;

namespace CommandCenter.Tests.Sync;

public class DesktopSyncCoordinatorTests
{
    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "cc-pos-sync-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
        }
    }

    private static UserSession CreateLoggedInSession()
    {
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Name = "Tester", Role = UserRole.Admin });
        return session;
    }

    [Fact]
    public async Task SyncCoordinator_Backoff_OnHubUnavailable()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteLocalStore(Path.Combine(directory, "local.db"));
            var settings = new FakeSettingsStore
            {
                Settings = new ClientAppSettings
                {
                    SyncDeviceId = Guid.CreateVersion7(),
                    SyncDeviceName = "Caja secundaria"
                }
            };
            var engine = new StubSyncEngine
            {
                Handler = (_, _) => throw new SyncHubUnavailableException("Hub apagado")
            };
            var jitter = new FixedJitterProvider();
            using var coordinator = new SyncCoordinator(store, engine, settings, CreateLoggedInSession(), jitter);

            await Assert.ThrowsAsync<SyncHubUnavailableException>(() => coordinator.SyncOnceAsync());

            Assert.Equal(SyncRunState.Offline, coordinator.Status.State);
            Assert.True(coordinator.Status.IsLinked);
            Assert.False(string.IsNullOrWhiteSpace(coordinator.Status.LastError));

            var first = SyncCoordinator.ComputeBackoffDelay(1, jitter);
            var second = SyncCoordinator.ComputeBackoffDelay(2, jitter);
            var third = SyncCoordinator.ComputeBackoffDelay(3, jitter);

            Assert.True(first < second, $"{first} no es menor que {second}");
            Assert.True(second < third, $"{second} no es menor que {third}");
            Assert.True(third <= TimeSpan.FromSeconds(61));
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task SyncCoordinator_PurgesAcknowledgedOutbox()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteLocalStore(Path.Combine(directory, "local.db"));
            var settings = new FakeSettingsStore
            {
                Settings = new ClientAppSettings { SyncDeviceId = Guid.CreateVersion7() }
            };

            var oldChangeId = Guid.CreateVersion7();
            var freshChangeId = Guid.CreateVersion7();
            await store.EnqueueOutboxAsync(NewOutboxItem(oldChangeId));
            await store.EnqueueOutboxAsync(NewOutboxItem(freshChangeId));
            await store.MarkOutboxAttemptAsync(
                oldChangeId,
                LocalOutboxStatus.Applied,
                null,
                null,
                DateTime.UtcNow.AddDays(-10));
            await store.MarkOutboxAttemptAsync(
                freshChangeId,
                LocalOutboxStatus.Applied,
                null,
                null,
                DateTime.UtcNow);

            var engine = new StubSyncEngine
            {
                Handler = (_, _) => Task.FromResult(new SyncEngineResult(false, 0, 0, 0, true))
            };
            using var coordinator = new SyncCoordinator(
                store,
                engine,
                settings,
                CreateLoggedInSession(),
                new FixedJitterProvider());

            await coordinator.SyncOnceAsync();

            Assert.Equal(SyncRunState.Synced, coordinator.Status.State);
            Assert.Equal(1, await store.GetOutboxCountAsync());
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task SyncCoordinator_RevokedDevice_UnlinksOnRevokedForbidden()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteLocalStore(Path.Combine(directory, "local.db"));
            var deviceId = Guid.CreateVersion7();
            var settings = new FakeSettingsStore
            {
                Settings = new ClientAppSettings { SyncDeviceId = deviceId, SyncDeviceName = "Caja revocada" }
            };
            var engine = new StubSyncEngine
            {
                Handler = (_, _) => throw new SyncHubRejectedException(
                    Core.Common.SyncDeviceMessages.Revoked,
                    System.Net.HttpStatusCode.Forbidden)
            };
            using var coordinator = new SyncCoordinator(
                store, engine, settings, CreateLoggedInSession(), new FixedJitterProvider());

            await Assert.ThrowsAsync<SyncHubRejectedException>(() => coordinator.SyncOnceAsync());

            Assert.Null(settings.Settings.SyncDeviceId);
            Assert.False(coordinator.Status.IsLinked);
            Assert.Equal(SyncRunState.Unlinked, coordinator.Status.State);
            Assert.Contains(Core.Common.SyncDeviceMessages.Revoked, coordinator.Status.LastError);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    private static LocalOutboxItem NewOutboxItem(Guid clientChangeId)
        => new(
            clientChangeId,
            SyncEntityTypes.Product,
            Guid.CreateVersion7(),
            "Upsert",
            "{}",
            null,
            DateTime.UtcNow.AddDays(-20),
            LocalOutboxStatus.Pending,
            0,
            null,
            null);

    private sealed class FakeSettingsStore : IClientSettingsStore
    {
        public ClientAppSettings Settings { get; set; } = new();

        public ClientAppSettings LoadSettings() => Settings;

        public void SaveSettings(ClientAppSettings settings) => Settings = settings;

        public void UpdateServerAddress(string newAddress, string? machineName = null)
        {
        }
    }

    private sealed class FixedJitterProvider : IJitterProvider
    {
        public int GetJitterDelayMs(int minMs, int maxMs) => minMs;
    }

    private sealed class StubSyncEngine : ISyncEngine
    {
        public Func<Guid, CancellationToken, Task<SyncEngineResult>> Handler { get; set; }
            = (_, _) => Task.FromResult(new SyncEngineResult(false, 0, 0, 0, true));

        public Task<SyncEngineResult> SyncAsync(Guid deviceId, CancellationToken cancellationToken = default)
            => Handler(deviceId, cancellationToken);
    }
}
