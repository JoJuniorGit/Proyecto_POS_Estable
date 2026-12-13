using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Core.Logging;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Backend.API.Services.Backup;

public sealed partial class DatabaseBackupService : IBackupService
{
    public const int AdvisoryLockClass = 10;
    public const int AdvisoryLockKey = 0;
    public const string RestoreTestDatabaseName = "commandcenter_restore_test";

    private static readonly BackupOperationType[] BackupOperationTypes =
    {
        BackupOperationType.ScheduledBackup,
        BackupOperationType.CatchUpBackup,
        BackupOperationType.ManualBackup
    };

    private static readonly BackupOperationType[] VerifyOperationTypes =
    {
        BackupOperationType.WeeklyRestoreVerify,
        BackupOperationType.ManualRestoreVerify
    };

    private static readonly SemaphoreSlim InProcessGate = new(1, 1);

    private readonly InventoryDbContext _db;
    private readonly ISystemSettingsService _settingsService;
    private readonly IConfiguration _configuration;
    private readonly ITimeZoneProvider _timeZoneProvider;
    private readonly IPostgresToolLocator _toolLocator;
    private readonly IBackupProcessRunner _processRunner;
    private readonly IBackupHistoryJournal _journal;
    private readonly ILogger<DatabaseBackupService> _logger;

    public DatabaseBackupService(
        InventoryDbContext db,
        ISystemSettingsService settingsService,
        IConfiguration configuration,
        ITimeZoneProvider timeZoneProvider,
        IPostgresToolLocator toolLocator,
        IBackupProcessRunner processRunner,
        IBackupHistoryJournal journal,
        ILogger<DatabaseBackupService> logger)
    {
        _db = db;
        _settingsService = settingsService;
        _configuration = configuration;
        _timeZoneProvider = timeZoneProvider;
        _toolLocator = toolLocator;
        _processRunner = processRunner;
        _journal = journal;
        _logger = logger;
    }

    public static bool IsOperationRunning => InProcessGate.CurrentCount == 0;

    public async Task<BackupSettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        var defaults = new BackupOptions();
        _configuration.GetSection(BackupOptions.SectionName).Bind(defaults);

        IReadOnlyDictionary<string, string?> stored;
        try
        {
            stored = await _settingsService.GetSettingsAsync(new[]
            {
                SettingKeys.Backup.Enabled,
                SettingKeys.Backup.Directory,
                SettingKeys.Backup.IntervalHours,
                SettingKeys.Backup.PreferredLocalTime,
                SettingKeys.Backup.RetentionDays,
                SettingKeys.Backup.WeeklyVerifyDayOfWeek,
                SettingKeys.Backup.WeeklyVerifyLocalTime
            }, cancellationToken);
        }
        catch
        {
            stored = new Dictionary<string, string?>();
        }

        bool enabled = stored.TryGetValue(SettingKeys.Backup.Enabled, out var enabledRaw) && bool.TryParse(enabledRaw, out var parsedEnabled)
            ? parsedEnabled
            : defaults.Enabled;

        string directory = stored.TryGetValue(SettingKeys.Backup.Directory, out var dirRaw) && !string.IsNullOrWhiteSpace(dirRaw)
            ? dirRaw.Trim()
            : defaults.Directory;

        int intervalHours = stored.TryGetValue(SettingKeys.Backup.IntervalHours, out var intRaw) && int.TryParse(intRaw, out var parsedInt)
            ? Math.Clamp(parsedInt, 1, 168)
            : Math.Clamp(defaults.IntervalHours, 1, 168);

        string preferredLocalTime = stored.TryGetValue(SettingKeys.Backup.PreferredLocalTime, out var prefRaw) && !string.IsNullOrWhiteSpace(prefRaw)
            ? BackupScheduleCalculator.ParseLocalTime(prefRaw, new TimeOnly(23, 30)).ToString("HH:mm")
            : BackupScheduleCalculator.ParseLocalTime(defaults.PreferredLocalTime, new TimeOnly(23, 30)).ToString("HH:mm");

