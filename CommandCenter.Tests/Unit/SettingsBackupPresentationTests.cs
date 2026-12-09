using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// The System settings tab must expose business-facing backup state: local store time, Spanish
/// labels, a single storage summary and an advanced panel collapsed by default.
/// </summary>
public class SettingsBackupPresentationTests
{
    private static string Plain(string value) => value.Replace('\u00A0', ' ');

    private readonly Mock<IPaymentService> _paymentService = new();
    private readonly Mock<ISettingsService> _settingsService = new();
    private readonly Mock<IBackupClientService> _backupService = new();

    private SettingsViewModel CreateViewModel()
    {
        _paymentService
            .Setup(service => service.GetAllMethodsAsync())
            .ReturnsAsync(new List<PaymentMethodDto>());
        _settingsService
            .Setup(service => service.GetCurrencyFormatAsync())
            .ReturnsAsync("Venezuelan");
        _settingsService
            .Setup(service => service.GetAllowNegativeStockAsync())
            .ReturnsAsync(false);
        _settingsService
            .Setup(service => service.GetTimeZoneAsync())
            .ReturnsAsync(TimeZoneHelper.GetVenezuelaTimeZone().Id);
        _settingsService
            .Setup(service => service.GetManualPriceOverridePolicyAsync())
            .ReturnsAsync(new ManualPriceOverridePolicyDto { AllowedRoles = new List<string> { "Admin" } });
        _settingsService
            .Setup(service => service.GetPricingPoliciesAsync())
            .ReturnsAsync(new PricingPoliciesDto());
        _settingsService
            .Setup(service => service.GetCashAdvanceCommissionAsync())
            .ReturnsAsync(new CashAdvanceCommissionSettingsDto());
        _settingsService
            .Setup(service => service.SetTimeZoneAsync(It.IsAny<string>()))
            .Returns(Task.CompletedTask);

        var session = new UserSession();
        session.SetUser(new UserDto
        {
            Id = 1,
            Name = "Admin",
            Role = UserRole.Admin,
            Cedula = "V-1",
            IsActive = true
        });

        return new SettingsViewModel(
            _paymentService.Object,
            _settingsService.Object,
            session,
            backupService: _backupService.Object);
    }

    private static BackupOverviewDto CreateOverview(int page = 1, int totalHistoryCount = 1) => new()
    {
        IsHealthy = true,
        BackupDirectory = @"C:\ProgramData\CommandCenterPOS\Backups",
        TotalFiles = 5,
        TotalBytes = 1_468_006,
        RetentionDays = 90,
        IntervalHours = 24,
        PreferredLocalTime = "23:30",
        WeeklyVerifyDayOfWeek = "Sunday",
        LastSuccessfulBackupUtc = new DateTime(2026, 12, 6, 12, 23, 0, DateTimeKind.Utc),
        LastSuccessfulRestoreVerifyUtc = new DateTime(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc),
        NextScheduledBackupUtc = new DateTime(2026, 12, 7, 3, 30, 0, DateTimeKind.Utc),
        Page = page,
        PageSize = SettingsViewModel.BackupHistoryPageSize,
        TotalHistoryCount = totalHistoryCount,
        History = new List<BackupExecutionLogDto>
        {
            new()
            {
                Id = 1,
                OperationType = "ScheduledBackup",
                Status = "Succeeded",
                StartedAtUtc = new DateTime(2026, 12, 6, 12, 23, 0, DateTimeKind.Utc),
                DurationMs = 1248,
                FileSizeBytes = 292_000,
                FileName = "commandcenter_20261206_121817_utc.dump",
                CanDownload = true
            }
        }
    };

