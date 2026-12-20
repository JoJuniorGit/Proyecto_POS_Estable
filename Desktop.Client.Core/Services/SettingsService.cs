using Core.DTOs;
using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public class SettingsService : ISettingsService
{
    private readonly HttpClient _httpClient;

    public SettingsService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<string> GetTimeZoneAsync()
    {
        try
        {
            var response = await _httpClient.GetFromJsonAsync<TimeZoneResponse>("api/settings/timezone");
            return response?.Id ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public async Task SetTimeZoneAsync(string timeZoneId)
    {
        var request = new { Id = timeZoneId };
        using var response = await _httpClient.PostAsJsonAsync("api/settings/timezone", request);
        response.EnsureSuccessStatusCode();
    }

    public async Task<string> GetCurrencyFormatAsync()
    {
        try
        {
            var response = await _httpClient.GetFromJsonAsync<CurrencyFormatResponse>("api/settings/currency-format");
            return response?.Format ?? "Venezuelan";
        }
        catch
        {
            return "Venezuelan";
        }
    }

    public async Task SetCurrencyFormatAsync(string format)
    {
        var request = new { Format = format };
        using var response = await _httpClient.PutAsJsonAsync("api/settings/currency-format", request);
        response.EnsureSuccessStatusCode();
    }

    public async Task<bool> GetAllowNegativeStockAsync()
    {
        try
        {
            var response = await _httpClient.GetFromJsonAsync<AllowNegativeStockResponse>("api/settings/allow-negative-stock");
            return response?.Allowed ?? false;
        }
        catch
        {
            return false;
        }
    }

    public async Task SetAllowNegativeStockAsync(bool allowed)
    {
        var request = new { Allowed = allowed };
        using var response = await _httpClient.PutAsJsonAsync("api/settings/allow-negative-stock", request);
        response.EnsureSuccessStatusCode();
    }

    public async Task<bool> GetAutoBsSChangeEnabledAsync()
    {
        try
        {
            var response = await _httpClient.GetFromJsonAsync<AutoBsSChangeEnabledResponse>("api/settings/auto-bss-change-enabled");
            return response?.AutoBsSChangeEnabled ?? true;
        }
        catch
        {
            return true;
        }
    }

    public async Task SetAutoBsSChangeEnabledAsync(bool enabled)
    {
        var request = new { AutoBsSChangeEnabled = enabled };
        using var response = await _httpClient.PutAsJsonAsync("api/settings/auto-bss-change-enabled", request);
        response.EnsureSuccessStatusCode();
    }

    public async Task<CheckoutToleranceSettingsDto> GetCheckoutTolerancesAsync()
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<CheckoutToleranceSettingsDto>("api/settings/checkout-tolerances")
                   ?? new CheckoutToleranceSettingsDto();
        }
        catch
        {
            return new CheckoutToleranceSettingsDto();
        }
    }

    public async Task<CheckoutToleranceSettingsDto> SetCheckoutTolerancesAsync(CheckoutToleranceSettingsDto settings)
    {
        using var response = await _httpClient.PutAsJsonAsync("api/settings/checkout-tolerances", settings);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CheckoutToleranceSettingsDto>() ?? settings;
    }

    public async Task<ManualPriceOverridePolicyDto> GetManualPriceOverridePolicyAsync()
    {
        try
        {
            var response = await _httpClient.GetFromJsonAsync<ManualPriceOverridePolicyDto>("api/settings/manual-price-override-roles");
            return response ?? new ManualPriceOverridePolicyDto();
        }
        catch
        {
            return new ManualPriceOverridePolicyDto();
        }
    }

    public async Task<ManualPriceOverridePolicyDto> SetManualPriceOverridePolicyAsync(System.Collections.Generic.IReadOnlyList<string> allowedRoles)
    {
        var request = new UpdateManualPriceOverridePolicyRequest
        {
            AllowedRoles = new System.Collections.Generic.List<string>(allowedRoles)
        };
        using var response = await _httpClient.PutAsJsonAsync("api/settings/manual-price-override-roles", request);
        response.EnsureSuccessStatusCode();
        var updated = await response.Content.ReadFromJsonAsync<ManualPriceOverridePolicyDto>();
        return updated ?? new ManualPriceOverridePolicyDto { AllowedRoles = request.AllowedRoles };
    }

    // 8.184-T3 (S4): molde allow-negative-stock — lectura al abrir cada superficie; ante error o
    // respuesta vacía rigen los defaults del sistema (ExactMath / ExactMath / piso activo).
    public async Task<PricingPoliciesDto> GetPricingPoliciesAsync()
    {
        try
        {
            var response = await _httpClient.GetFromJsonAsync<PricingPoliciesDto>("api/settings/pricing-policies");
            return response ?? new PricingPoliciesDto();
        }
        catch
        {
            return new PricingPoliciesDto();
        }
    }

    // 8.184-T4 (S2): PUT del bloque completo (regla USD, regla de efectivo Bs.S y toggle de piso)
    // para el auto-guardado de Ajustes; EnsureSuccessStatusCode deja visible el fallo al ViewModel.
    public async Task SetPricingPoliciesAsync(PricingPoliciesDto policies)
    {
        using var response = await _httpClient.PutAsJsonAsync("api/settings/pricing-policies", policies);
        response.EnsureSuccessStatusCode();
    }

    public async Task<CashAdvanceCommissionSettingsDto> GetCashAdvanceCommissionAsync()
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<CashAdvanceCommissionSettingsDto>(
                       "api/settings/cash-advance-commission")
                   ?? new CashAdvanceCommissionSettingsDto();
        }
        catch
        {
            return new CashAdvanceCommissionSettingsDto();
        }
    }

    public async Task SetCashAdvanceCommissionAsync(CashAdvanceCommissionSettingsDto settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        using var response = await _httpClient.PutAsJsonAsync(
            "api/settings/cash-advance-commission",
            settings);
        response.EnsureSuccessStatusCode();
    }

    public async Task<int> GetAdvanceExpirationDaysAsync()
    {
        try
        {
            var result = await _httpClient.GetFromJsonAsync<AdvanceExpirationSettingDto>("api/settings/advance-expiration-days");
            return Math.Max(0, result?.Days ?? 0);
        }
        catch
        {
            return 0;
        }
    }

    public async Task<int> SetAdvanceExpirationDaysAsync(int days)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            "api/settings/advance-expiration-days",
            new AdvanceExpirationSettingDto { Days = days });
        response.EnsureSuccessStatusCode();
        var saved = await response.Content.ReadFromJsonAsync<AdvanceExpirationSettingDto>();
        return saved?.Days ?? days;
    }

    public async Task<int> GetReturnWindowDaysAsync()
    {
        try
        {
            var result = await _httpClient.GetFromJsonAsync<ReturnWindowSettingDto>("api/settings/return-window-days");
            return Math.Max(0, result?.Days ?? 0);
        }
        catch
        {
            return 0;
        }
    }

    public async Task<int> SetReturnWindowDaysAsync(int days)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            "api/settings/return-window-days",
            new ReturnWindowSettingDto { Days = days });
        response.EnsureSuccessStatusCode();
        var saved = await response.Content.ReadFromJsonAsync<ReturnWindowSettingDto>();
        return saved?.Days ?? days;
    }

    public async Task RestartSystemAsync()
    {
        using var response = await _httpClient.PostAsync("api/administration/restart", null);
        response.EnsureSuccessStatusCode();
    }

    private class TimeZoneResponse
    {
        public string Id { get; set; } = string.Empty;
    }

    private class CurrencyFormatResponse
    {
        public string Format { get; set; } = "Venezuelan";
    }

    private class AllowNegativeStockResponse
    {
        public bool Allowed { get; set; }
    }

    private class AutoBsSChangeEnabledResponse
    {
        public bool AutoBsSChangeEnabled { get; set; } = true;
    }
}
