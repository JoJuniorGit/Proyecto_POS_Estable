using Core.Entities;
using Inventory.Module.Data;
using Inventory.Module.Services;

namespace Backend.API.Services.Sync;

internal static class CatalogSyncProjection
{
    public static bool IsNewer(ProductPriceValues candidate, ProductPriceVersion? active)
    {
        if (active is null)
        {
            return true;
        }

        if (candidate.EffectiveAtUtc != active.EffectiveAtUtc)
        {
            return candidate.EffectiveAtUtc > active.EffectiveAtUtc;
        }

        return candidate.CreatedAtUtc > active.CreatedAtUtc;
    }

    /// <summary>
    /// Recalcula el Bs.S canónico de la proyección con la tasa vigente del hub. La versión solo
    /// snapshotea USD; el Bs.S se deriva (pos-financial-integrity).
    /// </summary>
    public static async Task RefreshPriceBsSAsync(
        InventoryDbContext context,
        Product product,
        CancellationToken cancellationToken)
    {
        if ((product.IsGroupHeader && product.HasIndependentPricing) || product.PriceRetailUSD <= 0m)
        {
            return;
        }

        var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
        var rate = await ExchangeRateQueries.ReadEffectiveAsync(context, today, requirePositive: true, cancellationToken);
        if (rate is not null)
        {
            product.PriceBsS = Core.Helpers.PricingCalculator.ToBsSCeiling(product.PriceRetailUSD, rate.Rate);
        }
    }
}
