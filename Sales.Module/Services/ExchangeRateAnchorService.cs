using Core.Common;
using Core.Helpers;
using Core.Interfaces;
using Core.Logging;
using Microsoft.Extensions.Logging;
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

public enum ExchangeRateAnchorOutcome
{
    Accepted,
    Anchored,
    NoOfficialRate,
    Rejected,
    // 8.211-T3c3b1 (S4): Single mode short-circuits to an effective rate of 1 before validation.
    Identity
}

public sealed record ExchangeRateAnchorResult(
    decimal EffectiveRate,
    decimal ClientRate,
    decimal OfficialRate,
    decimal DeviationPct,
    decimal TolerancePct,
    ExchangeRateAnchorOutcome Outcome,
    // 8.211-T3c3c1 (S4): source of the official/effective rate so callers can distinguish BCV
    // from a manual pair without inferring it. Null when no official source was available.
    CurrencyRateSource? RateSource = null);

/// <summary>
/// 8.205 (C-01): política única de anclaje de tasa BCV compartida por SalesService y
/// CashDrawerController. Solo calcula y decide; el llamador conserva su contrato de excepción.
/// </summary>
public sealed class ExchangeRateAnchorService
{
    private const string UsdCode = "USD";
    private const string VesCode = "VES";

    private readonly IInventoryService? _inventoryService;
    private readonly ILogger? _logger;
    // 8.211-T3c3b1 (S4): optional profile lookup so Single mode can resolve identity before
    // any validation or BCV query. Null preserves the historical Dual behavior.
    private readonly IMonetaryProfileService? _monetaryProfileService;
    // 8.211-T3c3c1 (S4): manual per-pair quotes for Dual USD/{COP,MXN,EUR}. Null keeps the
    // historical BCV-only behavior and fails closed if a manual pair actually needs a rate.
    private readonly ICurrencyRateService? _currencyRateService;

    public ExchangeRateAnchorService(
        IInventoryService? inventoryService,
        ISystemSettingsService? settingsService,
        ILogger? logger = null,
        IMonetaryProfileService? monetaryProfileService = null,
        ICurrencyRateService? currencyRateService = null)
    {
        _inventoryService = inventoryService;
        _ = settingsService;
        _logger = logger;
        _monetaryProfileService = monetaryProfileService;
        _currencyRateService = currencyRateService;
    }

    public async Task<ExchangeRateAnchorResult> ResolveAsync(
        decimal clientRate,
        string contextLabel,
        int referenceId,
        CancellationToken cancellationToken = default)
    {
        // 8.211-T3c3b1 (S4): Single mode is an identity regime. Resolve it before the client-rate
        // validation and the BCV anchor so any stored rate (including 0) yields an effective 1.
        // 8.211-T3c3c1 (S4): keep the Dual pair so non-VES secondaries can resolve a manual quote.
        string? dualPrimary = null;
        string? dualSecondary = null;
        bool hasDualProfile = false;
        if (_monetaryProfileService is not null)
        {
            try
            {
                var profile = await _monetaryProfileService.GetAsync(cancellationToken);
                if (profile.Mode == Core.DTOs.MonetaryMode.Single)
                {
                    return Identity(clientRate);
                }

                hasDualProfile = profile.Mode == Core.DTOs.MonetaryMode.Dual;
                if (hasDualProfile)
                {
                    dualPrimary = CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode);
                    dualSecondary = CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 8.211-T6-U1: a configured profile read failure must not reinterpret the rate
                // base. Fail closed instead of silently falling back to BCV.
                throw new InvalidOperationException(
                    $"No se pudo leer el perfil monetario para {contextLabel} #{referenceId}. Verifique la configuración monetaria.",
                    ex);
            }
        }

        if (clientRate <= 0m || clientRate > 1000000m)
        {
            throw new InvalidOperationException("Rechazo Defensivo: Tasa de cambio AppliedRate inválida o no inicializada (<= 0).");
        }

        // 8.211-T3c3c1 (S4): Dual USD + non-VES secondary belongs to the manual daily pair. A
        // missing quote/service fails closed: this path never degrades to BCV or to client input.
        // 8.211-T3c3d (S4/S5): the manual quote and the client rate keep 8dp; the legacy 2dp
        // ceiling stays BCV-only because it distorts EUR/MXN/COP tenders (~0.5% on 0.9245).
        if (hasDualProfile
            && string.Equals(dualPrimary, UsdCode, StringComparison.Ordinal)
            && dualSecondary is not null
            && !string.Equals(dualSecondary, VesCode, StringComparison.Ordinal))
        {
            if (_currencyRateService == null)
            {
                throw new InvalidOperationException(
                    $"No hay servicio de tasas manuales configurado para el par {UsdCode}/{dualSecondary}.");
            }

            decimal manualClientRate = PricingCalculator.RoundExchangeRate(clientRate, PricingCalculator.ManualRateDecimals);
            var quote = await _currencyRateService.GetRateAsync(UsdCode, dualSecondary, null, cancellationToken);
            decimal manualOfficialRate = PricingCalculator.RoundExchangeRate(quote.Rate, PricingCalculator.ManualRateDecimals);
            if (manualOfficialRate <= 0m)
            {
                throw new InvalidOperationException(
                    $"La tasa manual configurada para el par {UsdCode}/{dualSecondary} no es válida.");
            }

            return EvaluateAgainstOfficialRate(
                manualClientRate,
                manualOfficialRate,
                quote.Source,
                officialLabel: $"manual del par {UsdCode}/{dualSecondary}",
                contextLabel,
                referenceId);
        }

        // USD/VES keeps the historical client-rate ceiling before the BCV kernel.
        clientRate = PricingCalculator.RoundExchangeRateCeiling(clientRate);

        if (_inventoryService == null)
        {
            LogWarning("[A5-AUDIT] Servicio de inventario/BCV no disponible en {Context} #{Ref}. Fail-closed: operación abortada.", contextLabel, referenceId);
            throw new InvalidOperationException(
                $"No hay servicio de tasa BCV configurado para {contextLabel} #{referenceId}.");
        }

        decimal officialRate;
        try
        {
            officialRate = await _inventoryService.GetTodayExchangeRateAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogError(ex, "[A5-AUDIT] Error obteniendo la tasa BCV del día en {Context} #{Ref}. Fail-closed: operación abortada.", contextLabel, referenceId);
            throw new InvalidOperationException(
                $"No se pudo obtener la tasa BCV oficial del día para {contextLabel} #{referenceId}. Reintente cuando el servicio esté disponible.",
                ex);
        }

        if (officialRate <= 0m)
        {
            LogWarning("[A5-AUDIT] Sin tasa BCV del día registrada en {Context} #{Ref}. Fail-closed: operación abortada.", contextLabel, referenceId);
            throw new InvalidOperationException(
                $"No existe una tasa BCV oficial vigente para {contextLabel} #{referenceId}. Configure o sincronice la tasa del día antes de operar.");
        }

        return EvaluateAgainstOfficialRate(
            clientRate,
            officialRate,
            CurrencyRateSource.Bcv,
            officialLabel: "BCV",
            contextLabel,
            referenceId);
    }

