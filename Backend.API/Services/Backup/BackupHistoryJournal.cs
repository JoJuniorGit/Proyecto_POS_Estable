using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Logging;

namespace Backend.API.Services.Backup;

public interface IBackupHistoryJournal
{
    Task AppendSafeAsync(string backupDirectory, BackupExecutionLogDto entry, CancellationToken cancellationToken = default);
    Task<List<BackupExecutionLogDto>> ReadRecentAsync(string backupDirectory, CancellationToken cancellationToken = default);
    int ApplyRetention(string backupDirectory, int retentionDays, IReadOnlySet<string> protectedFileNames, DateTime nowUtc);
}

public sealed class BackupHistoryJournal : IBackupHistoryJournal
{
    public const string JournalFileName = "backup-history.jsonl";
    public const string RotatedJournalFileName = "backup-history.1.jsonl";
    public const long MaxJournalBytes = 10L * 1024 * 1024; // 10 MB

    private static readonly Regex ManagedBackupRegex = new(
        @"^commandcenter_(\d{8}_\d{6})_utc\.dump$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public async Task AppendSafeAsync(string backupDirectory, BackupExecutionLogDto entry, CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(backupDirectory))
            {
                return;
            }

            Directory.CreateDirectory(backupDirectory);
            var journalPath = Path.Combine(backupDirectory, JournalFileName);
            var rotatedPath = Path.Combine(backupDirectory, RotatedJournalFileName);
            var line = JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine;

            await WriteGate.WaitAsync(cancellationToken);
            try
            {
                if (File.Exists(journalPath) && new FileInfo(journalPath).Length >= MaxJournalBytes)
                {
                    File.Move(journalPath, rotatedPath, overwrite: true);
                }

                await File.AppendAllTextAsync(journalPath, line, Encoding.UTF8, cancellationToken);
            }
            finally
            {
                WriteGate.Release();
            }
        }
        catch (Exception ex)
        {
            // El espejo en disco nunca debe tumbar el flujo principal ni lanzar excepciones no controladas.
            AppLogger.LogWarn($"[BACKUP] No se pudo escribir en backup-history.jsonl: {ex.Message}");
        }
    }

    public async Task<List<BackupExecutionLogDto>> ReadRecentAsync(string backupDirectory, CancellationToken cancellationToken = default)
    {
        var results = new List<BackupExecutionLogDto>();
        try
        {
            if (string.IsNullOrWhiteSpace(backupDirectory))
            {
                return results;
            }

            var journalPath = Path.Combine(backupDirectory, JournalFileName);
            if (!File.Exists(journalPath))
            {
                return results;
            }

            var lines = await File.ReadAllLinesAsync(journalPath, Encoding.UTF8, cancellationToken);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var dto = JsonSerializer.Deserialize<BackupExecutionLogDto>(line, JsonOptions);
                    if (dto != null)
                    {
                        dto.Source = "DiskJournal";
                        results.Add(dto);
                    }
                }
                catch
                {
                    // Ignora líneas corruptas o truncadas.
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.LogWarn($"[BACKUP] No se pudo leer backup-history.jsonl: {ex.Message}");
        }

        return results;
    }

    public int ApplyRetention(string backupDirectory, int retentionDays, IReadOnlySet<string> protectedFileNames, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
        {
            return 0;
        }

        var cutoffUtc = nowUtc - TimeSpan.FromDays(Math.Max(7, retentionDays));
        int deleted = 0;

        foreach (var filePath in Directory.EnumerateFiles(backupDirectory, "commandcenter_*.dump", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(filePath);
            if (protectedFileNames.Contains(fileName))
            {
                continue;
            }

            DateTime fileTimestampUtc;
            var match = ManagedBackupRegex.Match(fileName);
            if (match.Success && DateTime.TryParseExact(
                    match.Groups[1].Value,
                    "yyyyMMdd_HHmmss",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsedUtc))
            {
                fileTimestampUtc = parsedUtc;
            }
            else
            {
                fileTimestampUtc = File.GetCreationTimeUtc(filePath);
            }

            if (fileTimestampUtc < cutoffUtc)
            {
                try
                {
                    File.Delete(filePath);
                    deleted++;
                }
                catch (Exception ex)
                {
                    AppLogger.LogWarn($"[BACKUP] No se pudo eliminar respaldo expirado '{fileName}': {ex.Message}");
                }
            }
        }

        return deleted;
    }
}
