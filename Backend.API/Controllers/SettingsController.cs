using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Backend.API.Attributes;
using Backend.API.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Controllers;

[RequireSecurityStampValidation]
[Authorize(Roles = "Admin,Manager")]
[ApiController]
[Route("api/[controller]")]
public class SettingsController : ControllerBase
{
    private readonly ISystemSettingsService _settingsService;
    private readonly Core.Interfaces.ICurrentUserService _currentUserService;
    private readonly IExchangeRateHistoryService _historyService;
    private readonly IExchangeRateWriteService? _writeService;
    private readonly ITimeZoneProvider _timeZoneProvider;
    private readonly Microsoft.AspNetCore.SignalR.IHubContext<Backend.API.Hubs.ExchangeRateHub>? _hubContext;
    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache? _cache;
    private readonly IMonetaryProfileService? _monetaryProfileService;
    private readonly ICurrencyRateService? _currencyRateService;
    private readonly IMonetaryTransitionGuard? _monetaryTransitionGuard;
    private readonly IMonetaryPaymentMethodSeeder? _monetaryPaymentMethodSeeder;
    private readonly IManualPricePolicy _manualPricePolicy;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public SettingsController(
        ISystemSettingsService settingsService,
        Core.Interfaces.ICurrentUserService currentUserService,
        IExchangeRateHistoryService historyService,
        IExchangeRateWriteService? writeService = null,
        ITimeZoneProvider? timeZoneProvider = null,
        Microsoft.AspNetCore.SignalR.IHubContext<Backend.API.Hubs.ExchangeRateHub>? hubContext = null,
        Microsoft.Extensions.Caching.Memory.IMemoryCache? cache = null,
        IMonetaryProfileService? monetaryProfileService = null,
        ICurrencyRateService? currencyRateService = null,
        IMonetaryTransitionGuard? monetaryTransitionGuard = null,
        IMonetaryPaymentMethodSeeder? monetaryPaymentMethodSeeder = null,
        IManualPricePolicy? manualPricePolicy = null)
    {
        _settingsService = settingsService;
        _currentUserService = currentUserService;
        _historyService = historyService;
        _writeService = writeService;
        _timeZoneProvider = timeZoneProvider ?? new Core.Services.TimeZoneProvider(settingsService);
        _hubContext = hubContext;
        _cache = cache;
        _monetaryProfileService = monetaryProfileService;
        _currencyRateService = currencyRateService;
        _monetaryTransitionGuard = monetaryTransitionGuard;
        _monetaryPaymentMethodSeeder = monetaryPaymentMethodSeeder;
        _manualPricePolicy = manualPricePolicy ?? new Core.Services.ManualPricePolicy(settingsService);
    }

    [HttpGet("exchange-rate")]
    public async Task<ActionResult> GetExchangeRateAsync(CancellationToken cancellationToken = default)
    {
        var (rate, _, updatedAt) = await _historyService.GetTodayRateWithMetadataAsync(cancellationToken);
        if (rate > 0)
        {
            return Ok(new SettingValueResponseDto { Value = rate, LastUpdated = updatedAt });
        }

        var settingValue = await _settingsService.GetSettingAsync("ExchangeRate");
        if (settingValue == null)
            return Ok(new SettingValueResponseDto { Value = 0m, LastUpdated = null });

        if (decimal.TryParse(settingValue, System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var parsedRate))
        {
            return Ok(new SettingValueResponseDto { Value = parsedRate, LastUpdated = null });
        }

        return Ok(new SettingValueResponseDto { Value = 0m, LastUpdated = null });
    }

