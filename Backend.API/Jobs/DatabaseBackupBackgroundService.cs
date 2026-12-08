using System;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Services.Backup;
using Backend.API.Startup;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Backend.API.Jobs;

public sealed class DatabaseBackupBackgroundService : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<DatabaseBackupBackgroundService> _logger;
    private readonly TimeProvider _timeProvider;

    private DateTime? _lastScheduledBackupDateLocal;
    private DateTime? _lastScheduledVerifyDateLocal;

    public DatabaseBackupBackgroundService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<DatabaseBackupBackgroundService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await StartupReadiness.WaitUntilReadyAsync(stoppingToken);

        try
        {
            await RunStartupCatchUpAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[BACKUP_JOB] Error inesperado durante el catch-up de arranque.");
        }

        using var timer = new PeriodicTimer(TickInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await EvaluateScheduledTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[BACKUP_JOB] Error inesperado en ciclo programado de respaldos.");
            }
        }
    }

    private async Task RunStartupCatchUpAsync(CancellationToken stoppingToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var backupService = scope.ServiceProvider.GetRequiredService<IBackupService>();
        var overview = await backupService.GetOverviewAsync(page: 1, pageSize: 1, includeDiskFallback: false, stoppingToken);

        if (!overview.Enabled)
        {
            return;
        }

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        bool hasBackup = overview.LastSuccessfulBackupUtc.HasValue;

        if (BackupScheduleCalculator.IsBackupCatchUpDue(nowUtc, overview.LastSuccessfulBackupUtc, overview.IntervalHours))
        {
            _logger.LogInformation("[BACKUP_JOB] Ventana de respaldo vencida al arrancar; ejecutando CatchUpBackup.");
            var result = await TryExecuteBackupAsync(backupService, BackupOperationType.CatchUpBackup, stoppingToken);
            if (result?.Status == nameof(BackupExecutionStatus.Succeeded))
            {
                hasBackup = true;
            }
        }

        if (BackupScheduleCalculator.IsWeeklyVerifyCatchUpDue(nowUtc, overview.LastSuccessfulRestoreVerifyUtc, hasBackup))
        {
            int delaySeconds = Math.Clamp(_configuration.GetValue<int?>("Backup:StartupVerifyDelaySeconds") ?? 30, 0, 600);
            if (delaySeconds > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken);
            }

            _logger.LogInformation("[BACKUP_JOB] Verificación semanal vencida (>7 días); ejecutando WeeklyRestoreVerify.");
            await TryExecuteVerifyAsync(backupService, BackupOperationType.WeeklyRestoreVerify, stoppingToken);
        }
    }

    internal async Task EvaluateScheduledTickAsync(CancellationToken stoppingToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var backupService = scope.ServiceProvider.GetRequiredService<IBackupService>();
        var tzProvider = scope.ServiceProvider.GetService<ITimeZoneProvider>();
        var overview = await backupService.GetOverviewAsync(page: 1, pageSize: 1, includeDiskFallback: false, stoppingToken);

        if (!overview.Enabled)
        {
            return;
        }

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var tz = tzProvider != null
            ? await tzProvider.GetTimeZoneInfoAsync(stoppingToken)
            : TimeZoneHelper.GetTimeZone(null);
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz);

        var prefTime = BackupScheduleCalculator.ParseLocalTime(overview.PreferredLocalTime, new TimeOnly(23, 30));
        bool backupDue;
        if (overview.IntervalHours == 24)
        {
            var localTimeNow = TimeOnly.FromDateTime(nowLocal);
            bool reachedPreferredTime = localTimeNow >= prefTime;
            bool succeededToday = _lastScheduledBackupDateLocal == nowLocal.Date ||
                                  (overview.LastSuccessfulBackupUtc.HasValue &&
                                   TimeZoneInfo.ConvertTimeFromUtc(NormalizeUtc(overview.LastSuccessfulBackupUtc.Value), tz).Date >= nowLocal.Date);
            backupDue = reachedPreferredTime && !succeededToday;
        }
        else
        {
            backupDue = BackupScheduleCalculator.IsBackupCatchUpDue(nowUtc, overview.LastSuccessfulBackupUtc, overview.IntervalHours);
        }

        if (backupDue)
        {
            var result = await TryExecuteBackupAsync(backupService, BackupOperationType.ScheduledBackup, stoppingToken);
            if (result?.Status == nameof(BackupExecutionStatus.Succeeded))
            {
                _lastScheduledBackupDateLocal = nowLocal.Date;
            }
        }

        var verifyDay = BackupScheduleCalculator.ParseDayOfWeek(overview.WeeklyVerifyDayOfWeek);
        var verifyTime = BackupScheduleCalculator.ParseLocalTime(overview.WeeklyVerifyLocalTime, new TimeOnly(3, 0));
        var nowLocalTime = TimeOnly.FromDateTime(nowLocal);
        bool inWeeklyVerifyWindow = nowLocal.DayOfWeek == verifyDay &&
                                    nowLocalTime >= verifyTime &&
                                    nowLocalTime < verifyTime.AddMinutes(5);
        bool notVerifiedToday = _lastScheduledVerifyDateLocal != nowLocal.Date &&
                                (!overview.LastSuccessfulRestoreVerifyUtc.HasValue ||
                                 TimeZoneInfo.ConvertTimeFromUtc(overview.LastSuccessfulRestoreVerifyUtc.Value, tz).Date < nowLocal.Date);

        if (inWeeklyVerifyWindow && notVerifiedToday && overview.LastSuccessfulBackupUtc.HasValue)
        {
            _lastScheduledVerifyDateLocal = nowLocal.Date;
            await TryExecuteVerifyAsync(backupService, BackupOperationType.WeeklyRestoreVerify, stoppingToken);
        }
    }

    private async Task<BackupExecutionLogDto?> TryExecuteBackupAsync(
        IBackupService backupService,
        BackupOperationType opType,
        CancellationToken stoppingToken)
    {
        try
        {
            return await backupService.RunBackupAsync(opType, triggerUserId: null, stoppingToken);
        }
        catch (BackupOperationInProgressException)
        {
            _logger.LogInformation("[BACKUP_JOB] Operación {OpType} omitida: ya existe una ejecución en curso.", opType);
            return null;
        }
    }

    private async Task TryExecuteVerifyAsync(
        IBackupService backupService,
        BackupOperationType opType,
        CancellationToken stoppingToken)
    {
        try
        {
            await backupService.RunRestoreVerificationAsync(opType, triggerUserId: null, stoppingToken);
        }
        catch (BackupOperationInProgressException)
        {
            _logger.LogInformation("[BACKUP_JOB] Verificación {OpType} omitida: ya existe una ejecución en curso.", opType);
        }
    }

    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
