using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Backend.API.Services.Backup;

public sealed partial class DatabaseBackupService
{
    private static readonly string[] CriticalTables =
    {
        "Products",
        "Sales",
        "Customers",
        "StockMovements",
        "CashDrawerSessions"
    };

    public async Task<BackupExecutionLogDto> RunRestoreVerificationAsync(
        BackupOperationType operationType,
        int? triggerUserId = null,
        CancellationToken cancellationToken = default)
    {
        if (!await InProcessGate.WaitAsync(0, cancellationToken))
        {
            throw new BackupOperationInProgressException("Ya existe una operación de respaldo o verificación en curso.");
        }

        NpgsqlConnection? lockConnection = null;
        string? secretPassword = null;
        string? maintenanceConnString = null;
        bool tempDbCreated = false;
        var sw = Stopwatch.StartNew();
        var startedAtUtc = DateTime.UtcNow;
        BackupSettingsDto? settings = null;
        BackupExecutionLog? entity = null;

        try
        {
            settings = await GetSettingsAsync(cancellationToken);
            var connString = GetRequiredConnectionString();
            var connBuilder = new NpgsqlConnectionStringBuilder(connString);
            secretPassword = connBuilder.Password;

            lockConnection = await AcquireAdvisoryLockAsync(connString, cancellationToken);

            var latestBackup = await _db.BackupExecutionLogs.AsNoTracking()
                .Where(b => BackupOperationTypes.Contains(b.OperationType) &&
                            b.Status == BackupExecutionStatus.Succeeded &&
                            !string.IsNullOrWhiteSpace(b.FilePath))
                .OrderByDescending(b => b.CompletedAtUtc)
                .FirstOrDefaultAsync(cancellationToken);

            if (latestBackup == null || string.IsNullOrWhiteSpace(latestBackup.FilePath))
            {
                throw new InvalidOperationException("No existe ningún respaldo exitoso disponible para verificar.");
            }

            entity = new BackupExecutionLog
            {
                OperationType = operationType,
                Status = BackupExecutionStatus.Running,
                StartedAtUtc = startedAtUtc,
                BackupExecutionId = latestBackup.Id,
                FileName = latestBackup.FileName,
                FilePath = latestBackup.FilePath,
                FileSizeBytes = latestBackup.FileSizeBytes,
                TriggerUserId = triggerUserId,
                CreatedAt = startedAtUtc
            };
            await TryInsertLogAsync(entity, cancellationToken);

            // Capa 1: Integridad en disco (SHA-256).
            if (!File.Exists(latestBackup.FilePath))
            {
                throw new FileNotFoundException($"El archivo de respaldo '{latestBackup.FileName}' no existe en disco.");
            }

            var actualSha256 = await ComputeSha256HexAsync(latestBackup.FilePath, cancellationToken);
            entity.Sha256Hash = actualSha256;
            if (!string.IsNullOrWhiteSpace(latestBackup.Sha256Hash) &&
                !string.Equals(actualSha256, latestBackup.Sha256Hash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Fallo de integridad SHA-256 en '{latestBackup.FileName}': posible corrupción silenciosa en disco.");
            }

            // Capa 2: Restauración aislada en commandcenter_restore_test.
            int serverMajor = await QueryServerMajorVersionAsync(connString, cancellationToken);
            var pgRestore = await _toolLocator.ResolveToolAsync("pg_restore.exe", settings.PostgresBinPath, serverMajor, cancellationToken);

            var maintBuilder = BuildMaintenanceConnectionString(connString);
            maintenanceConnString = maintBuilder;

            await DropTempDatabaseAsync(maintenanceConnString, cancellationToken);
            await CreateTempDatabaseAsync(maintenanceConnString, cancellationToken);
            tempDbCreated = true;

            var args = new List<string>
            {
                "--exit-on-error",
                "--no-owner",
                "--no-privileges",
                "-h", connBuilder.Host ?? "localhost",
                "-p", connBuilder.Port.ToString(),
                "-U", connBuilder.Username ?? "postgres",
                "-d", RestoreTestDatabaseName,
                latestBackup.FilePath
            };

            var timeout = TimeSpan.FromMinutes(settings.ProcessTimeoutMinutes);
            var procResult = await _processRunner.RunAsync(pgRestore.ExecutablePath, args, secretPassword, timeout, cancellationToken);

            if (procResult.TimedOut)
            {
                throw new TimeoutException($"pg_restore excedió el límite de {settings.ProcessTimeoutMinutes} minutos.");
            }

            if (procResult.ExitCode != 0)
            {
                throw new InvalidOperationException($"pg_restore finalizó con código {procResult.ExitCode}: {procResult.StandardError}");
            }

            // Capa 3: Sanidad SQL (migración más reciente + tablas críticas).
            var restoreConnString = BuildRestoreConnectionString(connString);

            var (verifiedMigrationId, tableCounts) = await RunSqlSanityChecksAsync(
                connString,
                restoreConnString,
                cancellationToken);

            sw.Stop();
            entity.Status = BackupExecutionStatus.Succeeded;
            entity.CompletedAtUtc = DateTime.UtcNow;
            entity.DurationMs = sw.ElapsedMilliseconds;
            entity.VerifiedMigrationId = verifiedMigrationId;
            entity.VerifiedTableCountsJson = JsonSerializer.Serialize(tableCounts);

            await TryUpdateLogAsync(entity, cancellationToken);
            var dto = ToDto(entity, settings.Directory);
            await _journal.AppendSafeAsync(settings.Directory, dto, CancellationToken.None);

            AppLogger.LogSecurityAudit($"[BACKUP_VERIFY_SUCCEEDED] Type={operationType}, SourceBackupId={latestBackup.Id}, Migration={verifiedMigrationId}, DurationMs={entity.DurationMs}");
            return dto;
        }
        catch (BackupOperationInProgressException)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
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

            _logger.LogError(ex, "[BACKUP_VERIFY] Falló verificación {OperationType}: {Error}", operationType, sanitized);
            AppLogger.LogSecurityAudit($"[BACKUP_VERIFY_FAILED] Type={operationType}, Error={sanitized}");
            return dto;
        }
        finally
        {
            if (tempDbCreated && !string.IsNullOrEmpty(maintenanceConnString))
            {
                try
                {
                    await DropTempDatabaseAsync(maintenanceConnString, CancellationToken.None);
                }
                catch (Exception dropEx)
                {
                    _logger.LogWarning(dropEx, "[BACKUP_VERIFY] No se pudo eliminar la BD temporal {DbName}.", RestoreTestDatabaseName);
                }
            }

            await ReleaseAdvisoryLockAsync(lockConnection);
            InProcessGate.Release();
        }
    }

