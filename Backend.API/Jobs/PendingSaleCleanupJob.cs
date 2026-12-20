using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sales.Module.Data;
using Sales.Module.Entities;

namespace Backend.API.Jobs;

/// <summary>
/// Tarea programada en segundo plano para purgar ventas <see cref="SaleStatus.Pending"/>
/// huérfanas y antiguas (por defecto &gt; 7 días) en lotes de 1.000 filas con pausas de 100 ms.
/// Solo elimina ventas sin pagos ni referencias hijas protegidas; en PostgreSQL adquiere
/// <c>pg_advisory_xact_lock(2, saleId)</c> (mismo keyspace que <c>CancelSaleAsync</c>) y
/// revalida estado e hijos dentro de la transacción del lote.
/// </summary>
public class PendingSaleCleanupJob : BackgroundService
{
    private const int BatchSize = 1000;
    private const int BatchDelayMs = 100;
    private const int SaleAdvisoryLockKeyspace = 2;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PendingSaleCleanupJob> _logger;
    private readonly TimeSpan _interval = TimeSpan.FromHours(1);
    private readonly TimeSpan _ttl;

    public PendingSaleCleanupJob(
        IServiceScopeFactory scopeFactory,
        ILogger<PendingSaleCleanupJob> logger,
        IConfiguration? configuration = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;

        double ttlDays = configuration?.GetValue<double?>("PendingSales:TtlDays") ?? 7.0;
        _ttl = ttlDays > 0 ? TimeSpan.FromDays(ttlDays) : TimeSpan.FromDays(7);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Backend.API.Startup.StartupReadiness.WaitUntilReadyAsync(stoppingToken);
        _logger.LogInformation("[PENDING_SALE_CLEANUP] Servicio de purga programada iniciado con intervalo de {Interval} y TTL de {Ttl}.", _interval, _ttl);

        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunCleanupCycleAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[PENDING_SALE_CLEANUP] Error no controlado durante el ciclo de purga de ventas pendientes.");
            }

            try
            {
                await Task.Delay(_interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        _logger.LogInformation("[PENDING_SALE_CLEANUP] Servicio de purga programada finalizado.");
    }

    public async Task<int> RunCleanupCycleAsync(CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<SalesDbContext>();

        if (!dbContext.Database.IsRelational())
        {
            return 0;
        }

        using var cycleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cycleCts.CancelAfter(TimeSpan.FromMinutes(2));

        int totalPurged = 0;
        DateTime? oldestPurged = null;
        var skippedIds = new HashSet<int>();

        try
        {
            var cutoffUtc = DateTime.UtcNow - _ttl;

            while (!cycleCts.Token.IsCancellationRequested)
            {
                var candidateIds = await dbContext.Sales
                    .AsNoTracking()
                    .Where(s => s.Status == SaleStatus.Pending
                        && s.Date < cutoffUtc
                        && !skippedIds.Contains(s.Id)
                        && !dbContext.SalePayments.Any(p => p.SaleId == s.Id)
                        && !dbContext.CashTransactions.Any(t => t.SaleId == s.Id)
                        && !dbContext.Receivables.Any(r => r.SaleId == s.Id)
                        && !dbContext.CreditReturns.Any(cr => cr.SaleId == s.Id)
                        && !dbContext.CustomerCreditMovements.Any(m => m.RelatedSaleId == s.Id)
                        && !dbContext.SaleDeliveries.Any(d => d.SaleId == s.Id)
                        && !dbContext.SalesReturns.Any(sr => sr.OriginalOrderId == s.Id || sr.ExchangeOrderId == s.Id)
                        && !dbContext.AuthorizationRequests.Any(a => a.SaleId == s.Id && a.Status == AuthorizationStatus.Pending))
                    .OrderBy(s => s.Date)
                    .ThenBy(s => s.Id)
                    .Take(BatchSize)
                    .Select(s => s.Id)
                    .ToListAsync(cycleCts.Token)
                    .ConfigureAwait(false);

                if (candidateIds.Count == 0)
                {
                    break;
                }

                var batchResult = await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
                {
                    dbContext.ChangeTracker.Clear();

                    await using var txn = await dbContext.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

                    // Orden ascendente de saleId para evitar interbloqueos entre instancias concurrentes.
                    if (dbContext.Database.IsNpgsql())
                    {
                        foreach (var saleId in candidateIds.OrderBy(id => id))
                        {
                            await dbContext.Database.ExecuteSqlRawAsync(
                                "SELECT pg_advisory_xact_lock({0}, {1})",
                                new object[] { SaleAdvisoryLockKeyspace, saleId },
                                ct).ConfigureAwait(false);
                        }
                    }

                    var sales = await dbContext.Sales
                        .Where(s => candidateIds.Contains(s.Id) && s.Status == SaleStatus.Pending && s.Date < cutoffUtc)
                        .ToListAsync(ct)
                        .ConfigureAwait(false);

                    var blockedIds = await GetProtectedSaleIdsAsync(dbContext, candidateIds, ct).ConfigureAwait(false);

                    var deletable = sales.Where(s => !blockedIds.Contains(s.Id)).ToList();
                    var deletableIdSet = deletable.Select(s => s.Id).ToHashSet();
                    var newlySkipped = candidateIds.Where(id => !deletableIdSet.Contains(id)).ToList();

                    DateTime? batchOldest = deletable.Count > 0 ? deletable.Min(s => (DateTime?)s.Date) : null;

                    if (deletable.Count > 0)
                    {
                        dbContext.Sales.RemoveRange(deletable);
                        await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
                    }

                    await txn.CommitAsync(ct).ConfigureAwait(false);
                    return (Deleted: deletable.Count, Skipped: newlySkipped, Oldest: batchOldest);
                }, cycleCts.Token).ConfigureAwait(false);

                foreach (var skippedId in batchResult.Skipped)
                {
                    skippedIds.Add(skippedId);
                }

                if (batchResult.Deleted > 0)
                {
                    totalPurged += batchResult.Deleted;
                    if (!oldestPurged.HasValue || (batchResult.Oldest.HasValue && batchResult.Oldest.Value < oldestPurged.Value))
                    {
                        oldestPurged = batchResult.Oldest;
                    }
                }

                if (candidateIds.Count < BatchSize)
                {
                    break;
                }

                await Task.Delay(BatchDelayMs, cycleCts.Token).ConfigureAwait(false);
            }

            if (totalPurged > 0)
            {
                _logger.LogInformation("[PENDING_SALE_CLEANUP] Purga completada. Total ventas eliminadas: {TotalPurged}. Omitidas tras revalidación: {SkippedCount}. Venta más antigua: {OldestPurged:O}.", totalPurged, skippedIds.Count, oldestPurged);
                Core.Logging.AppLogger.LogSecurityAudit($"[PENDING_SALE_PURGE] Se purgaron {totalPurged} ventas Pending expiradas sin hijos protegidos. Fecha más antigua: {oldestPurged:O}.");
            }
            else if (skippedIds.Count > 0)
            {
                _logger.LogInformation("[PENDING_SALE_CLEANUP] Ciclo completado sin eliminaciones. Omitidas tras revalidación: {SkippedCount}.", skippedIds.Count);
            }
        }
        catch (OperationCanceledException) when (cycleCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("[PENDING_SALE_CLEANUP] Ciclo de purga alcanzó el timeout defensivo de 2 minutos. Total purgado en esta iteración: {TotalPurged}.", totalPurged);
        }

        return totalPurged;
    }

