using Core.DTOs;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public interface ISettingsService
{
    Task<string> GetTimeZoneAsync();
    Task SetTimeZoneAsync(string timeZoneId);
    Task<string> GetCurrencyFormatAsync();
    Task SetCurrencyFormatAsync(string format);
    Task<bool> GetAllowNegativeStockAsync();
    Task SetAllowNegativeStockAsync(bool allowed);

    /// <summary>S4: automatiza el vuelto en Bs.S para cobros 100% Bs.S; default true.</summary>
    Task<bool> GetAutoBsSChangeEnabledAsync() => Task.FromResult(true);

    Task SetAutoBsSChangeEnabledAsync(bool enabled) => Task.CompletedTask;

    /// <summary>Tolerancias configurables de cobro y vuelto en Bs.S (rango 0.00–50.00).</summary>
    Task<CheckoutToleranceSettingsDto> GetCheckoutTolerancesAsync()
        => Task.FromResult(new CheckoutToleranceSettingsDto());

    Task<CheckoutToleranceSettingsDto> SetCheckoutTolerancesAsync(CheckoutToleranceSettingsDto settings)
        => Task.FromResult(settings);

    /// <summary>
    /// 8.184-T3 (S4): políticas globales de precios y redondeo (regla USD, regla de efectivo Bs.S y
    /// toggle de protección de margen) para precargar los selectores del modal de producto. El
    /// fallback silencioso ante error es el default del sistema: ExactMath / ExactMath / piso activo.
    /// </summary>
    Task<PricingPoliciesDto> GetPricingPoliciesAsync();

    /// <summary>
    /// Comisiones del adelanto de efectivo por canal (transferencia y efectivo). Un valor 0
    /// significa "no configurada"; el coordinador rechaza el adelanto hasta que un Admin guarde
    /// ambos canales con un porcentaje mayor a cero.
    /// </summary>
    Task<CashAdvanceCommissionSettingsDto> GetCashAdvanceCommissionAsync();

    Task SetCashAdvanceCommissionAsync(CashAdvanceCommissionSettingsDto settings);

    Task<int> GetAdvanceExpirationDaysAsync() => Task.FromResult(0);

    Task<int> SetAdvanceExpirationDaysAsync(int days) => Task.FromResult(days);

    /// <summary>Fase 2 (Devoluciones): plazo máximo configurable en días (0 = ilimitado).</summary>
    Task<int> GetReturnWindowDaysAsync() => Task.FromResult(0);

    Task<int> SetReturnWindowDaysAsync(int days) => Task.FromResult(days);

    Task<ManualPriceOverridePolicyDto> GetManualPriceOverridePolicyAsync()
        => Task.FromResult(new ManualPriceOverridePolicyDto());

    Task<ManualPriceOverridePolicyDto> SetManualPriceOverridePolicyAsync(System.Collections.Generic.IReadOnlyList<string> allowedRoles)
        => Task.FromResult(new ManualPriceOverridePolicyDto { AllowedRoles = new System.Collections.Generic.List<string>(allowedRoles) });

    /// <summary>
    /// 8.184-T4 (S2): persiste las políticas globales de precios y redondeo. Los TRES campos viajan
    /// juntos (el endpoint reemplaza el bloque completo); un fallo propaga la excepción para que la
    /// UI revierta al último estado aplicado (molde SetAllowNegativeStockAsync).
    /// </summary>
    Task SetPricingPoliciesAsync(PricingPoliciesDto policies);

    Task RestartSystemAsync();
}