    internal static string BuildMaintenanceConnectionString(string baseConnectionString) =>
        new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Database = "postgres",
            Pooling = false
        }.ConnectionString;

    internal static string BuildRestoreConnectionString(string baseConnectionString) =>
        new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Database = RestoreTestDatabaseName,
            Pooling = false
        }.ConnectionString;

    private static async Task DropTempDatabaseAsync(string maintenanceConnString, CancellationToken cancellationToken)
    {
        await using var conn = new NpgsqlConnection(maintenanceConnString);
        await conn.OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{RestoreTestDatabaseName}\" WITH (FORCE);", conn);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task CreateTempDatabaseAsync(string maintenanceConnString, CancellationToken cancellationToken)
    {
        await using var conn = new NpgsqlConnection(maintenanceConnString);
        await conn.OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{RestoreTestDatabaseName}\";", conn);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<(string LatestMigrationId, Dictionary<string, long> RestoredCounts)> RunSqlSanityChecksAsync(
        string productionConnString,
        string restoreConnString,
        CancellationToken cancellationToken)
    {
        await using var prodConn = new NpgsqlConnection(productionConnString);
        await prodConn.OpenAsync(cancellationToken);

        await using var restConn = new NpgsqlConnection(restoreConnString);
        await restConn.OpenAsync(cancellationToken);

        var prodMigration = await QueryLatestMigrationIdAsync(prodConn, cancellationToken);
        var restMigration = await QueryLatestMigrationIdAsync(restConn, cancellationToken);

        if (string.IsNullOrWhiteSpace(restMigration))
        {
            throw new InvalidOperationException("La BD restaurada no contiene registros en \"__EFMigrationsHistory\".");
        }

        if (!string.IsNullOrWhiteSpace(prodMigration) &&
            !string.Equals(prodMigration, restMigration, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Desajuste de migraciones en restore: producción='{prodMigration}', restaurado='{restMigration}'.");
        }

        var restoredCounts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in CriticalTables)
        {
            if (!await TableExistsAsync(prodConn, table, cancellationToken))
            {
                continue;
            }

            if (!await TableExistsAsync(restConn, table, cancellationToken))
            {
                throw new InvalidOperationException($"La tabla crítica \"{table}\" no existe en la BD restaurada.");
            }

            long prodCount = await CountTableRowsAsync(prodConn, table, cancellationToken);
            long restCount = await CountTableRowsAsync(restConn, table, cancellationToken);
            restoredCounts[table] = restCount;

            if (prodCount > 0 && restCount == 0)
            {
                throw new InvalidOperationException(
                    $"La tabla crítica \"{table}\" quedó vacía tras restaurar (producción tiene {prodCount} registros).");
            }
        }

        return (restMigration, restoredCounts);
    }

    private static async Task<string?> QueryLatestMigrationIdAsync(NpgsqlConnection conn, CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(conn, "__EFMigrationsHistory", cancellationToken))
        {
            return null;
        }

        await using var cmd = new NpgsqlCommand(
            "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\" DESC LIMIT 1;",
            conn);
        return (await cmd.ExecuteScalarAsync(cancellationToken))?.ToString();
    }

    private static async Task<bool> TableExistsAsync(NpgsqlConnection conn, string tableName, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("SELECT to_regclass(@tbl) IS NOT NULL;", conn);
        cmd.Parameters.AddWithValue("tbl", $"\"{tableName}\"");
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken) ?? false);
    }

    private static async Task<long> CountTableRowsAsync(NpgsqlConnection conn, string tableName, CancellationToken cancellationToken)
    {
        // tableName viene exclusivamente de la whitelist estática CriticalTables.
        await using var cmd = new NpgsqlCommand($"SELECT COUNT(*) FROM \"{tableName}\";", conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }
}
