using Core.Common;
using Core.Interfaces;
using Core.Logging;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Backend.API.Attributes;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Controllers;

/// <summary>
/// Switch de facturación propia del punto de venta. Vive fuera de SettingsController porque
/// aquel exige Admin/Manager a nivel de clase y la lectura debe estar disponible para el cajero
/// que opera el checkout. La escritura sigue siendo exclusiva de Admin.
/// </summary>
[RequireSecurityStampValidation]
[ApiController]
[Route("api/settings/invoicing")]
public class InvoicingSettingsController : ControllerBase
{
    private readonly ISystemSettingsService _settingsService;
    private readonly ICurrentUserService _currentUserService;

    public InvoicingSettingsController(
        ISystemSettingsService settingsService,
        ICurrentUserService currentUserService)
    {
        _settingsService = settingsService;
        _currentUserService = currentUserService;
    }

    [HttpGet]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult<InvoicingSettingsDto>> GetAsync(CancellationToken cancellationToken = default)
    {
        return Ok(new InvoicingSettingsDto { Enabled = await IsEnabledAsync(cancellationToken) });
    }

    [HttpPut]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<InvoicingSettingsDto>> SetAsync(
        [FromBody] InvoicingSettingsDto request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return this.ApiBadRequest("La configuración de facturación es obligatoria.");
        }

        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar la configuración de facturación.");
        }

        await _settingsService.SetSettingAsync(
            Core.Constants.SettingKeys.Invoicing.Enabled,
            request.Enabled.ToString());

        AppLogger.LogSecurityAudit(
            $"[INVOICING_SETTING] Usuario '{_currentUserService.UserId ?? "desconocido"}' cambió Invoicing.Enabled a {request.Enabled}.");

        return Ok(new InvoicingSettingsDto { Enabled = request.Enabled });
    }

    private async Task<bool> IsEnabledAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        var value = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Invoicing.Enabled);
        return bool.TryParse(value, out var enabled) && enabled;
    }
}

public sealed class InvoicingSettingsDto
{
    public bool Enabled { get; set; }
}
