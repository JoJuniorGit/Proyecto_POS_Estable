using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Hubs;
using Core.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sales.Module.Data;

namespace Backend.API.Jobs;

public class OutboxProcessorJob : BackgroundService
{
    internal static readonly TimeSpan MinPollInterval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan MaxIdlePollInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultInitialStartupDelay = TimeSpan.FromSeconds(3);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OutboxProcessorJob> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly TimeSpan _initialStartupDelay;

    public OutboxProcessorJob(
        IServiceScopeFactory scopeFactory,
        ILogger<OutboxProcessorJob> logger,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        TimeSpan? initialStartupDelay = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _delayAsync = delayAsync ?? ((delay, ct) => Task.Delay(delay, ct));
        _initialStartupDelay = initialStartupDelay ?? DefaultInitialStartupDelay;
    }

    private DateTime _lastPurgeCheckUtc = DateTime.MinValue;

    // 8.16-H07: un mensaje Dispatching es reclamado (reatribuido) si su claim excede este umbral.
    // Cubre el crash del worker entre el commit de la tx y el SaveChanges del estado final.
    private static readonly TimeSpan StaleDispatchThreshold = TimeSpan.FromSeconds(90);

    internal static TimeSpan ComputeNextPollDelay(int consecutiveIdleTicks)
    {
        if (consecutiveIdleTicks <= 0)
        {
            return MinPollInterval;
        }

        int shift = Math.Min(consecutiveIdleTicks, 10);
        long seconds = (long)MinPollInterval.TotalSeconds * (1L << shift);
        var candidate = TimeSpan.FromSeconds(seconds);
        return candidate > MaxIdlePollInterval ? MaxIdlePollInterval : candidate;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Backend.API.Startup.StartupReadiness.WaitUntilReadyAsync(stoppingToken);
        _logger.LogInformation(
            "[OutboxProcessor] Background Service iniciado con polling adaptativo ({MinSeconds}s - {MaxSeconds}s).",
            MinPollInterval.TotalSeconds,
            MaxIdlePollInterval.TotalSeconds);

        try
        {
            // Initial wait for database and schema migration to settle
            if (_initialStartupDelay > TimeSpan.Zero)
            {
                await _delayAsync(_initialStartupDelay, stoppingToken);
            }

            int consecutiveIdleTicks = 0;

            while (!stoppingToken.IsCancellationRequested)
            {
                var nextDelay = MinPollInterval;

                try
                {
                    int processed = await ProcessPendingMessagesAsync(stoppingToken);

                    // Ejecutar purga de mensajes procesados con más de 7 días de antigüedad (cada 1 hora)
                    if (DateTime.UtcNow - _lastPurgeCheckUtc >= TimeSpan.FromHours(1))
                    {
                        await PurgeProcessedMessagesAsync(cancellationToken: stoppingToken);
                        _lastPurgeCheckUtc = DateTime.UtcNow;
                    }

                    if (processed > 0)
                    {
                        consecutiveIdleTicks = 0;
                        nextDelay = MinPollInterval;
                    }
                    else
                    {
                        consecutiveIdleTicks++;
                        nextDelay = ComputeNextPollDelay(consecutiveIdleTicks);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw; // Dejar que el finally externo lo maneje correctamente
                }
                catch (Exception tickEx)
                {
                    // 8.5-M5: Un error en un tick NO debe matar el servicio. Se registra y se
                    // continúa con el siguiente ciclo de polling tras el intervalo mínimo.
                    consecutiveIdleTicks = 0;
                    nextDelay = MinPollInterval;
                    _logger.LogWarning(tickEx, "[OutboxProcessor] Error transitorio en ciclo de polling; se reintentará en el siguiente tick.");
                }

                await _delayAsync(nextDelay, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("[OutboxProcessor] Background Service deteniéndose de manera controlada.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[OutboxProcessor] Error no controlado en ciclo de polling del Outbox.");
        }
    }

    /// <summary>
    /// Purga de forma defensiva y en lotes de 1.000 registros los mensajes de Outbox con estado 'Processed'
    /// que superen la retención configurada (por defecto 7 días).
    /// IMPORTANTE: Jamás purga mensajes en estado 'Pending', 'Failed' ni 'DeadLetter'.
    /// </summary>
    public async Task<int> PurgeProcessedMessagesAsync(DateTime? cutoffDate = null, CancellationToken cancellationToken = default)
    {
        var cutoff = cutoffDate ?? DateTime.UtcNow.AddDays(-7);
        int totalPurged = 0;
        DateTime? oldestPurged = null;

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<SalesDbContext>();

            using var cycleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cycleCts.CancelAfter(TimeSpan.FromMinutes(2));

            var targetQuery = dbContext.OutboxMessages.AsNoTracking()
                .Where(m => m.Status == "Processed" && m.ProcessedAtUtc.HasValue && m.ProcessedAtUtc.Value < cutoff);

            int pendingPurgeCount = await targetQuery.CountAsync(cycleCts.Token);
            if (pendingPurgeCount == 0) return 0;

            oldestPurged = await targetQuery.MinAsync(m => m.ProcessedAtUtc, cycleCts.Token);

            while (!cycleCts.Token.IsCancellationRequested)
            {
                int deleted = 0;
                if (dbContext.Database.IsNpgsql())
                {
                    deleted = await dbContext.Database.ExecuteSqlRawAsync(
                        "DELETE FROM \"OutboxMessages\" WHERE \"Id\" IN (SELECT \"Id\" FROM \"OutboxMessages\" WHERE \"Status\" = 'Processed' AND \"ProcessedAtUtc\" < {0} ORDER BY \"ProcessedAtUtc\" LIMIT 1000 FOR UPDATE SKIP LOCKED);",
                        new object[] { cutoff },
                        cycleCts.Token);
                }
                else
                {
                    var batch = await targetQuery.OrderBy(m => m.ProcessedAtUtc).Take(1000).Select(m => m.Id).ToListAsync(cycleCts.Token);
                    if (batch.Count == 0) break;
                    
                    var toDelete = await dbContext.OutboxMessages.Where(m => batch.Contains(m.Id)).ToListAsync(cycleCts.Token);
                    dbContext.OutboxMessages.RemoveRange(toDelete);
                    deleted = await dbContext.SaveChangesAsync(cycleCts.Token);
                }

                if (deleted == 0) break;
                totalPurged += deleted;
                await Task.Delay(100, cycleCts.Token);
            }

            if (totalPurged > 0)
            {
                _logger.LogInformation("[OutboxProcessor] Purga completada exitosamente. Total mensajes eliminados: {TotalPurged}. Mensaje más antiguo: {OldestPurged:O}.", totalPurged, oldestPurged);
                Core.Logging.AppLogger.LogSecurityAudit($"[OUTBOX_PURGE] Se purgaron {totalPurged} mensajes procesados de Outbox anteriores a {cutoff:O}. Fecha de mensaje más antiguo: {oldestPurged:O}.");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("[OutboxProcessor] Ciclo de purga de Outbox alcanzó el timeout defensivo de 2 minutos. Total purgado: {TotalPurged}.", totalPurged);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[OutboxProcessor] Error inesperado durante la purga de mensajes procesados de Outbox.");
        }

return totalPurged;
    }


    public async Task<int> ProcessPendingMessagesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
            var hubContext = scope.ServiceProvider.GetService<IHubContext<ExchangeRateHub>>();

            List<OutboxMessage> messages = new();
            int claimedCount = 0;

            if (dbContext.Database.IsNpgsql())
            {
                // 8.9-B4: con NpgsqlRetryingExecutionStrategy (EnableRetryOnFailure) EF Core exige
                // que la transacción manual viva DENTRO del lambda de CreateExecutionStrategy().
                // El SELECT con FOR UPDATE SKIP LOCKED es SQL crudo (FromSqlRaw) y EF lo enruta por
                // la execution strategy: fuera del lambda, la retrying strategy rechaza transacciones
                // user-initiated ("does not support user-initiated transactions") en la primera query.
                await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    claimedCount = 0;
                    if (dbContext.Database.CurrentTransaction is not null)
                        throw new InvalidOperationException("[OutboxProcessor] No se admite una transacción ya abierta al seleccionar mensajes pendientes.");

                    await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

                    // Lote 12 (S8): consultas separadas por estado para que cada una use su índice
                    // parcial. Un claim Dispatching vencido consume un intento (RetryCount) y se
                    // envía a DeadLetter al máximo para cortar poison pills.
                    var now = DateTime.UtcNow;
                    var staleBefore = now - StaleDispatchThreshold;

                    var pending = await dbContext.OutboxMessages
                        .FromSqlRaw("SELECT * FROM \"OutboxMessages\" WHERE \"Status\" = 'Pending' AND \"NextRetryUtc\" <= {0} ORDER BY \"CreatedAtUtc\" LIMIT 20 FOR UPDATE SKIP LOCKED",
                            now)
                        .ToListAsync(cancellationToken);

                    var stale = await dbContext.OutboxMessages
                        .FromSqlRaw("SELECT * FROM \"OutboxMessages\" WHERE \"Status\" = 'Dispatching' AND (\"DispatchedAtUtc\" IS NULL OR \"DispatchedAtUtc\" < {0}) ORDER BY \"CreatedAtUtc\" LIMIT 20 FOR UPDATE SKIP LOCKED",
                            staleBefore)
                        .ToListAsync(cancellationToken);

                    if (pending.Count == 0 && stale.Count == 0)
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return;
                    }

                    claimedCount = pending.Count + stale.Count;
                    var claimedAtUtc = now;
                    foreach (var message in pending)
                    {
                        message.Status = "Dispatching";
                        message.DispatchedAtUtc = claimedAtUtc;
                        message.ErrorMessage = null;
                    }

                    foreach (var message in stale)
                    {
                        message.RetryCount++;
                        message.ErrorMessage = "Reclamo Dispatching vencido (>90s); intento consumido.";
                        if (message.RetryCount >= 5)
                        {
                            message.Status = "DeadLetter";
                            message.ErrorMessage = "Falló tras 5 intentos (claim Dispatching vencido).";
                            _logger.LogCritical(
                                "[OutboxProcessor] CRÍTICO: Mensaje {MessageId} ({EventType}) movido a DeadLetter tras 5 intentos (claim vencido).",
                                message.Id,
                                message.EventType);
                        }
                        else
                        {
                            message.Status = "Dispatching";
                            message.DispatchedAtUtc = claimedAtUtc;
                        }
                    }

                    await dbContext.SaveChangesAsync(cancellationToken);

                    // 8.9-M8: el despacho SignalR (llamada de red a todos los clientes) se ejecuta
                    // FUERA de la transacción. El commit ANTES de difundir libera el lock FOR UPDATE
                    // SKIP LOCKED; mantenerlo durante la operación de red bloquearía otras escrituras
                    // sobre OutboxMessages.
                    await tx.CommitAsync(cancellationToken);

                    messages = pending
                        .Concat(stale.Where(m => m.Status != "DeadLetter"))
                        .ToList();
                });
            }
            else
            {
                // InMemory (unit tests): no hay locking; se replica la semántica del claim con un
                // filtro de staleness equivalente para poder probar la ventana de doble dispatch.
                var now = DateTime.UtcNow;
                var staleBefore = now - StaleDispatchThreshold;

                var pending = await dbContext.OutboxMessages
                    .Where(m => m.Status == OutboxMessage.PendingStatus && m.NextRetryUtc <= now)
                    .OrderBy(m => m.CreatedAtUtc)
                    .Take(20)
                    .ToListAsync(cancellationToken);

                var stale = await dbContext.OutboxMessages
                    .Where(m => m.Status == "Dispatching" && (!m.DispatchedAtUtc.HasValue || m.DispatchedAtUtc.Value < staleBefore))
                    .OrderBy(m => m.CreatedAtUtc)
                    .Take(20)
                    .ToListAsync(cancellationToken);

                var claimedAtUtc = now;
                foreach (var message in pending)
                {
                    message.Status = "Dispatching";
                    message.DispatchedAtUtc = claimedAtUtc;
                    message.ErrorMessage = null;
                }

                foreach (var message in stale)
                {
                    message.RetryCount++;
                    message.ErrorMessage = "Reclamo Dispatching vencido (>90s); intento consumido.";
                    if (message.RetryCount >= 5)
                    {
                        message.Status = "DeadLetter";
                        message.ErrorMessage = "Falló tras 5 intentos (claim Dispatching vencido).";
                    }
                    else
                    {
                        message.Status = "Dispatching";
                        message.DispatchedAtUtc = claimedAtUtc;
                    }
                }

                if (pending.Count > 0 || stale.Count > 0)
                {
                    await dbContext.SaveChangesAsync(cancellationToken);
                }

                claimedCount = pending.Count + stale.Count;
                messages = pending
                    .Concat(stale.Where(m => m.Status != "DeadLetter"))
                    .ToList();
            }

