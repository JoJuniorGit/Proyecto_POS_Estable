using System;
using Core.DTOs;
using Desktop.Client.Formatting;
using Desktop.Client.ViewModels;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Presentation-only translations for the backup card: the owner never sees raw UTC timestamps,
/// millisecond counts, English enum names or technical file names.
/// </summary>
public class BackupDisplayFormatterTests
{
    private static string Plain(string value) => value.Replace('\u00A0', ' ');

    private static readonly TimeZoneInfo MinusFour = TimeZoneInfo.CreateCustomTimeZone(
        "TEST-MinusFour", TimeSpan.FromHours(-4), "Test -4", "Test -4");

    [Fact]
    public void LocalDateTime_ConvertsUtcToStoreZoneWithSpanishMeridiem()
    {
        var utc = new DateTime(2026, 12, 6, 12, 23, 0, DateTimeKind.Utc);

        Assert.Equal("06/12/2026 · 08:23 a. m.", Plain(BackupDisplayFormatter.LocalDateTime(utc, MinusFour)));
    }

    [Fact]
    public void LocalDateTime_UsesPmAndCrossesTheDateBoundary()
    {
        var lateMorning = new DateTime(2026, 12, 6, 20, 15, 0, DateTimeKind.Utc);
        var midnight = new DateTime(2026, 12, 6, 0, 30, 0, DateTimeKind.Utc);

        Assert.Equal("06/12/2026 · 04:15 p. m.", Plain(BackupDisplayFormatter.LocalDateTime(lateMorning, MinusFour)));
        Assert.Equal("05/12/2026 · 08:30 p. m.", Plain(BackupDisplayFormatter.LocalDateTime(midnight, MinusFour)));
    }

    [Theory]
    [InlineData(1248L, "1,2 s")]
    [InlineData(2600L, "2,6 s")]
    [InlineData(106L, "< 1 s")]
    [InlineData(999L, "< 1 s")]
    [InlineData(60000L, "1 m")]
    [InlineData(72100L, "1 m 12 s")]
    public void Duration_RendersReadableSecondsAndMinutes(long milliseconds, string expected)
    {
        Assert.Equal(expected, BackupDisplayFormatter.Duration(milliseconds));
    }

    [Fact]
    public void Duration_HidesMissingValues()
    {
        Assert.Equal("—", BackupDisplayFormatter.Duration(null));
    }

    [Theory]
    [InlineData(1023L, "1023 B")]
    [InlineData(1024L, "1 KB")]
    [InlineData(292000L, "285 KB")]
    [InlineData(1468006L, "1,4 MB")]
    public void FileSize_RendersReadableUnits(long bytes, string expected)
    {
        Assert.Equal(expected, BackupDisplayFormatter.FileSize(bytes));
    }

    [Fact]
    public void OperationTypeLabel_UsesBusinessLanguage()
    {
        Assert.Equal("Automática", BackupDisplayFormatter.OperationTypeLabel("ScheduledBackup"));
        Assert.Equal("Automática (al iniciar)", BackupDisplayFormatter.OperationTypeLabel("CatchUpBackup"));
        Assert.Equal("Manual", BackupDisplayFormatter.OperationTypeLabel("ManualBackup"));
        Assert.Equal("Verificación semanal", BackupDisplayFormatter.OperationTypeLabel("WeeklyRestoreVerify"));
        Assert.Equal("Verificación manual", BackupDisplayFormatter.OperationTypeLabel("ManualRestoreVerify"));
        Assert.Equal("Otra operación", BackupDisplayFormatter.OperationTypeLabel("Unknown"));
    }

    [Fact]
    public void StatusLabel_UsesBusinessLanguage()
    {
        Assert.Equal("Completada", BackupDisplayFormatter.StatusLabel("Succeeded"));
        Assert.Equal("No completada", BackupDisplayFormatter.StatusLabel("Failed"));
        Assert.Equal("En curso", BackupDisplayFormatter.StatusLabel("Running"));
    }

