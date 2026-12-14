using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Core.DTOs;

namespace Backend.API.Services.Backup;

public sealed class BackupOptions
{
    public const string SectionName = "Backup";

    public bool Enabled { get; set; } = true;
    public string Directory { get; set; } = @"C:\ProgramData\CommandCenterPOS\Backups";
    public int IntervalHours { get; set; } = 24;
    public string PreferredLocalTime { get; set; } = "23:30";
    public int RetentionDays { get; set; } = 90;
    public string WeeklyVerifyDayOfWeek { get; set; } = nameof(DayOfWeek.Sunday);
    public string WeeklyVerifyLocalTime { get; set; } = "03:00";
    public string PostgresBinPath { get; set; } = string.Empty;
    // Lote 21 (S8): optional PostgreSQL data directory for the same-volume warning. When empty the
    // advisor falls back to the PGDATA environment variable and then to the system drive.
    public string PostgresDataDirectory { get; set; } = string.Empty;
    public int ProcessTimeoutMinutes { get; set; } = 20;
    public int StartupVerifyDelaySeconds { get; set; } = 30;
}

public static class BackupPathValidator
{
    public static string ValidateAndNormalizeDirectory(string? rawPath, bool verifyWriteAccess = true)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new ArgumentException("La ruta de respaldos es obligatoria.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(rawPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex)
        {
            throw new ArgumentException($"La ruta de respaldos no es válida: {ex.Message}", nameof(rawPath));
        }

        var root = Path.GetPathRoot(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(root) || string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("No se permite usar una unidad raíz del sistema como carpeta de respaldos.");
        }

        string[] forbiddenRoots =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            AppContext.BaseDirectory
        };

