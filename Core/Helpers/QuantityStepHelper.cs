using Core.Entities;

namespace Core.Helpers;

/// <summary>
/// Única fuente canónica del paso unitario de cantidad por unidad de medida
/// (tabla del anexo 8.185, reporte.txt D1): el piso de la resta es un paso por
/// línea y la cantidad nunca llega a 0 por resta.
/// </summary>
public static class QuantityStepHelper
{
    public static decimal GetStepAmount(UnitOfMeasureType unitOfMeasure) => unitOfMeasure switch
    {
        UnitOfMeasureType.Und => 1m,
        UnitOfMeasureType.Oz => 1m,
        UnitOfMeasureType.Kg => 0.100m,
        UnitOfMeasureType.Lt => 0.100m,
        UnitOfMeasureType.Lb => 0.250m,
        UnitOfMeasureType.Grs => 100m,
        UnitOfMeasureType.Ml => 100m,
        _ => 1m
    };
}
