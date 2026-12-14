using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace UpdaterService;

internal sealed class UpdaterState
{
    public string InstalledVersion { get; set; } = string.Empty;

    public DateTimeOffset UpdatedAtUtc { get; set; }

    public string TargetDir { get; set; } = string.Empty;

    public string? LastBackupDir { get; set; }
}

/// <summary>
/// Persiste la versión instalada a nivel de máquina en %ProgramData%\CommandCenter\Updater\state.json
/// fuera de targetDir para resistir podas de actualización y prevenir downgrades.
/// </summary>
internal static class UpdaterStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static string GetDefaultDataRoot()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "CommandCenter",
            "Updater");

    public static string GetStateFilePath(string dataRoot)
        => Path.Combine(dataRoot, "state.json");

    public static string GetBackupsDirectory(string dataRoot)
        => Path.Combine(dataRoot, "Backups");

    public static bool TryReadInstalledVersion(
        string dataRoot,
        string targetDir,
        out SemVer? installedVersion,
        out string? error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);

        installedVersion = null;
        error = null;

        string statePath = GetStateFilePath(dataRoot);
        if (File.Exists(statePath))
        {
            UpdaterState? state;
            try
            {
                string json = File.ReadAllText(statePath, Encoding.UTF8);
                state = JsonSerializer.Deserialize<UpdaterState>(json, JsonOptions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                error = $"[Updater] ERROR CRÍTICO: No se pudo leer el estado de versión '{statePath}': {ex.Message}";
                return false;
            }

            if (state is null || !SemVer.TryParse(state.InstalledVersion, out SemVer parsedStateVersion))
            {
                error = $"[Updater] ERROR CRÍTICO: El estado '{statePath}' contiene una versión inválida o corrupta ('{state?.InstalledVersion}').";
                return false;
            }

            installedVersion = parsedStateVersion;
            return true;
        }

        if (string.IsNullOrWhiteSpace(targetDir))
        {
            return true;
        }

        foreach (string binaryName in new[] { "Backend.API.dll", "Backend.API.exe" })
        {
            string candidatePath = Path.Combine(targetDir, binaryName);
            if (!File.Exists(candidatePath))
            {
                continue;
            }

            if (TryReadBinarySemVer(candidatePath, out SemVer binaryVersion))
            {
                installedVersion = binaryVersion;
                return true;
            }
        }

        return true;
    }

    public static void SaveState(string dataRoot, UpdaterState state)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        ArgumentNullException.ThrowIfNull(state);

        Directory.CreateDirectory(dataRoot);
        string statePath = GetStateFilePath(dataRoot);
        string tempPath = Path.Combine(dataRoot, $"state.{Guid.NewGuid():N}.tmp");

        try
        {
            string json = JsonSerializer.Serialize(state, JsonOptions);
            File.WriteAllText(tempPath, json + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, statePath, overwrite: true);
        }
        catch
        {
            VerifiedPackageCopy.TryDeleteFile(tempPath);
            throw;
        }
    }

    public static void ClearState(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);

        string statePath = GetStateFilePath(dataRoot);
        if (File.Exists(statePath))
        {
            File.Delete(statePath);
        }
    }

    private static bool TryReadBinarySemVer(string binaryPath, out SemVer version)
    {
        version = default;

        try
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(binaryPath);
            if (!string.IsNullOrWhiteSpace(info.ProductVersion) && SemVer.TryParse(info.ProductVersion.Trim(), out version))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(info.FileVersion))
            {
                string[] parts = info.FileVersion.Trim().Split('.');
                if (parts.Length >= 3)
                {
                    string threePart = $"{parts[0]}.{parts[1]}.{parts[2]}";
                    if (SemVer.TryParse(threePart, out version))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
