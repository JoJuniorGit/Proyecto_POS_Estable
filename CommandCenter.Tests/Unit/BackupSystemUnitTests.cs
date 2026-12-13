using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Attributes;
using Backend.API.Controllers;
using Backend.API.Jobs;
using Backend.API.Services.Backup;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Desktop.Client.Services;
using Inventory.Module.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class BackupSystemUnitTests
{
    [Fact]
    public async Task PostgresToolLocator_CascadeOrder_AndRejectsIncompatibleMajorVersion()
    {
        var existingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\CustomPg\pg_dump.exe",
            @"C:\App\tools\postgres\pg_dump.exe",
            @"C:\Program Files\PostgreSQL\15\bin\pg_dump.exe",
            @"C:\Program Files\PostgreSQL\18\bin\pg_dump.exe"
        };

        var runner = new Mock<IBackupProcessRunner>();
        runner.Setup(r => r.RunAsync(@"C:\CustomPg\pg_dump.exe", It.IsAny<IReadOnlyList<string>>(), null, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "pg_dump (PostgreSQL) 15.6", "", false));
        runner.Setup(r => r.RunAsync(@"C:\App\tools\postgres\pg_dump.exe", It.IsAny<IReadOnlyList<string>>(), null, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "pg_dump (PostgreSQL) 18.1", "", false));
        runner.Setup(r => r.RunAsync(@"C:\Program Files\PostgreSQL\18\bin\pg_dump.exe", It.IsAny<IReadOnlyList<string>>(), null, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "pg_dump (PostgreSQL) 18.1", "", false));
        runner.Setup(r => r.RunAsync(@"C:\Program Files\PostgreSQL\15\bin\pg_dump.exe", It.IsAny<IReadOnlyList<string>>(), null, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "pg_dump (PostgreSQL) 15.6", "", false));

        var locator = new PostgresToolLocator(
            runner.Object,
            bundledToolsRoot: @"C:\App\tools\postgres",
            windowsPostgresRoot: @"C:\Program Files\PostgreSQL",
            fileExists: p => existingFiles.Contains(p),
            getDirectories: _ => new[] { @"C:\Program Files\PostgreSQL\15", @"C:\Program Files\PostgreSQL\18" });

        // CustomPg is v15 (< server v18), so locator skips it and resolves BundledTools v18.
        var resolved = await locator.ResolveToolAsync("pg_dump.exe", @"C:\CustomPg", serverMajorVersion: 18);
        Assert.Equal(@"C:\App\tools\postgres\pg_dump.exe", resolved.ExecutablePath);
        Assert.Equal(18, resolved.MajorVersion);
        Assert.Equal("BundledTools", resolved.ResolutionSource);

        // When only PG 15 exists against PG 18 server, locator rejects with clear error.
        var onlyOldFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Program Files\PostgreSQL\15\bin\pg_dump.exe"
        };
        var oldOnlyLocator = new PostgresToolLocator(
            runner.Object,
            bundledToolsRoot: @"C:\Missing",
            windowsPostgresRoot: @"C:\Program Files\PostgreSQL",
            fileExists: p => onlyOldFiles.Contains(p),
            getDirectories: _ => new[] { @"C:\Program Files\PostgreSQL\15" });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            oldOnlyLocator.ResolveToolAsync("pg_dump.exe", null, serverMajorVersion: 18));
        Assert.Contains("15", ex.Message);
        Assert.Contains("18", ex.Message);
    }

    [Fact]
    public void CatchUpLogic_DetectsOverdueBackupAndWeeklyVerify()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

        Assert.True(BackupScheduleCalculator.IsBackupCatchUpDue(now, null, intervalHours: 24));
        Assert.False(BackupScheduleCalculator.IsBackupCatchUpDue(now, now.AddHours(-23), intervalHours: 24));
        Assert.True(BackupScheduleCalculator.IsBackupCatchUpDue(now, now.AddHours(-25), intervalHours: 24));
        Assert.True(BackupScheduleCalculator.IsBackupCatchUpDue(now, now.AddHours(-7), intervalHours: 6));

        Assert.False(BackupScheduleCalculator.IsWeeklyVerifyCatchUpDue(now, null, hasValidBackup: false));
        Assert.True(BackupScheduleCalculator.IsWeeklyVerifyCatchUpDue(now, null, hasValidBackup: true));
        Assert.False(BackupScheduleCalculator.IsWeeklyVerifyCatchUpDue(now, now.AddDays(-6), hasValidBackup: true));
        Assert.True(BackupScheduleCalculator.IsWeeklyVerifyCatchUpDue(now, now.AddDays(-8), hasValidBackup: true));
    }

    [Fact]
    public void RetentionPolicy_90Days_PreservesLatestSuccessAndLatestVerifiedEvenIfOlder()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cc_ret_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
            string oldRegular = "commandcenter_20260101_060000_utc.dump";       // > 90d -> delete
            string oldRegular6h = "commandcenter_20260101_120000_utc.dump";     // > 90d -> delete
            string oldLatestSuccess = "commandcenter_20260201_000000_utc.dump"; // > 90d -> protected
            string oldLatestVerified = "commandcenter_20260115_000000_utc.dump";// > 90d -> protected
            string recentFile = "commandcenter_20261205_000000_utc.dump";       // < 90d -> keep

            foreach (var f in new[] { oldRegular, oldRegular6h, oldLatestSuccess, oldLatestVerified, recentFile })
            {
                File.WriteAllText(Path.Combine(tempDir, f), "dump-data");
            }

            var journal = new BackupHistoryJournal();
            var protectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                oldLatestSuccess,
                oldLatestVerified
            };

            int deleted = journal.ApplyRetention(tempDir, retentionDays: 90, protectedFiles, now);

            Assert.Equal(2, deleted);
            Assert.False(File.Exists(Path.Combine(tempDir, oldRegular)));
            Assert.False(File.Exists(Path.Combine(tempDir, oldRegular6h)));
            Assert.True(File.Exists(Path.Combine(tempDir, oldLatestSuccess)));
            Assert.True(File.Exists(Path.Combine(tempDir, oldLatestVerified)));
            Assert.True(File.Exists(Path.Combine(tempDir, recentFile)));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Alerts_PathValidation_AndDownloadPathTraversalProtection()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

        var okAlerts = BackupScheduleCalculator.EvaluateAlerts(now, now.AddHours(-10), now.AddDays(-5), intervalHours: 24);
        Assert.Empty(okAlerts);

        var overdueAlerts = BackupScheduleCalculator.EvaluateAlerts(now, now.AddHours(-49), now.AddDays(-11), intervalHours: 24);
        Assert.Contains(overdueAlerts, a => a.Code == "BackupOverdue");
        Assert.Contains(overdueAlerts, a => a.Code == "RestoreVerifyOverdue");

        // System roots and app base dir rejected.
        Assert.Throws<ArgumentException>(() => BackupPathValidator.ValidateAndNormalizeDirectory(@"C:\", verifyWriteAccess: false));
        Assert.Throws<ArgumentException>(() => BackupPathValidator.ValidateAndNormalizeDirectory(Environment.GetFolderPath(Environment.SpecialFolder.Windows), verifyWriteAccess: false));
        Assert.Throws<ArgumentException>(() => BackupPathValidator.ValidateAndNormalizeDirectory(AppContext.BaseDirectory, verifyWriteAccess: false));

        // Path traversal rejected.
        Assert.False(BackupPathValidator.IsPathStrictlyInsideDirectory(@"C:\Backups\..\Windows\win.ini", @"C:\Backups"));
        Assert.False(BackupPathValidator.IsPathStrictlyInsideDirectory(@"C:\Backups2\file.dump", @"C:\Backups"));
        Assert.True(BackupPathValidator.IsPathStrictlyInsideDirectory(@"C:\Backups\commandcenter_20261206_000000_utc.dump", @"C:\Backups"));
    }

    [Fact]
    public async Task BackupsController_EnforcesAdminRbac_NoRestoreEndpoint_AndReturns409OnConcurrency()
    {
        // Structural RBAC + SecurityStamp + No production restore endpoint.
        var authorizeAttr = typeof(BackupsController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(authorizeAttr);
        Assert.Equal("Admin", authorizeAttr!.Roles);
        Assert.NotNull(typeof(BackupsController).GetCustomAttribute<RequireSecurityStampValidationAttribute>());

        var actions = typeof(BackupsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.DoesNotContain(actions, m => m.Name.Contains("RestoreDatabase", StringComparison.OrdinalIgnoreCase));

        // Cashier / Manager denied with 403 Forbidden via CanMutateSettings guard.
        var mockService = new Mock<IBackupService>();
        var nonAdmin = new Mock<ICurrentUserService>();
        nonAdmin.SetupGet(u => u.CanMutateSettings).Returns(false);

        var controllerNonAdmin = new BackupsController(mockService.Object, nonAdmin.Object);
        var getForbidden = await controllerNonAdmin.GetOverviewAsync();
        Assert.Equal(403, Assert.IsType<ObjectResult>(getForbidden.Result).StatusCode);

        var runForbidden = await controllerNonAdmin.RunManualBackupAsync();
        Assert.Equal(403, Assert.IsType<ObjectResult>(runForbidden.Result).StatusCode);

        // Admin authorized; concurrent run returns 409 Conflict.
        var admin = new Mock<ICurrentUserService>();
        admin.SetupGet(u => u.CanMutateSettings).Returns(true);
        admin.SetupGet(u => u.UserId).Returns("1");

        mockService.Setup(s => s.GetOverviewAsync(1, 20, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackupOverviewDto { IsHealthy = true });
        mockService.Setup(s => s.RunBackupAsync(BackupOperationType.ManualBackup, 1, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BackupOperationInProgressException("En curso"));

        var controllerAdmin = new BackupsController(mockService.Object, admin.Object);
        var okResult = await controllerAdmin.GetOverviewAsync();
        Assert.IsType<OkObjectResult>(okResult.Result);

        var conflictResult = await controllerAdmin.RunManualBackupAsync();
        Assert.IsType<ConflictObjectResult>(conflictResult.Result);
    }

    [Fact]
    public async Task DiskJournal_AppendsAndReadsWithoutDatabaseAccess()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cc_journal_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var journal = new BackupHistoryJournal();
            var entry = new BackupExecutionLogDto
            {
                Id = 0,
                OperationType = nameof(BackupOperationType.ManualBackup),
                Status = nameof(BackupExecutionStatus.Failed),
                StartedAtUtc = DateTime.UtcNow,
                CompletedAtUtc = DateTime.UtcNow,
                ErrorSummary = "DB offline"
            };

            await journal.AppendSafeAsync(tempDir, entry);
            var read = await journal.ReadRecentAsync(tempDir);

            var item = Assert.Single(read);
            Assert.Equal("Failed", item.Status);
            Assert.Equal("DB offline", item.ErrorSummary);
            Assert.Equal("DiskJournal", item.Source);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ResolveDownloadAsync_RejectsRecordOutsideAuthorizedDirectory()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cc_dl_{Guid.NewGuid():N}");
        var outsideDir = Path.Combine(Path.GetTempPath(), $"cc_outside_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(outsideDir);
        try
        {
            var outsideFile = Path.Combine(outsideDir, "secret.dump");
            await File.WriteAllTextAsync(outsideFile, "data");

            var options = new DbContextOptionsBuilder<InventoryDbContext>()
                .UseInMemoryDatabase($"dl_guard_{Guid.NewGuid():N}")
                .Options;
            using var db = new InventoryDbContext(options);
            db.BackupExecutionLogs.Add(new BackupExecutionLog
            {
                Id = 99,
                OperationType = BackupOperationType.ManualBackup,
                Status = BackupExecutionStatus.Succeeded,
                StartedAtUtc = DateTime.UtcNow,
                CompletedAtUtc = DateTime.UtcNow,
                FileName = "secret.dump",
                FilePath = outsideFile
            });
            await db.SaveChangesAsync();

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Backup:Directory"] = tempDir })
                .Build();
            var settingsMock = new Mock<ISystemSettingsService>();
            settingsMock.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, string?>());
            var tzMock = new Mock<ITimeZoneProvider>();
            tzMock.Setup(t => t.GetTimeZoneInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(TimeZoneInfo.Utc);

            var service = new DatabaseBackupService(
                db,
                settingsMock.Object,
                config,
                tzMock.Object,
                new Mock<IPostgresToolLocator>().Object,
                new Mock<IBackupProcessRunner>().Object,
                new BackupHistoryJournal(),
                NullLogger<DatabaseBackupService>.Instance);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ResolveDownloadAsync(99));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
            Directory.Delete(outsideDir, recursive: true);
        }
    }

    [Fact]
    public void RestoreVerify_DisablesPoolingOnTempConnections_AndDoesNotClearAllPools()
    {
        const string baseConnString = "Host=localhost;Port=5432;Database=CommandCenterDb;Username=postgres;Password=secret;Pooling=true";

        var maintBuilder = new NpgsqlConnectionStringBuilder(DatabaseBackupService.BuildMaintenanceConnectionString(baseConnString));
        Assert.False(maintBuilder.Pooling);
        Assert.Equal("postgres", maintBuilder.Database);

        var restoreBuilder = new NpgsqlConnectionStringBuilder(DatabaseBackupService.BuildRestoreConnectionString(baseConnString));
        Assert.False(restoreBuilder.Pooling);
        Assert.Equal(DatabaseBackupService.RestoreTestDatabaseName, restoreBuilder.Database);

        var restoreVerifyPath = Path.Combine(
            FindRepositoryRoot(),
            "Backend.API",
            "Services",
            "Backup",
            "DatabaseBackupService.RestoreVerify.cs");
        var source = File.ReadAllText(restoreVerifyPath);

        Assert.DoesNotContain("ClearAllPools", source, StringComparison.Ordinal);
        Assert.Contains("DROP DATABASE IF EXISTS", source, StringComparison.Ordinal);
        Assert.Contains("WITH (FORCE)", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScheduledTick_24hInterval_TriggersPastPreferredWindow_WhenNoBackupSucceededToday()
    {
        var overview = new BackupOverviewDto
        {
            Enabled = true,
            IntervalHours = 24,
            PreferredLocalTime = "03:00",
            LastSuccessfulBackupUtc = new DateTime(2026, 12, 6, 3, 2, 0, DateTimeKind.Utc)
        };

        var backupMock = new Mock<IBackupService>();
        backupMock.Setup(b => b.GetOverviewAsync(1, 1, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(overview);
        backupMock.Setup(b => b.RunBackupAsync(BackupOperationType.ScheduledBackup, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackupExecutionLogDto { Status = nameof(BackupExecutionStatus.Succeeded) });

        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 30, 0, TimeSpan.Zero));
        var job = CreateBackgroundService(backupMock.Object, timeProvider);

        await job.EvaluateScheduledTickAsync();

        backupMock.Verify(b => b.RunBackupAsync(BackupOperationType.ScheduledBackup, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ScheduledTick_24hInterval_WhenAttemptFails_RetriesSameDayUntilSucceeded()
    {
        var overview = new BackupOverviewDto
        {
            Enabled = true,
            IntervalHours = 24,
            PreferredLocalTime = "03:00",
            LastSuccessfulBackupUtc = new DateTime(2026, 12, 6, 3, 0, 0, DateTimeKind.Utc)
        };

        var backupMock = new Mock<IBackupService>();
        backupMock.Setup(b => b.GetOverviewAsync(1, 1, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(overview);
        backupMock.SetupSequence(b => b.RunBackupAsync(BackupOperationType.ScheduledBackup, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackupExecutionLogDto { Status = nameof(BackupExecutionStatus.Failed), ErrorSummary = "pg_dump error" })
            .ReturnsAsync(new BackupExecutionLogDto { Status = nameof(BackupExecutionStatus.Succeeded) });

        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 30, 0, TimeSpan.Zero));
        var job = CreateBackgroundService(backupMock.Object, timeProvider);

        await job.EvaluateScheduledTickAsync();
        timeProvider.UtcNow = timeProvider.UtcNow.AddMinutes(5);
        await job.EvaluateScheduledTickAsync();
        timeProvider.UtcNow = timeProvider.UtcNow.AddMinutes(5);
        await job.EvaluateScheduledTickAsync();

        backupMock.Verify(b => b.RunBackupAsync(BackupOperationType.ScheduledBackup, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ScheduledTick_24hInterval_DoesNotRunTwiceSameDay_AfterSucceededExecution()
    {
        var overview = new BackupOverviewDto
        {
            Enabled = true,
            IntervalHours = 24,
            PreferredLocalTime = "03:00",
            LastSuccessfulBackupUtc = new DateTime(2026, 12, 6, 3, 0, 0, DateTimeKind.Utc)
        };

        var backupMock = new Mock<IBackupService>();
        backupMock.Setup(b => b.GetOverviewAsync(1, 1, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(overview);
        backupMock.Setup(b => b.RunBackupAsync(BackupOperationType.ScheduledBackup, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackupExecutionLogDto { Status = nameof(BackupExecutionStatus.Succeeded) });

        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 30, 0, TimeSpan.Zero));
        var job = CreateBackgroundService(backupMock.Object, timeProvider);

        await job.EvaluateScheduledTickAsync();
        timeProvider.UtcNow = new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero);
        await job.EvaluateScheduledTickAsync();

        backupMock.Verify(b => b.RunBackupAsync(BackupOperationType.ScheduledBackup, null, It.IsAny<CancellationToken>()), Times.Once);

        // Next calendar day runs again once preferred time is reached.
        timeProvider.UtcNow = new DateTimeOffset(2026, 12, 8, 3, 5, 0, TimeSpan.Zero);
        await job.EvaluateScheduledTickAsync();

        backupMock.Verify(b => b.RunBackupAsync(BackupOperationType.ScheduledBackup, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ScheduledTick_WeeklyVerify_WhenAttemptFails_RetriesUpTo3TimesWith15MinCooldownAndResetsNextWeek()
    {
        var overview = new BackupOverviewDto
        {
            Enabled = true,
            IntervalHours = 24,
            PreferredLocalTime = "23:30",
            WeeklyVerifyDayOfWeek = nameof(DayOfWeek.Monday),
            WeeklyVerifyLocalTime = "03:00",
            LastSuccessfulBackupUtc = new DateTime(2026, 12, 7, 1, 0, 0, DateTimeKind.Utc),
            LastSuccessfulRestoreVerifyUtc = null
        };

        var backupMock = new Mock<IBackupService>();
        backupMock.Setup(b => b.GetOverviewAsync(1, 1, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(overview);
        backupMock.Setup(b => b.RunRestoreVerificationAsync(BackupOperationType.WeeklyRestoreVerify, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackupExecutionLogDto { Status = nameof(BackupExecutionStatus.Failed), ErrorSummary = "restore failed" });

        // 2026-12-07 is Monday.
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 3, 5, 0, TimeSpan.Zero));
        var job = CreateBackgroundService(backupMock.Object, timeProvider);

        await job.EvaluateScheduledTickAsync();
        backupMock.Verify(b => b.RunRestoreVerificationAsync(BackupOperationType.WeeklyRestoreVerify, null, It.IsAny<CancellationToken>()), Times.Once);

        // Within 15-minute cooldown -> skipped.
        timeProvider.UtcNow = timeProvider.UtcNow.AddMinutes(10);
        await job.EvaluateScheduledTickAsync();
        backupMock.Verify(b => b.RunRestoreVerificationAsync(BackupOperationType.WeeklyRestoreVerify, null, It.IsAny<CancellationToken>()), Times.Once);

        // Cooldown elapsed -> attempt 2.
        timeProvider.UtcNow = timeProvider.UtcNow.AddMinutes(5);
        await job.EvaluateScheduledTickAsync();
        backupMock.Verify(b => b.RunRestoreVerificationAsync(BackupOperationType.WeeklyRestoreVerify, null, It.IsAny<CancellationToken>()), Times.Exactly(2));

        // Cooldown elapsed -> attempt 3 (daily cap = 3).
        timeProvider.UtcNow = timeProvider.UtcNow.AddMinutes(15);
        await job.EvaluateScheduledTickAsync();
        backupMock.Verify(b => b.RunRestoreVerificationAsync(BackupOperationType.WeeklyRestoreVerify, null, It.IsAny<CancellationToken>()), Times.Exactly(3));

        // 4th attempt same day blocked even after cooldown.
        timeProvider.UtcNow = timeProvider.UtcNow.AddMinutes(30);
        await job.EvaluateScheduledTickAsync();
        backupMock.Verify(b => b.RunRestoreVerificationAsync(BackupOperationType.WeeklyRestoreVerify, null, It.IsAny<CancellationToken>()), Times.Exactly(3));

        // Next Monday boundary resets attempt counter cleanly.
        timeProvider.UtcNow = new DateTimeOffset(2026, 12, 14, 3, 5, 0, TimeSpan.Zero);
        await job.EvaluateScheduledTickAsync();
        backupMock.Verify(b => b.RunRestoreVerificationAsync(BackupOperationType.WeeklyRestoreVerify, null, It.IsAny<CancellationToken>()), Times.Exactly(4));
    }

    [Fact]
    public async Task ScheduledTick_WeeklyVerify_InProgressExceptionDoesNotConsumeAttempts_AndStopsAfterSuccess()
    {
        var overview = new BackupOverviewDto
        {
            Enabled = true,
            IntervalHours = 24,
            PreferredLocalTime = "23:30",
            WeeklyVerifyDayOfWeek = nameof(DayOfWeek.Monday),
            WeeklyVerifyLocalTime = "03:00",
            LastSuccessfulBackupUtc = new DateTime(2026, 12, 7, 1, 0, 0, DateTimeKind.Utc),
            LastSuccessfulRestoreVerifyUtc = null
        };

        var backupMock = new Mock<IBackupService>();
        backupMock.Setup(b => b.GetOverviewAsync(1, 1, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(overview);
        backupMock.SetupSequence(b => b.RunRestoreVerificationAsync(BackupOperationType.WeeklyRestoreVerify, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BackupOperationInProgressException("busy"))
            .ReturnsAsync(new BackupExecutionLogDto { Status = nameof(BackupExecutionStatus.Failed), ErrorSummary = "err 1" })
            .ReturnsAsync(new BackupExecutionLogDto { Status = nameof(BackupExecutionStatus.Failed), ErrorSummary = "err 2" })
            .ReturnsAsync(new BackupExecutionLogDto { Status = nameof(BackupExecutionStatus.Succeeded) });

        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 3, 5, 0, TimeSpan.Zero));
        var job = CreateBackgroundService(backupMock.Object, timeProvider);

        // 1. InProgress -> does not record cooldown or consume one of the 3 attempts.
        await job.EvaluateScheduledTickAsync();
        timeProvider.UtcNow = timeProvider.UtcNow.AddMinutes(1);
        await job.EvaluateScheduledTickAsync(); // Failed attempt #1 (ran immediately without waiting 15m).
        timeProvider.UtcNow = timeProvider.UtcNow.AddMinutes(15);
        await job.EvaluateScheduledTickAsync(); // Failed attempt #2.
        timeProvider.UtcNow = timeProvider.UtcNow.AddMinutes(15);
        await job.EvaluateScheduledTickAsync(); // Attempt #3 -> Succeeded.
        timeProvider.UtcNow = timeProvider.UtcNow.AddMinutes(20);
        await job.EvaluateScheduledTickAsync(); // Must not run again same day after success.

        backupMock.Verify(b => b.RunRestoreVerificationAsync(BackupOperationType.WeeklyRestoreVerify, null, It.IsAny<CancellationToken>()), Times.Exactly(4));
    }

    [Fact]
    public async Task BackupsController_RunAndVerify_WhenStatusFailed_Return503ProblemDetailsWithBackupLog()
    {
        var mockService = new Mock<IBackupService>();
        var admin = new Mock<ICurrentUserService>();
        admin.SetupGet(u => u.CanMutateSettings).Returns(true);
        admin.SetupGet(u => u.UserId).Returns("1");

        var failedRun = new BackupExecutionLogDto
        {
            Id = 10,
            OperationType = nameof(BackupOperationType.ManualBackup),
            Status = nameof(BackupExecutionStatus.Failed),
            ErrorSummary = "pg_dump exited with code 1"
        };
        var failedVerify = new BackupExecutionLogDto
        {
            Id = 11,
            OperationType = nameof(BackupOperationType.ManualRestoreVerify),
            Status = nameof(BackupExecutionStatus.Failed),
            ErrorSummary = "pg_restore verification failed"
        };

        mockService.Setup(s => s.RunBackupAsync(BackupOperationType.ManualBackup, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(failedRun);
        mockService.Setup(s => s.RunRestoreVerificationAsync(BackupOperationType.ManualRestoreVerify, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(failedVerify);

        var controller = new BackupsController(mockService.Object, admin.Object);

        var runResult = Assert.IsType<ObjectResult>((await controller.RunManualBackupAsync()).Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, runResult.StatusCode);
        var runProblem = Assert.IsType<ProblemDetails>(runResult.Value);
        Assert.Equal("pg_dump exited with code 1", runProblem.Detail);
        Assert.Equal("pg_dump exited with code 1", runProblem.Extensions["message"]?.ToString());
        var attachedRunLog = Assert.IsType<BackupExecutionLogDto>(runProblem.Extensions["backupLog"]);
        Assert.Equal(10, attachedRunLog.Id);
        Assert.Equal("Failed", attachedRunLog.Status);

        var verifyResult = Assert.IsType<ObjectResult>((await controller.VerifyLatestBackupAsync()).Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, verifyResult.StatusCode);
        var verifyProblem = Assert.IsType<ProblemDetails>(verifyResult.Value);
        Assert.Equal("pg_restore verification failed", verifyProblem.Detail);
        var attachedVerifyLog = Assert.IsType<BackupExecutionLogDto>(verifyProblem.Extensions["backupLog"]);
        Assert.Equal(11, attachedVerifyLog.Id);
        Assert.Equal("Failed", attachedVerifyLog.Status);
    }

    [Fact]
    public void BackupStorageAdvisor_DetectsSameVolumeUncAndUnknownFallback()
    {
        string root = Path.GetPathRoot(Path.GetTempPath())!;
        string backupDir = Path.Combine(root, "cc_backup_advisor");
        string pgDirSameVolume = Path.Combine(root, "pgdata");

        var same = BackupStorageAdvisor.Assess(backupDir, pgDirSameVolume);
        Assert.True(same.BackupOnSameVolume);
        Assert.False(string.IsNullOrWhiteSpace(same.Warning));

        var unc = BackupStorageAdvisor.Assess(@"\\server\share\backups", pgDirSameVolume);
        Assert.False(unc.BackupOnSameVolume);
        Assert.Null(unc.Warning);

        if (OperatingSystem.IsWindows())
        {
            string otherRoot = string.Equals(root, @"C:\", StringComparison.OrdinalIgnoreCase) ? @"D:\" : @"C:\";
            var otherVolume = BackupStorageAdvisor.Assess(backupDir, Path.Combine(otherRoot, "pgdata"));
            Assert.False(otherVolume.BackupOnSameVolume);
        }

        // Unknown PostgreSQL location falls back to the system drive.
        string systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.System))!;
        var unknown = BackupStorageAdvisor.Assess(backupDir, (string?)null);
        Assert.Equal(
            string.Equals(root, systemRoot, StringComparison.OrdinalIgnoreCase),
            unknown.BackupOnSameVolume);
    }

    [Fact]
    public async Task GetOverviewAsync_WhenBackupSharesPostgresVolume_AddsWarningAlertWithoutBlocking()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cc_volume_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            // Intentionally skip EnsureCreated() so BackupExecutionLogs queries fail.
            var options = new DbContextOptionsBuilder<InventoryDbContext>()
                .UseSqlite(connection)
                .Options;
            using var db = new InventoryDbContext(options);

            string root = Path.GetPathRoot(tempDir)!;
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Backup:Directory"] = tempDir,
                    [BackupStorageAdvisor.PostgresDataDirectorySetting] = Path.Combine(root, "pgdata")
                })
                .Build();
            var settingsMock = new Mock<ISystemSettingsService>();
            settingsMock.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, string?>());
            var tzMock = new Mock<ITimeZoneProvider>();
            tzMock.Setup(t => t.GetTimeZoneInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(TimeZoneInfo.Utc);

            var service = new DatabaseBackupService(
                db,
                settingsMock.Object,
                config,
                tzMock.Object,
                new Mock<IPostgresToolLocator>().Object,
                new Mock<IBackupProcessRunner>().Object,
                new BackupHistoryJournal(),
                NullLogger<DatabaseBackupService>.Instance);

            var overview = await service.GetOverviewAsync(includeDiskFallback: false);

            Assert.True(overview.BackupOnSameVolume);
            Assert.False(string.IsNullOrWhiteSpace(overview.BackupStorageWarning));
            Assert.Contains(overview.Alerts, alert => alert.Code == "BackupOnSameVolume" && alert.Severity == "Warning");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GetOverviewAsync_BackupOnSameVolumeAlone_IsHealthyTrueAndKeepsWarningAlert()
    {
        var overview = await CreateHealthOverviewAsync(TimeSpan.FromHours(1), TimeSpan.FromDays(1));

        Assert.True(overview.BackupOnSameVolume);
        Assert.Contains(overview.Alerts, alert => alert.Code == "BackupOnSameVolume" && alert.Severity == "Warning");
        Assert.True(overview.IsHealthy);
    }

    [Fact]
    public async Task GetOverviewAsync_RestoreVerifyOverdue_IsHealthyFalse()
    {
        var overview = await CreateHealthOverviewAsync(TimeSpan.FromHours(1), TimeSpan.FromDays(11));

        Assert.Contains(overview.Alerts, alert => alert.Code == "RestoreVerifyOverdue");
        Assert.False(overview.IsHealthy);
    }

    [Fact]
    public async Task GetOverviewAsync_BackupOverdue_IsHealthyFalse()
    {
        var overview = await CreateHealthOverviewAsync(TimeSpan.FromHours(49), TimeSpan.FromDays(1));

        Assert.Contains(overview.Alerts, alert => alert.Code == "BackupOverdue");
        Assert.False(overview.IsHealthy);
    }

    [Fact]
    public async Task GetOverviewAsync_BackupOnSameVolumePlusBackupOverdue_IsHealthyFalse()
    {
        var overview = await CreateHealthOverviewAsync(TimeSpan.FromHours(49), TimeSpan.FromDays(1));

        Assert.Contains(overview.Alerts, alert => alert.Code == "BackupOnSameVolume");
        Assert.Contains(overview.Alerts, alert => alert.Code == "BackupOverdue");
        Assert.False(overview.IsHealthy);
    }

    private static async Task<BackupOverviewDto> CreateHealthOverviewAsync(TimeSpan backupAge, TimeSpan verifyAge)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cc_health_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var nowUtc = DateTime.UtcNow;
            var options = new DbContextOptionsBuilder<InventoryDbContext>()
                .UseInMemoryDatabase($"health_{Guid.NewGuid():N}")
                .Options;
            using var db = new InventoryDbContext(options);
            db.BackupExecutionLogs.AddRange(
                new BackupExecutionLog
                {
                    OperationType = BackupOperationType.ManualBackup,
                    Status = BackupExecutionStatus.Succeeded,
                    StartedAtUtc = nowUtc - backupAge - TimeSpan.FromMinutes(1),
                    CompletedAtUtc = nowUtc - backupAge,
                    FileName = "commandcenter_recent.dump"
                },
                new BackupExecutionLog
                {
                    OperationType = BackupOperationType.ManualRestoreVerify,
                    Status = BackupExecutionStatus.Succeeded,
                    StartedAtUtc = nowUtc - verifyAge - TimeSpan.FromMinutes(1),
                    CompletedAtUtc = nowUtc - verifyAge,
                    FileName = "commandcenter_recent.dump"
                });
            await db.SaveChangesAsync();

            string root = Path.GetPathRoot(tempDir)!;
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Backup:Directory"] = tempDir,
                    [BackupStorageAdvisor.PostgresDataDirectorySetting] = Path.Combine(root, "pgdata")
                })
                .Build();
            var settingsMock = new Mock<ISystemSettingsService>();
            settingsMock.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, string?>());
            var tzMock = new Mock<ITimeZoneProvider>();
            tzMock.Setup(t => t.GetTimeZoneInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(TimeZoneInfo.Utc);

            var service = new DatabaseBackupService(
                db,
                settingsMock.Object,
                config,
                tzMock.Object,
                new Mock<IPostgresToolLocator>().Object,
                new Mock<IBackupProcessRunner>().Object,
                new BackupHistoryJournal(),
                NullLogger<DatabaseBackupService>.Instance);

            return await service.GetOverviewAsync(includeDiskFallback: false);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GetOverviewAsync_WhenDatabaseFails_OnlyReadsDiskJournalWhenIncludeDiskFallbackTrue()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cc_fallback_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var journal = new BackupHistoryJournal();
            await journal.AppendSafeAsync(tempDir, new BackupExecutionLogDto
            {
                Id = 0,
                OperationType = nameof(BackupOperationType.ManualBackup),
                Status = nameof(BackupExecutionStatus.Succeeded),
                StartedAtUtc = DateTime.UtcNow.AddMinutes(-5),
                CompletedAtUtc = DateTime.UtcNow.AddMinutes(-4),
                FileName = "commandcenter_disk.dump"
            });

            using var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            // Intentionally skip EnsureCreated() so BackupExecutionLogs queries fail.
            var options = new DbContextOptionsBuilder<InventoryDbContext>()
                .UseSqlite(connection)
                .Options;
            using var db = new InventoryDbContext(options);

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Backup:Directory"] = tempDir })
                .Build();
            var settingsMock = new Mock<ISystemSettingsService>();
            settingsMock.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, string?>());
            var tzMock = new Mock<ITimeZoneProvider>();
            tzMock.Setup(t => t.GetTimeZoneInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(TimeZoneInfo.Utc);

            var service = new DatabaseBackupService(
                db,
                settingsMock.Object,
                config,
                tzMock.Object,
                new Mock<IPostgresToolLocator>().Object,
                new Mock<IBackupProcessRunner>().Object,
                journal,
                NullLogger<DatabaseBackupService>.Instance);

            var noFallback = await service.GetOverviewAsync(includeDiskFallback: false);
            Assert.Equal("DatabaseUnavailable", noFallback.HistorySource);
            Assert.Empty(noFallback.History);
            Assert.Equal(0, noFallback.TotalHistoryCount);
            Assert.Null(noFallback.LastSuccessfulBackupUtc);

            var withFallback = await service.GetOverviewAsync(includeDiskFallback: true);
            Assert.Equal("DiskJournal", withFallback.HistorySource);
            Assert.Equal(1, withFallback.TotalHistoryCount);
            var entry = Assert.Single(withFallback.History);
            Assert.Equal("commandcenter_disk.dump", entry.FileName);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task BackupClientService_RunAndVerify_On503_ParsesBackupLogErrorSummaryAndProblemDetails()
    {
        var handler = new MockHttpMessageHandler((req, _) =>
        {
            var payload = req.RequestUri!.AbsolutePath.EndsWith("/run", StringComparison.Ordinal)
                ? """{"status":503,"detail":"Fallback detail","backupLog":{"id":5,"status":"Failed","errorSummary":"Error de pg_dump en disco"}}"""
                : """{"status":503,"detail":"La prueba de restauración falló en pg_restore."}""";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        });
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/") };
        var client = new BackupClientService(httpClient);

        var runEx = await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunManualBackupAsync());
        Assert.Equal("Error de pg_dump en disco", runEx.Message);

        var verifyEx = await Assert.ThrowsAsync<InvalidOperationException>(() => client.VerifyLatestBackupAsync());
        Assert.Equal("La prueba de restauración falló en pg_restore.", verifyEx.Message);
    }

    private static DatabaseBackupBackgroundService CreateBackgroundService(IBackupService backupService, TimeProvider timeProvider)
    {
        var tzMock = new Mock<ITimeZoneProvider>();
        tzMock.Setup(t => t.GetTimeZoneInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(TimeZoneInfo.Utc);

        var services = new ServiceCollection();
        services.AddScoped(_ => backupService);
        services.AddScoped(_ => tzMock.Object);
        var provider = services.BuildServiceProvider();

        var config = new ConfigurationBuilder().Build();
        return new DatabaseBackupBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            config,
            NullLogger<DatabaseBackupBackgroundService>.Instance,
            timeProvider);
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        public MutableTimeProvider(DateTimeOffset utcNow) => UtcNow = utcNow;
        public DateTimeOffset UtcNow { get; set; }
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private static string FindRepositoryRoot([System.Runtime.CompilerServices.CallerFilePath] string callerFilePath = "")
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(callerFilePath), Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(start))
            {
                continue;
            }

            var directory = new DirectoryInfo(start);
            while (directory is not null
                && !File.Exists(Path.Combine(directory.FullName, "CommandCenter.slnx")))
            {
                directory = directory.Parent;
            }

            if (directory is not null)
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Repository root with CommandCenter.slnx was not found.");
    }
}
