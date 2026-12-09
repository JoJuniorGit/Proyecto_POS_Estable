using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Formatting;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public partial class SettingsViewModel
{
    private readonly IBackupClientService? _backupService;
    private BackupOverviewDto? _lastBackupOverview;
    private bool _isBackupHistoryLoading;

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
    private string _backupLastRunDisplay = "Sin copias";

    [ObservableProperty]
    private string _backupLastVerifyDisplay = "Sin verificar";

    [ObservableProperty]
    private string _backupNextRunDisplay = "Pendiente";

    [ObservableProperty]
    private string _backupStorageSummary = "0 copias · 0 KB";

    [ObservableProperty]
    private string _backupStorageDetail = "Historial de 90 días";

    [ObservableProperty]
    private string _backupScheduleSummary = "Programación: pendiente de configurar";

    [ObservableProperty]
    private string _backupHealthStatusText = "● Protegido";

    [ObservableProperty]
    private string _backupFolderTooltip = string.Empty;

    [ObservableProperty]
    private bool _hasBackupVerify;

    [ObservableProperty]
    private bool _isBackupAdvancedExpanded;

    [ObservableProperty]
    private string _backupFeedbackMessage = string.Empty;

    [ObservableProperty]
    private string _backupErrorMessage = string.Empty;

    public ObservableCollection<BackupHistoryRowViewModel> BackupHistory { get; } = new();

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

    public const int BackupHistoryPageSize = PaginationSupport.DefaultPageSize;

    public ObservableCollection<PageNumberItem> BackupHistoryPageNumbers { get; } = new();

    [ObservableProperty]
    private int _backupHistoryPage;

    [ObservableProperty]
    private int _backupHistoryTotalPages;

    [ObservableProperty]
    private int _backupHistoryTotalCount;

    [ObservableProperty]
    private string _backupHistoryPageSummary =
        PaginationSupport.BuildPageSummary(0, 0, 0, "registro", "registros");

    [ObservableProperty]
    private string _backupHistoryTargetPageInput = "0";

    public bool CanGoToBackupFirstPage =>
        !_isBackupHistoryLoading && BackupHistoryPage > 1 && BackupHistoryTotalPages > 1;

    public bool CanGoToBackupPreviousPage =>
        !_isBackupHistoryLoading && BackupHistoryPage > 1 && BackupHistoryTotalPages > 1;

    public bool CanGoToBackupNextPage =>
        !_isBackupHistoryLoading && BackupHistoryPage < BackupHistoryTotalPages && BackupHistoryTotalPages > 1;

    public bool CanGoToBackupLastPage =>
        !_isBackupHistoryLoading && BackupHistoryPage < BackupHistoryTotalPages && BackupHistoryTotalPages > 1;

    partial void OnBackupHistoryPageChanged(int value) => NotifyBackupHistoryNavigationChanged();

    partial void OnBackupHistoryTotalPagesChanged(int value) => NotifyBackupHistoryNavigationChanged();

    [RelayCommand]
    private Task LoadBackupOverviewAsync() => LoadBackupHistoryPageAsync(1);

    [RelayCommand]
    private async Task BackupHistoryFirstPageAsync()
    {
        if (CanGoToBackupFirstPage)
        {
            await LoadBackupHistoryPageAsync(1);
        }
    }

    [RelayCommand]
    private async Task BackupHistoryPreviousPageAsync()
    {
        if (CanGoToBackupPreviousPage)
        {
            await LoadBackupHistoryPageAsync(BackupHistoryPage - 1);
        }
    }

    [RelayCommand]
    private async Task BackupHistoryNextPageAsync()
    {
        if (CanGoToBackupNextPage)
        {
            await LoadBackupHistoryPageAsync(BackupHistoryPage + 1);
        }
    }

    [RelayCommand]
    private async Task BackupHistoryLastPageAsync()
    {
        if (CanGoToBackupLastPage)
        {
            await LoadBackupHistoryPageAsync(BackupHistoryTotalPages);
        }
    }

    [RelayCommand]
    private async Task BackupHistoryGoToPageAsync(int page)
    {
        if (page >= 1 && page <= BackupHistoryTotalPages && page != BackupHistoryPage)
        {
            await LoadBackupHistoryPageAsync(page);
        }
    }

    [RelayCommand]
    private async Task BackupHistorySubmitGoToPageAsync()
    {
        if (int.TryParse(BackupHistoryTargetPageInput, out int target) && BackupHistoryTotalPages > 0)
        {
            int clamped = Math.Clamp(target, 1, BackupHistoryTotalPages);
            if (clamped != BackupHistoryPage)
            {
                await LoadBackupHistoryPageAsync(clamped);
            }
            else
            {
                BackupHistoryTargetPageInput = BackupHistoryPage.ToString(CultureInfo.InvariantCulture);
            }
        }
        else
        {
            BackupHistoryTargetPageInput = BackupHistoryPage > 0
                ? BackupHistoryPage.ToString(CultureInfo.InvariantCulture)
                : "1";
        }
    }

    private async Task LoadBackupHistoryPageAsync(int page)
    {
        if (_backupService == null || UserSession?.IsAdmin != true)
        {
            return;
        }

        _isBackupHistoryLoading = true;
        NotifyBackupHistoryNavigationChanged();
        BackupErrorMessage = string.Empty;
        try
        {
            var overview = await _backupService.GetOverviewAsync(page, BackupHistoryPageSize);
            ApplyBackupOverview(overview);
        }
        catch (Exception ex)
        {
            BackupErrorMessage = ex.Message;
        }
        finally
        {
            _isBackupHistoryLoading = false;
            NotifyBackupHistoryNavigationChanged();
        }
    }

    private void NotifyBackupHistoryNavigationChanged()
    {
        OnPropertyChanged(nameof(CanGoToBackupFirstPage));
        OnPropertyChanged(nameof(CanGoToBackupPreviousPage));
        OnPropertyChanged(nameof(CanGoToBackupNextPage));
        OnPropertyChanged(nameof(CanGoToBackupLastPage));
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

            var overview = await _backupService.GetOverviewAsync(page: 1, pageSize: BackupHistoryPageSize);
            ApplyBackupOverview(overview);
            BackupFeedbackMessage = "Configuración de copias de seguridad guardada correctamente.";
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
            var overview = await _backupService.GetOverviewAsync(page: 1, pageSize: BackupHistoryPageSize);
            ApplyBackupOverview(overview);

            if (string.Equals(result.Status, "Succeeded", StringComparison.OrdinalIgnoreCase))
            {
                BackupFeedbackMessage = "Copia de seguridad completada correctamente.";
            }
            else
            {
                BackupErrorMessage = result.ErrorSummary ?? "No se pudo completar la copia de seguridad.";
            }
        }
        catch (Exception ex)
        {
            BackupErrorMessage = ex.Message;
            await TryRefreshBackupOverviewSafeAsync();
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
            var overview = await _backupService.GetOverviewAsync(page: 1, pageSize: BackupHistoryPageSize);
            ApplyBackupOverview(overview);

            if (string.Equals(result.Status, "Succeeded", StringComparison.OrdinalIgnoreCase))
            {
                BackupFeedbackMessage = "Verificación completada: la copia está en buen estado.";
            }
            else
            {
                BackupErrorMessage = result.ErrorSummary ?? "No se pudo verificar la copia de seguridad.";
            }
        }
        catch (Exception ex)
        {
            BackupErrorMessage = ex.Message;
            await TryRefreshBackupOverviewSafeAsync();
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    private async Task TryRefreshBackupOverviewSafeAsync()
    {
        if (_backupService == null)
        {
            return;
        }

        try
        {
            var overview = await _backupService.GetOverviewAsync(page: 1, pageSize: BackupHistoryPageSize);
            ApplyBackupOverview(overview);
        }
        catch
        {
            // Preserve the primary backup/verify error message if refreshing history also fails.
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
            BackupFeedbackMessage = "Copia descargada en tu carpeta de Descargas.";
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
        _lastBackupOverview = overview;

        BackupEnabled = overview.Enabled;
        BackupDirectory = overview.BackupDirectory;
        BackupIntervalHours = overview.IntervalHours;
        BackupPreferredLocalTime = overview.PreferredLocalTime;
        BackupRetentionDays = overview.RetentionDays;
        BackupWeeklyVerifyDay = overview.WeeklyVerifyDayOfWeek;
        BackupWeeklyVerifyLocalTime = overview.WeeklyVerifyLocalTime;
        IsBackupHealthy = overview.IsHealthy;

        ApplyBackupHistoryPagination(overview.Page, overview.TotalHistoryCount);
        ApplyBackupOverviewDisplay(overview);
    }

    private void ApplyBackupHistoryPagination(int page, int totalCount)
    {
        BackupHistoryTotalCount = Math.Max(0, totalCount);
        BackupHistoryTotalPages = PaginationSupport.ComputeTotalPages(BackupHistoryTotalCount, BackupHistoryPageSize);
        BackupHistoryPage = BackupHistoryTotalPages > 0
            ? PaginationSupport.ClampPage(page, BackupHistoryTotalPages)
            : 0;
        BackupHistoryPageSummary = PaginationSupport.BuildPageSummary(
            BackupHistoryPage,
            BackupHistoryTotalPages,
            BackupHistoryTotalCount,
            "registro",
            "registros");
        BackupHistoryTargetPageInput = BackupHistoryPage > 0
            ? BackupHistoryPage.ToString(CultureInfo.InvariantCulture)
            : "0";
        PaginationSupport.UpdatePageNumbers(BackupHistoryPageNumbers, BackupHistoryPage, BackupHistoryTotalPages);
        NotifyBackupHistoryNavigationChanged();
    }

    private void ApplyBackupOverviewDisplay(BackupOverviewDto overview)
    {
        var storeTimeZone = SelectedTimeZone ?? Core.Helpers.TimeZoneHelper.GetVenezuelaTimeZone();

        BackupLastRunDisplay = overview.LastSuccessfulBackupUtc.HasValue
            ? BackupDisplayFormatter.LocalDateTime(overview.LastSuccessfulBackupUtc.Value, storeTimeZone)
            : "Sin copias";
        BackupLastVerifyDisplay = overview.LastSuccessfulRestoreVerifyUtc.HasValue
            ? BackupDisplayFormatter.LocalDateTime(overview.LastSuccessfulRestoreVerifyUtc.Value, storeTimeZone)
            : "Sin verificar";
        BackupNextRunDisplay = overview.NextScheduledBackupUtc.HasValue
            ? BackupDisplayFormatter.LocalDateTime(overview.NextScheduledBackupUtc.Value, storeTimeZone)
            : "Desactivado";

        HasBackupVerify = overview.LastSuccessfulRestoreVerifyUtc.HasValue;
        BackupStorageSummary = BackupDisplayFormatter.StorageSummary(overview.TotalFiles, overview.TotalBytes);
        BackupStorageDetail = BackupDisplayFormatter.StorageDetail(overview.RetentionDays);
        BackupScheduleSummary = BackupDisplayFormatter.ScheduleSummary(
            overview.IntervalHours,
            overview.PreferredLocalTime,
            overview.WeeklyVerifyDayOfWeek,
            overview.RetentionDays);
        BackupHealthStatusText = BackupDisplayFormatter.HealthLabel(overview.IsHealthy);
        BackupFolderTooltip = $"Carpeta de guardado: {overview.BackupDirectory}";

        BackupHistory.Clear();
        foreach (var item in overview.History)
        {
            BackupHistory.Add(new BackupHistoryRowViewModel(item, storeTimeZone));
        }

        HasBackupAlert = overview.Alerts.Count > 0;
        BackupAlertBannerText = overview.Alerts.Count > 0
            ? string.Join(" · ", overview.Alerts.Select(a => a.Message))
            : string.Empty;
    }

    /// <summary>Re-renders cached history when the store time zone changes, without re-fetching.</summary>
    private void RefreshBackupOverviewDisplayForTimeZone()
    {
        if (_lastBackupOverview is null)
        {
            return;
        }

        ApplyBackupOverviewDisplay(_lastBackupOverview);
    }
}

