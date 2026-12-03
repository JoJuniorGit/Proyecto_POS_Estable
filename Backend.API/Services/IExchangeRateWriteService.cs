using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Services;

/// <summary>8.7-M3: contrato único para escribir la tasa del día (append + invalidación de caché +
/// recálculo de ventas OnHold + difusión SignalR). El handoff 02 lo vuelve append-only: cada tasa
/// distinta crea una fila nueva y su SyncChange, nunca actualiza el historial.</summary>
public interface IExchangeRateWriteService
{
    /// <summary>Agrega la tasa del día (origen Manual). Devuelve true si hubo cambio persistente
    /// y se recalculó/difundió; false si la tasa ya era la vigente (no-op).</summary>
    Task<bool> UpsertTodayRateAsync(decimal roundedRate, CancellationToken cancellationToken = default);

    /// <summary>Igual que el anterior, declarando el origen (Bcv/Manual) para el historial.</summary>
    Task<bool> UpsertTodayRateAsync(decimal roundedRate, string source, CancellationToken cancellationToken = default);
}
