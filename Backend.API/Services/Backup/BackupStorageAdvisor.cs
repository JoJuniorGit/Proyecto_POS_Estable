using System;
using System.IO;
using Microsoft.Extensions.Configuration;

namespace Backend.API.Services.Backup;

/// <summary>
/// Lote 21 (S8): non-blocking storage advice for backups. Compares the backup directory volume with
/// the PostgreSQL data directory volume so the Admin UI can warn when both live on the same disk.
/// It never blocks a backup or an install; a failure to resolve a volume simply yields no warning.
/// </summary>
public sealed record BackupStorageAssessment(bool BackupOnSameVolume, string? Warning);

public static class BackupStorageAdvisor
{
    public const string PostgresDataDirectorySetting = "Backup:PostgresDataDirectory";
    public const string PostgresDataDirectoryEnvironmentVariable = "PGDATA";

    public static BackupStorageAssessment NotOnSameVolume { get; } = new(false, null);

    public static BackupStorageAssessment Assess(string? backupDirectory, IConfiguration? configuration)
        => Assess(backupDirectory, ResolvePostgresDataDirectory(configuration));

    public static BackupStorageAssessment Assess(string? backupDirectory, string? postgresDataDirectory)
    {
        string? backupRoot = TryGetLocalVolumeRoot(backupDirectory);
        if (backupRoot is null)
        {
            return NotOnSameVolume;
        }

        // Unknown PostgreSQL location falls back to the system drive: that is where an installer
        // without PGDATA/configuration would place the database.
        string? postgresRoot = TryGetLocalVolumeRoot(postgresDataDirectory) ?? TryGetSystemDriveRoot();
        if (postgresRoot is null
            || !string.Equals(backupRoot, postgresRoot, StringComparison.OrdinalIgnoreCase))
        {
            return NotOnSameVolume;
        }

        string rootLabel = backupRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string warning =
            $"La carpeta de respaldos está en la misma unidad ({rootLabel}) que los datos de PostgreSQL. " +
            "Un fallo de ese disco afectaría tanto la base de datos como los respaldos; " +
            "configure una unidad distinta o una ubicación de red.";
        return new BackupStorageAssessment(true, warning);
    }

    public static string? ResolvePostgresDataDirectory(IConfiguration? configuration)
    {
        string? configured = configuration?[PostgresDataDirectorySetting];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        string? environment = Environment.GetEnvironmentVariable(PostgresDataDirectoryEnvironmentVariable);
        return string.IsNullOrWhiteSpace(environment) ? null : environment.Trim();
    }

    /// <summary>
    /// Root of a local path. UNC shares (<c>\\server\share</c>) and unresolvable paths return null,
    /// so a network backup location is never reported as sharing the database volume.
    /// </summary>
    private static string? TryGetLocalVolumeRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            string fullPath = Path.GetFullPath(path.Trim());
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return null;
            }

            string? root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return null;
            }

            return root;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetSystemDriveRoot()
    {
        string systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (string.IsNullOrWhiteSpace(systemDirectory))
        {
            return null;
        }

        return TryGetLocalVolumeRoot(systemDirectory);
    }
}
