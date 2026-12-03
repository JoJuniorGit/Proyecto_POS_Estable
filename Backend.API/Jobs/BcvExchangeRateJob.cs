using System;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Hubs;
using Backend.API.Services;
using Core.Entities;
using Inventory.Module.Data;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Backend.API.Jobs;

public class BcvExchangeRateJob : BackgroundService
{
    // 8.7-M4: se inyecta IServiceScopeFactory (no IServiceProvider) para acotar la superficie del contenedor.
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BcvExchangeRateJob> _logger;
    private readonly IConfiguration _configuration;

    public BcvExchangeRateJob(IServiceScopeFactory scopeFactory, ILogger<BcvExchangeRateJob> logger, IConfiguration configuration)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _configuration = configuration;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Backend.API.Startup.StartupReadiness.WaitUntilReadyAsync(stoppingToken);
        // 8.16-B09/B10: la sincronizacion automatica del BCV es CONFIGURABLE.
        // "BcvSettings:AutoSyncIntervalMinutes" (default 120 = 2h); un valor <= 0 desactiva
        // el ciclo periodico (modo manual exclusivo, diseno declarado del BCV).
        int intervalMinutes = _configuration.GetValue<int?>("BcvSettings:AutoSyncIntervalMinutes") ?? 120;

        if (intervalMinutes <= 0)
        {
            _logger.LogInformation("BCV Exchange Rate Background Service auto-sync is DISABLED (BcvSettings:AutoSyncIntervalMinutes <= 0). It will only sync on demand.");
            return;
        }

        _logger.LogInformation("BCV Exchange Rate Background Service is starting with a {Minutes}-minute periodic sync cycle.", intervalMinutes);

        // Periodic timer; el intervalo se resuelve desde configuracion (8.16-B10).
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(intervalMinutes));

        try
        {
            // Initial run at startup: wait 5 seconds for database and infrastructure initialization
            await Task.Delay(5000, stoppingToken);

            await SyncRateAsync(stoppingToken);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await SyncRateAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("BCV Exchange Rate Background Service is stopping gracefully.");
        }
    }

    public const long BcvSyncLockId = 7483921048576102L;

    public async Task SyncRateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var scraperService = scope.ServiceProvider.GetRequiredService<BcvScraperService>();
            var rateWriteService = scope.ServiceProvider.GetRequiredService<IExchangeRateWriteService>();
            var dbContext = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();

            var rawRate = await scraperService.GetOfficialUsdRateAsync(cancellationToken);
            if (!rawRate.HasValue)
            {
                _logger.LogWarning("[BCV Scraper Audit] Scraper returned null. BCV site might be unreachable or unresponsive. Active system rate is preserved.");
                return;
            }

            // Defensive range validation
            if (rawRate.Value <= 0 || rawRate.Value >= 1_000_000m)
            {
                _logger.LogWarning("[BCV Scraper Audit] Scraped rate {RawRate} was rejected because it is outside the valid range (0, 1000000). Current system rate is preserved.", rawRate.Value);
                return;
            }

            // Ceiling rounding to 2 decimal places (redondeo hacia arriba, guia §2.4: ej. 804.63005 -> 804.64)
            decimal roundedRate = Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(rawRate.Value);

            bool isNpgsql = dbContext.Database.IsNpgsql();
            bool lockAcquired = false;

            if (isNpgsql)
            {
                await dbContext.Database.OpenConnectionAsync(cancellationToken);
                try
                {
                    lockAcquired = await dbContext.Database
                        .SqlQueryRaw<bool>("SELECT pg_try_advisory_lock({0}) AS \"Value\"", BcvSyncLockId)
                        .FirstOrDefaultAsync(cancellationToken);

                    if (!lockAcquired)
                    {
                        _logger.LogInformation("[BCV Job] Otra instancia del backend ya está ejecutando la sincronización del BCV (advisory lock activo). Omitiendo este ciclo.");
                        return;
                    }

                    await PersistSyncedRateAsync(rateWriteService, roundedRate, cancellationToken);
                }
                finally
                {
                    if (lockAcquired)
                    {
                        try
                        {
                            await dbContext.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock({0})", BcvSyncLockId);
                        }
                        catch (Exception unlockEx)
                        {
                            _logger.LogWarning(unlockEx, "[BCV Job] Advertencia al liberar advisory lock del BCV.");
                        }
                    }

                    try
                    {
                        await dbContext.Database.CloseConnectionAsync();
                    }
                    catch (Exception closeEx)
                    {
                        _logger.LogWarning(closeEx, "[BCV Job] Advertencia al cerrar conexión del advisory lock.");
                    }
                }
            }
            else
            {
                await PersistSyncedRateAsync(rateWriteService, roundedRate, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BCV Scraper Audit] Error syncing BCV exchange rate in background job. Active rate is preserved.");
        }
    }

    private async Task PersistSyncedRateAsync(IExchangeRateWriteService rateWriteService, decimal roundedRate, CancellationToken cancellationToken)
    {
        // 8.7-M3: upsert + invalidación de caché + recálculo OnHold + broadcast centralizados.
        bool changed = await rateWriteService.UpsertTodayRateAsync(roundedRate, "Bcv", cancellationToken);

        if (changed)
        {
            _logger.LogInformation("System exchange rate updated to {Rate} for Venezuela date {Date}", roundedRate, Core.Helpers.TimeZoneHelper.GetVenezuelaDate());
        }
        else
        {
            _logger.LogInformation("BCV rate hasn't changed from today's value ({Rate}). No database update needed.", roundedRate);
        }
    }
}
