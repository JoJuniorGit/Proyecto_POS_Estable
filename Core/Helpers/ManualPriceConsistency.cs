namespace Core.Helpers;

/// <summary>
/// Lote 20: validación cruzada de un precio manual expresado en USD y en moneda local.
/// Ambas patas son opcionales; solo se contrastan cuando las dos vienen informadas.
/// </summary>
public static class ManualPriceConsistency
{
    // Tolerancia en moneda local: 1% de la tasa redondeado a 2 decimales (mínimo 0.05). Cubre el
    // redondeo de 2 decimales de un precio digitado en Bs.S sin aceptar una pareja contradictoria.
    public static bool IsConsistent(decimal customUnitPriceUsd, decimal customUnitPriceLocal, decimal appliedRate)
    {
        if (customUnitPriceUsd <= 0m || customUnitPriceLocal <= 0m || appliedRate <= 0m)
        {
            return true;
        }

        decimal expectedLocal = PricingCalculator.RoundToDigital(customUnitPriceUsd * appliedRate);
        decimal tolerance = Math.Max(0.05m, Math.Round(appliedRate * 0.01m, 2, MidpointRounding.AwayFromZero));
        return Math.Abs(customUnitPriceLocal - expectedLocal) <= tolerance;
    }
}
