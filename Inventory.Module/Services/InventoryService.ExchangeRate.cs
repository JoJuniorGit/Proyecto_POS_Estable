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
        // (Venezuela date); a cached entry stamped with another date is a miss.
        var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
        if (_cache != null && _cache.TryGetValue(ExchangeRateCacheKey, out object? cachedValue))
        {
            decimal? cachedRate = cachedValue switch
            {
                ValueTuple<decimal, DateOnly> entry when entry.Item2 == today && entry.Item1 > 0 => entry.Item1,
                ValueTuple<decimal, DateTime> entry when DateOnly.FromDateTime(entry.Item2) == today && entry.Item1 > 0 => entry.Item1,
                // Compat: pre-S3 raw-decimal entries have no lookup date (they expire in 10 min);
                // new writes below always store the (rate, lookupDate) tuple.
                decimal legacyRate when legacyRate > 0 => legacyRate,
                _ => null
            };
            if (cachedRate.HasValue)
            {
                return Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(cachedRate.Value);
            }
        }

        var record = await _context.ExchangeRateHistory.AsNoTracking().FirstOrDefaultAsync(r => r.Date == today, cancellationToken);
        decimal rate = 0m;
        if (record != null && record.Rate > 0)
        {
            rate = record.Rate;
        }
        else
        {
            var lastRecord = await _context.ExchangeRateHistory.AsNoTracking().Where(r => r.Date <= today).OrderByDescending(r => r.Date).FirstOrDefaultAsync(cancellationToken);
            rate = lastRecord?.Rate ?? 0m;
        }

        // 8.103: la lectura para cálculo SIEMPRE devuelve la referencia redondeada (techo 2d),
        // aunque el registro persistido conserve un valor histórico con más decimales.
        if (rate > 0)
        {
            rate = Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(rate);
        }

        if (rate > 0)
        {
            try
            {
                _cache?.Set(ExchangeRateCacheKey, (rate, today), new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10),
                    Size = 1
                });
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogWarn($"[InventoryService] Fallo al escribir la tasa BCV de hoy en la caché. {ex.Message}");
            }
        }
        return rate;
    }

    public void InvalidateTodayExchangeRateCache()
    {
        _cache?.Remove(ExchangeRateCacheKey);
    }
}