    [HttpPost("exchange-rate")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> SetExchangeRateAsync([FromBody] SetExchangeRateRequest request, CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar la configuración de tasa de cambio.");
        }
        if (request.Value <= 0 || request.Value > 1_000_000m)
            return this.ApiBadRequest("La tasa de cambio debe ser mayor a cero y menor o igual a 1.000.000.");

        var roundedRate = Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(request.Value);

        await _settingsService.SetSettingAsync("ExchangeRate", roundedRate.ToString(System.Globalization.CultureInfo.InvariantCulture));

        if (_writeService != null)
        {
            await _writeService.UpsertTodayRateAsync(roundedRate, cancellationToken);
        }

        var todayDate = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
        _cache?.Remove($"er_today_{todayDate:yyyy-MM-dd}");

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

    [HttpGet("cash-advance-commission")]
    [ProducesResponseType(typeof(CashAdvanceCommissionSettingsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<CashAdvanceCommissionSettingsDto>> GetCashAdvanceCommissionAsync(
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        var transfer = await ReadCommissionPctAsync(Core.Constants.SettingKeys.CashAdvanceTransferCommissionPct);
        var cash = await ReadCommissionPctAsync(Core.Constants.SettingKeys.CashAdvanceCashCommissionPct);

        return Ok(new CashAdvanceCommissionSettingsDto
        {
            TransferCommissionPct = transfer,
            CashCommissionPct = cash
        });
    }

    [HttpPut("cash-advance-commission")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(typeof(CashAdvanceCommissionSettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<CashAdvanceCommissionSettingsDto>> SetCashAdvanceCommissionAsync(
        [FromBody] CashAdvanceCommissionSettingsDto request,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar las comisiones de adelanto de efectivo.");
        }

        if (request is null)
        {
            return this.ApiBadRequest("La configuración de comisiones de adelanto es obligatoria.");
        }

        if (request.TransferCommissionPct <= 0m || request.TransferCommissionPct > 100m)
        {
            return this.ApiBadRequest("La comisión de transferencia debe ser mayor a cero y menor o igual a 100.");
        }

        if (request.CashCommissionPct <= 0m || request.CashCommissionPct > 100m)
        {
            return this.ApiBadRequest("La comisión de efectivo debe ser mayor a cero y menor o igual a 100.");
        }

        await _settingsService.SetSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Core.Constants.SettingKeys.CashAdvanceTransferCommissionPct] =
                request.TransferCommissionPct.ToString(CultureInfo.InvariantCulture),
            [Core.Constants.SettingKeys.CashAdvanceCashCommissionPct] =
                request.CashCommissionPct.ToString(CultureInfo.InvariantCulture)
        });

        return Ok(new CashAdvanceCommissionSettingsDto
        {
            TransferCommissionPct = request.TransferCommissionPct,
            CashCommissionPct = request.CashCommissionPct
        });
    }

    private async Task<decimal> ReadCommissionPctAsync(string key)
    {
        var value = await _settingsService.GetSettingAsync(key);
        return decimal.TryParse(
                   value,
                   NumberStyles.Number,
                   CultureInfo.InvariantCulture,
                   out var percentage) &&
               percentage > 0m
            ? percentage
            : 0m;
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

    [HttpPut("currency-format")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> SetCurrencyFormatAsync([FromBody] SetCurrencyFormatRequest request, CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar el formato de moneda.");
        }

        if (string.IsNullOrWhiteSpace(request?.Format) ||
            (!request.Format.Equals("Venezuelan", StringComparison.OrdinalIgnoreCase) &&
             !request.Format.Equals("International", StringComparison.OrdinalIgnoreCase)))
        {
            return this.ApiBadRequest("El formato debe ser 'Venezuelan' o 'International'.");
        }

        var normalizedFormat = request.Format.Equals("International", StringComparison.OrdinalIgnoreCase)
            ? "International"
            : "Venezuelan";

        await _settingsService.SetSettingAsync("CurrencyFormat", normalizedFormat);

        if (_hubContext != null)
        {
            await _hubContext.Clients.All.SendAsync("OnCurrencyFormatUpdated", normalizedFormat, cancellationToken);
        }

        return Ok(new CurrencyFormatResponseDto { Format = normalizedFormat, LastUpdated = DateTime.UtcNow });
    }

    [HttpGet("allow-negative-stock")]
    public async Task<ActionResult> GetAllowNegativeStockAsync(CancellationToken cancellationToken = default)
    {
        var value = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.AllowNegativeStock);
        var allowed = bool.TryParse(value, out var parsed) && parsed;
        return Ok(new AllowNegativeStockResponseDto { Allowed = allowed });
    }

    [HttpPut("allow-negative-stock")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> SetAllowNegativeStockAsync([FromBody] SetAllowNegativeStockRequest request, CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar esta configuración.");
        }

        await _settingsService.SetSettingAsync(Core.Constants.SettingKeys.AllowNegativeStock, request.Allowed.ToString());
        return Ok(new AllowNegativeStockResponseDto { Allowed = request.Allowed });
    }

    [HttpGet("manual-price-override-roles")]
    public async Task<ActionResult<ManualPriceOverridePolicyDto>> GetManualPriceOverrideRolesAsync(CancellationToken cancellationToken = default)
    {
        var allowedRoles = await _manualPricePolicy.GetAllowedRolesAsync(cancellationToken);
        var currentRole = User?.IsInRole("Admin") == true ? UserRole.Admin
            : User?.IsInRole("Manager") == true ? UserRole.Manager
            : User?.IsInRole("Cashier") == true ? UserRole.Cashier
            : _currentUserService.UserRole;

        return Ok(new ManualPriceOverridePolicyDto
        {
            AllowedRoles = allowedRoles.Select(r => r.ToString()).ToList(),
            CanDirectOverrideManualPrice = currentRole.HasValue && allowedRoles.Contains(currentRole.Value)
        });
    }

    [HttpPut("manual-price-override-roles")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<ManualPriceOverridePolicyDto>> SetManualPriceOverrideRolesAsync(
        [FromBody] UpdateManualPriceOverridePolicyRequest? request,
        CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar esta configuración.");
        }

        if (request is null)
        {
            return this.ApiBadRequest("Debe especificar la lista de roles permitidos para precio manual.");
        }

        try
        {
            var normalized = await _manualPricePolicy.SetAllowedRolesAsync(request.AllowedRoles, cancellationToken);
            return Ok(new ManualPriceOverridePolicyDto
            {
                AllowedRoles = normalized.Select(r => r.ToString()).ToList(),
                CanDirectOverrideManualPrice = true
            });
        }
        catch (ArgumentException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }
    }

    // 8.184-T1 (S1): políticas globales de precios y redondeo. GET resuelve defaults si la clave
    // falta o es ilegible (ExactMath / ExactMath / protección de margen ACTIVADA); PUT valida la
    // whitelist de enums definidos y persiste por NOMBRE. SIN SignalR v1 (supuesto): la lectura
    // ocurre al abrir cada superficie (molde allow-negative-stock).
    [HttpGet("pricing-policies")]
    public async Task<ActionResult> GetPricingPoliciesAsync(CancellationToken cancellationToken = default)
    {
        var usdRule = await GetStoredRoundingRuleAsync(Core.Constants.SettingKeys.Pricing.DefaultUsdRoundingRule, RoundingRuleType.ExactMath);
        var cashRule = await GetStoredRoundingRuleAsync(Core.Constants.SettingKeys.Pricing.DefaultCashBsRoundingRule, RoundingRuleType.ExactMath);

        var floorValue = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor);
        var enforceFloor = !bool.TryParse(floorValue, out var parsedFloor) || parsedFloor;

        return Ok(new PricingPoliciesDto
        {
            UsdRoundingRule = usdRule,
            CashBsRoundingRule = cashRule,
            EnforceMinimumMarginFloor = enforceFloor
        });
    }

    [HttpPut("pricing-policies")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> SetPricingPoliciesAsync([FromBody] PricingPoliciesDto request, CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar las políticas de precios.");
        }

        // Whitelist estricta: solo reglas definidas del contrato de redondeo (S1).
        if (request is null ||
            !Enum.IsDefined(request.UsdRoundingRule) ||
            !Enum.IsDefined(request.CashBsRoundingRule))
        {
            return this.ApiBadRequest("Las reglas de redondeo deben ser valores válidos del contrato de políticas de precios.");
        }

        await _settingsService.SetSettingAsync(Core.Constants.SettingKeys.Pricing.DefaultUsdRoundingRule, request.UsdRoundingRule.ToString());
        await _settingsService.SetSettingAsync(Core.Constants.SettingKeys.Pricing.DefaultCashBsRoundingRule, request.CashBsRoundingRule.ToString());
        await _settingsService.SetSettingAsync(Core.Constants.SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor, request.EnforceMinimumMarginFloor.ToString());

        return Ok(new PricingPoliciesDto
        {
            UsdRoundingRule = request.UsdRoundingRule,
            CashBsRoundingRule = request.CashBsRoundingRule,
            EnforceMinimumMarginFloor = request.EnforceMinimumMarginFloor
        });
    }

    // 8.211-T3c3a (S11): vista de onboarding de instalación nueva. Manager puede leer si el
    // perfil está configurado y si la moneda base todavía puede elegirse; una guarda ausente o
    // con datos financieros solo bloquea la base, nunca los símbolos.
    [HttpGet("monetary-setup-status")]
    public async Task<ActionResult> GetMonetarySetupStatusAsync(CancellationToken cancellationToken = default)
    {
        var service = _monetaryProfileService
            ?? throw new InvalidOperationException("El servicio de perfil monetario no está configurado.");

        var profile = await service.GetAsync(cancellationToken);
        var canConfigure = _monetaryTransitionGuard is not null
            && !await _monetaryTransitionGuard.HasFinancialDataAsync(cancellationToken);

        return Ok(new MonetarySetupStatusDto
        {
            IsConfigured = profile.IsConfigured,
            CanConfigureMonetaryProfile = canConfigure,
            Profile = profile
        });
    }

    // 8.211-T1 (S1/S3): perfil monetario configurable. GET queda cubierto por la política de clase
    // (Admin/Manager); PUT exige Admin y el guard CanMutateSettings. F1 no emite SignalR ni toca
    // flujos financieros: solo almacena la configuración para las fases posteriores.
    // 8.211-T3c3a (S11): antes de persistir se compara la base (modo y códigos) contra el perfil
    // vigente; con datos financieros solo se permiten cambios de símbolos.
    // 8.211-T3c3b3 (S7/S11): en una instalación sin datos financieros, guardar un perfil Single
    // prepara el catálogo de métodos de pago en la moneda primaria (paso idempotente aparte).
    [HttpGet("monetary-profile")]
    public async Task<ActionResult> GetMonetaryProfileAsync(CancellationToken cancellationToken = default)
    {
        var service = _monetaryProfileService
            ?? throw new InvalidOperationException("El servicio de perfil monetario no está configurado.");

        return Ok(await service.GetAsync(cancellationToken));
    }

    [HttpPut("monetary-profile")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> SetMonetaryProfileAsync(
        [FromBody] MonetaryProfileDto? profile,
        CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar el perfil monetario.");
        }

        if (profile is null)
        {
            return this.ApiBadRequest("El perfil monetario es obligatorio.");
        }

        var service = _monetaryProfileService
            ?? throw new InvalidOperationException("El servicio de perfil monetario no está configurado.");

        // 8.211-T6-U10: hold the advisory lock before reading the current profile, so the
        // comparison and the save use the same serialized view.
        await using var transitionLock = _monetaryTransitionGuard is null
            ? null
            : await _monetaryTransitionGuard.AcquireTransitionLockAsync(cancellationToken);

        var currentProfile = await service.GetAsync(cancellationToken);

        // 8.211-T3c3b3: the probe feeds both the base-change guard and the catalog seeding gate,
        // so a single read decides whether this install is still fresh.
        bool? hasFinancialData = _monetaryTransitionGuard is null
            ? null
            : await _monetaryTransitionGuard.HasFinancialDataAsync(cancellationToken);

        if (ChangesMonetaryBase(currentProfile, profile))
        {
            if (hasFinancialData is null)
            {
                return this.ApiBadRequest("No se pudo verificar si la instalación tiene datos financieros; el cambio de moneda base está bloqueado.");
            }

            if (hasFinancialData.Value)
            {
                return this.ApiBadRequest("No se puede cambiar el modo ni la moneda base porque ya existen datos financieros. La moneda base solo puede cambiarse en una instalación nueva o mediante una migración explícita.");
            }
        }

        MonetaryProfileDto saved;
        try
        {
            saved = await service.SaveAsync(profile, cancellationToken);
        }
        catch (ArgumentException exception)
        {
            return this.ApiBadRequest(exception.Message);
        }

        // Never seed over financial history: the seeder rewrites catalog rows, so it only runs
        // when the same probe that authorized a fresh-install base change says the install is
        // empty. The seeder itself also no-ops for Dual and unsupported Single currencies.
        if (_monetaryPaymentMethodSeeder is not null && hasFinancialData == false)
        {
            await _monetaryPaymentMethodSeeder.EnsureForProfileAsync(saved, cancellationToken);
        }

        return Ok(saved);
    }

    /// <summary>
    /// 8.211-T3c3a (S11): a base change is any difference in the monetary mode or in a currency
    /// code. Symbols are presentation-only. Codes compare canonically (Bs.S/BsS resolve to VES);
    /// an unrecognized requested value is left to the profile service so its domain message wins.
    /// </summary>
    private static bool ChangesMonetaryBase(MonetaryProfileDto current, MonetaryProfileDto requested)
    {
        if (Enum.IsDefined(requested.Mode) && current.Mode != requested.Mode)
        {
            return true;
        }

        return ChangesCurrencyCode(current.PrimaryCurrencyCode, requested.PrimaryCurrencyCode)
            || ChangesCurrencyCode(current.SecondaryCurrencyCode, requested.SecondaryCurrencyCode);
    }

    private static bool ChangesCurrencyCode(string? currentCode, string? requestedCode)
    {
        var requestedIso = CurrencyCodeNormalizer.NormalizeToIso(requestedCode);
        if (requestedIso is null)
        {
            return false;
        }

        var currentIso = CurrencyCodeNormalizer.NormalizeToIso(currentCode);
        return !string.Equals(currentIso, requestedIso, StringComparison.Ordinal);
    }

    // 8.211-T2a (S4): tasas manuales por par/fecha. GET queda cubierto por la política de clase
    // (Admin/Manager); PUT exige Admin y el guard CanMutateSettings. F2a solo persiste y expone la
    // configuración: la integración con checkout, ventas, caja y clientes es F3.
    [HttpGet("manual-currency-rates")]
    public async Task<ActionResult> GetManualCurrencyRatesAsync(
        [FromQuery] DateOnly? date = null,
        CancellationToken cancellationToken = default)
    {
        var service = _currencyRateService
            ?? throw new InvalidOperationException("El servicio de tasas manuales de moneda no está configurado.");

        return Ok(await service.GetManualRatesAsync(date, cancellationToken));
    }

    [HttpPut("manual-currency-rates")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> SetManualCurrencyRateAsync(
        [FromBody] ManualCurrencyRateRequest? request,
        CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar las tasas manuales de moneda.");
        }

        if (request is null)
        {
            return this.ApiBadRequest("La tasa manual de moneda es obligatoria.");
        }

        var service = _currencyRateService
            ?? throw new InvalidOperationException("El servicio de tasas manuales de moneda no está configurado.");

        int? userId = int.TryParse(_currentUserService.UserId, out var parsedUserId) ? parsedUserId : null;

        try
        {
            return Ok(await service.SetManualRateAsync(request, userId, cancellationToken));
        }
        catch (ArgumentException exception)
        {
            return this.ApiBadRequest(exception.Message);
        }
    }

    /// <summary>
    /// 8.184-T1 (S1): lee una regla de redondeo almacenada por NOMBRE de enum; cualquier valor
    /// ausente, ilegible o fuera del contrato cae al default indicado.
    /// </summary>
    private async Task<RoundingRuleType> GetStoredRoundingRuleAsync(string key, RoundingRuleType fallback)
    {
        var stored = await _settingsService.GetSettingAsync(key);
        return Enum.TryParse<RoundingRuleType>(stored, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : fallback;
    }

    // 8.177-T2 (S3): razón social usada en el encabezado legal de las exportaciones del Kardex.
    [HttpGet("company-name")]
    public async Task<ActionResult> GetCompanyNameAsync(CancellationToken cancellationToken = default)
    {
        var value = await _settingsService.GetSettingAsync("CompanyLegalName");
        return Ok(new CompanyNameSettingResponseDto
        {
            Name = string.IsNullOrWhiteSpace(value) ? "COMMANDCENTER POS" : value
        });
    }

    [HttpPost("company-name")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> SetCompanyNameAsync([FromBody] SetCompanyNameRequest request, CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar la razón social.");
        }

        var value = request?.Name?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return this.ApiBadRequest("La razón social no puede estar vacía.");
        }

        if (value.Length > 120)
        {
            return this.ApiBadRequest("La razón social no puede exceder los 120 caracteres.");
        }

        await _settingsService.SetSettingAsync("CompanyLegalName", value);
        return Ok(new CompanyNameSettingResponseDto { Name = value });
    }

    [HttpGet("advance-expiration-days")]
    public async Task<ActionResult<AdvanceExpirationSettingDto>> GetAdvanceExpirationDaysAsync(
        [FromServices] Sales.Module.Interfaces.ICustomerCreditService? customerCreditService = null,
        CancellationToken cancellationToken = default)
    {
        if (customerCreditService != null)
        {
            int days = await customerCreditService.GetAdvanceExpirationDaysAsync(cancellationToken);
            return Ok(new AdvanceExpirationSettingDto { Days = days });
        }

        var raw = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.CustomerCredit.AdvanceExpirationDays);
        int fallbackDays = int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed >= 0
            ? parsed
            : 0;
        return Ok(new AdvanceExpirationSettingDto { Days = fallbackDays });
    }

    [HttpPost("advance-expiration-days")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<AdvanceExpirationSettingDto>> SetAdvanceExpirationDaysAsync(
        [FromBody] AdvanceExpirationSettingDto request,
        [FromServices] Sales.Module.Interfaces.ICustomerCreditService? customerCreditService = null,
        CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar la vigencia de anticipos.");
        }

        if (request == null || request.Days < 0 || request.Days > 3650)
        {
            return this.ApiBadRequest("La vigencia de anticipos debe ser un entero entre 0 y 3650 días.");
        }

        if (customerCreditService != null)
        {
            int saved = await customerCreditService.SetAdvanceExpirationDaysAsync(request.Days, cancellationToken);
            return Ok(new AdvanceExpirationSettingDto { Days = saved });
        }

        await _settingsService.SetSettingAsync(
            Core.Constants.SettingKeys.CustomerCredit.AdvanceExpirationDays,
            request.Days.ToString(CultureInfo.InvariantCulture));
        return Ok(new AdvanceExpirationSettingDto { Days = request.Days });
    }

    [HttpGet("return-window-days")]
    public async Task<ActionResult<ReturnWindowSettingDto>> GetReturnWindowDaysAsync(
        [FromServices] Sales.Module.Interfaces.ISalesReturnService? salesReturnService = null,
        CancellationToken cancellationToken = default)
    {
        if (salesReturnService != null)
        {
            int days = await salesReturnService.GetReturnWindowDaysAsync(cancellationToken);
            return Ok(new ReturnWindowSettingDto { Days = days });
        }

        var raw = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Returns.ReturnWindowDays);
        int fallbackDays = int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed >= 0
            ? parsed
            : 0;
        return Ok(new ReturnWindowSettingDto { Days = fallbackDays });
    }

