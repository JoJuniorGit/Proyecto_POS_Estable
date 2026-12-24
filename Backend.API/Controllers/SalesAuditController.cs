using System.Threading;
using System.Threading.Tasks;
using Backend.API.Attributes;
using Core.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sales.Module.Interfaces;

namespace Backend.API.Controllers;

/// <summary>
/// Auditoría de ventas por medio de pago: cajas cerradas (último cierre por defecto) y sus
/// pagos repartidos en Punto, Biopago y Transferencia / Pago Móvil. Solo lectura, Admin/Manager.
/// </summary>
[ApiController]
[Authorize(Roles = "Admin,Manager")]
[RequireSecurityStampValidation]
[Route("api/audit")]
public sealed class SalesAuditController : ControllerBase
{
    private readonly ISalesAuditService _salesAuditService;

    public SalesAuditController(ISalesAuditService salesAuditService)
    {
        ArgumentNullException.ThrowIfNull(salesAuditService);
        _salesAuditService = salesAuditService;
    }

    [HttpGet("sales")]
    public async Task<ActionResult<SalesAuditResponseDto>> GetSalesAuditAsync(
        [FromQuery] int? closureId = null,
        CancellationToken cancellationToken = default)
    {
        if (closureId is <= 0)
        {
            return this.ApiBadRequest("El parámetro closureId debe ser un identificador de cierre mayor a cero.");
        }

        var result = await _salesAuditService.GetSalesAuditAsync(closureId, cancellationToken);
        return Ok(result);
    }
}
