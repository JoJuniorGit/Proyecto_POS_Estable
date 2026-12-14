using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Backend.API.DTOs;
using Backend.API.Services;
using Backend.API.Services.Backup;
using Core.Constants;
using Core.Interfaces;

namespace Backend.API.Controllers;

[ApiController]
public class HealthController : ControllerBase
{
    private readonly ISalesHealthProbe _salesHealthProbe;
    private readonly IInventoryHealthProbe _inventoryHealthProbe;
    private readonly IConfiguration _configuration;
    private readonly IWebHostEnvironment _environment;
    private readonly Backend.API.Metrics.RequestMetricsRegistry _requestMetrics;
    private readonly ISystemSettingsService? _settingsService;
    private readonly TlsCertificateInfo? _tlsCertificateInfo;
    private readonly IHealthProbeCache? _probeCache;
    private readonly Func<bool> _isStartupReady;
    private readonly IBcvSyncStatusTracker? _bcvSyncStatusTracker;

    public HealthController(
        ISalesHealthProbe salesHealthProbe,
        IInventoryHealthProbe inventoryHealthProbe,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        Backend.API.Metrics.RequestMetricsRegistry requestMetrics,
        ISystemSettingsService? settingsService = null,
        TlsCertificateInfo? tlsCertificateInfo = null,
        IHealthProbeCache? probeCache = null,
        Func<bool>? isStartupReady = null,
        IBcvSyncStatusTracker? bcvSyncStatusTracker = null)
    {
        _salesHealthProbe = salesHealthProbe;
        _inventoryHealthProbe = inventoryHealthProbe;
        _configuration = configuration;
        _environment = environment;
        _requestMetrics = requestMetrics;
        _settingsService = settingsService;
        _tlsCertificateInfo = tlsCertificateInfo;
        _probeCache = probeCache;
        _isStartupReady = isStartupReady ?? (() => Backend.API.Startup.StartupReadiness.IsReady);
        _bcvSyncStatusTracker = bcvSyncStatusTracker;
    }

    [AllowAnonymous]
    [HttpGet("health")]
    [HttpGet("api/health")]
    public async Task<IActionResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        if (!_isStartupReady())
        {
            return StatusCode((int)HttpStatusCode.ServiceUnavailable, new HealthStatusDto
            {
                Status = "Starting",
                Service = "Proyecto_POS_Server",
                Database = "Initializing",
                Message = "La base de datos se está inicializando. Reintente en unos segundos.",
                Timestamp = DateTime.UtcNow.ToString("o")
            });
        }

        if (_probeCache?.IsHealthyCached() == true)
        {
            return CreateHealthyResult();
        }