    /// <summary>
    /// Endurecimiento Lote 4: cuando existe tasa oficial vigente (&gt; 0), todo desvío &lt; ±100%
    /// se ancla estrictamente a <paramref name="officialRate"/> para impedir descuentos silenciosos
    /// (p. ej. 9.99% debajo de BCV); desvíos &gt;= ±100% se rechazan como manipulación.
    /// </summary>
    private ExchangeRateAnchorResult EvaluateAgainstOfficialRate(
        decimal clientRate,
        decimal officialRate,
        CurrencyRateSource rateSource,
        string officialLabel,
        string contextLabel,
        int referenceId)
    {
        decimal deviationPct = Math.Abs(clientRate - officialRate) / officialRate;

        if (deviationPct >= 1.0m)
        {
            LogWarning("[A5-AUDIT] Tasa rechazada por posible manipulación. {Context} #{Ref}, TasaRecibida={Received}, TasaOficial={Official}, Desvío={Deviation:P2}", contextLabel, referenceId, clientRate, officialRate, deviationPct);
            return new ExchangeRateAnchorResult(clientRate, clientRate, officialRate, deviationPct, 0m, ExchangeRateAnchorOutcome.Rejected, rateSource);
        }

        if (clientRate != officialRate)
        {
            LogWarning("[A5-AUDIT] Desvío de tasa ({Deviation:P2}) en {Context} #{Ref}. Se ANCLA estrictamente a la tasa {SourceLabel} del día: {Received} -> {Official}", deviationPct, contextLabel, referenceId, officialLabel, clientRate, officialRate);
            return new ExchangeRateAnchorResult(officialRate, clientRate, officialRate, deviationPct, 0m, ExchangeRateAnchorOutcome.Anchored, rateSource);
        }

        return new ExchangeRateAnchorResult(officialRate, clientRate, officialRate, 0m, 0m, ExchangeRateAnchorOutcome.Accepted, rateSource);
    }

    private static ExchangeRateAnchorResult Identity(decimal clientRate)
        => new(1m, clientRate, 0m, 0m, 0m, ExchangeRateAnchorOutcome.Identity, CurrencyRateSource.Identity);

    private void LogWarning(string message, params object?[] args)
    {
        if (_logger != null)
        {
            _logger.LogWarning(message, args);
            return;
        }

        string formatted;
        try
        {
            formatted = string.Format(CultureInfo.InvariantCulture, message, args);
        }
        catch (FormatException)
        {
            formatted = message;
        }
        AppLogger.LogWarn(formatted, args.Length > 0 ? args[0]?.ToString() ?? "General" : "General");
    }

    private void LogError(Exception ex, string message, params object?[] args)
    {
        if (_logger != null)
        {
            _logger.LogError(ex, message, args);
            return;
        }

        string formatted;
        try
        {
            formatted = string.Format(CultureInfo.InvariantCulture, message, args);
        }
        catch (FormatException)
        {
            formatted = message;
        }
        AppLogger.LogDbError(ex, args.Length > 0 ? args[0]?.ToString() ?? "General" : "General");
        AppLogger.LogWarn($"{formatted} {ex.Message}", args.Length > 0 ? args[0]?.ToString() ?? "General" : "General");
    }
}
