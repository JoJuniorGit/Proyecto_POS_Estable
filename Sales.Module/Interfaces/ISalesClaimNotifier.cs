using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Interfaces;

/// <summary>
/// Notificador en tiempo real para cambios de estado y reclamos en Retiros Pendientes y CxC.
/// </summary>
public interface ISalesClaimNotifier
{
    Task NotifyPendingPickupsChangedAsync(CancellationToken cancellationToken = default);
    Task NotifyCreditReceivablesChangedAsync(CancellationToken cancellationToken = default);
}
