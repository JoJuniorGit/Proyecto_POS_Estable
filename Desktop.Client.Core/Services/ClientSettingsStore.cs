using System;
using System.IO;
using System.Text.Json;
using Core.Logging;

namespace Desktop.Client.Services;

public class ClientAppSettings
{
    public string ServerBaseAddress { get; set; } = "https://localhost:5001/";
    public string? LastKnownServerIp { get; set; }
    public string? LastKnownServerMachineName { get; set; }
    public bool AutoDiscoverOnFailure { get; set; } = true;
    public DateTime? LastUpdatedUtc { get; set; }
}

public interface IClientSettingsStore
{
    ClientAppSettings LoadSettings();
    void SaveSettings(ClientAppSettings settings);
    void UpdateServerAddress(string newAddress, string? machineName = null);
}

public class ClientSettingsStore : IClientSettingsStore
{
    private readonly string _settingsFilePath;
    private readonly object _lock = new object();
    private ClientAppSettings? _cachedSettings;

    public ClientSettingsStore(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            _settingsFilePath = customPath;
        }
        else
        {
            var folder = ClientDataPaths.DataDirectory;
            Directory.CreateDirectory(folder);
            _settingsFilePath = ClientDataPaths.GetDefaultFilePath("client_settings.json");
            ClientDataPaths.MigrateLegacyFileIfNeeded(_settingsFilePath, "client_settings.json");
        }
    }

    public ClientAppSettings LoadSettings()
    {
        lock (_lock)
        {
            if (_cachedSettings != null)
                return _cachedSettings;

            if (File.Exists(_settingsFilePath))
            {
                try
                {
                    var json = File.ReadAllText(_settingsFilePath);
                    var settings = JsonSerializer.Deserialize<ClientAppSettings>(json);
                    if (settings != null)
                    {
                        var secureAddress = ServerPortResolver.NormalizeHttpsAddress(settings.ServerBaseAddress);
                        bool migratedAddress = !string.Equals(
                            secureAddress,
                            settings.ServerBaseAddress,
                            StringComparison.OrdinalIgnoreCase);
                        settings.ServerBaseAddress = secureAddress;

                        _cachedSettings = settings;
                        if (migratedAddress)
                        {
                            SaveSettings(settings);
                        }
                        return settings;
                    }
                }
                catch
                {
                    // Fallback si el archivo está corrupto
                }
            }

            _cachedSettings = new ClientAppSettings();
            return _cachedSettings;
        }
    }

    public void SaveSettings(ClientAppSettings settings)
    {
        lock (_lock)
        {
            if (!settings.ServerBaseAddress.EndsWith("/"))
                settings.ServerBaseAddress += "/";

            settings.LastUpdatedUtc = DateTime.UtcNow;
            _cachedSettings = settings;

            var tempPath = _settingsFilePath + ".tmp";
            try
            {
                var dir = Path.GetDirectoryName(_settingsFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _settingsFilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                DeleteTempFileQuietly(tempPath);
                ClientStateLogger.LogWarning($"[SETTINGS] Failed to save client settings to disk ({_settingsFilePath}): {ex.Message}", nameof(ClientSettingsStore));
            }
        }
    }

    private static void DeleteTempFileQuietly(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
            // La escritura atómica ya falló y se registró; la limpieza del temporal es best-effort.
        }
    }

    public void UpdateServerAddress(string newAddress, string? machineName = null)
    {
        var settings = LoadSettings();
        settings.ServerBaseAddress = ServerPortResolver.NormalizeHttpsAddress(newAddress);
        if (!string.IsNullOrWhiteSpace(machineName))
        {
            settings.LastKnownServerMachineName = machineName;
        }

        // Si es una IP, extraerla para LastKnownServerIp
        if (Uri.TryCreate(newAddress, UriKind.Absolute, out var uri))
        {
            settings.LastKnownServerIp = uri.Host;
        }

        SaveSettings(settings);
    }
}
