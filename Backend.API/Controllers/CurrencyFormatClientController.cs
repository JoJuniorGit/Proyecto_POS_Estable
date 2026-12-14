using Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Backend.API.Controllers;

/// <summary>
/// Formato de moneda de solo lectura para cualquier usuario autenticado (incluido Cashier).
/// La preferencia es global y afecta la presentación de montos en todas las pantallas; el PUT
/// sigue perteneciendo al endpoint administrativo de settings.
/// </summary>
[Authorize]
[ApiController]
[Route("api/client")]
public class CurrencyFormatClientController : ControllerBase
{
    private readonly ISystemSettingsService _settingsService;

    public CurrencyFormatClientController(ISystemSettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    [HttpGet("currency-format")]
    public async Task<ActionResult> GetCurrencyFormatAsync(CancellationToken cancellationToken = default)
    {
        var format = await _settingsService.GetSettingAsync("CurrencyFormat");
        if (string.IsNullOrWhiteSpace(format) ||
            (!format.Equals("Venezuelan", StringComparison.OrdinalIgnoreCase) &&
             !format.Equals("International", StringComparison.OrdinalIgnoreCase)))
        {
            format = "Venezuelan";
        }

        return Ok(new CurrencyFormatResponseDto { Format = format });
    }
}
