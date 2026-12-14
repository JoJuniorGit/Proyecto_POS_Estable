using System;
using Core.Common;

namespace Core.Helpers;

/// <summary>
/// Centralized calculation engine for pricing, currency conversion, and precision rounding.
/// Shared across backend and frontend layers to ensure zero calculation drift.
/// </summary>
public static class PricingCalculator
{
    public const int DigitalDecimals = 2;
    public const int CashDecimals = 0;

    /// <summary>
    /// 8.211-T3c3d (S4/S5): maximum scale of the persisted rate snapshots (columns 18,4).
    /// A manual pair rate is frozen at this scale; the calculation keeps the 8dp quote.
    /// </summary>
    public const int RateSnapshotDecimals = 4;

    /// <summary>
    /// 8.211-T3c3d (S4/S5): scale of a manually loaded pair quote (CurrencyPairRate is 18,8).
    /// The sale/abono calculation uses this value so a 4dp snapshot never distorts the totals.
    /// </summary>
    public const int ManualRateDecimals = 8;

    /// <summary>
    /// Rounds an amount to digital precision (2 decimal places) using MidpointRounding.AwayFromZero.
    /// Used for electronic payments, bank transfers, credit cards, and ledger totals.
    /// </summary>
    public static decimal RoundToDigital(decimal amount)
    {
        return Math.Round(amount, DigitalDecimals, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Rounds an exchange rate up to 2 decimal places (ceiling rounding), alineado a la guia §2.4.
    /// Example: 804.63001 -> 804.64, 804.64 -> 804.64 (identidad al tope de precision).
    /// BCV keeps this policy; manual pair rates use <see cref="RoundExchangeRate"/> instead.
    /// </summary>
    public static decimal RoundExchangeRateCeiling(decimal rate)
    {
        return Math.Ceiling(rate * 100m) / 100m;
    }

    /// <summary>
    /// 8.211-T3c3d (S4/S5): rounds an exchange rate to an explicit scale using
    /// MidpointRounding.AwayFromZero. Defaults to the 4dp snapshot scale; pass
    /// <see cref="ManualRateDecimals"/> for the manual calculation rate.
    /// </summary>
    public static decimal RoundExchangeRate(decimal rate, int decimals = RateSnapshotDecimals)
    {
        return Math.Round(rate, decimals, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Rounds a monetary value up to 2 decimal places (ceiling rounding).
    /// Used para precios calculados desde costo+margen (nunca se redondea hacia abajo).
    /// </summary>
    public static decimal RoundPriceUp(decimal amount)
    {
        return Math.Ceiling(amount * 100m) / 100m;
    }

    /// <summary>
    /// Rounds an amount to cash precision (0 decimal places / integer).
    /// Chained from digital rounding to guarantee consistency.
    /// </summary>
    public static decimal RoundToCash(decimal amount)
    {
        decimal digitalValue = RoundToDigital(amount);
        return Math.Round(digitalValue, CashDecimals, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Converts a USD amount to Bs.S using the provided exchange rate and digital rounding.
    /// </summary>
    public static decimal ToBsS(decimal amountUsd, decimal rate)
    {
        if (rate <= 0) return 0m;
        return RoundToDigital(amountUsd * rate);
    }

    /// <summary>
    /// Converts a USD amount to Bs.S rounding UP to 2 decimal places (ceiling).
    /// Estandar 8.104: el precio unitario en Bs.S se redondea siempre hacia arriba (0.81 * 842.21 = 682.1901 -> 682.20)
    /// y es la unica fuente de verdad en catalogo, carrito, caja, facturacion y recibos.
    /// </summary>
    public static decimal ToBsSCeiling(decimal amountUsd, decimal rate)
    {
        if (rate <= 0) return 0m;
        return RoundPriceUp(amountUsd * rate);
    }

    /// <summary>
    /// Converts a Bs.S amount to USD using the provided exchange rate.
    /// Defaults to 2 decimals for digital presentation, supports 4 decimals for high-precision currency conversions [8C-M1].
    /// </summary>
    public static decimal ToUSD(decimal amountBsS, decimal rate, int decimals = 2)
    {
        if (rate <= 0) return 0m;
        return Math.Round(amountBsS / rate, decimals, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// 8.186-T3 (S2/S3): inverso USD EFECTIVO del Total Bs.S (ya redondeado por la política de
    /// efectivo) a la tasa anclada — 4 decimales con MidpointRounding.AwayFromZero. Fuente de
    /// verdad: ANEXO XII B1 (misma semántica de Sale.EffectiveTotalUSD). Sin Bs.S cobrado o sin
    /// tasa cae al canónico. Única implementación de la inversa: la comparten la entidad Sale,
    /// el checkout preview y los clientes que consuman el Gran Total $ sin desfase.
    /// </summary>
    public static decimal EffectiveUsdFromBsS(decimal totalBsS, decimal rate, decimal canonicalUsd)
    {
        if (totalBsS <= 0m || rate <= 0m)
        {
            return canonicalUsd;
        }

        return ToUSD(totalBsS, rate, decimals: 4);
    }

    /// <summary>
    /// 8.169 [CLEAN-01]: canonical calculation of a supplier invoice line unit cost, dividing the
    /// document unit cost by the effective box-to-unit conversion factor (rounded to 4 decimals when
    /// factor != 1).
    /// 8.211-T3d (F3d): <see cref="Core.Entities.SupplierInvoiceLine.UnitCostUSD"/> keeps its legacy
    /// name but stores the cost in the active profile PRIMARY currency. USD and any rate-1 document
    /// (Single primary) need no conversion; a Dual secondary divides by the invoice AppliedRate
    /// snapshot. The historical Bs.S branch keeps the same divide-by-rate result.
    /// </summary>
    public static decimal CalculateInvoiceUnitCostUsd(
        decimal unitCostDocument,
        decimal conversionFactor,
        string? currency,
        decimal appliedRate)
    {
        decimal effectiveFactor = conversionFactor > 0m ? conversionFactor : 1m;
        decimal unitDocumentCost = effectiveFactor == 1m
            ? unitCostDocument
            : Math.Round(unitCostDocument / effectiveFactor, 4, MidpointRounding.AwayFromZero);

        // Lote 7: la moneda primaria ya opera con appliedRate == 1m. No se cortocircuita por el
        // código USD: en un perfil Dual EUR/USD, un documento en USD es la moneda secundaria y
        // debe dividirse por la tasa aplicada.
        // 4 decimales: un artículo unitario barato en Bs.S (2.20 @ 500 = 0.0044) no se trunca.
        if (appliedRate == 1m)
        {
            return unitDocumentCost;
        }

        return ToUSD(unitDocumentCost, appliedRate, decimals: 4);
    }

    /// <summary>
    /// [CLEAN-09] Lote 20: Canonical calculation of a suggested USD selling price from USD cost and
    /// profit margin percentage, rounded UP to digital precision (ceiling, never down) to match the
    /// server fallback in the inventory catalog.
    /// </summary>
    public static decimal CalculateSuggestedPrice(decimal costUsd, decimal profitMarginPercent)
    {
        return RoundPriceUp(costUsd * (1m + (profitMarginPercent / 100m)));
    }
}