        int retentionDays = stored.TryGetValue(SettingKeys.Backup.RetentionDays, out var retRaw) && int.TryParse(retRaw, out var parsedRet)
            ? Math.Max(7, parsedRet)
            : Math.Max(7, defaults.RetentionDays);

        string weeklyDay = stored.TryGetValue(SettingKeys.Backup.WeeklyVerifyDayOfWeek, out var dayRaw) && !string.IsNullOrWhiteSpace(dayRaw)
            ? BackupScheduleCalculator.ParseDayOfWeek(dayRaw).ToString()
            : BackupScheduleCalculator.ParseDayOfWeek(defaults.WeeklyVerifyDayOfWeek).ToString();

        string weeklyTime = stored.TryGetValue(SettingKeys.Backup.WeeklyVerifyLocalTime, out var wtRaw) && !string.IsNullOrWhiteSpace(wtRaw)
            ? BackupScheduleCalculator.ParseLocalTime(wtRaw, new TimeOnly(3, 0)).ToString("HH:mm")
            : BackupScheduleCalculator.ParseLocalTime(defaults.WeeklyVerifyLocalTime, new TimeOnly(3, 0)).ToString("HH:mm");

        return new BackupSettingsDto
        {
            Enabled = enabled,
            Directory = directory,
            IntervalHours = intervalHours,
            PreferredLocalTime = preferredLocalTime,
            RetentionDays = retentionDays,
            WeeklyVerifyDayOfWeek = weeklyDay,
            WeeklyVerifyLocalTime = weeklyTime,
            PostgresBinPath = defaults.PostgresBinPath,
            ProcessTimeoutMinutes = Math.Clamp(defaults.ProcessTimeoutMinutes, 1, 180)
        };
    }

    public async Task<BackupSettingsDto> UpdateSettingsAsync(UpdateBackupSettingsDto dto, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dto);

        var normalizedDir = BackupPathValidator.ValidateAndNormalizeDirectory(dto.Directory, verifyWriteAccess: true);
        if (dto.IntervalHours is < 1 or > 168)
        {
            throw new ArgumentException("La frecuencia de respaldo debe estar entre 1 y 168 horas.");
        }

        if (dto.RetentionDays < 7 || dto.RetentionDays > 3650)
        {
            throw new ArgumentException("La retención debe estar entre 7 y 3650 días.");
        }

        if (!TimeOnly.TryParseExact(dto.PreferredLocalTime?.Trim(), new[] { "HH:mm", "H:mm" }, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var prefTime))
        {
            throw new ArgumentException("La hora preferida de respaldo debe tener formato HH:mm (24h).");
        }

        if (!TimeOnly.TryParseExact(dto.WeeklyVerifyLocalTime?.Trim(), new[] { "HH:mm", "H:mm" }, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var verifyTime))
        {
            throw new ArgumentException("La hora semanal de verificación debe tener formato HH:mm (24h).");
        }

        if (!Enum.TryParse<DayOfWeek>(dto.WeeklyVerifyDayOfWeek?.Trim(), ignoreCase: true, out var verifyDay) || !Enum.IsDefined(verifyDay))
        {
            throw new ArgumentException("El día semanal de verificación no es válido.");
        }

        await _settingsService.SetSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SettingKeys.Backup.Enabled] = dto.Enabled.ToString(),
            [SettingKeys.Backup.Directory] = normalizedDir,
            [SettingKeys.Backup.IntervalHours] = dto.IntervalHours.ToString(),
            [SettingKeys.Backup.PreferredLocalTime] = prefTime.ToString("HH:mm"),
            [SettingKeys.Backup.RetentionDays] = dto.RetentionDays.ToString(),
            [SettingKeys.Backup.WeeklyVerifyDayOfWeek] = verifyDay.ToString(),
            [SettingKeys.Backup.WeeklyVerifyLocalTime] = verifyTime.ToString("HH:mm")
        });

        return await GetSettingsAsync(cancellationToken);
    }

    public async Task<BackupOverviewDto> GetOverviewAsync(
        int page = 1,
        int pageSize = 20,
        bool includeDiskFallback = false,
        CancellationToken cancellationToken = default)
    {
        page = Math.Clamp(page, 1, 100_000);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var settings = await GetSettingsAsync(cancellationToken);
        var nowUtc = DateTime.UtcNow;
        var tz = await ResolveTimeZoneSafeAsync();

        DateTime? lastBackupUtc = null;
        DateTime? lastVerifyUtc = null;
        int totalCount = 0;
        var history = new List<BackupExecutionLogDto>();
        string historySource = "Database";

        bool dbLoaded = false;
        try
        {
            lastBackupUtc = await _db.BackupExecutionLogs.AsNoTracking()
                .Where(b => BackupOperationTypes.Contains(b.OperationType) && b.Status == BackupExecutionStatus.Succeeded)
                .OrderByDescending(b => b.CompletedAtUtc)
                .Select(b => b.CompletedAtUtc)
                .FirstOrDefaultAsync(cancellationToken);

            lastVerifyUtc = await _db.BackupExecutionLogs.AsNoTracking()
                .Where(b => VerifyOperationTypes.Contains(b.OperationType) && b.Status == BackupExecutionStatus.Succeeded)
                .OrderByDescending(b => b.CompletedAtUtc)
                .Select(b => b.CompletedAtUtc)
                .FirstOrDefaultAsync(cancellationToken);

            totalCount = await _db.BackupExecutionLogs.AsNoTracking().CountAsync(cancellationToken);
            var rows = await _db.BackupExecutionLogs.AsNoTracking()
                .OrderByDescending(b => b.StartedAtUtc)
                .ThenByDescending(b => b.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            history = rows.Select(r => ToDto(r, settings.Directory)).ToList();
            dbLoaded = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                includeDiskFallback
                    ? "[BACKUP] Falló consulta a BackupExecutionLogs; usando espejo JSONL en disco."
                    : "[BACKUP] Falló consulta a BackupExecutionLogs (fallback a disco deshabilitado).");
        }

        if (!dbLoaded && includeDiskFallback)
        {
            historySource = "DiskJournal";
            var diskEntries = await _journal.ReadRecentAsync(settings.Directory, cancellationToken);
            totalCount = diskEntries.Count;
            lastBackupUtc = diskEntries
                .Where(e => IsBackupOp(e.OperationType) && e.Status == nameof(BackupExecutionStatus.Succeeded))
                .Select(e => e.CompletedAtUtc)
                .FirstOrDefault();
            lastVerifyUtc = diskEntries
                .Where(e => IsVerifyOp(e.OperationType) && e.Status == nameof(BackupExecutionStatus.Succeeded))
                .Select(e => e.CompletedAtUtc)
                .FirstOrDefault();
            history = diskEntries.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        }
        else if (!dbLoaded)
        {
            historySource = "DatabaseUnavailable";
        }

        var (totalFiles, totalBytes) = InspectBackupDirectory(settings.Directory);
        var alerts = BackupScheduleCalculator.EvaluateAlerts(nowUtc, lastBackupUtc, lastVerifyUtc, settings.IntervalHours);
        var storageAssessment = BackupStorageAdvisor.Assess(settings.Directory, _configuration);
        if (storageAssessment.BackupOnSameVolume && !string.IsNullOrWhiteSpace(storageAssessment.Warning))
        {
            // Lote 21 (S8): warning only; the backup directory keeps working as configured.
            alerts.Add(new BackupAlertDto
            {
                Code = "BackupOnSameVolume",
                Severity = "Warning",
                Message = storageAssessment.Warning
            });
        }

        var prefTime = BackupScheduleCalculator.ParseLocalTime(settings.PreferredLocalTime, new TimeOnly(23, 30));
        var verifyDay = BackupScheduleCalculator.ParseDayOfWeek(settings.WeeklyVerifyDayOfWeek);
        var verifyTime = BackupScheduleCalculator.ParseLocalTime(settings.WeeklyVerifyLocalTime, new TimeOnly(3, 0));

        return new BackupOverviewDto
        {
            // S2 (#15): BackupOnSameVolume is a visibility warning only; every other alert
            // (BackupOverdue, RestoreVerifyOverdue, ...) still marks the system unhealthy.
            IsHealthy = alerts.All(alert => string.Equals(alert.Code, "BackupOnSameVolume", StringComparison.Ordinal)),
            IsOperationRunning = IsOperationRunning,
            Alerts = alerts,
            LastSuccessfulBackupUtc = lastBackupUtc,
            LastSuccessfulRestoreVerifyUtc = lastVerifyUtc,
            NextScheduledBackupUtc = settings.Enabled
                ? BackupScheduleCalculator.ComputeNextScheduledBackupUtc(nowUtc, lastBackupUtc, settings.IntervalHours, prefTime, tz)
                : null,
            NextScheduledVerifyUtc = settings.Enabled
                ? BackupScheduleCalculator.ComputeNextWeeklyVerifyUtc(nowUtc, verifyDay, verifyTime, tz)
                : null,
            BackupDirectory = settings.Directory,
            BackupOnSameVolume = storageAssessment.BackupOnSameVolume,
            BackupStorageWarning = storageAssessment.Warning,
            TotalFiles = totalFiles,
            TotalBytes = totalBytes,
            RetentionDays = settings.RetentionDays,
            IntervalHours = settings.IntervalHours,
            PreferredLocalTime = settings.PreferredLocalTime,
            Enabled = settings.Enabled,
            WeeklyVerifyDayOfWeek = settings.WeeklyVerifyDayOfWeek,
            WeeklyVerifyLocalTime = settings.WeeklyVerifyLocalTime,
            Page = page,
            PageSize = pageSize,
            TotalHistoryCount = totalCount,
            HistorySource = historySource,
            History = history
        };
    }

    public async Task<BackupExecutionLogDto> RunBackupAsync(
        BackupOperationType operationType,
        int? triggerUserId = null,
        CancellationToken cancellationToken = default)
    {
        if (!await InProcessGate.WaitAsync(0, cancellationToken))
        {
            throw new BackupOperationInProgressException("Ya existe una operación de respaldo o verificación en curso.");
        }

        NpgsqlConnection? lockConnection = null;
        string? tempFilePath = null;
        string? secretPassword = null;
        var sw = Stopwatch.StartNew();
        var startedAtUtc = DateTime.UtcNow;
        BackupSettingsDto? settings = null;
        BackupExecutionLog? entity = null;

        try
        {
            settings = await GetSettingsAsync(cancellationToken);
            var backupDir = BackupPathValidator.ValidateAndNormalizeDirectory(settings.Directory, verifyWriteAccess: true);
            var connString = GetRequiredConnectionString();
            var connBuilder = new NpgsqlConnectionStringBuilder(connString);
            secretPassword = connBuilder.Password;

            lockConnection = await AcquireAdvisoryLockAsync(connString, cancellationToken);

            entity = new BackupExecutionLog
            {
                OperationType = operationType,
                Status = BackupExecutionStatus.Running,
                StartedAtUtc = startedAtUtc,
                TriggerUserId = triggerUserId,
                CreatedAt = startedAtUtc
            };
            await TryInsertLogAsync(entity, cancellationToken);

            int serverMajor = await QueryServerMajorVersionAsync(connString, cancellationToken);
            var pgDump = await _toolLocator.ResolveToolAsync("pg_dump.exe", settings.PostgresBinPath, serverMajor, cancellationToken);

            var stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
            var finalFileName = $"commandcenter_{stamp}_utc.dump";
            var finalFilePath = Path.Combine(backupDir, finalFileName);
            tempFilePath = finalFilePath + ".tmp";

            var args = new List<string>
            {
                "-Fc",
                "--no-owner",
                "--no-privileges",
                "-f", tempFilePath,
                "-h", connBuilder.Host ?? "localhost",
                "-p", connBuilder.Port.ToString(),
                "-U", connBuilder.Username ?? "postgres",
                connBuilder.Database ?? throw new InvalidOperationException("La cadena de conexión no especifica Database.")
            };

            var timeout = TimeSpan.FromMinutes(settings.ProcessTimeoutMinutes);
            var procResult = await _processRunner.RunAsync(pgDump.ExecutablePath, args, secretPassword, timeout, cancellationToken);

            if (procResult.TimedOut)
            {
                throw new TimeoutException($"pg_dump excedió el límite de {settings.ProcessTimeoutMinutes} minutos.");
            }

            if (procResult.ExitCode != 0)
            {
                throw new InvalidOperationException($"pg_dump finalizó con código {procResult.ExitCode}: {procResult.StandardError}");
            }

            var fileInfo = new FileInfo(tempFilePath);
            if (!fileInfo.Exists || fileInfo.Length <= 0)
            {
                throw new InvalidOperationException("pg_dump generó un archivo vacío o inexistente.");
            }

            var sha256 = await ComputeSha256HexAsync(tempFilePath, cancellationToken);
            File.Move(tempFilePath, finalFilePath, overwrite: false);
            tempFilePath = null;

            sw.Stop();
            entity.Status = BackupExecutionStatus.Succeeded;
            entity.CompletedAtUtc = DateTime.UtcNow;
            entity.DurationMs = sw.ElapsedMilliseconds;
            entity.FileName = finalFileName;
            entity.FilePath = finalFilePath;
            entity.FileSizeBytes = new FileInfo(finalFilePath).Length;
            entity.Sha256Hash = sha256;

            await TryUpdateLogAsync(entity, cancellationToken);
            var dto = ToDto(entity, backupDir);
            await _journal.AppendSafeAsync(backupDir, dto, CancellationToken.None);

            await ApplyRetentionSafeAsync(backupDir, settings.RetentionDays, finalFileName, cancellationToken);

            AppLogger.LogSecurityAudit($"[BACKUP_SUCCEEDED] Type={operationType}, File={finalFileName}, Bytes={entity.FileSizeBytes}, DurationMs={entity.DurationMs}, TriggerUserId={triggerUserId}");
            return dto;
        }
        catch (BackupOperationInProgressException)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            TryDeleteFile(tempFilePath);
            var sanitized = BackupScheduleCalculator.SanitizeErrorMessage(ex.Message, secretPassword);

            entity ??= new BackupExecutionLog
            {
                OperationType = operationType,
                StartedAtUtc = startedAtUtc,
                TriggerUserId = triggerUserId,
                CreatedAt = startedAtUtc
            };
            entity.Status = BackupExecutionStatus.Failed;
            entity.CompletedAtUtc = DateTime.UtcNow;
            entity.DurationMs = sw.ElapsedMilliseconds;
            entity.ErrorSummary = sanitized;

            await TryPersistFailureAsync(entity);
            var dto = ToDto(entity, settings?.Directory ?? string.Empty);
            await _journal.AppendSafeAsync(settings?.Directory ?? _configuration["Backup:Directory"] ?? string.Empty, dto, CancellationToken.None);

            _logger.LogError(ex, "[BACKUP] Falló ejecución {OperationType}: {Error}", operationType, sanitized);
            AppLogger.LogSecurityAudit($"[BACKUP_FAILED] Type={operationType}, Error={sanitized}, TriggerUserId={triggerUserId}");
            return dto;
        }
        finally
        {
            await ReleaseAdvisoryLockAsync(lockConnection);
            InProcessGate.Release();
        }
    }

    public async Task<BackupDownloadDescriptor?> ResolveDownloadAsync(int backupExecutionId, CancellationToken cancellationToken = default)
    {
        if (backupExecutionId <= 0)
        {
            return null;
        }

        var settings = await GetSettingsAsync(cancellationToken);
        var record = await _db.BackupExecutionLogs.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == backupExecutionId, cancellationToken);

        if (record == null ||
            record.Status != BackupExecutionStatus.Succeeded ||
            string.IsNullOrWhiteSpace(record.FilePath) ||
            string.IsNullOrWhiteSpace(record.FileName))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(record.FilePath);
        if (!BackupPathValidator.IsPathStrictlyInsideDirectory(fullPath, settings.Directory))
        {
            throw new UnauthorizedAccessException("La ruta del respaldo está fuera del directorio autorizado.");
        }

        if (!File.Exists(fullPath))
        {
            return null;
        }

        return new BackupDownloadDescriptor(fullPath, Path.GetFileName(record.FileName));
    }

    private async Task ApplyRetentionSafeAsync(string backupDir, int retentionDays, string latestBackupFileName, CancellationToken cancellationToken)
    {
        try
        {
            var protectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { latestBackupFileName };

            var latestVerifiedBackupId = await _db.BackupExecutionLogs.AsNoTracking()
                .Where(b => VerifyOperationTypes.Contains(b.OperationType) &&
                            b.Status == BackupExecutionStatus.Succeeded &&
                            b.BackupExecutionId.HasValue)
                .OrderByDescending(b => b.CompletedAtUtc)
                .Select(b => b.BackupExecutionId)
                .FirstOrDefaultAsync(cancellationToken);

            if (latestVerifiedBackupId.HasValue)
            {
                var verifiedFileName = await _db.BackupExecutionLogs.AsNoTracking()
                    .Where(b => b.Id == latestVerifiedBackupId.Value)
                    .Select(b => b.FileName)
                    .FirstOrDefaultAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(verifiedFileName))
                {
                    protectedFiles.Add(verifiedFileName);
                }
            }

            _journal.ApplyRetention(backupDir, retentionDays, protectedFiles, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BACKUP] Error aplicando política de retención en {Dir}", backupDir);
        }
    }

    private string GetRequiredConnectionString()
    {
        var conn = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(conn))
        {
            throw new InvalidOperationException("No se encontró ConnectionStrings:DefaultConnection para ejecutar respaldos.");
        }
        return conn;
    }

    private async Task<NpgsqlConnection> AcquireAdvisoryLockAsync(string connectionString, CancellationToken cancellationToken)
    {
        var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand("SELECT pg_try_advisory_lock(@classId, @keyId);", conn);
        cmd.Parameters.AddWithValue("classId", AdvisoryLockClass);
        cmd.Parameters.AddWithValue("keyId", AdvisoryLockKey);
        var acquired = (bool)(await cmd.ExecuteScalarAsync(cancellationToken) ?? false);
        if (!acquired)
        {
            await conn.DisposeAsync();
            throw new BackupOperationInProgressException("Otro proceso mantiene el bloqueo de respaldo en PostgreSQL.");
        }
        return conn;
    }

    private static async Task ReleaseAdvisoryLockAsync(NpgsqlConnection? conn)
    {
        if (conn == null) return;
        try
        {
            if (conn.State == System.Data.ConnectionState.Open)
            {
                await using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@classId, @keyId);", conn);
                cmd.Parameters.AddWithValue("classId", AdvisoryLockClass);
                cmd.Parameters.AddWithValue("keyId", AdvisoryLockKey);
                await cmd.ExecuteScalarAsync(CancellationToken.None);
            }
        }
        catch
        {
            // Closing the connection also releases session advisory locks.
        }
        finally
        {
            await conn.DisposeAsync();
        }
    }

    private static async Task<int> QueryServerMajorVersionAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand("SHOW server_version_num;", conn);
        var raw = (await cmd.ExecuteScalarAsync(cancellationToken))?.ToString();
        return int.TryParse(raw, out var versionNum) ? versionNum / 10000 : 0;
    }

    private static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private async Task TryInsertLogAsync(BackupExecutionLog entity, CancellationToken cancellationToken)
    {
        try
        {
            _db.BackupExecutionLogs.Add(entity);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BACKUP] No se pudo insertar BackupExecutionLog inicial en PostgreSQL.");
        }
    }

    private async Task TryUpdateLogAsync(BackupExecutionLog entity, CancellationToken cancellationToken)
    {
        try
        {
            if (entity.Id == 0)
            {
                _db.BackupExecutionLogs.Add(entity);
            }
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BACKUP] No se pudo actualizar BackupExecutionLog en PostgreSQL.");
        }
    }

    private async Task TryPersistFailureAsync(BackupExecutionLog entity)
    {
        try
        {
            if (entity.Id == 0)
            {
                _db.BackupExecutionLogs.Add(entity);
            }
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BACKUP] No se pudo registrar el fallo en PostgreSQL (se guardará en JSONL).");
        }
    }

    private async Task<TimeZoneInfo> ResolveTimeZoneSafeAsync()
    {
        try
        {
            return await _timeZoneProvider.GetTimeZoneInfoAsync();
        }
        catch
        {
            return Core.Helpers.TimeZoneHelper.GetTimeZone(null);
        }
    }

    private static (int TotalFiles, long TotalBytes) InspectBackupDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return (0, 0);
        }

        int count = 0;
        long bytes = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "commandcenter_*.dump", SearchOption.TopDirectoryOnly))
            {
                count++;
                bytes += new FileInfo(file).Length;
            }
        }
        catch
        {
            // Directory inaccessible.
        }
        return (count, bytes);
    }

    private static BackupExecutionLogDto ToDto(BackupExecutionLog entity, string authorizedDirectory)
    {
        bool canDownload = entity.Id > 0 &&
                           entity.Status == BackupExecutionStatus.Succeeded &&
                           BackupOperationTypes.Contains(entity.OperationType) &&
                           !string.IsNullOrWhiteSpace(entity.FilePath) &&
                           BackupPathValidator.IsPathStrictlyInsideDirectory(entity.FilePath, authorizedDirectory) &&
                           File.Exists(entity.FilePath);

        return new BackupExecutionLogDto
        {
            Id = entity.Id,
            OperationType = entity.OperationType.ToString(),
            Status = entity.Status.ToString(),
            StartedAtUtc = entity.StartedAtUtc,
            CompletedAtUtc = entity.CompletedAtUtc,
            DurationMs = entity.DurationMs,
            FileName = entity.FileName,
            FileSizeBytes = entity.FileSizeBytes,
            Sha256Hash = entity.Sha256Hash,
            BackupExecutionId = entity.BackupExecutionId,
            VerifiedMigrationId = entity.VerifiedMigrationId,
            VerifiedTableCountsJson = entity.VerifiedTableCountsJson,
            TriggerUserId = entity.TriggerUserId,
            ErrorSummary = entity.ErrorSummary,
            CanDownload = canDownload,
            Source = "Database"
        };
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }

    private static bool IsBackupOp(string op) =>
        op is nameof(BackupOperationType.ScheduledBackup) or nameof(BackupOperationType.CatchUpBackup) or nameof(BackupOperationType.ManualBackup);

    private static bool IsVerifyOp(string op) =>
        op is nameof(BackupOperationType.WeeklyRestoreVerify) or nameof(BackupOperationType.ManualRestoreVerify);
}
