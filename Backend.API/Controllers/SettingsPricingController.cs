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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Controllers;

[RequireSecurityStampValidation]
[Authorize(Roles = "Admin,Manager")]
[ApiController]
[Route("api/settings")]
public class SettingsPricingController : ControllerBase
{
    private readonly ISystemSettingsService _settingsService;
    private readonly Core.Interfaces.ICurrentUserService _currentUserService;
    private readonly Microsoft.AspNetCore.SignalR.IHubContext<Backend.API.Hubs.ExchangeRateHub>? _hubContext;
    private readonly IManualPricePolicy _manualPricePolicy;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public SettingsPricingController(
        ISystemSettingsService settingsService,
        Core.Interfaces.ICurrentUserService currentUserService,
        Microsoft.AspNetCore.SignalR.IHubContext<Backend.API.Hubs.ExchangeRateHub>? hubContext = null,
        IManualPricePolicy? manualPricePolicy = null)
    {
        _settingsService = settingsService;
        _currentUserService = currentUserService;
        _hubContext = hubContext;
        _manualPricePolicy = manualPricePolicy ?? new Core.Services.ManualPricePolicy(settingsService);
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

    [HttpGet("auto-bss-change-enabled")]
    [ProducesResponseType(typeof(AutoBsSChangeEnabledResponseDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<AutoBsSChangeEnabledResponseDto>> GetAutoBsSChangeEnabledAsync(
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        var value = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Checkout.AutoBsSChangeEnabled);
        var enabled = !bool.TryParse(value, out var parsed) || parsed;
        return Ok(new AutoBsSChangeEnabledResponseDto { AutoBsSChangeEnabled = enabled });
    }

    [HttpPut("auto-bss-change-enabled")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(typeof(AutoBsSChangeEnabledResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AutoBsSChangeEnabledResponseDto>> SetAutoBsSChangeEnabledAsync(
        [FromBody] SetAutoBsSChangeEnabledRequest request,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar esta configuración.");
        }

        if (request is null)
        {
            return this.ApiBadRequest("La configuración de vuelto automático en Bs.S es obligatoria.");
        }

        await _settingsService.SetSettingAsync(
            Core.Constants.SettingKeys.Checkout.AutoBsSChangeEnabled,
            request.AutoBsSChangeEnabled.ToString());
        return Ok(new AutoBsSChangeEnabledResponseDto { AutoBsSChangeEnabled = request.AutoBsSChangeEnabled });
    }

    [HttpGet("checkout-tolerances")]
    [ProducesResponseType(typeof(CheckoutToleranceSettingsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<CheckoutToleranceSettingsDto>> GetCheckoutTolerancesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var underRaw = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Checkout.SaleUnderpaymentToleranceBsS);
        if (string.IsNullOrWhiteSpace(underRaw))
        {
            underRaw = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Checkout.CashBsSSettlementToleranceBsS);
        }

        var overRaw = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Checkout.SaleOverpaymentToleranceBsS);
        var changeShortRaw = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Checkout.ChangeShortfallToleranceBsS);
        var changeOverRaw = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Checkout.ChangeOverpaymentToleranceBsS);
        var electronicRaw = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.Checkout.ApplySaleTolerancesToElectronicMethods);

        return Ok(new CheckoutToleranceSettingsDto
        {
            SaleUnderpaymentToleranceBsS = ParseCheckoutToleranceOrDefault(underRaw, 1.00m),
            SaleOverpaymentToleranceBsS = ParseCheckoutToleranceOrDefault(overRaw, 1.00m),
            ChangeShortfallToleranceBsS = ParseCheckoutToleranceOrDefault(changeShortRaw, 1.00m),
            ChangeOverpaymentToleranceBsS = ParseCheckoutToleranceOrDefault(changeOverRaw, 1.00m),
            ApplySaleTolerancesToElectronicMethods = bool.TryParse(electronicRaw, out var parsedElectronic) && parsedElectronic
        });
    }

    [HttpPut("checkout-tolerances")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(typeof(CheckoutToleranceSettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<CheckoutToleranceSettingsDto>> SetCheckoutTolerancesAsync(
        [FromBody] CheckoutToleranceSettingsDto? request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Su rol no tiene permisos para actualizar las tolerancias de cobro y vuelto.");
        }

        if (request is null)
        {
            return this.ApiBadRequest("La configuración de tolerancias de cobro y vuelto es obligatoria.");
        }

        if (!IsValidCheckoutTolerance(request.SaleUnderpaymentToleranceBsS)
            || !IsValidCheckoutTolerance(request.SaleOverpaymentToleranceBsS)
            || !IsValidCheckoutTolerance(request.ChangeShortfallToleranceBsS)
            || !IsValidCheckoutTolerance(request.ChangeOverpaymentToleranceBsS))
        {
            return this.ApiBadRequest("Cada tolerancia debe estar entre 0.00 y 50.00 Bs.S.");
        }

        var normalized = new CheckoutToleranceSettingsDto
        {
            SaleUnderpaymentToleranceBsS = Core.Helpers.PricingCalculator.RoundToDigital(request.SaleUnderpaymentToleranceBsS),
            SaleOverpaymentToleranceBsS = Core.Helpers.PricingCalculator.RoundToDigital(request.SaleOverpaymentToleranceBsS),
            ChangeShortfallToleranceBsS = Core.Helpers.PricingCalculator.RoundToDigital(request.ChangeShortfallToleranceBsS),
            ChangeOverpaymentToleranceBsS = Core.Helpers.PricingCalculator.RoundToDigital(request.ChangeOverpaymentToleranceBsS),
            ApplySaleTolerancesToElectronicMethods = request.ApplySaleTolerancesToElectronicMethods
        };

        await _settingsService.SetSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Core.Constants.SettingKeys.Checkout.CashBsSSettlementToleranceBsS] =
                normalized.SaleUnderpaymentToleranceBsS.ToString("F2", CultureInfo.InvariantCulture),
            [Core.Constants.SettingKeys.Checkout.SaleUnderpaymentToleranceBsS] =
                normalized.SaleUnderpaymentToleranceBsS.ToString("F2", CultureInfo.InvariantCulture),
            [Core.Constants.SettingKeys.Checkout.SaleOverpaymentToleranceBsS] =
                normalized.SaleOverpaymentToleranceBsS.ToString("F2", CultureInfo.InvariantCulture),
            [Core.Constants.SettingKeys.Checkout.ChangeShortfallToleranceBsS] =
                normalized.ChangeShortfallToleranceBsS.ToString("F2", CultureInfo.InvariantCulture),
            [Core.Constants.SettingKeys.Checkout.ChangeOverpaymentToleranceBsS] =
                normalized.ChangeOverpaymentToleranceBsS.ToString("F2", CultureInfo.InvariantCulture),
            [Core.Constants.SettingKeys.Checkout.ApplySaleTolerancesToElectronicMethods] =
                normalized.ApplySaleTolerancesToElectronicMethods.ToString()
        });

        return Ok(normalized);
    }

    private static bool IsValidCheckoutTolerance(decimal value) => value >= 0.00m && value <= 50.00m;

    private static decimal ParseCheckoutToleranceOrDefault(string? raw, decimal defaultValue)
    {
        if (string.IsNullOrWhiteSpace(raw)
            || !decimal.TryParse(raw.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            || parsed < 0.00m
            || parsed > 50.00m)
        {
            return defaultValue;
        }

        return Core.Helpers.PricingCalculator.RoundToDigital(parsed);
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
}

public class SetCurrencyFormatRequest
{
    public string Format { get; set; } = "Venezuelan";
}

public class SetAllowNegativeStockRequest
{
    public bool Allowed { get; set; }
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

public class SetAutoBsSChangeEnabledRequest
{
    public bool AutoBsSChangeEnabled { get; set; } = true;
}

public class AutoBsSChangeEnabledResponseDto
{
    public bool AutoBsSChangeEnabled { get; set; } = true;
}
