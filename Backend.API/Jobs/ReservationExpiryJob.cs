using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Core.Interfaces;
using Inventory.Module.Data;

namespace Backend.API.Jobs;

/// <summary>
/// Tarea programada en segundo plano para expirar automáticamente reservas de inventario
/// que no hayan sido confirmadas antes de su ExpiryDate [8I-CR2].
/// Libera atómicamente el stock reservado devolviéndolo al disponible.
/// </summary>
public class ReservationExpiryJob : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ReservationExpiryJob> _logger;
    private readonly TimeSpan _interval = TimeSpan.FromSeconds(60);

    public ReservationExpiryJob(IServiceScopeFactory scopeFactory, ILogger<ReservationExpiryJob> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Backend.API.Startup.StartupReadiness.WaitUntilReadyAsync(stoppingToken);
        _logger.LogInformation("[RESERVATION_EXPIRY] Servicio de expiración automática de reservas iniciado con intervalo de {Interval}.", _interval);

        // Breve pausa inicial tras el arranque del backend
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunExpiryCycleAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[RESERVATION_EXPIRY] Error no controlado durante el ciclo de expiración de reservas.");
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

        _logger.LogInformation("[RESERVATION_EXPIRY] Servicio de expiración automática de reservas finalizado.");
    }

    /// <summary>
    /// Ejecuta un ciclo de expiración y cancelación de reservas vencidas.
    /// Retorna la cantidad de reservas vencidas liberadas.
    /// </summary>
    public async Task<int> RunExpiryCycleAsync(CancellationToken cancellationToken = default)
    {
        const int pageSize = 100;
        const int maxPagesPerCycle = 200;

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        var inventoryService = scope.ServiceProvider.GetRequiredService<IInventoryService>();

        var now = DateTime.UtcNow;
        int releasedCount = 0;
        DateTime? lastExpiryDate = null;
        int lastId = 0;

        for (int pageIndex = 0; pageIndex < maxPagesPerCycle; pageIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var page = await FetchExpiredPageAsync(
                dbContext,
                now,
                lastExpiryDate,
                lastId,
                pageSize,
                cancellationToken).ConfigureAwait(false);

            if (page.Count == 0)
            {
                break;
            }

            foreach (var reservation in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await inventoryService.CancelReservationAsync(reservation.Id, cancellationToken).ConfigureAwait(false);
                    releasedCount++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[RESERVATION_EXPIRY] Fallo al liberar la reserva expirada #{ReservationId}.", reservation.Id);
                }
            }

            var tail = page[^1];
            if (lastExpiryDate.HasValue &&
                (tail.ExpiryDate < lastExpiryDate.Value ||
                 (tail.ExpiryDate == lastExpiryDate.Value && tail.Id <= lastId)))
            {
                break;
            }

            lastExpiryDate = tail.ExpiryDate;
            lastId = tail.Id;

            if (page.Count < pageSize)
            {
                break;
            }
        }

        if (releasedCount > 0)
        {
            _logger.LogInformation("[RESERVATION_EXPIRY] Ciclo completado. Se liberaron {Count} reservas vencidas.", releasedCount);
            Core.Logging.AppLogger.LogSecurityAudit($"[RESERVATION_EXPIRY] Se liberaron {releasedCount} reservas vencidas de stock no confirmadas.");
        }

        return releasedCount;
    }

    private static Task<System.Collections.Generic.List<ExpiredReservationCursorItem>> FetchExpiredPageAsync(
        InventoryDbContext dbContext,
        DateTime now,
        DateTime? lastExpiryDate,
        int lastId,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = dbContext.StockReservations
            .AsNoTracking()
            .Where(r => !r.IsConfirmed && r.ExpiryDate <= now);

        if (lastExpiryDate.HasValue)
        {
            var cursorDate = lastExpiryDate.Value;
            var cursorId = lastId;
            query = query.Where(r =>
                r.ExpiryDate > cursorDate ||
                (r.ExpiryDate == cursorDate && r.Id > cursorId));
        }

        return query
            .OrderBy(r => r.ExpiryDate)
            .ThenBy(r => r.Id)
            .Select(r => new ExpiredReservationCursorItem
            {
                Id = r.Id,
                ExpiryDate = r.ExpiryDate
            })
            .Take(pageSize)
            .ToListAsync(cancellationToken);
    }

    private sealed class ExpiredReservationCursorItem
    {
        public int Id { get; init; }
        public DateTime ExpiryDate { get; init; }
    }
}
