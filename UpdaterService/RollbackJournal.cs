using System.Security;
using System.Text;
using System.Text.Json;

namespace UpdaterService;

/// <summary>
/// Journal persistido por actualización en <c>%ProgramData%\CommandCenter\Updater\Backups\&lt;respaldo&gt;\rollback-journal.json</c>
/// para habilitar rollback automático/manual y barrido de retención ≥24h.
/// </summary>
public sealed class RollbackJournal
{
    public const string JournalFileName = "rollback-journal.json";

    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public string? SourceVersion { get; set; }

    public string TargetVersion { get; set; } = string.Empty;

    public DateTimeOffset CreatedAtUtc { get; set; }

    public string TargetDir { get; set; } = string.Empty;

    public bool CommitVerified { get; set; }

    public DateTimeOffset? VerifiedAtUtc { get; set; }

    public List<string> ReplacedFiles { get; set; } = new();

    public List<string> PrunedFiles { get; set; } = new();

    public List<string> CreatedFiles { get; set; } = new();

    public List<string> CreatedDirectories { get; set; } = new();

    public static void SaveAtomic(string backupDirectory, RollbackJournal journal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectory);
        ArgumentNullException.ThrowIfNull(journal);

        Directory.CreateDirectory(backupDirectory);
        string journalPath = Path.Combine(backupDirectory, JournalFileName);
        string tempPath = Path.Combine(backupDirectory, $"{JournalFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            string json = JsonSerializer.Serialize(journal, JsonOptions);
            File.WriteAllText(tempPath, json + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, journalPath, overwrite: true);
        }
        catch
        {
            VerifiedPackageCopy.TryDeleteFile(tempPath);
            throw;
        }
    }

    public static RollbackJournal Load(string backupDirectory)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
        {
            throw new InvalidOperationException($"El directorio de respaldo no existe: '{backupDirectory}'.");
        }

        string journalPath = Path.Combine(backupDirectory, JournalFileName);
        if (!File.Exists(journalPath))
        {
            throw new InvalidOperationException($"Falta el archivo '{JournalFileName}' en '{backupDirectory}'.");
        }

        RollbackJournal? journal;
        try
        {
            string json = File.ReadAllText(journalPath, Encoding.UTF8);
            journal = JsonSerializer.Deserialize<RollbackJournal>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            throw new InvalidOperationException($"No se pudo leer o interpretar '{journalPath}': {ex.Message}", ex);
        }

        if (journal is null)
        {
            throw new InvalidOperationException($"El journal '{journalPath}' está vacío o es nulo.");
        }

        if (journal.SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidOperationException($"SchemaVersion no soportado ({journal.SchemaVersion}) en '{journalPath}'.");
        }

        if (string.IsNullOrWhiteSpace(journal.TargetDir))
        {
            throw new InvalidOperationException($"El journal '{journalPath}' no define TargetDir.");
        }

        if (string.IsNullOrWhiteSpace(journal.TargetVersion))
        {
            throw new InvalidOperationException($"El journal '{journalPath}' no define TargetVersion.");
        }

        journal.ReplacedFiles ??= new List<string>();
        journal.PrunedFiles ??= new List<string>();
        journal.CreatedFiles ??= new List<string>();
        journal.CreatedDirectories ??= new List<string>();
        return journal;
    }

    public static (bool Restored, RollbackJournal Journal) RestoreFromBackupDirectory(
        string backupDirectory,
        string? targetDirOverride = null,
        Action<string>? logAction = null)
    {
        var log = logAction ?? Console.WriteLine;
        RollbackJournal journal = Load(backupDirectory);

        string targetDir = !string.IsNullOrWhiteSpace(targetDirOverride) ? targetDirOverride : journal.TargetDir;
        string canonicalBackup = EnsureTrailingSeparator(Path.GetFullPath(backupDirectory));
        string canonicalTarget = EnsureTrailingSeparator(Path.GetFullPath(targetDir));

        EnsureRootNotReparsePoint(canonicalBackup, log);
        EnsureRootNotReparsePoint(canonicalTarget, log);

        var restorablePairs = new List<(string BackupPath, string TargetPath)>();
        foreach (string relativePath in journal.ReplacedFiles.Concat(journal.PrunedFiles))
        {
            string backupPath = ValidateAndResolveRelativePath(canonicalBackup, relativePath, log);
            string targetPath = ValidateAndResolveRelativePath(canonicalTarget, relativePath, log);
            restorablePairs.Add((backupPath, targetPath));
        }

        var createdFileTargets = new List<string>();
        foreach (string relativePath in journal.CreatedFiles)
        {
            createdFileTargets.Add(ValidateAndResolveRelativePath(canonicalTarget, relativePath, log));
        }

        var createdDirTargets = new List<string>();
        foreach (string relativePath in journal.CreatedDirectories)
        {
            createdDirTargets.Add(ValidateAndResolveRelativePath(canonicalTarget, relativePath, log));
        }

        bool restored = true;

        foreach (var (backupPath, targetPath) in restorablePairs)
        {
            try
            {
                if (!File.Exists(backupPath))
                {
                    restored = false;
                    log($"[Updater] ERROR: falta archivo de respaldo '{backupPath}' para restaurar '{targetPath}'.");
                    continue;
                }

                string? targetParent = Path.GetDirectoryName(targetPath);
                if (targetParent != null && !Directory.Exists(targetParent))
                {
                    Directory.CreateDirectory(targetParent);
                }

                File.Copy(backupPath, targetPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                restored = false;
                log($"[Updater] ERROR al restaurar '{targetPath}' desde '{backupPath}': {ex.Message}");
            }
        }

        foreach (string createdFile in createdFileTargets)
        {
            try
            {
                if (File.Exists(createdFile))
                {
                    File.Delete(createdFile);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                restored = false;
                log($"[Updater] ERROR al eliminar archivo nuevo '{createdFile}': {ex.Message}");
            }
        }

        foreach (string createdDir in createdDirTargets.OrderByDescending(dir => dir.Length))
        {
            try
            {
                if (Directory.Exists(createdDir) && !Directory.EnumerateFileSystemEntries(createdDir).Any())
                {
                    Directory.Delete(createdDir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                restored = false;
                log($"[Updater] ERROR al eliminar directorio nuevo '{createdDir}': {ex.Message}");
            }
        }

        return (restored, journal);
    }

    public static void SweepExpiredBackups(
        string backupsRoot,
        TimeSpan retention,
        DateTimeOffset utcNow,
        string? preserveBackupDir = null,
        Action<string>? logAction = null)
    {
        var log = logAction ?? Console.WriteLine;
        if (string.IsNullOrWhiteSpace(backupsRoot) || !Directory.Exists(backupsRoot))
        {
            return;
        }

        string? normalizedPreserve = string.IsNullOrWhiteSpace(preserveBackupDir)
            ? null
            : TrimDirectorySeparators(Path.GetFullPath(preserveBackupDir));

        var verifiedBackups = new List<(string Directory, DateTimeOffset Timestamp, string Name)>();
        foreach (string subDir in Directory.EnumerateDirectories(backupsRoot))
        {
            try
            {
                RollbackJournal journal = Load(subDir);
                if (!journal.CommitVerified)
                {
                    continue;
                }

                DateTimeOffset timestamp = journal.VerifiedAtUtc ?? journal.CreatedAtUtc;
                verifiedBackups.Add((TrimDirectorySeparators(Path.GetFullPath(subDir)), timestamp, Path.GetFileName(subDir)));
            }
            catch (InvalidOperationException ex)
            {
                log($"[Updater] [AVISO] Respaldo ignorado en barrido '{subDir}': {ex.Message}");
            }
        }

        if (verifiedBackups.Count == 0)
        {
            return;
        }

        string mostRecentVerified = verifiedBackups
            .OrderByDescending(entry => entry.Timestamp)
            .ThenByDescending(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .First()
            .Directory;

        foreach (var (directory, timestamp, _) in verifiedBackups)
        {
            if (string.Equals(directory, mostRecentVerified, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (normalizedPreserve is not null
                && string.Equals(directory, normalizedPreserve, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if ((utcNow - timestamp) <= retention)
            {
                continue;
            }

            try
            {
                Directory.Delete(directory, recursive: true);
                log($"[Updater] Respaldo expirado eliminado (> {retention.TotalHours:0.#}h): '{directory}'");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"[Updater] [AVISO] No se pudo eliminar respaldo expirado '{directory}': {ex.Message}");
            }
        }
    }

    public static string? FindLatestBackupDirectory(string backupsRoot)
    {
        if (string.IsNullOrWhiteSpace(backupsRoot) || !Directory.Exists(backupsRoot))
        {
            return null;
        }

        var candidates = new List<(string Directory, DateTimeOffset SortTimestamp, DateTimeOffset CreatedAtUtc, string Name)>();
        foreach (string subDir in Directory.EnumerateDirectories(backupsRoot))
        {
            try
            {
                RollbackJournal journal = Load(subDir);
                DateTimeOffset sortTimestamp = journal.VerifiedAtUtc ?? journal.CreatedAtUtc;
                candidates.Add((subDir, sortTimestamp, journal.CreatedAtUtc, Path.GetFileName(subDir)));
            }
            catch (InvalidOperationException)
            {
                // Ignorar subdirectorios sin journal válido.
            }
        }

        return candidates
            .OrderByDescending(c => c.SortTimestamp)
            .ThenByDescending(c => c.CreatedAtUtc)
            .ThenByDescending(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => c.Directory)
            .FirstOrDefault();
    }

    private static string ValidateAndResolveRelativePath(string canonicalRootWithSep, string relativePath, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(relativePath)
            || Path.IsPathRooted(relativePath)
            || relativePath.Contains(':')
            || relativePath.IndexOf('\0') >= 0)
        {
            throw new SecurityException($"[RollbackJournal] Ruta inválida o absoluta en journal: '{relativePath}'.");
        }

        string[] segments = relativePath.Split(['/', '\\'], StringSplitOptions.None);
        foreach (string segment in segments)
        {
            if (string.IsNullOrEmpty(segment) || segment == "." || segment == "..")
            {
                throw new SecurityException($"[RollbackJournal] Segmento de ruta no permitido en journal: '{relativePath}'.");
            }
        }

        string osRelative = relativePath.Replace('/', Path.DirectorySeparatorChar);
        string fullPath = Path.GetFullPath(Path.Combine(canonicalRootWithSep, osRelative));
        if (!fullPath.StartsWith(canonicalRootWithSep, StringComparison.OrdinalIgnoreCase)
            || fullPath.Length <= canonicalRootWithSep.Length)
        {
            throw new SecurityException($"[RollbackJournal] Evasión de directorio detectada en journal: '{relativePath}'.");
        }

        UpdatePackageExtractor.EnsureNoReparsePointComponents(canonicalRootWithSep, fullPath, relativePath, log);
        return fullPath;
    }

    private static void EnsureRootNotReparsePoint(string canonicalRootWithSep, Action<string> log)
    {
        string trimmed = TrimDirectorySeparators(canonicalRootWithSep);
        if (!Directory.Exists(trimmed))
        {
            return;
        }

        try
        {
            if ((File.GetAttributes(trimmed) & FileAttributes.ReparsePoint) != 0)
            {
                log($"[RollbackJournal] Directorio raíz con Reparse Point detectado: '{trimmed}'");
                throw new SecurityException($"[RollbackJournal] El directorio '{trimmed}' es un Reparse Point no permitido.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new SecurityException($"[RollbackJournal] No se pudo verificar atributos de '{trimmed}': {ex.Message}", ex);
        }
    }

    private static string EnsureTrailingSeparator(string fullPath)
        => fullPath.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? fullPath
            : fullPath + Path.DirectorySeparatorChar;

    private static string TrimDirectorySeparators(string fullPath)
        => fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
