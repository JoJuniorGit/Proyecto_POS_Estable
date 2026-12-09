using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.DTOs;
using Backend.API.Metrics;
using Backend.API.Services.Backup;
using Core.Constants;
using Core.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// /api/health/details debe inspeccionar la carpeta de respaldos que usa el respaldo real:
/// primero el ajuste persistido Backup.Directory y, si no existe, BackupOptions de configuración.
/// </summary>
public class HealthControllerBackupDirectoryTests
{
    [Fact]
    public async Task GetDetailsAsync_PrefersPersistedBackupDirectorySetting()
    {
        var (settingsDir, settingsDumpUtc) = CreateBackupDirectory();
        var (configDir, _) = CreateBackupDirectory();
        try
        {
            var settings = new Mock<ISystemSettingsService>();
            settings.Setup(s => s.GetSettingAsync(SettingKeys.Backup.Directory))
                .ReturnsAsync(settingsDir);

            var (dto, _) = await GetDetailsAsync(settings.Object, configDir);

            Assert.Equal(settingsDumpUtc, dto.LastBackupUtc);
            Assert.True(dto.LastBackupFresh);
        }
        finally
        {
            TryDelete(settingsDir);
            TryDelete(configDir);
        }
    }

    [Fact]
    public async Task GetDetailsAsync_FallsBackToBackupOptionsDirectory_WhenSettingIsMissing()
    {
        var (configDir, configDumpUtc) = CreateBackupDirectory();
        try
        {
            var settings = new Mock<ISystemSettingsService>();
            settings.Setup(s => s.GetSettingAsync(SettingKeys.Backup.Directory))
                .ReturnsAsync((string?)null);

            var (dto, _) = await GetDetailsAsync(settings.Object, configDir);

            Assert.Equal(configDumpUtc, dto.LastBackupUtc);
            Assert.True(dto.LastBackupFresh);
        }
        finally
        {
            TryDelete(configDir);
        }
    }

    [Fact]
    public async Task GetDetailsAsync_WarnsWhenBackupDirectorySharesThePostgresVolume()
    {
        var (settingsDir, _) = CreateBackupDirectory();
        try
        {
            var settings = new Mock<ISystemSettingsService>();
            settings.Setup(s => s.GetSettingAsync(SettingKeys.Backup.Directory))
                .ReturnsAsync(settingsDir);

            string? root = Path.GetPathRoot(settingsDir);
            Assert.NotNull(root);

            var (dto, _) = await GetDetailsAsync(
                settings.Object,
                settingsDir,
                postgresDataDirectory: Path.Combine(root!, "pgdata"));

            Assert.True(dto.BackupOnSameVolume);
            Assert.False(string.IsNullOrWhiteSpace(dto.BackupStorageWarning));
        }
        finally
        {
            TryDelete(settingsDir);
        }
    }

    [Fact]
    public async Task GetDetailsAsync_DoesNotWarnForAnotherVolumeOrUnc()
    {
        var (settingsDir, _) = CreateBackupDirectory();
        try
        {
            var settings = new Mock<ISystemSettingsService>();
            settings.Setup(s => s.GetSettingAsync(SettingKeys.Backup.Directory))
                .ReturnsAsync(settingsDir);

            if (OperatingSystem.IsWindows())
            {
                string tempRoot = Path.GetPathRoot(settingsDir)!;
                string otherRoot = string.Equals(tempRoot, @"C:\", StringComparison.OrdinalIgnoreCase)
                    ? @"D:\"
                    : @"C:\";
                var (dto, _) = await GetDetailsAsync(
                    settings.Object,
                    settingsDir,
                    postgresDataDirectory: Path.Combine(otherRoot, "PostgreSQL", "data"));
                Assert.False(dto.BackupOnSameVolume);
                Assert.Null(dto.BackupStorageWarning);
            }

            BackupStorageAssessment unc = BackupStorageAdvisor.Assess(@"\\server\share\backups", @"\\server\share\pgdata");
            Assert.False(unc.BackupOnSameVolume);
            Assert.Null(unc.Warning);
        }
        finally
        {
            TryDelete(settingsDir);
        }
    }

    private static async Task<(HealthDetailsDto Dto, string ContentRoot)> GetDetailsAsync(
        ISystemSettingsService settings,
        string configuredBackupDirectory,
        string? postgresDataDirectory = null)
    {
        var salesProbe = new Mock<ISalesHealthProbe>();
        salesProbe.Setup(p => p.GetMigrationStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((5, 0));

        var inventoryProbe = new Mock<IInventoryHealthProbe>();
        inventoryProbe.Setup(p => p.GetTodayRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)40m);
        inventoryProbe.Setup(p => p.GetLatestRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)40m);

        var values = new Dictionary<string, string?>
        {
            [BackupOptions.SectionName + ":Directory"] = configuredBackupDirectory
        };
        if (!string.IsNullOrWhiteSpace(postgresDataDirectory))
        {
            values[BackupStorageAdvisor.PostgresDataDirectorySetting] = postgresDataDirectory;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

        string contentRoot = AppContext.BaseDirectory;
        var environment = new Mock<IWebHostEnvironment>();
        environment.SetupGet(e => e.ContentRootPath).Returns(contentRoot);

        var controller = new HealthController(
            salesProbe.Object,
            inventoryProbe.Object,
            configuration,
            environment.Object,
            new RequestMetricsRegistry(),
            settings);

        var result = await controller.GetDetailsAsync();
        var ok = Assert.IsType<OkObjectResult>(result);
        return (Assert.IsType<HealthDetailsDto>(ok.Value), contentRoot);
    }

    private static (string Directory, DateTime DumpUtc) CreateBackupDirectory()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "health_backup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        string dump = Path.Combine(directory, "commandcenter_test.dump");
        File.WriteAllText(dump, "dump");
        File.SetLastWriteTimeUtc(dump, DateTime.UtcNow.AddMinutes(-5));
        return (directory, File.GetLastWriteTimeUtc(dump));
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // Limpieza best-effort del directorio temporal.
        }
    }
}
