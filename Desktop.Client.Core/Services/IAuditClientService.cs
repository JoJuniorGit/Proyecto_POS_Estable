using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;

namespace Desktop.Client.Services;

/// <summary>Cliente Desktop de la Auditoría de ventas por medio de pago (solo lectura).</summary>
public interface IAuditClientService
{
    /// <summary>
    /// Obtiene las cajas cerradas y las tres listas de pagos de la caja seleccionada.
    /// Sin <paramref name="closureId"/> el servidor selecciona el último cierre.
    /// </summary>
    Task<SalesAuditResponseDto> GetSalesAuditAsync(int? closureId = null, CancellationToken cancellationToken = default);
}
