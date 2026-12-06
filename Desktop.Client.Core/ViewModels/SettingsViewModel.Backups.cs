using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public partial class SettingsViewModel
{
    private readonly IBackupClientService? _backupService;

    [ObservableProperty]
    private bool _backupEnabled = true;

    [ObservableProperty]
    private string _backupDirectory = @"C:\ProgramData\CommandCenterPOS\Backups";

    [ObservableProperty]
    private int _backupIntervalHours = 24;

    [ObservableProperty]
    private string _backupPreferredLocalTime = "23:30";

    [ObservableProperty]
    private int _backupRetentionDays = 90;

    [ObservableProperty]
    private string _backupWeeklyVerifyDay = nameof(DayOfWeek.Sunday);

    [ObservableProperty]
    private string _backupWeeklyVerifyLocalTime = "03:00";

    [ObservableProperty]
    private bool _isBackupBusy;

    [ObservableProperty]
    private bool _isBackupHealthy = true;

    [ObservableProperty]
    private bool _hasBackupAlert;

    [ObservableProperty]
    private string _backupAlertBannerText = string.Empty;

    [ObservableProperty]
    private string _backupLastRunDisplay = "Sin respaldos";

    [ObservableProperty]
    private string _backupLastVerifyDisplay = "Sin verificar";

    [ObservableProperty]
    private string _backupNextRunDisplay = "Pendiente";

    [ObservableProperty]
    private string _backupStorageSummary = "0 archivos (0 MB)";

    [ObservableProperty]
    private string _backupFeedbackMessage = string.Empty;

    [ObservableProperty]
    private string _backupErrorMessage = string.Empty;

    public ObservableCollection<BackupExecutionLogDto> BackupHistory { get; } = new();

    public string[] BackupVerifyDayOptions { get; } =
    {
        nameof(DayOfWeek.Sunday),
        nameof(DayOfWeek.Monday),
        nameof(DayOfWeek.Tuesday),
        nameof(DayOfWeek.Wednesday),
        nameof(DayOfWeek.Thursday),
        nameof(DayOfWeek.Friday),
        nameof(DayOfWeek.Saturday)
    };

    public int[] BackupIntervalOptions { get; } = { 6, 12, 24 };

    [RelayCommand]
    private async Task LoadBackupOverviewAsync()
    {
        if (_backupService == null || UserSession?.IsAdmin != true)
        {
            return;
        }

        BackupErrorMessage = string.Empty;
        try
        {
            var overview = await _backupService.GetOverviewAsync(page: 1, pageSize: 12);
            ApplyBackupOverview(overview);
        }
        catch (Exception ex)
        {
            BackupErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task SaveBackupSettingsAsync()
    {
        if (_backupService == null || UserSession?.CanMutateSettings != true || IsBackupBusy)
        {
            return;
        }

        IsBackupBusy = true;
        BackupErrorMessage = string.Empty;
        BackupFeedbackMessage = string.Empty;
        try
        {
            await _backupService.UpdateSettingsAsync(new UpdateBackupSettingsDto
            {
                Enabled = BackupEnabled,
                Directory = BackupDirectory,
                IntervalHours = BackupIntervalHours,
                PreferredLocalTime = BackupPreferredLocalTime,
                RetentionDays = BackupRetentionDays,
                WeeklyVerifyDayOfWeek = BackupWeeklyVerifyDay,
                WeeklyVerifyLocalTime = BackupWeeklyVerifyLocalTime
            });

            var overview = await _backupService.GetOverviewAsync(page: 1, pageSize: 12);
            ApplyBackupOverview(overview);
            BackupFeedbackMessage = "Configuración de respaldos guardada correctamente.";
        }
        catch (Exception ex)
        {
            BackupErrorMessage = ex.Message;
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    [RelayCommand]
    private async Task RunManualBackupAsync()
    {
        if (_backupService == null || UserSession?.CanMutateSettings != true || IsBackupBusy)
        {
            return;
        }

        IsBackupBusy = true;
        BackupErrorMessage = string.Empty;
        BackupFeedbackMessage = string.Empty;
        try
        {
            var result = await _backupService.RunManualBackupAsync();
            var overview = await _backupService.GetOverviewAsync(page: 1, pageSize: 12);
            ApplyBackupOverview(overview);

            if (string.Equals(result.Status, "Succeeded", StringComparison.OrdinalIgnoreCase))
            {
                BackupFeedbackMessage = $"Respaldo completado: {result.FileName}";
            }
            else
            {
                BackupErrorMessage = result.ErrorSummary ?? "El respaldo manual falló.";
            }
        }
        catch (Exception ex)
        {
            BackupErrorMessage = ex.Message;
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    [RelayCommand]
    private async Task VerifyLatestBackupAsync()
    {
        if (_backupService == null || UserSession?.CanMutateSettings != true || IsBackupBusy)
        {
            return;
        }

        IsBackupBusy = true;
        BackupErrorMessage = string.Empty;
        BackupFeedbackMessage = string.Empty;
        try
        {
            var result = await _backupService.VerifyLatestBackupAsync();
            var overview = await _backupService.GetOverviewAsync(page: 1, pageSize: 12);
            ApplyBackupOverview(overview);

            if (string.Equals(result.Status, "Succeeded", StringComparison.OrdinalIgnoreCase))
            {
                BackupFeedbackMessage = $"Prueba de restauración aprobada ({result.VerifiedMigrationId}).";
            }
            else
            {
                BackupErrorMessage = result.ErrorSummary ?? "La prueba de restauración falló.";
            }
        }
        catch (Exception ex)
        {
            BackupErrorMessage = ex.Message;
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    [RelayCommand]
    private async Task DownloadBackupAsync(BackupExecutionLogDto? row)
    {
        if (_backupService == null || row == null || !row.CanDownload || UserSession?.CanMutateSettings != true || IsBackupBusy)
        {
            return;
        }

        IsBackupBusy = true;
        BackupErrorMessage = string.Empty;
        BackupFeedbackMessage = string.Empty;
        try
        {
            var downloadsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads");
            Directory.CreateDirectory(downloadsDir);
            var safeName = Path.GetFileName(row.FileName ?? $"backup_{row.Id}.dump");
            var destination = Path.Combine(downloadsDir, safeName);

            await _backupService.DownloadBackupAsync(row.Id, destination);
            BackupFeedbackMessage = $"Descargado en: {destination}";
        }
        catch (Exception ex)
        {
            BackupErrorMessage = ex.Message;
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    private void ApplyBackupOverview(BackupOverviewDto overview)
    {
        BackupEnabled = overview.Enabled;
        BackupDirectory = overview.BackupDirectory;
        BackupIntervalHours = overview.IntervalHours;
        BackupPreferredLocalTime = overview.PreferredLocalTime;
        BackupRetentionDays = overview.RetentionDays;
        BackupWeeklyVerifyDay = overview.WeeklyVerifyDayOfWeek;
        BackupWeeklyVerifyLocalTime = overview.WeeklyVerifyLocalTime;
        IsBackupHealthy = overview.IsHealthy;

        BackupLastRunDisplay = overview.LastSuccessfulBackupUtc.HasValue
            ? FormatVenezuelaDate(overview.LastSuccessfulBackupUtc.Value)
            : "Sin respaldos";
        BackupLastVerifyDisplay = overview.LastSuccessfulRestoreVerifyUtc.HasValue
            ? FormatVenezuelaDate(overview.LastSuccessfulRestoreVerifyUtc.Value)
            : "Sin verificar";
        BackupNextRunDisplay = overview.NextScheduledBackupUtc.HasValue
            ? FormatVenezuelaDate(overview.NextScheduledBackupUtc.Value)
            : "Desactivado";

        double totalMb = overview.TotalBytes / (1024.0 * 1024.0);
        BackupStorageSummary = $"{overview.TotalFiles} archivos ({totalMb:0.0} MB · {overview.RetentionDays} días)";

        BackupHistory.Clear();
        foreach (var item in overview.History)
        {
            BackupHistory.Add(item);
        }

        HasBackupAlert = overview.Alerts.Count > 0;
        BackupAlertBannerText = overview.Alerts.Count > 0
            ? string.Join(" · ", overview.Alerts.Select(a => a.Message))
            : string.Empty;
    }

    private static string FormatVenezuelaDate(DateTime utc)
    {
        var local = Core.Helpers.TimeZoneHelper.ToVenezuelaTime(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
        return local.ToString("dd/MM/yyyy hh:mm tt", Core.Helpers.MoneyFormat.Culture);
    }
}
