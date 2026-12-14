using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Core.Common;
using Core.DTOs;
using Core.Helpers;
using Core.Interfaces;

namespace Backend.API.Services;

/// <summary>
/// Resolves the effective daily exchange rate and enforces BCV-only write/sync guards according to
/// the active <see cref="MonetaryProfileDto"/>, matching <c>ExchangeRateAnchorService</c> semantics.
/// </summary>
public static class EffectiveExchangeRateHelper
{
    private const string UsdCode = "USD";
    private const string VesCode = "VES";

    public static async Task<ExchangeRateTodayResponseDto> GetTodayEffectiveRateAsync(
        IExchangeRateHistoryService historyService,
        ITimeZoneProvider timeZoneProvider,
        IMonetaryProfileService? monetaryProfileService,
        ICurrencyRateService? currencyRateService,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(historyService);
        ArgumentNullException.ThrowIfNull(timeZoneProvider);

        var profile = await ReadProfileOrDefaultDualAsync(monetaryProfileService, cancellationToken);
        var tz = await timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);

        if (profile.Mode == MonetaryMode.Single)
        {
            var nowUtc = DateTime.UtcNow;
            var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz);
            return new ExchangeRateTodayResponseDto
            {
                Value = 1m,
                Date = DateOnly.FromDateTime(nowLocal),
                UpdatedAt = nowUtc,
                UpdatedAtLocal = nowLocal
            };
        }

        string? primary = CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode);
        string? secondary = CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode);

        if (IsBcvDualProfile(profile.Mode, primary, secondary))
        {
            return await GetTodayBcvRateAsync(historyService, tz, cancellationToken);
        }

        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz));
        if (currencyRateService is null || string.IsNullOrEmpty(primary) || string.IsNullOrEmpty(secondary))
        {
            return FailClosedDto(localToday);
        }

        CurrencyRateQuote? quote;
        try
        {
            quote = await currencyRateService.GetRateAsync(primary, secondary, null, cancellationToken);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            return FailClosedDto(localToday);
        }

        if (quote is null)
        {
            return FailClosedDto(localToday);
        }

        decimal effectiveRate = PricingCalculator.RoundExchangeRate(quote.Rate, PricingCalculator.ManualRateDecimals);
        DateOnly effectiveDate = quote.RateDate != default ? quote.RateDate : localToday;
        if (effectiveRate <= 0m)
        {
            return FailClosedDto(effectiveDate);
        }

        DateTime effectiveUtc = await TryResolvePairUpdatedAtUtcAsync(
            currencyRateService,
            primary,
            secondary,
            effectiveDate,
            cancellationToken) ?? DateTime.UtcNow;
        DateTime effectiveLocal = TimeZoneInfo.ConvertTimeFromUtc(effectiveUtc, tz);

        return new ExchangeRateTodayResponseDto
        {
            Value = effectiveRate,
            Date = effectiveDate,
            UpdatedAt = effectiveUtc,
            UpdatedAtLocal = effectiveLocal
        };
    }

    public static async Task<string?> ValidateBcvMutationAllowedAsync(
        IMonetaryProfileService? monetaryProfileService,
        CancellationToken cancellationToken = default)
    {
        if (monetaryProfileService is null)
        {
            return null;
        }

        var profile = await monetaryProfileService.GetAsync(cancellationToken);
        string primary = CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode)
            ?? (string.IsNullOrWhiteSpace(profile.PrimaryCurrencyCode) ? UsdCode : profile.PrimaryCurrencyCode.Trim().ToUpperInvariant());

        if (profile.Mode == MonetaryMode.Single)
        {
            return $"El modo de moneda única ({primary}) utiliza la tasa identidad 1 y no admite actualizaciones manuales ni sincronización BCV de tasa de cambio.";
        }

        string secondary = CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode)
            ?? (string.IsNullOrWhiteSpace(profile.SecondaryCurrencyCode) ? string.Empty : profile.SecondaryCurrencyCode.Trim().ToUpperInvariant());

        if (IsBcvDualProfile(profile.Mode, primary, secondary))
        {
            return null;
        }

        string pairLabel = string.IsNullOrEmpty(secondary) ? primary : $"{primary}/{secondary}";
        return $"Las actualizaciones de tasa BCV solo aplican al perfil Dual USD/VES (perfil activo: {pairLabel}). Configure la tasa manual del par de monedas en Configuración > Tasas manuales por par.";
    }

    private static async Task<ExchangeRateTodayResponseDto> GetTodayBcvRateAsync(
        IExchangeRateHistoryService historyService,
        TimeZoneInfo tz,
        CancellationToken cancellationToken)
    {
        var today = TimeZoneHelper.GetVenezuelaDate();
        var (rate, date, updatedAt) = await historyService.GetTodayRateWithMetadataAsync(cancellationToken);

        if (updatedAt == null && rate == 0m)
        {
            return FailClosedDto(today);
        }

        DateTime? utc = updatedAt.HasValue
            ? (updatedAt.Value.Kind == DateTimeKind.Utc
                ? updatedAt.Value
                : DateTime.SpecifyKind(updatedAt.Value, DateTimeKind.Utc))
            : null;
        DateTime? local = utc.HasValue ? TimeZoneInfo.ConvertTimeFromUtc(utc.Value, tz) : null;

        return new ExchangeRateTodayResponseDto
        {
            Value = rate,
            Date = date,
            UpdatedAt = utc,
            UpdatedAtLocal = local
        };
    }

    private static async Task<DateTime?> TryResolvePairUpdatedAtUtcAsync(
        ICurrencyRateService currencyRateService,
        string primary,
        string secondary,
        DateOnly rateDate,
        CancellationToken cancellationToken)
    {
        var rates = await currencyRateService.GetManualRatesAsync(rateDate, cancellationToken);
        if (rates is null || rates.Count == 0)
        {
            return null;
        }

        var direct = rates.FirstOrDefault(r =>
            string.Equals(r.FromCurrencyCode, primary, StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.ToCurrencyCode, secondary, StringComparison.OrdinalIgnoreCase));
        var match = direct ?? rates.FirstOrDefault(r =>
            string.Equals(r.FromCurrencyCode, secondary, StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.ToCurrencyCode, primary, StringComparison.OrdinalIgnoreCase));

        if (match is null || match.UpdatedAtUtc == default)
        {
            return null;
        }

        return match.UpdatedAtUtc.Kind == DateTimeKind.Utc
            ? match.UpdatedAtUtc
            : DateTime.SpecifyKind(match.UpdatedAtUtc, DateTimeKind.Utc);
    }

    private static async Task<MonetaryProfileDto> ReadProfileOrDefaultDualAsync(
        IMonetaryProfileService? monetaryProfileService,
        CancellationToken cancellationToken)
    {
        if (monetaryProfileService is null)
        {
            return new MonetaryProfileDto
            {
                Mode = MonetaryMode.Dual,
                PrimaryCurrencyCode = UsdCode,
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = VesCode,
                SecondaryCurrencySymbol = "Bs.S",
                IsConfigured = false
            };
        }

        return await monetaryProfileService.GetAsync(cancellationToken);
    }

    private static bool IsBcvDualProfile(MonetaryMode mode, string? primary, string? secondary)
        => mode == MonetaryMode.Dual
            && string.Equals(primary, UsdCode, StringComparison.Ordinal)
            && string.Equals(secondary, VesCode, StringComparison.Ordinal);

    private static ExchangeRateTodayResponseDto FailClosedDto(DateOnly date)
        => new()
        {
            Value = 0m,
            Date = date,
            UpdatedAt = null,
            UpdatedAtLocal = null
        };
}