    [HttpPost("return-window-days")]
    [HttpPut("return-window-days")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<ReturnWindowSettingDto>> SetReturnWindowDaysAsync(
        [FromBody] ReturnWindowSettingDto request,
        [FromServices] Sales.Module.Interfaces.ISalesReturnService? salesReturnService = null,
        CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar el plazo máximo de devoluciones.");
        }

        if (request == null || request.Days < 0 || request.Days > 3650)
        {
            return this.ApiBadRequest("El plazo máximo de devoluciones debe ser un entero entre 0 y 3650 días.");
        }

        if (salesReturnService != null)
        {
            int saved = await salesReturnService.SetReturnWindowDaysAsync(request.Days, cancellationToken);
            return Ok(new ReturnWindowSettingDto { Days = saved });
        }

        await _settingsService.SetSettingAsync(
            Core.Constants.SettingKeys.Returns.ReturnWindowDays,
            request.Days.ToString(CultureInfo.InvariantCulture));
        return Ok(new ReturnWindowSettingDto { Days = request.Days });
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

public class SetCurrencyFormatRequest
{
    public string Format { get; set; } = "Venezuelan";
}

public class SetAllowNegativeStockRequest
{
    public bool Allowed { get; set; }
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

public class CurrencyFormatResponseDto
{
    public string Format { get; set; } = string.Empty;
    public DateTime? LastUpdated { get; set; }
}

public class AllowNegativeStockResponseDto
{
    public bool Allowed { get; set; }
}

public class SetCompanyNameRequest
{
    public string Name { get; set; } = string.Empty;
}

public class CompanyNameSettingResponseDto
{
    public string Name { get; set; } = string.Empty;
}

