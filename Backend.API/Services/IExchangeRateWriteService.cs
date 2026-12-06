using System;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Services;

/// <summary>Resultado de una escritura de tasa. Distingue un no-op de una fecha protegida por un
/// override manual y de un pico rechazado por la guardia relativa (Lote 12/S5).</summary>
public enum ExchangeRateWriteOutcome
{
    Unchanged,
    Updated,
    ManualOverrideProtected,
    SpikeRejected,
    InvalidRate
}

public sealed record ExchangeRateWriteResult(
    ExchangeRateWriteOutcome Outcome,
    DateOnly EffectiveDate,
    decimal Rate,
    decimal? PreviousRate = null)
{
    public bool Changed => Outcome == ExchangeRateWriteOutcome.Updated;
}

/// <summary>8.7-M3: contrato único para escribir la tasa del día (upsert + invalidación de caché +
/// recálculo de ventas OnHold + difusión SignalR). Elimina la duplicación entre controller y job.</summary>
public interface IExchangeRateWriteService
{
    /// <summary>Upserta la tasa del día (fecha Venezuela) como override manual. Devuelve true si
    /// hubo cambio persistente y se recalculó/difundió; false si la tasa ya era idéntica (no-op).</summary>
    Task<bool> UpsertTodayRateAsync(decimal roundedRate, CancellationToken cancellationToken = default);

    /// <summary>Lote 12 (S5): upsert con fecha efectiva real. Las escrituras automáticas omiten
    /// las fechas marcadas manuales y rechazan saltos relativos mayores al 25% salvo confirmación
    /// explícita. Una tasa con fecha futura se guarda en su fecha y nunca pisa la de hoy.</summary>
    Task<ExchangeRateWriteResult> UpsertRateAsync(
        decimal roundedRate,
        DateOnly effectiveDate,
        bool isManualOverride,
        bool allowSpike = false,
        CancellationToken cancellationToken = default);
}
