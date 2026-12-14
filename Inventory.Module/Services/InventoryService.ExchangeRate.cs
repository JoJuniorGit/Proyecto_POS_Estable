using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Inventory.Module.Services;

public partial class InventoryService
{
    public async Task<decimal> GetTodayExchangeRateAsync(System.Threading.CancellationToken cancellationToken = default)
    {
        // Ola 2 S3 (#14): lookup date computed ONCE from the same source as the DB lookup
        // (Venezuela date); a cached entry must match today's lookup date and freshness window.
        var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
        var minDate = Core.Helpers.ExchangeRateFreshnessPolicy.GetMinAcceptedDate(today);
        if (_cache != null && _cache.TryGetValue(ExchangeRateCacheKey, out object? cachedValue))
        {
            if (cachedValue is ValueTuple<decimal, DateOnly, DateOnly> entry
                && entry.Item2 == today
                && Core.Helpers.ExchangeRateFreshnessPolicy.IsWithinMaxAge(entry.Item3, today)
                && entry.Item1 > 0m)
            {
                return Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(entry.Item1);
            }
        }

        var record = await _context.ExchangeRateHistory.AsNoTracking().FirstOrDefaultAsync(r => r.Date == today, cancellationToken);
        decimal rate = 0m;
        DateOnly rateDate = today;
        if (record != null && record.Rate > 0m)
        {
            rate = record.Rate;
            rateDate = record.Date;
        }
        else
        {
            var lastRecord = await _context.ExchangeRateHistory
                .AsNoTracking()
                .Where(r => r.Date >= minDate && r.Date <= today && r.Rate > 0m)
                .OrderByDescending(r => r.Date)
                .FirstOrDefaultAsync(cancellationToken);
            if (lastRecord != null)
            {
                rate = lastRecord.Rate;
                rateDate = lastRecord.Date;
            }
        }

        // 8.103: la lectura para cálculo SIEMPRE devuelve la referencia redondeada (techo 2d),
        // aunque el registro persistido conserve un valor histórico con más decimales.
        if (rate <= 0m)
        {
            return 0m;
        }

        rate = Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(rate);

        try
        {
            _cache?.Set(ExchangeRateCacheKey, (rate, today, rateDate), new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10),
                Size = 1
            });
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"[InventoryService] Fallo al escribir la tasa BCV de hoy en la caché. {ex.Message}");
        }

        return rate;
    }

    public void InvalidateTodayExchangeRateCache()
    {
        _cache?.Remove(ExchangeRateCacheKey);
    }
}
