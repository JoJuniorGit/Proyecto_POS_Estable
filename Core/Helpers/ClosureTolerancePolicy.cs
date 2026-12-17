using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.Constants;
using Core.Interfaces;

namespace Core.Helpers;

/// <summary>
/// Daily closure per-currency variance tolerances. USD uses the USD setting; every other
/// currency (Bs.S/VES, local or other) uses the Bs.S setting.
/// </summary>
public readonly record struct ClosureToleranceSettings(decimal UsdTolerance, decimal BsSTolerance)
{
    public static ClosureToleranceSettings Default => new(
        ClosureTolerancePolicy.DefaultUsdTolerance,
        ClosureTolerancePolicy.DefaultBsSTolerance);

    public decimal ForCurrency(string? currency)
        => ClosureTolerancePolicy.IsUsdCurrency(currency)
            ? UsdTolerance
            : BsSTolerance;
}

public static class ClosureTolerancePolicy
{
    public const decimal DefaultUsdTolerance = 0.05m;
    public const decimal DefaultBsSTolerance = 5.00m;

    // Legacy dotted aliases accepted only when the canonical key is absent.
    private const string UsdAliasKey = "DailyClosure.ToleranceUsd";
    private const string BsSAliasKey = "DailyClosure.ToleranceBsS";

    public static bool IsUsdCurrency(string? currency)
        => string.Equals(
            CurrencyCodeNormalizer.NormalizeToIso(currency),
            "USD",
            StringComparison.Ordinal);

    public static async Task<ClosureToleranceSettings> ResolveAsync(
        ISystemSettingsService? settingsService,
        CancellationToken cancellationToken = default)
    {
        if (settingsService is null)
        {
            return ClosureToleranceSettings.Default;
        }

        cancellationToken.ThrowIfCancellationRequested();
        string? usdRaw = await ReadRawAsync(settingsService, SettingKeys.DailyClosureToleranceUsd, UsdAliasKey);
        cancellationToken.ThrowIfCancellationRequested();
        string? bsSRaw = await ReadRawAsync(settingsService, SettingKeys.DailyClosureToleranceBsS, BsSAliasKey);

        return new ClosureToleranceSettings(
            ParseTolerance(usdRaw, DefaultUsdTolerance),
            ParseTolerance(bsSRaw, DefaultBsSTolerance));
    }

    public static decimal ParseTolerance(string? raw, decimal fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        return decimal.TryParse(
                raw.Trim(),
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out decimal parsed)
            && parsed >= 0m
                ? parsed
                : fallback;
    }

    private static async Task<string?> ReadRawAsync(
        ISystemSettingsService settingsService,
        string key,
        string aliasKey)
    {
        try
        {
            string? raw = await settingsService.GetSettingAsync(key);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                return raw;
            }

            return await settingsService.GetSettingAsync(aliasKey);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
