using System;
using System.IO;
using System.Text.Json;
using Core.Logging;

namespace Desktop.Client.Services;

public class SaleRecoverySnapshot
{
    public int SaleId { get; set; }
    public int? CashierId { get; set; }
    public string? CashierName { get; set; }
    public string? CustomerName { get; set; }
    public int ItemCount { get; set; }
    public decimal TotalUSD { get; set; }
    public string Status { get; set; } = "Pending";
    public DateTime SavedAtUtc { get; set; }
    public int Version { get; set; } = 1;
}

public interface ISaleRecoveryStore
{
    void Save(SaleRecoverySnapshot snapshot);
    SaleRecoverySnapshot? Load();
    void Clear();
}

public class SaleRecoveryStore : ISaleRecoveryStore
{
    private readonly string _recoveryFilePath;
    private readonly object _lock = new object();

    public SaleRecoveryStore(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            _recoveryFilePath = customPath;
        }
        else
        {
            var folder = ClientDataPaths.DataDirectory;
            try
            {
                Directory.CreateDirectory(folder);
            }
            catch (Exception ex)
            {
                ClientStateLogger.LogWarning($"[RECOVERY] Failed to create recovery directory ({folder}): {ex.Message}", nameof(SaleRecoveryStore));
            }

            _recoveryFilePath = ClientDataPaths.GetDefaultFilePath("active_sale_recovery.json");
            ClientDataPaths.MigrateLegacyFileIfNeeded(_recoveryFilePath, "active_sale_recovery.json");
        }
    }

    public void Save(SaleRecoverySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        lock (_lock)
        {
            var tempPath = _recoveryFilePath + ".tmp";
            try
            {
                var dir = Path.GetDirectoryName(_recoveryFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _recoveryFilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                DeleteTempFileQuietly(tempPath);
                ClientStateLogger.LogWarning($"[RECOVERY] Failed to save sale snapshot to disk ({_recoveryFilePath}): {ex.Message}", nameof(SaleRecoveryStore));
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

    public SaleRecoverySnapshot? Load()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_recoveryFilePath))
                {
                    return null;
                }

                var json = File.ReadAllText(_recoveryFilePath);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return null;
                }

                return JsonSerializer.Deserialize<SaleRecoverySnapshot>(json);
            }
            catch (Exception ex)
            {
                ClientStateLogger.LogError($"[RECOVERY] Failed to load sale snapshot from disk ({_recoveryFilePath}): {ex.Message}", nameof(SaleRecoveryStore));
                return null;
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_recoveryFilePath))
                {
                    File.Delete(_recoveryFilePath);
                }
            }
            catch (Exception ex)
            {
                ClientStateLogger.LogWarning($"[RECOVERY] Failed to clear recovery file from disk ({_recoveryFilePath}): {ex.Message}", nameof(SaleRecoveryStore));
            }
        }
    }
}