    [Theory]
    [InlineData("Sunday", "Domingo")]
    [InlineData("Monday", "Lunes")]
    [InlineData("Tuesday", "Martes")]
    [InlineData("Wednesday", "Miércoles")]
    [InlineData("Thursday", "Jueves")]
    [InlineData("Friday", "Viernes")]
    [InlineData("Saturday", "Sábado")]
    public void DayOfWeekLabel_TranslatesWithoutChangingTheStoredValue(string stored, string expected)
    {
        Assert.Equal(expected, BackupDisplayFormatter.DayOfWeekLabel(stored));
    }

    [Fact]
    public void ScheduleSummary_ReadsLikeSentences()
    {
        var summary = BackupDisplayFormatter.ScheduleSummary(24, "23:30", "Sunday", 90);

        Assert.Equal(
            "Programación: Cada 24 horas a las 11:30 p. m. · Verificación los domingos · Conserva 90 días",
            Plain(summary));
        Assert.Equal("Cada 6 h", BackupDisplayFormatter.IntervalLabel(6));
        Assert.Equal("90 días", BackupDisplayFormatter.RetentionLabel(90));
    }

    [Fact]
    public void StorageAndHealth_UseOwnerFacingText()
    {
        Assert.Equal("5 copias · 1,4 MB", BackupDisplayFormatter.StorageSummary(5, 1_468_006));
        Assert.Equal("1 copia · 285 KB", BackupDisplayFormatter.StorageSummary(1, 292_000));
        Assert.Equal("Historial de 90 días", BackupDisplayFormatter.StorageDetail(90));
        Assert.Equal("● Protegido", BackupDisplayFormatter.HealthLabel(true));
        Assert.Equal("● Atención requerida", BackupDisplayFormatter.HealthLabel(false));
    }

    [Fact]
    public void HistoryRow_ExposesHumanFieldsAndKeepsTheDownloadContract()
    {
        const string fileName = "commandcenter_20261206_121817_utc.dump";
        var log = new BackupExecutionLogDto
        {
            Id = 7,
            OperationType = "ScheduledBackup",
            Status = "Succeeded",
            StartedAtUtc = new DateTime(2026, 12, 6, 12, 23, 0, DateTimeKind.Utc),
            DurationMs = 1248,
            FileSizeBytes = 292_000,
            FileName = fileName,
            CanDownload = true
        };

        var row = new BackupHistoryRowViewModel(log, MinusFour);

        Assert.Same(log, row.Log);
        Assert.Equal("06/12/2026 · 08:23 a. m.", Plain(row.LocalDateDisplay));
        Assert.Equal("Automática", row.TypeDisplay);
        Assert.Equal("Completada", row.StatusDisplay);
        Assert.Equal("285 KB · 1,2 s", row.DetailDisplay);
        Assert.True(row.CanDownload);
        Assert.Equal(fileName, row.DownloadTooltip);
        Assert.Null(row.StatusTooltip);
    }

    [Fact]
    public void HistoryRow_VerificationWithoutFileHasNoDownloadAndFriendlyReason()
    {
        var log = new BackupExecutionLogDto
        {
            Id = 8,
            OperationType = "WeeklyRestoreVerify",
            Status = "Failed",
            StartedAtUtc = new DateTime(2026, 12, 6, 12, 23, 0, DateTimeKind.Utc),
            DurationMs = 2600,
            CanDownload = false,
            ErrorSummary = "pg_dump: error: connection to server failed"
        };

        var row = new BackupHistoryRowViewModel(log, MinusFour);

        Assert.Equal("Verificación semanal", row.TypeDisplay);
        Assert.Equal("No completada", row.StatusDisplay);
        Assert.Equal("2,6 s", row.DetailDisplay);
        Assert.False(row.CanDownload);
        Assert.NotNull(row.StatusTooltip);
        Assert.DoesNotContain("pg_dump", row.StatusTooltip!, StringComparison.OrdinalIgnoreCase);
    }
}

