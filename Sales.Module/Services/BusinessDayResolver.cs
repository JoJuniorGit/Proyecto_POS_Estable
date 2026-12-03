using System;
using Core.Helpers;

namespace Sales.Module.Services;

/// <summary>
/// Modelo único del día de negocio: el intervalo entre cierres. La hora de sincronización no
/// participa; solo la hora real de la venta y el corte del cierre.
/// </summary>
public static class BusinessDayResolver
{
    /// <summary>
    /// Día abierto para una venta nueva: el siguiente al último cierre. Sin cierres, la fecha
    /// local de la propia venta (contrato conservador del primer arranque).
    /// </summary>
    public static DateOnly ResolveOpenBusinessDay(DateOnly? lastClosureBusinessDay, DateTime saleDateUtc)
        => lastClosureBusinessDay?.AddDays(1) ?? TimeZoneHelper.GetVenezuelaDate(saleDateUtc);

    /// <summary>
    /// Día que clausura un cierre con corte. Sin cierre anterior se usa el día de la primera
    /// venta abierta; sin ventas, la fecha local del corte. Es determinista y no depende de la
    /// fecha calendario del corte, que puede caer después de medianoche.
    /// </summary>
    public static DateOnly ResolveClosedBusinessDay(
        DateOnly? lastClosureBusinessDay,
        DateOnly? earliestOpenSaleBusinessDay,
        DateTime cutoffUtc)
        => lastClosureBusinessDay?.AddDays(1)
            ?? earliestOpenSaleBusinessDay
            ?? TimeZoneHelper.GetVenezuelaDate(cutoffUtc);
}
