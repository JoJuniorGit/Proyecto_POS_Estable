using System;

namespace Core.Entities;

public enum BackupOperationType
{
    ScheduledBackup,
    CatchUpBackup,
    ManualBackup,
    WeeklyRestoreVerify,
    ManualRestoreVerify
}

public enum BackupExecutionStatus
{
    Running,
    Succeeded,
    Failed
}

public class BackupExecutionLog
{
    public int Id { get; set; }
    public BackupOperationType OperationType { get; set; }
    public BackupExecutionStatus Status { get; set; }
    public DateTime StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public long? DurationMs { get; set; }
    public string? FileName { get; set; }
    public string? FilePath { get; set; }
    public long? FileSizeBytes { get; set; }
    public string? Sha256Hash { get; set; }
    public int? BackupExecutionId { get; set; }
    public BackupExecutionLog? SourceBackup { get; set; }
    public string? VerifiedMigrationId { get; set; }
    public string? VerifiedTableCountsJson { get; set; }
    public int? TriggerUserId { get; set; }
    public string? ErrorSummary { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
