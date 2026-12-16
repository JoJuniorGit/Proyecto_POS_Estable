using System;
using System.IO;
using System.Text.Json;
using Desktop.Client.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class ClientDataPathsAndAtomicStoreTests
{
    [Fact]
    public void SaleRecoveryStore_SaveTwice_LeavesNoTempFileAndKeepsValidJson()
    {
        string root = CreateTempRoot();
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "active_sale_recovery.json");
            var store = new SaleRecoveryStore(path);

            store.Save(new SaleRecoverySnapshot { SaleId = 1, ItemCount = 1, TotalUSD = 10m, SavedAtUtc = DateTime.UtcNow });
            store.Save(new SaleRecoverySnapshot { SaleId = 2, ItemCount = 4, TotalUSD = 25.5m, SavedAtUtc = DateTime.UtcNow });

            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
            Assert.True(File.Exists(path));

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(2, document.RootElement.GetProperty("SaleId").GetInt32());
            Assert.Equal(4, document.RootElement.GetProperty("ItemCount").GetInt32());

            var loaded = store.Load();
            Assert.NotNull(loaded);
            Assert.Equal(2, loaded!.SaleId);
            Assert.Equal(25.5m, loaded.TotalUSD);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void ClientSettingsStore_SaveTwice_LeavesNoTempFileAndKeepsValidJson()
    {
        string root = CreateTempRoot();
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "client_settings.json");
            var store = new ClientSettingsStore(path);

            store.SaveSettings(new ClientAppSettings { ServerBaseAddress = "https://192.168.1.10:5001", LastKnownServerMachineName = "POS-A" });
            store.SaveSettings(new ClientAppSettings { ServerBaseAddress = "https://192.168.1.20:5001", LastKnownServerMachineName = "POS-B" });

            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
            Assert.True(File.Exists(path));

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal("https://192.168.1.20:5001/", document.RootElement.GetProperty("ServerBaseAddress").GetString());
            Assert.Equal("POS-B", document.RootElement.GetProperty("LastKnownServerMachineName").GetString());

            var loaded = store.LoadSettings();
            Assert.Equal("https://192.168.1.20:5001/", loaded.ServerBaseAddress);
            Assert.Equal("POS-B", loaded.LastKnownServerMachineName);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void MigrateLegacyFileIfNeeded_WhenTargetMissing_MigratesLegacyFileOnce()
    {
        string root = CreateTempRoot();
        string targetDirectory = Path.Combine(root, "SolucionesPOS");
        string legacyDirectory = Path.Combine(root, "ProyectoPOS");
        Directory.CreateDirectory(targetDirectory);
        Directory.CreateDirectory(legacyDirectory);
        try
        {
            string legacyPath = Path.Combine(legacyDirectory, "client_settings.json");
            string targetPath = Path.Combine(targetDirectory, "client_settings.json");
            File.WriteAllText(legacyPath, "{\"ServerBaseAddress\":\"https://legacy:5001/\"}");

            ClientDataPaths.MigrateLegacyFileIfNeeded(targetPath, "client_settings.json");

            Assert.True(File.Exists(targetPath));
            Assert.Equal("{\"ServerBaseAddress\":\"https://legacy:5001/\"}", File.ReadAllText(targetPath));

            File.WriteAllText(targetPath, "{\"ServerBaseAddress\":\"https://new:5001/\"}");
            ClientDataPaths.MigrateLegacyFileIfNeeded(targetPath, "client_settings.json");

            Assert.Equal("{\"ServerBaseAddress\":\"https://new:5001/\"}", File.ReadAllText(targetPath));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void MigrateLegacyFileIfNeeded_WhenTargetExists_DoesNotOverwrite()
    {
        string root = CreateTempRoot();
        string targetDirectory = Path.Combine(root, "SolucionesPOS");
        string legacyDirectory = Path.Combine(root, "ProyectoPOS");
        Directory.CreateDirectory(targetDirectory);
        Directory.CreateDirectory(legacyDirectory);
        try
        {
            string legacyPath = Path.Combine(legacyDirectory, "client_settings.json");
            string targetPath = Path.Combine(targetDirectory, "client_settings.json");
            File.WriteAllText(legacyPath, "legacy");
            File.WriteAllText(targetPath, "existing");

            ClientDataPaths.MigrateLegacyFileIfNeeded(targetPath, "client_settings.json");

            Assert.Equal("existing", File.ReadAllText(targetPath));
            Assert.Equal("legacy", File.ReadAllText(legacyPath));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void MigrateLegacyFileIfNeeded_WhenTargetOutsideSolucionesPOS_DoesNotMigrate()
    {
        string root = CreateTempRoot();
        string customDirectory = Path.Combine(root, "custom");
        string legacyDirectory = Path.Combine(root, "ProyectoPOS");
        Directory.CreateDirectory(customDirectory);
        Directory.CreateDirectory(legacyDirectory);
        try
        {
            string legacyPath = Path.Combine(legacyDirectory, "client_settings.json");
            string targetPath = Path.Combine(customDirectory, "client_settings.json");
            File.WriteAllText(legacyPath, "legacy");

            ClientDataPaths.MigrateLegacyFileIfNeeded(targetPath, "client_settings.json");

            Assert.False(File.Exists(targetPath));
            Assert.Equal("legacy", File.ReadAllText(legacyPath));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void Stores_WithCustomPath_DoNotMigrateLegacyFiles()
    {
        string root = CreateTempRoot();
        string targetDirectory = Path.Combine(root, "SolucionesPOS");
        string legacyDirectory = Path.Combine(root, "ProyectoPOS");
        Directory.CreateDirectory(targetDirectory);
        Directory.CreateDirectory(legacyDirectory);
        try
        {
            string legacyRecoveryPath = Path.Combine(legacyDirectory, "active_sale_recovery.json");
            string legacySettingsPath = Path.Combine(legacyDirectory, "client_settings.json");
            File.WriteAllText(legacyRecoveryPath, "{\"SaleId\":99}");
            File.WriteAllText(legacySettingsPath, "{\"ServerBaseAddress\":\"https://legacy:5001/\"}");

            string customRecoveryPath = Path.Combine(targetDirectory, "active_sale_recovery.json");
            string customSettingsPath = Path.Combine(targetDirectory, "client_settings.json");

            var recoveryStore = new SaleRecoveryStore(customRecoveryPath);
            var settingsStore = new ClientSettingsStore(customSettingsPath);

            Assert.Null(recoveryStore.Load());
            Assert.Equal("https://localhost:5001/", settingsStore.LoadSettings().ServerBaseAddress);
            Assert.False(File.Exists(customRecoveryPath));
            Assert.False(File.Exists(customSettingsPath));
            Assert.True(File.Exists(legacyRecoveryPath));
            Assert.True(File.Exists(legacySettingsPath));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void Stores_SaveWhenTargetIsDirectory_DoNotThrowAndCleanUpTempFile()
    {
        string root = CreateTempRoot();
        Directory.CreateDirectory(root);
        try
        {
            string blockedTargetPath = Path.Combine(root, "blocked_target.json");
            Directory.CreateDirectory(blockedTargetPath);
            string unrelatedPath = Path.Combine(root, "unrelated.txt");
            File.WriteAllText(unrelatedPath, "keep");

            var recoveryStore = new SaleRecoveryStore(blockedTargetPath);
            var settingsStore = new ClientSettingsStore(blockedTargetPath);

            var recoveryException = Record.Exception(() =>
                recoveryStore.Save(new SaleRecoverySnapshot { SaleId = 1, SavedAtUtc = DateTime.UtcNow }));
            var settingsException = Record.Exception(() =>
                settingsStore.SaveSettings(new ClientAppSettings { ServerBaseAddress = "https://localhost:5001/" }));

            Assert.Null(recoveryException);
            Assert.Null(settingsException);
            Assert.True(Directory.Exists(blockedTargetPath));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
            Assert.Equal("keep", File.ReadAllText(unrelatedPath));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private static string CreateTempRoot() =>
        Path.Combine(Path.GetTempPath(), $"pos_client_data_{Guid.NewGuid():N}");

    private static void DeleteTempRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
