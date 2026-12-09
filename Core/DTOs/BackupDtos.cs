using System;
using System.Collections.Generic;
using Core.Entities;

namespace Core.DTOs;

public class BackupSettingsDto
{
    public bool Enabled { get; set; } = true;
    public string Directory { get; set; } = @"C:\ProgramData\CommandCenterPOS\Backups";
    public int IntervalHours { get; set; } = 24;
    public string PreferredLocalTime { get; set; } = "23:30";
    public int RetentionDays { get; set; } = 90;
    public string WeeklyVerifyDayOfWeek { get; set; } = nameof(DayOfWeek.Sunday);
    public string WeeklyVerifyLocalTime { get; set; } = "03:00";
    public string? PostgresBinPath { get; set; }
    public int ProcessTimeoutMinutes { get; set; } = 20;
}

public class UpdateBackupSettingsDto
{
    public bool Enabled { get; set; } = true;
    public string Directory { get; set; } = string.Empty;
    public int IntervalHours { get; set; } = 24;
    public string PreferredLocalTime { get; set; } = "23:30";
    public int RetentionDays { get; set; } = 90;
    public string WeeklyVerifyDayOfWeek { get; set; } = nameof(DayOfWeek.Sunday);
    public string WeeklyVerifyLocalTime { get; set; } = "03:00";
}

public class BackupAlertDto
{
    public string Code { get; set; } = string.Empty;
    public string Severity { get; set; } = "Warning";
    public string Message { get; set; } = string.Empty;
}

public class BackupExecutionLogDto
{
    public int Id { get; set; }
    public string OperationType { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTime StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public long? DurationMs { get; set; }
    public string? FileName { get; set; }
    public long? FileSizeBytes { get; set; }
    public string? Sha256Hash { get; set; }
    public int? BackupExecutionId { get; set; }
    public string? VerifiedMigrationId { get; set; }
    public string? VerifiedTableCountsJson { get; set; }
    public int? TriggerUserId { get; set; }
    public string? ErrorSummary { get; set; }
    public bool CanDownload { get; set; }
    public string Source { get; set; } = "Database";
}

public class BackupOverviewDto
{
    public bool IsHealthy { get; set; }
    public bool IsOperationRunning { get; set; }
    public List<BackupAlertDto> Alerts { get; set; } = new();
    public DateTime? LastSuccessfulBackupUtc { get; set; }
    public DateTime? LastSuccessfulRestoreVerifyUtc { get; set; }
    public DateTime? NextScheduledBackupUtc { get; set; }
    public DateTime? NextScheduledVerifyUtc { get; set; }
    public string BackupDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Lote 21 (S8): true when the backup directory and the PostgreSQL data directory live on the
    /// same volume. Informational only; backups are never blocked by this flag.
    /// </summary>
    public bool BackupOnSameVolume { get; set; }

    /// <summary>Lote 21 (S8): human-readable warning when <see cref="BackupOnSameVolume"/> is true.</summary>
    public string? BackupStorageWarning { get; set; }

    public int TotalFiles { get; set; }
    public long TotalBytes { get; set; }
    public int RetentionDays { get; set; }
    public int IntervalHours { get; set; }
    public string PreferredLocalTime { get; set; } = "23:30";
    public bool Enabled { get; set; }
    public string WeeklyVerifyDayOfWeek { get; set; } = nameof(DayOfWeek.Sunday);
    public string WeeklyVerifyLocalTime { get; set; } = "03:00";
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
    public int TotalHistoryCount { get; set; }
    public string HistorySource { get; set; } = "Database";
    public List<BackupExecutionLogDto> History { get; set; } = new();
}

public sealed record BackupDownloadDescriptor(string FullPath, string FileName);

public sealed class BackupOperationInProgressException : InvalidOperationException
{
    public BackupOperationInProgressException(string message) : base(message) { }
}