    private static async Task<HashSet<int>> GetProtectedSaleIdsAsync(
        SalesDbContext dbContext,
        List<int> candidateIds,
        CancellationToken ct)
    {
        var blocked = new HashSet<int>();

        void AddRange(IEnumerable<int> ids)
        {
            foreach (var id in ids)
            {
                blocked.Add(id);
            }
        }

        AddRange(await dbContext.SalePayments.AsNoTracking()
            .Where(p => candidateIds.Contains(p.SaleId))
            .Select(p => p.SaleId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false));

        AddRange(await dbContext.CashTransactions.AsNoTracking()
            .Where(t => t.SaleId.HasValue && candidateIds.Contains(t.SaleId.Value))
            .Select(t => t.SaleId!.Value)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false));

        AddRange(await dbContext.Receivables.AsNoTracking()
            .Where(r => candidateIds.Contains(r.SaleId))
            .Select(r => r.SaleId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false));

        AddRange(await dbContext.CreditReturns.AsNoTracking()
            .Where(cr => candidateIds.Contains(cr.SaleId))
            .Select(cr => cr.SaleId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false));

        AddRange(await dbContext.CustomerCreditMovements.AsNoTracking()
            .Where(m => m.RelatedSaleId.HasValue && candidateIds.Contains(m.RelatedSaleId.Value))
            .Select(m => m.RelatedSaleId!.Value)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false));

        AddRange(await dbContext.SaleDeliveries.AsNoTracking()
            .Where(d => candidateIds.Contains(d.SaleId))
            .Select(d => d.SaleId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false));

        var returnLinks = await dbContext.SalesReturns.AsNoTracking()
            .Where(sr => candidateIds.Contains(sr.OriginalOrderId)
                || (sr.ExchangeOrderId.HasValue && candidateIds.Contains(sr.ExchangeOrderId.Value)))
            .Select(sr => new { sr.OriginalOrderId, sr.ExchangeOrderId })
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var link in returnLinks)
        {
            if (candidateIds.Contains(link.OriginalOrderId))
            {
                blocked.Add(link.OriginalOrderId);
            }
            if (link.ExchangeOrderId.HasValue && candidateIds.Contains(link.ExchangeOrderId.Value))
            {
                blocked.Add(link.ExchangeOrderId.Value);
            }
        }

        AddRange(await dbContext.AuthorizationRequests.AsNoTracking()
            .Where(a => a.SaleId.HasValue
                && candidateIds.Contains(a.SaleId.Value)
                && a.Status == AuthorizationStatus.Pending)
            .Select(a => a.SaleId!.Value)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false));

        return blocked;
    }
}
