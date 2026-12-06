using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Jobs;

/// <summary>
/// A background hosted service that periodically deletes or archives old StockMovement records to prevent database bloating.
/// </summary>
public class StockMovementArchiverJob : BackgroundService
{
    private const int BatchSize = 1000;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<StockMovementArchiverJob> _logger;

    private readonly TimeSpan _period;
    private readonly TimeSpan _retentionPeriod;

    public StockMovementArchiverJob(
        IServiceScopeFactory scopeFactory,
        ILogger<StockMovementArchiverJob> logger,
        Microsoft.Extensions.Configuration.IConfiguration? configuration = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;

        int intervalHours = configuration != null && int.TryParse(configuration["Archiver:IntervalHours"], out var hours) && hours > 0
            ? hours
            : 24;
        _period = TimeSpan.FromHours(intervalHours);

        int retentionDays = configuration != null && int.TryParse(configuration["Archiver:RetentionDays"], out var days) && days > 0
            ? days
            : 365;
        _retentionPeriod = TimeSpan.FromDays(retentionDays);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Backend.API.Startup.StartupReadiness.WaitUntilReadyAsync(stoppingToken);

        // Lote 12 (S9): primera ejecución inmediata al arrancar; el timer de 24 h recién
        // empieza a contar después. Antes, la primera purga podía tardar un día completo.
        try
        {
            await ArchiveOldRecordsAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while cleaning up old StockMovement records.");
        }

        using var timer = new PeriodicTimer(_period);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ArchiveOldRecordsAsync(stoppingToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "An error occurred while cleaning up old StockMovement records.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Graceful shutdown
        }
    }

    internal async Task ArchiveOldRecordsAsync(CancellationToken stoppingToken)
    {
        var cutoffDate = DateTime.UtcNow.Subtract(_retentionPeriod);
        _logger.LogInformation("Starting StockMovement maintenance. Archiving records older than {CutoffDate}", cutoffDate);

        int totalArchived = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            int archived = await ArchiveBatchAsync(cutoffDate, stoppingToken);
            if (archived == 0)
            {
                break;
            }

            totalArchived += archived;
            await Task.Delay(100, stoppingToken);
        }

        if (totalArchived > 0)
        {
            _logger.LogInformation("StockMovement maintenance completed. Archived and removed {TotalArchived} old records.", totalArchived);
            Core.Logging.AppLogger.LogSecurityAudit($"[STOCK_MOVEMENT_ARCHIVE] Se archivaron y purgaron {totalArchived} movimientos de stock anteriores a {cutoffDate:O}.");
        }
    }

    /// <summary>
    /// Claims and archives one batch. On PostgreSQL the rows are locked with
    /// <c>FOR UPDATE SKIP LOCKED</c> inside the transaction, so two backend instances can run
    /// this job concurrently without inserting duplicate archive rows.
    /// </summary>
    internal async Task<int> ArchiveBatchAsync(DateTime cutoffDate, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        int archived = 0;

        await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            context.ChangeTracker.Clear();

            await using var transaction = context.Database.IsRelational()
                ? await context.Database.BeginTransactionAsync(cancellationToken)
                : null;

            try
            {
                List<Core.Entities.StockMovement> batch;
                if (context.Database.IsNpgsql())
                {
                    // 8.16-H02: the manual transaction lives inside the execution strategy. The
                    // row claim makes two concurrent archivers partition the same batch instead
                    // of both copying it to StockMovements_Archive.
                    batch = await context.StockMovements
                        .FromSqlRaw(
                            "SELECT * FROM \"StockMovements\" WHERE \"MovementDate\" < {0} ORDER BY \"MovementDate\" LIMIT {1} FOR UPDATE SKIP LOCKED",
                            cutoffDate,
                            BatchSize)
                        .AsNoTracking()
                        .ToListAsync(cancellationToken);
                }
                else
                {
                    batch = await context.StockMovements
                        .AsNoTracking()
                        .Where(m => m.MovementDate < cutoffDate)
                        .OrderBy(m => m.MovementDate)
                        .Take(BatchSize)
                        .ToListAsync(cancellationToken);
                }

                if (batch.Count == 0)
                {
                    if (transaction != null)
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                    }
                    return;
                }

                var archiveEntries = batch
                    .Select(movement =>
                    {
                        // Lote 12 (S9): el archivo conserva CreatedAt/UpdatedAt del movimiento original
                        // (auditoría del Kardex unificado activa + archivo).
                        var archive = Core.Entities.StockMovementArchive.FromStockMovement(movement);
                        archive.CreatedAt = movement.CreatedAt;
                        archive.UpdatedAt = movement.UpdatedAt;
                        return archive;
                    })
                    .ToList();

                context.StockMovements_Archive.AddRange(archiveEntries);
                await context.SaveChangesAsync(cancellationToken);

                var batchIds = batch.Select(m => m.Id).ToList();
                if (context.Database.IsRelational())
                {
                    await context.StockMovements
                        .Where(m => batchIds.Contains(m.Id))
                        .ExecuteDeleteAsync(cancellationToken);
                }
                else
                {
                    var entitiesToDelete = await context.StockMovements
                        .Where(m => batchIds.Contains(m.Id))
                        .ToListAsync(cancellationToken);
                    context.StockMovements.RemoveRange(entitiesToDelete);
                    await context.SaveChangesAsync(cancellationToken);
                }

                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                archived = batch.Count;
            }
            catch
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                throw;
            }
        });

        return archived;
    }
}