        foreach (var forbidden in forbiddenRoots)
        {
            if (string.IsNullOrWhiteSpace(forbidden)) continue;
            var normForbidden = Path.GetFullPath(forbidden).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(fullPath, normForbidden, StringComparison.OrdinalIgnoreCase) ||
                IsSubPathOf(fullPath, normForbidden))
            {
                throw new ArgumentException("La carpeta de respaldos no puede ubicarse dentro de directorios del sistema ni de la aplicación.");
            }
        }

        if (verifyWriteAccess)
        {
            try
            {
                Directory.CreateDirectory(fullPath);
                var probeFile = Path.Combine(fullPath, $".pos-write-probe-{Guid.NewGuid():N}.tmp");
                File.WriteAllText(probeFile, "ok");
                File.Delete(probeFile);
            }
            catch (Exception ex)
            {
                throw new ArgumentException($"No hay permisos de escritura en la carpeta de respaldos '{fullPath}': {ex.Message}", nameof(rawPath));
            }
        }

        return fullPath;
    }

    public static bool IsPathStrictlyInsideDirectory(string filePath, string allowedDirectory)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(allowedDirectory))
        {
            return false;
        }

        try
        {
            var fullFile = Path.GetFullPath(filePath);
            var fullDir = Path.GetFullPath(allowedDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                          + Path.DirectorySeparatorChar;
            return fullFile.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSubPathOf(string candidate, string parent)
    {
        var prefix = parent + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

public static class BackupScheduleCalculator
{
    private static readonly Regex ConnectionPasswordRegex = new(
        @"(Password|Pwd|PGPASSWORD)\s*=\s*[^;\s""']+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static TimeOnly ParseLocalTime(string? value, TimeOnly fallback)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            TimeOnly.TryParseExact(value.Trim(), new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }
        return fallback;
    }

    public static DayOfWeek ParseDayOfWeek(string? value, DayOfWeek fallback = DayOfWeek.Sunday)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            Enum.TryParse<DayOfWeek>(value.Trim(), ignoreCase: true, out var parsed) &&
            Enum.IsDefined(parsed))
        {
            return parsed;
        }
        return fallback;
    }

    public static bool IsBackupCatchUpDue(DateTime nowUtc, DateTime? lastSuccessBackupUtc, int intervalHours)
    {
        var clampedInterval = Math.Clamp(intervalHours, 1, 168);
        if (!lastSuccessBackupUtc.HasValue)
        {
            return true;
        }

        return (nowUtc - lastSuccessBackupUtc.Value) > TimeSpan.FromHours(clampedInterval);
    }

    public static bool IsWeeklyVerifyCatchUpDue(DateTime nowUtc, DateTime? lastSuccessVerifyUtc, bool hasValidBackup)
    {
        if (!hasValidBackup)
        {
            return false;
        }

        if (!lastSuccessVerifyUtc.HasValue)
        {
            return true;
        }

        return (nowUtc - lastSuccessVerifyUtc.Value) > TimeSpan.FromDays(7);
    }

    public static DateTime ComputeNextScheduledBackupUtc(
        DateTime nowUtc,
        DateTime? lastSuccessBackupUtc,
        int intervalHours,
        TimeOnly preferredLocalTime,
        TimeZoneInfo timeZone)
    {
        var clampedInterval = Math.Clamp(intervalHours, 1, 168);

        if (clampedInterval == 24)
        {
            var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), timeZone);
            var candidateLocal = nowLocal.Date.Add(preferredLocalTime.ToTimeSpan());
            if (candidateLocal <= nowLocal)
            {
                candidateLocal = candidateLocal.AddDays(1);
            }
            return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(candidateLocal, DateTimeKind.Unspecified), timeZone);
        }

        if (lastSuccessBackupUtc.HasValue)
        {
            var next = lastSuccessBackupUtc.Value.AddHours(clampedInterval);
            return next > nowUtc ? next : nowUtc;
        }

        return nowUtc;
    }

    public static DateTime ComputeNextWeeklyVerifyUtc(
        DateTime nowUtc,
        DayOfWeek targetDay,
        TimeOnly targetLocalTime,
        TimeZoneInfo timeZone)
    {
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), timeZone);
        int daysUntil = ((int)targetDay - (int)nowLocal.DayOfWeek + 7) % 7;
        var candidateLocal = nowLocal.Date.AddDays(daysUntil).Add(targetLocalTime.ToTimeSpan());
        if (candidateLocal <= nowLocal)
        {
            candidateLocal = candidateLocal.AddDays(7);
        }

        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(candidateLocal, DateTimeKind.Unspecified), timeZone);
    }

    public static List<BackupAlertDto> EvaluateAlerts(
        DateTime nowUtc,
        DateTime? lastSuccessBackupUtc,
        DateTime? lastSuccessVerifyUtc,
        int intervalHours)
    {
        var alerts = new List<BackupAlertDto>();
        var clampedInterval = Math.Clamp(intervalHours, 1, 168);
        var backupThreshold = TimeSpan.FromHours(clampedInterval * 2.0);

        if (!lastSuccessBackupUtc.HasValue)
        {
            alerts.Add(new BackupAlertDto
            {
                Code = "BackupOverdue",
                Severity = "Error",
                Message = "No existe ningún respaldo exitoso registrado todavía."
            });
        }
        else if ((nowUtc - lastSuccessBackupUtc.Value) > backupThreshold)
        {
            var hours = Math.Floor((nowUtc - lastSuccessBackupUtc.Value).TotalHours);
            alerts.Add(new BackupAlertDto
            {
                Code = "BackupOverdue",
                Severity = "Error",
                Message = $"El último respaldo exitoso ocurrió hace {hours:0} horas (umbral: {clampedInterval * 2} h)."
            });
        }

        var verifyThreshold = TimeSpan.FromDays(10);
        if (!lastSuccessVerifyUtc.HasValue)
        {
            alerts.Add(new BackupAlertDto
            {
                Code = "RestoreVerifyOverdue",
                Severity = "Warning",
                Message = "Aún no se ha completado ninguna verificación de restauración exitosa."
            });
        }
        else if ((nowUtc - lastSuccessVerifyUtc.Value) > verifyThreshold)
        {
            var days = Math.Floor((nowUtc - lastSuccessVerifyUtc.Value).TotalDays);
            alerts.Add(new BackupAlertDto
            {
                Code = "RestoreVerifyOverdue",
                Severity = "Warning",
                Message = $"La última prueba exitosa de restauración fue hace {days:0} días (umbral: 10 días)."
            });
        }

        return alerts;
    }

    public static string SanitizeErrorMessage(string? message, params string?[] secrets)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "Error desconocido durante la operación de respaldo.";
        }

        var sanitized = ConnectionPasswordRegex.Replace(message, "$1=***");
        foreach (var secret in secrets)
        {
            if (!string.IsNullOrWhiteSpace(secret) && secret.Length >= 3)
            {
                sanitized = sanitized.Replace(secret, "***", StringComparison.Ordinal);
            }
        }

        const int maxLen = 1800;
        return sanitized.Length > maxLen ? sanitized[..maxLen] + "..." : sanitized;
    }
}
