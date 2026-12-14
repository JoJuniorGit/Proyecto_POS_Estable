using Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Backend.API.Attributes;
using Backend.API.Services;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Controllers;

[RequireSecurityStampValidation]
[Authorize(Roles = "Admin,Manager")]
[ApiController]
[Route("api/settings")]
public class SettingsExchangeRateController : ControllerBase
{
    private readonly ISystemSettingsService _settingsService;
    private readonly Core.Interfaces.ICurrentUserService _currentUserService;
    private readonly IExchangeRateHistoryService _historyService;
    private readonly IExchangeRateWriteService? _writeService;
    private readonly ITimeZoneProvider _timeZoneProvider;
    private readonly IMonetaryProfileService? _monetaryProfileService;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public SettingsExchangeRateController(
        ISystemSettingsService settingsService,
        Core.Interfaces.ICurrentUserService currentUserService,
        IExchangeRateHistoryService historyService,
        IExchangeRateWriteService? writeService = null,
        ITimeZoneProvider? timeZoneProvider = null,
        IMonetaryProfileService? monetaryProfileService = null)
    {
        _settingsService = settingsService;
        _currentUserService = currentUserService;
        _historyService = historyService;
        _writeService = writeService;
        _timeZoneProvider = timeZoneProvider ?? new Core.Services.TimeZoneProvider(settingsService);
        _monetaryProfileService = monetaryProfileService;
    }

    [HttpGet("exchange-rate")]
    public async Task<ActionResult> GetExchangeRateAsync(CancellationToken cancellationToken = default)
    {
        var (rate, _, updatedAt) = await _historyService.GetTodayRateWithMetadataAsync(cancellationToken);
        if (rate > 0)
        {
            return Ok(new SettingValueResponseDto { Value = rate, LastUpdated = updatedAt });
        }

        return Ok(new SettingValueResponseDto { Value = 0m, LastUpdated = null });
    }

    [HttpPost("exchange-rate")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> SetExchangeRateAsync(
        [FromBody] SetExchangeRateRequest request,
        CancellationToken cancellationToken = default,
        [FromServices] Inventory.Module.Data.InventoryDbContext? inventoryDbContext = null)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar la configuración de tasa de cambio.");
        }
        var nonBcvError = await EffectiveExchangeRateHelper.ValidateBcvMutationAllowedAsync(
            _monetaryProfileService,
            cancellationToken);
        if (nonBcvError is not null)
        {
            return this.ApiBadRequest(nonBcvError);
        }
        if (request.Value <= 0 || request.Value > 1_000_000m)
            return this.ApiBadRequest("La tasa de cambio debe ser mayor a cero y menor o igual a 1.000.000.");

        var roundedRate = Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(request.Value);

        // Audit Round 2 (#2): same advisory lock as sync-bcv/BcvExchangeRateJob so a manual
        // upsert cannot race an automatic insert for today's date (PK violation). On
        // non-Postgres providers TryAcquireAsync is a safe no-op. Direct constructions
        // without DI (unit tests) pass no context and keep the previous unlocked behavior.
        if (inventoryDbContext != null)
        {
            bool lockAcquired = await BcvSyncAdvisoryLock.TryAcquireAsync(inventoryDbContext, cancellationToken);
            if (!lockAcquired)
            {
                await BcvSyncAdvisoryLock.ReleaseAsync(inventoryDbContext, lockAcquired);
                return this.ApiProblem(
                    "Ya hay una sincronización del BCV en curso. Intente nuevamente en unos segundos.",
                    StatusCodes.Status409Conflict,
                    "Conflict");
            }

            try
            {
                if (_writeService != null)
                {
                    await _writeService.UpsertTodayRateAsync(roundedRate, cancellationToken);
                }

                return Ok(new SettingValueResponseDto { Value = roundedRate, LastUpdated = DateTime.UtcNow });
            }
            finally
            {
                await BcvSyncAdvisoryLock.ReleaseAsync(inventoryDbContext, lockAcquired);
            }
        }

        if (_writeService != null)
        {
            await _writeService.UpsertTodayRateAsync(roundedRate, cancellationToken);
        }

        return Ok(new SettingValueResponseDto { Value = roundedRate, LastUpdated = DateTime.UtcNow });
    }

    [HttpGet("timezone")]
    public async Task<ActionResult> GetTimeZoneAsync(CancellationToken cancellationToken = default)
    {
        var tzId = await _timeZoneProvider.GetTimeZoneIdAsync(cancellationToken);
        return Ok(new TimeZoneSettingResponseDto { Id = tzId ?? string.Empty });
    }

    [HttpPost("timezone")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> SetTimeZoneAsync([FromBody] SetTimeZoneRequest? request, CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar la zona horaria.");
        }

        var timeZoneId = request?.Id?.Trim();
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return this.ApiBadRequest("El identificador de zona horaria es obligatorio.");
        }

        if (!Core.Helpers.TimeZoneHelper.TryGetValidTimeZone(timeZoneId, out _))
        {
            return this.ApiBadRequest("La zona horaria especificada no es válida.");
        }

        await _settingsService.SetSettingAsync("SelectedTimeZoneId", timeZoneId);
        _timeZoneProvider.Invalidate();
        return Ok(new TimeZoneSettingResponseDto { Id = timeZoneId });
    }
}

public class SetExchangeRateRequest
{
    public decimal Value { get; set; }
}

public class SetTimeZoneRequest
{
    public string? Id { get; set; }
}

public class SettingValueResponseDto
{
    public decimal Value { get; set; }
    public DateTime? LastUpdated { get; set; }
}

public class TimeZoneSettingResponseDto
{
    public string Id { get; set; } = string.Empty;
}
