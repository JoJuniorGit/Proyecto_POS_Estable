using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Services;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sales.Module.Data;
using Sales.Module.Services;

namespace Backend.API.Jobs;

/// <summary>
/// 8.150-T6 (spec S5 / design D6): barrido periodico de solicitudes de autorizacion vencidas.
/// Cada tick delega en <see cref="IAuthorizationCoordinator"/> (expira en lote las Pending vencidas
/// y las Approved abandonadas sin consumir dentro del TTL del token, audita y hace push de
/// AuthorizationExpired). Es un notificador, nunca el unico enforcement: la expiracion perezosa de
/// los caminos resolve/consume sigue vigente, y un tick fallido solo se registra.
/// </summary>
public class AuthorizationExpiryJob : BackgroundService
{
    private const int DefaultSweepSeconds = 5;
    private const int DefaultStartupDelaySeconds = 5;
    internal const int DefaultAuthorizationRetentionDays = 60;
    internal const int DefaultBackupLogRetentionDays = 180;
    private const int PurgeBatchSize = 1000;
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AuthorizationExpiryJob> _logger;
    private readonly TimeSpan _sweepInterval;
    private readonly TimeSpan _startupDelay;
    private readonly TimeSpan _authorizationRetention;
    private readonly TimeSpan _backupLogRetention;
    private DateTime _lastPurgeUtc = DateTime.MinValue;

    public AuthorizationExpiryJob(
        IServiceScopeFactory scopeFactory,
        ILogger<AuthorizationExpiryJob> logger,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(configuration);

        _scopeFactory = scopeFactory;
        _logger = logger;

        // 8.150-T6: un valor no positivo se descarta y se conserva el default para no
        // transformar la configuracion en un bucle sin espera.
        var configuredSeconds = configuration.GetValue<int?>("Authorization:ExpirySweepSeconds") ?? DefaultSweepSeconds;
        _sweepInterval = TimeSpan.FromSeconds(configuredSeconds > 0 ? configuredSeconds : DefaultSweepSeconds);

        var configuredStartupDelay = configuration.GetValue<int?>("Authorization:StartupDelaySeconds") ?? DefaultStartupDelaySeconds;
        _startupDelay = TimeSpan.FromSeconds(configuredStartupDelay >= 0 ? configuredStartupDelay : DefaultStartupDelaySeconds);

        var configuredAuthRetentionDays = configuration.GetValue<int?>("Authorization:RetentionDays") ?? DefaultAuthorizationRetentionDays;
        _authorizationRetention = TimeSpan.FromDays(configuredAuthRetentionDays > 0 ? configuredAuthRetentionDays : DefaultAuthorizationRetentionDays);

        var configuredBackupRetentionDays = configuration.GetValue<int?>("Backup:LogRetentionDays") ?? DefaultBackupLogRetentionDays;
        _backupLogRetention = TimeSpan.FromDays(configuredBackupRetentionDays > 0 ? configuredBackupRetentionDays : DefaultBackupLogRetentionDays);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Backend.API.Startup.StartupReadiness.WaitUntilReadyAsync(stoppingToken);
        _logger.LogInformation("[AUTHORIZATION_EXPIRY] Servicio de barrido de autorizaciones vencidas iniciado con intervalo de {Interval}.", _sweepInterval);

        // La expiracion perezosa de resolve/consume sigue vigente; este primer barrido puede
        // esperar a que Kestrel quede listo sin cambiar la semantica de seguridad.
        try
        {
            await Task.Delay(_startupDelay, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var coordinator = scope.ServiceProvider.GetRequiredService<IAuthorizationCoordinator>();
                var expiredCount = await coordinator.ExpireStaleAsync(stoppingToken).ConfigureAwait(false);

                if (expiredCount > 0)
                {
                    _logger.LogInformation("[AUTHORIZATION_EXPIRY] Se expiraron {Count} solicitudes vencidas.", expiredCount);
                }

                if (DateTime.UtcNow - _lastPurgeUtc >= PurgeInterval)
                {
                    await RunRetentionPurgeAsync(scope.ServiceProvider, stoppingToken).ConfigureAwait(false);
                    _lastPurgeUtc = DateTime.UtcNow;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[AUTHORIZATION_EXPIRY] Error no controlado durante el barrido de autorizaciones vencidas: {Message}", ex.Message);
            }

            try
            {
                await Task.Delay(_sweepInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        _logger.LogInformation("[AUTHORIZATION_EXPIRY] Servicio de barrido de autorizaciones vencidas finalizado.");
    }

    internal async Task RunRetentionPurgeAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var nowUtc = DateTime.UtcNow;
        var salesDb = services.GetService<SalesDbContext>();
        if (salesDb != null)
        {
            var authCutoff = nowUtc - _authorizationRetention;
            int purgedRequests = await AuthorizationService.PurgeResolvedOlderThanAsync(
                salesDb,
                authCutoff,
                PurgeBatchSize,
                cancellationToken).ConfigureAwait(false);

            if (purgedRequests > 0)
            {
                _logger.LogInformation("[AUTHORIZATION_EXPIRY] Poda completada: {Count} AuthorizationRequests anteriores a {Cutoff:O}.", purgedRequests, authCutoff);
            }
        }

        var inventoryDb = services.GetService<InventoryDbContext>();
        if (inventoryDb != null)
        {
            var backupCutoff = nowUtc - _backupLogRetention;
            int purgedLogs = await PurgeBackupLogsOlderThanAsync(
                inventoryDb,
                backupCutoff,
                PurgeBatchSize,
                cancellationToken).ConfigureAwait(false);

            if (purgedLogs > 0)
            {
                _logger.LogInformation("[AUTHORIZATION_EXPIRY] Poda completada: {Count} BackupExecutionLogs anteriores a {Cutoff:O}.", purgedLogs, backupCutoff);
            }
        }
    }

    public static async Task<int> PurgeBackupLogsOlderThanAsync(
        InventoryDbContext db,
        DateTime cutoffUtc,
        int batchSize = PurgeBatchSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        int effectiveBatchSize = Math.Clamp(batchSize <= 0 ? PurgeBatchSize : batchSize, 1, 5000);
        int totalPurged = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            int deleted;
            if (db.Database.IsNpgsql())
            {
                deleted = await db.Database.ExecuteSqlRawAsync(
                    "DELETE FROM \"BackupExecutionLogs\" WHERE \"Id\" IN (" +
                    "SELECT \"Id\" FROM \"BackupExecutionLogs\" " +
                    "WHERE \"StartedAtUtc\" < {0} " +
                    "ORDER BY \"StartedAtUtc\", \"Id\" " +
                    "LIMIT {1} FOR UPDATE SKIP LOCKED);",
                    new object[] { cutoffUtc, effectiveBatchSize },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var ids = await db.BackupExecutionLogs
                    .AsNoTracking()
                    .Where(l => l.StartedAtUtc < cutoffUtc)
                    .OrderBy(l => l.StartedAtUtc)
                    .ThenBy(l => l.Id)
                    .Take(effectiveBatchSize)
                    .Select(l => l.Id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (ids.Count == 0)
                {
                    break;
                }

                var rows = await db.BackupExecutionLogs
                    .Where(l => ids.Contains(l.Id))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                db.BackupExecutionLogs.RemoveRange(rows);
                deleted = await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            if (deleted == 0)
            {
                break;
            }

            totalPurged += deleted;
            if (deleted < effectiveBatchSize)
            {
                break;
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        return totalPurged;
    }
}