    [Fact]
    public async Task BackupOverview_UsesStoreTimeZoneAndOwnerFacingSummaries()
    {
        _backupService
            .Setup(service => service.GetOverviewAsync(1, SettingsViewModel.BackupHistoryPageSize, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateOverview());

        using var vm = CreateViewModel();
        await vm.EnsureLoadedAsync();

        Assert.Equal("06/12/2026 · 08:23 a. m.", Plain(vm.BackupLastRunDisplay));
        Assert.Equal("05/12/2026 · 05:00 a. m.", Plain(vm.BackupLastVerifyDisplay));
        Assert.Equal("06/12/2026 · 11:30 p. m.", Plain(vm.BackupNextRunDisplay));
        Assert.Equal("5 copias · 1,4 MB", vm.BackupStorageSummary);
        Assert.Equal("Historial de 90 días", vm.BackupStorageDetail);
        Assert.Equal("● Protegido", vm.BackupHealthStatusText);
        Assert.Equal(
            "Programación: Cada 24 horas a las 11:30 p. m. · Verificación los domingos · Conserva 90 días",
            Plain(vm.BackupScheduleSummary));
        Assert.False(vm.IsBackupAdvancedExpanded);
        Assert.Contains(@"C:\ProgramData\CommandCenterPOS\Backups", vm.BackupFolderTooltip);

        var row = Assert.Single(vm.BackupHistory);
        Assert.Equal("06/12/2026 · 08:23 a. m.", Plain(row.LocalDateDisplay));
        Assert.Equal("Automática", row.TypeDisplay);
        Assert.Equal("Completada", row.StatusDisplay);
        Assert.Equal("285 KB · 1,2 s", row.DetailDisplay);
        Assert.True(row.CanDownload);
    }

    [Fact]
    public async Task ChangingTimeZone_ReRendersCachedHistoryWithoutRefetching()
    {
        _backupService
            .Setup(service => service.GetOverviewAsync(1, SettingsViewModel.BackupHistoryPageSize, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateOverview());

        using var vm = CreateViewModel();
        await vm.EnsureLoadedAsync();

        vm.SelectedTimeZone = TimeZoneInfo.Utc;

        Assert.Equal("06/12/2026 · 12:23 p. m.", Plain(vm.BackupLastRunDisplay));
        Assert.Equal("06/12/2026 · 12:23 p. m.", Plain(Assert.Single(vm.BackupHistory).LocalDateDisplay));
        _backupService.Verify(
            service => service.GetOverviewAsync(1, SettingsViewModel.BackupHistoryPageSize, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task BackupHistory_UsesTheStandardPagerAndNavigatesBetweenPages()
    {
        _backupService
            .Setup(service => service.GetOverviewAsync(1, SettingsViewModel.BackupHistoryPageSize, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateOverview(page: 1, totalHistoryCount: 60));
        _backupService
            .Setup(service => service.GetOverviewAsync(2, SettingsViewModel.BackupHistoryPageSize, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateOverview(page: 2, totalHistoryCount: 60));

        using var vm = CreateViewModel();
        await vm.EnsureLoadedAsync();

        Assert.Equal("Página 1 de 3 (60 registros)", vm.BackupHistoryPageSummary);
        Assert.False(vm.CanGoToBackupPreviousPage);
        Assert.True(vm.CanGoToBackupNextPage);
        Assert.Contains(vm.BackupHistoryPageNumbers, item => item.IsActive && item.PageNumber == 1);

        await vm.BackupHistoryNextPageCommand.ExecuteAsync(null);

        _backupService.Verify(
            service => service.GetOverviewAsync(2, SettingsViewModel.BackupHistoryPageSize, It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Equal("Página 2 de 3 (60 registros)", vm.BackupHistoryPageSummary);
        Assert.True(vm.CanGoToBackupPreviousPage);
        Assert.True(vm.CanGoToBackupLastPage);
        Assert.Contains(vm.BackupHistoryPageNumbers, item => item.IsActive && item.PageNumber == 2);
    }

    [Fact]
    public async Task SavingManualPriceRoles_ShowsTheSameSavedPillAsTheTimeZoneCard()
    {
        _settingsService
            .Setup(service => service.SetManualPriceOverridePolicyAsync(It.IsAny<IReadOnlyList<string>>()))
            .ReturnsAsync(new ManualPriceOverridePolicyDto { AllowedRoles = new List<string> { "Admin" } });

        using var vm = CreateViewModel();
        await vm.SaveManualPriceOverridePolicyCommand.ExecuteAsync(null);

        Assert.Equal("✓ Guardado", vm.ManualPricePolicyStatus);
    }

    [Fact]
    public async Task RunManualBackupAndVerify_When503Throws_SetsErrorAndRefreshesHistory()
    {
        _backupService
            .Setup(service => service.GetOverviewAsync(1, SettingsViewModel.BackupHistoryPageSize, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateOverview());
        _backupService
            .Setup(service => service.RunManualBackupAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("El respaldo falló por falta de espacio."));
        _backupService
            .Setup(service => service.VerifyLatestBackupAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("La prueba de restauración falló."));

        using var vm = CreateViewModel();

        await vm.RunManualBackupCommand.ExecuteAsync(null);
        Assert.Equal("El respaldo falló por falta de espacio.", vm.BackupErrorMessage);
        Assert.Equal(string.Empty, vm.BackupFeedbackMessage);
        Assert.False(vm.IsBackupBusy);
        Assert.Single(vm.BackupHistory);

        await vm.VerifyLatestBackupCommand.ExecuteAsync(null);
        Assert.Equal("La prueba de restauración falló.", vm.BackupErrorMessage);
        Assert.Equal(string.Empty, vm.BackupFeedbackMessage);
        Assert.False(vm.IsBackupBusy);

        _backupService.Verify(
            service => service.GetOverviewAsync(1, SettingsViewModel.BackupHistoryPageSize, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task RunManualBackup_WhenRefreshAlsoFails_PreservesPrimaryErrorMessage()
    {
        _backupService
            .Setup(service => service.RunManualBackupAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Error primario del respaldo."));
        _backupService
            .Setup(service => service.GetOverviewAsync(1, SettingsViewModel.BackupHistoryPageSize, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Error secundario al refrescar."));

        using var vm = CreateViewModel();
        await vm.RunManualBackupCommand.ExecuteAsync(null);

        Assert.Equal("Error primario del respaldo.", vm.BackupErrorMessage);
        Assert.False(vm.IsBackupBusy);
    }
}

