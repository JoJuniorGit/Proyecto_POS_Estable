using System;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Services;
using Core.Common;
using Core.DTOs;
using Core.Interfaces;
using Inventory.Module.Data;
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

    public const long BcvSyncLockId = BcvSyncAdvisoryLock.LockId;

    public async Task SyncRateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();

            // S4: BCV scraping only applies to a Dual USD/VES store; any other profile skips the
            // scrape entirely (manual pairs such as USD/COP live in CurrencyRateService).
            var monetaryProfileService = scope.ServiceProvider.GetService<IMonetaryProfileService>();
            if (monetaryProfileService != null)
            {
                var profile = await monetaryProfileService.GetAsync(cancellationToken);
                bool isDualUsdVes = profile.Mode == MonetaryMode.Dual
                    && string.Equals(CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode), "USD", StringComparison.Ordinal)
                    && string.Equals(CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode), "VES", StringComparison.Ordinal);
                if (!isDualUsdVes)
                {
                    _logger.LogInformation(
                        "[BCV Job] Sincronización omitida: el perfil monetario activo ({Mode} {Primary}/{Secondary}) no es Dual USD/VES.",
                        profile.Mode, profile.PrimaryCurrencyCode, profile.SecondaryCurrencyCode);
                    return;
                }
            }

            var scraperService = scope.ServiceProvider.GetRequiredService<BcvScraperService>();
            var rateWriteService = scope.ServiceProvider.GetRequiredService<IExchangeRateWriteService>();
            var dbContext = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();

            bool lockAcquired = await BcvSyncAdvisoryLock.TryAcquireAsync(dbContext, cancellationToken);

            try
            {
                if (!lockAcquired)
                {
                    _logger.LogInformation("[BCV Job] Otra instancia del backend ya está ejecutando la sincronización del BCV (advisory lock activo). Omitiendo este ciclo.");
                    return;
                }

                var quote = await scraperService.GetOfficialUsdQuoteAsync(cancellationToken);
                if (quote == null)
                {
                    _logger.LogWarning("[BCV Scraper Audit] Scraper returned null. BCV site might be unreachable or unresponsive. Active system rate is preserved.");
                    return;
                }

                // Lote 12 (S5): la validación de rango y el redondeo ceiling viven en el scraper y en
                // el write service. El job ya no duplica IsValidRate/RoundExchangeRateCeiling.
                var effectiveDate = quote.EffectiveDate ?? Core.Helpers.TimeZoneHelper.GetVenezuelaDate();

                var result = await rateWriteService.UpsertRateAsync(
                    quote.Rate,
                    effectiveDate,
                    isManualOverride: false,
                    allowSpike: false,
                    cancellationToken);

                switch (result.Outcome)
                {
                    case ExchangeRateWriteOutcome.Updated:
                        _logger.LogInformation(
                            "System exchange rate updated to {Rate} for effective date {Date} (active today: {Active}).",
                            result.Rate,
                            result.EffectiveDate,
                            result.EffectiveDate <= Core.Helpers.TimeZoneHelper.GetVenezuelaDate());
                        break;
                    case ExchangeRateWriteOutcome.Unchanged:
                        _logger.LogInformation(
                            "BCV rate hasn't changed for effective date {Date} ({Rate}). No database update needed.",
                            result.EffectiveDate,
                            result.Rate);
                        break;
                    case ExchangeRateWriteOutcome.ManualOverrideProtected:
                        _logger.LogInformation(
                            "BCV sync skipped for effective date {Date}: the date is protected by an Admin manual override ({Rate}).",
                            result.EffectiveDate,
                            result.Rate);
                        break;
                    case ExchangeRateWriteOutcome.SpikeRejected:
                        _logger.LogError(
                            "[BCV Rate ALERT] Automatic BCV sync rejected for effective date {Date}: relative spike greater than 25% versus the last persisted rate {PreviousRate}.",
                            result.EffectiveDate,
                            result.PreviousRate);
                        break;
                    default:
                        _logger.LogWarning(
                            "BCV sync ignored for effective date {Date}: invalid rate {Rate}.",
                            result.EffectiveDate,
                            result.Rate);
                        break;
                }
            }
            finally
            {
                await BcvSyncAdvisoryLock.ReleaseAsync(dbContext, lockAcquired, _logger);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BCV Scraper Audit] Error syncing BCV exchange rate in background job. Active rate is preserved.");
        }
    }
}