            if (messages.Count == 0) return claimedCount;

            foreach (var message in messages)
            {
                try
                {
                    await DispatchMessageAsync(message, hubContext, cancellationToken);

                    message.DispatchedAtUtc = DateTime.UtcNow;
                    message.Status = "Processed";
                    message.ProcessedAtUtc = DateTime.UtcNow;
                    message.ErrorMessage = null;
                }
                catch (Exception ex)
                {
                    message.RetryCount++;

                    if (message.RetryCount < 5)
                    {
                        var delaySeconds = Math.Pow(2, message.RetryCount);
                        message.NextRetryUtc = DateTime.UtcNow.AddSeconds(delaySeconds);
                        message.ErrorMessage = ex.Message;
                        // 8.16-H07: el claim puso el mensaje en Dispatching; al fallar se revierte a
                        // Pending para que el siguiente ciclo (ya con backoff cumplido) lo reintente.
                        message.Status = OutboxMessage.PendingStatus;
                        _logger.LogWarning(ex, "[OutboxProcessor] Error al despachar mensaje {MessageId} (Intento {Attempt}/5). Próximo reintento en {Delay}s.",
                            message.Id, message.RetryCount, delaySeconds);
                    }
                    else
                    {
                        message.Status = "DeadLetter";
                        message.ErrorMessage = $"Falló tras 5 intentos: {ex.Message}";
                        _logger.LogCritical(ex, "[OutboxProcessor] CRÍTICO: Mensaje {MessageId} ({EventType}) movido a DeadLetter tras 5 intentos fallidos.",
                            message.Id, message.EventType);
                    }
                }
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            return claimedCount;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[OutboxProcessor] Error al procesar lote de mensajes Outbox.");
            return 0;
        }
    }

    private async Task DispatchMessageAsync(OutboxMessage message, IHubContext<ExchangeRateHub>? hubContext, CancellationToken cancellationToken)
    {
        if (hubContext == null)
        {
            // Lote 12 (S8): sin hub no hay entrega posible; el mensaje debe reintentarse y
            // terminar en DeadLetter, nunca marcarse Processed.
            throw new InvalidOperationException("[OutboxProcessor] IHubContext<ExchangeRateHub> no disponible para despachar el mensaje.");
        }

        switch (message.EventType)
        {
            case "SaleCompleted":
                using (var doc = JsonDocument.Parse(message.Payload))
                {
                    if (doc.RootElement.TryGetProperty("SaleId", out var saleIdProp))
                    {
                        int saleId = saleIdProp.GetInt32();
                        // Lote 11 (S3): Driver no opera ventas; el evento de venta completada
                        // viaja solo al grupo no-Driver del hub de tasa.
                        await hubContext.Clients.Group(ExchangeRateHub.NonDriverGroup)
                            .SendAsync("ReceiveSaleCompleted", saleId, cancellationToken);
                    }

                    await hubContext.Clients.Group(ExchangeRateHub.NonDriverGroup)
                        .SendAsync("OnHoldSalesUpdated", cancellationToken);
                }
                break;

            default:
                // Lote 12 (S8): un EventType desconocido es un fallo de despacho (retry ->
                // DeadLetter), no un éxito silencioso.
                throw new NotSupportedException($"EventType desconocido '{message.EventType}' para el mensaje {message.Id}.");
        }
    }
}