        try
        {
            bool canConnect = await _salesHealthProbe.CanConnectAsync(cancellationToken);
            if (canConnect)
            {
                _probeCache?.RecordHealthy();
                return CreateHealthyResult();
            }

            _probeCache?.Invalidate();
            return StatusCode((int)HttpStatusCode.ServiceUnavailable, new HealthStatusDto
            {
                Status = "Unhealthy",
                Service = "Proyecto_POS_Server",
                Database = "Disconnected",
                Message = "La conexión con la base de datos PostgreSQL no está disponible.",
                Timestamp = DateTime.UtcNow.ToString("o")
            });
        }
        catch (Exception ex)
        {
            _probeCache?.Invalidate();
            Core.Logging.AppLogger.LogStart($"[HEALTH_CHECK_ERROR] Error al verificar la salud de la base de datos: {ex.Message}");
            return StatusCode((int)HttpStatusCode.ServiceUnavailable, new HealthStatusDto
            {
                Status = "Unhealthy",
                Service = "Proyecto_POS_Server",
                Database = "Error",
                Message = "El servicio no se encuentra disponible temporalmente.",
                Timestamp = DateTime.UtcNow.ToString("o")
            });
        }
    }

    // 8.9-L9: el endpoint de salud es anónimo (lo usan el escaneo LAN y el polling
    // de conectividad); por ello NO se expone la versión exacta del servidor.
    private OkObjectResult CreateHealthyResult() => Ok(new HealthStatusDto
    {
        Status = "Healthy",
        Service = "Proyecto_POS_Server",
        Database = "Connected",
        Timestamp = DateTime.UtcNow.ToString("o")
    });

    [HttpGet("api/health/metrics")]
    [Authorize(Roles = "Admin,Manager")]
    public IActionResult GetMetrics()
    {
        var (hits, misses, hitRate) = Core.Metrics.CacheMetrics.GetSnapshot();
        return Ok(new HealthMetricsDto
        {
            CacheHits = hits,
            CacheMisses = misses,
            HitRatePercentage = Math.Round(hitRate, 2),
            Timestamp = DateTime.UtcNow.ToString("o")
        });
    }

    [HttpGet("api/health/requests")]
    [Authorize(Roles = "Admin,Manager")]
    public IActionResult GetRequestMetrics()
    {
        return Ok(new HealthRequestMetricsDto
        {
            Endpoints = _requestMetrics.GetSnapshot(),
            Timestamp = DateTime.UtcNow.ToString("o")
        });
    }

    [HttpGet("api/health/details")]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> GetDetailsAsync(CancellationToken cancellationToken = default)
    {
        var (migrationsApplied, pendingMigrations) = await _salesHealthProbe.GetMigrationStatusAsync(cancellationToken);
        decimal? bcvToday = await _inventoryHealthProbe.GetTodayRateAsync(cancellationToken);
        decimal? bcvLatest = await _inventoryHealthProbe.GetLatestRateAsync(cancellationToken);

        var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
        DateOnly? latestRateDate = _inventoryHealthProbe is Inventory.Module.Services.InventoryHealthProbe concreteProbe
            ? await concreteProbe.GetLatestRateDateAsync(cancellationToken)
            : (bcvToday.HasValue ? today : null);
        int maxAgeDays = _configuration.GetValue<int?>("BcvSettings:MaxRateAgeDays")
            ?? Core.Helpers.ExchangeRateFreshnessPolicy.MaxRateAgeDays;
        int? bcvRateAgeDays = latestRateDate.HasValue
            ? Math.Max(0, today.DayNumber - latestRateDate.Value.DayNumber)
            : null;
        bool bcvRateStale = latestRateDate.HasValue
            && !Core.Helpers.ExchangeRateFreshnessPolicy.IsWithinMaxAge(latestRateDate.Value, today, maxAgeDays);
        var spikeSnapshot = _bcvSyncStatusTracker?.GetSnapshot();

        DateTime? certExpiryUtc = _tlsCertificateInfo?.NotAfterUtc;
        var (lastBackupUtc, lastBackupAgeMinutes, lastBackupFresh, backupDirectory) =
            await ResolveLastBackupAsync(cancellationToken);
        var storageAssessment = BackupStorageAdvisor.Assess(backupDirectory, _configuration);
        var (convStatus, convVersion, convError) = Backend.API.Startup.StartupDiagnostics.GetConvergence();
        var (diskFreeMb, diskTotalMb) = GetDiskSpaceMb();

        return Ok(new HealthDetailsDto
        {
            Status = "Healthy",
            MigrationsApplied = migrationsApplied,
            PendingMigrations = pendingMigrations,
            BcvTodayRate = bcvToday,
            BcvLatestRate = bcvLatest,
            BcvFreshToday = bcvToday.HasValue,
            BcvRateAgeDays = bcvRateAgeDays,
            BcvRateStale = bcvRateStale,
            BcvConsecutiveSpikeRejections = spikeSnapshot?.ConsecutiveSpikeRejections ?? 0,
            LastSpikeRejectedRate = spikeSnapshot?.LastSpikeRejectedRate,
            LastSpikeRejectedAtUtc = spikeSnapshot?.LastSpikeRejectedAtUtc,
            DiskFreeMb = diskFreeMb ?? 0,
            DiskTotalMb = diskTotalMb ?? 0,
            CertExpiryUtc = certExpiryUtc,
            LastBackupUtc = lastBackupUtc,
            LastBackupAgeMinutes = lastBackupAgeMinutes,
            LastBackupFresh = lastBackupFresh,
            BackupOnSameVolume = storageAssessment.BackupOnSameVolume,
            BackupStorageWarning = storageAssessment.Warning,
            ConvergenceStatus = convStatus,
            ConvergenceVersion = convVersion,
            ConvergenceError = convError,
            Timestamp = DateTime.UtcNow.ToString("o")
        });
    }

    /// <summary>
    /// 15B/S7: una sola lectura del disco para el DTO (contrato publico double intacto via null -> 0).
    /// </summary>
    private (long? FreeMb, long? TotalMb) GetDiskSpaceMb()
    {
        try
        {
            var drive = new DriveInfo(_environment.ContentRootPath);
            return (
                (long)Math.Round(drive.AvailableFreeSpace / 1024d / 1024d, 0),
                (long)Math.Round(drive.TotalSize / 1024d / 1024d, 0));
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogStart($"[HealthController] No se pudo obtener el espacio en disco: {ex.Message}");
            return (null, null);
        }
    }

    /// <summary>
    /// Alinea la carpeta inspeccionada con la que usa el respaldo real: primero el ajuste
    /// persistido (<see cref="SettingKeys.Backup.Directory"/>) y, si no existe, el default de
    /// <see cref="BackupOptions"/> de la sección "Backup". Nunca cae a una ruta fija legacy.
    /// </summary>
    private async Task<(DateTime? LastBackupUtc, double? AgeMinutes, bool IsFresh, string Directory)> ResolveLastBackupAsync(
        CancellationToken cancellationToken)
    {
        var defaultOptions = new BackupOptions();
        string fallbackDirectory = defaultOptions.Directory;
        _configuration.GetSection(BackupOptions.SectionName).Bind(defaultOptions);

        string? storedDirectory = null;
        if (_settingsService != null)
        {
            try
            {
                storedDirectory = await _settingsService.GetSettingAsync(SettingKeys.Backup.Directory);
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogStart($"[HealthController] No se pudo leer la carpeta de respaldos configurada: {ex.Message}");
            }
        }

        string directory = !string.IsNullOrWhiteSpace(storedDirectory)
            ? storedDirectory.Trim()
            : (!string.IsNullOrWhiteSpace(defaultOptions.Directory) ? defaultOptions.Directory : fallbackDirectory);

        var result = Backend.API.Metrics.BackupFreshnessEvaluator.Evaluate(
            directory,
            _configuration.GetValue<double?>("Backup:MaxAgeHours"));
        return (result.LastBackupUtc, result.AgeMinutes, result.IsFresh, directory);
    }
}
