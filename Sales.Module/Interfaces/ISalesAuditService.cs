using Core.DTOs;

namespace Sales.Module.Interfaces;

public interface ISalesAuditService
{
    /// <summary>
    /// Devuelve los cierres de caja disponibles y las tres listas de pagos de la caja seleccionada
    /// (último cierre por defecto). Lanza <see cref="System.Collections.Generic.KeyNotFoundException"/>
    /// si el <paramref name="closureId"/> solicitado no existe.
    /// </summary>
    Task<SalesAuditResponseDto> GetSalesAuditAsync(int? closureId, CancellationToken cancellationToken = default);
}
