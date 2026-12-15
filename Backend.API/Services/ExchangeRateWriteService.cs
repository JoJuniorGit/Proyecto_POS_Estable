using System;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Hubs;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Logging;
using Inventory.Module.Data;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sales.Module.Interfaces;

namespace Backend.API.Services;

public interface IExchangeRateRecalculationState
{
    bool IsDirty { get; }
    void MarkDirty();
    void ClearDirty();
}

/// <summary>
/// Thread-safe singleton state tracking whether held-sale recalculation or SignalR broadcast
/// failed after persisting an exchange rate, so the next same-rate sync retries propagation.
/// </summary>
public sealed class ExchangeRateRecalculationState : IExchangeRateRecalculationState
{
    private int _isDirty;

    public bool IsDirty => Volatile.Read(ref _isDirty) != 0;

    public void MarkDirty() => Interlocked.Exchange(ref _isDirty, 1);

    public void ClearDirty() => Interlocked.Exchange(ref _isDirty, 0);
}

public class ExchangeRateWriteService : IExchangeRateWriteService
{
    /// <summary>Lote 12 (S5): guardia relativa contra saltos automáticos de tasa.</summary>
    public const decimal MaxAutomaticRelativeJump = 0.25m;

    /// <summary>Cota exclusiva de una tasa BCV válida ya redondeada: rango válido (0, 1_000_000).</summary>
    public const decimal MaxExclusiveRate = 1_000_000m;

    /// <summary>Única fuente de verdad del rango válido para una tasa redondeada (servicio y controllers manuales).</summary>
    public static bool IsValidRoundedRate(decimal roundedRate)
        => roundedRate > 0m && roundedRate < MaxExclusiveRate;

    private readonly InventoryDbContext _context;
    private readonly Core.Interfaces.IInventoryService _inventoryService;
    private readonly ISalesService? _salesService;
    private readonly IHubContext<ExchangeRateHub>? _hubContext;
    private readonly ILogger<ExchangeRateWriteService>? _logger;
    private readonly Core.Interfaces.IMonetaryProfileService? _monetaryProfileService;
    private readonly IExchangeRateRecalculationState _recalculationState;
    private readonly IBcvSyncStatusTracker? _syncStatusTracker;

    public ExchangeRateWriteService(
        InventoryDbContext context,
        Core.Interfaces.IInventoryService inventoryService,
        IExchangeRateRecalculationState recalculationState,
        ISalesService? salesService = null,
        IHubContext<ExchangeRateHub>? hubContext = null,
        ILogger<ExchangeRateWriteService>? logger = null,
        Core.Interfaces.IMonetaryProfileService? monetaryProfileService = null,
        IBcvSyncStatusTracker? syncStatusTracker = null)
    {
        ArgumentNullException.ThrowIfNull(recalculationState);
        _context = context;
        _inventoryService = inventoryService;
        _recalculationState = recalculationState;
        _salesService = salesService;
        _hubContext = hubContext;
        _logger = logger;
        _monetaryProfileService = monetaryProfileService;
        _syncStatusTracker = syncStatusTracker;
    }

    public async Task<bool> UpsertTodayRateAsync(decimal roundedRate, CancellationToken cancellationToken = default)
    {
        var result = await UpsertRateAsync(
            roundedRate,
            Core.Helpers.TimeZoneHelper.GetVenezuelaDate(),
            isManualOverride: true,
            allowSpike: true,
            cancellationToken);

        return result.Changed;
    }

    public async Task<ExchangeRateWriteResult> UpsertRateAsync(
        decimal roundedRate,
        DateOnly effectiveDate,
        bool isManualOverride,
        bool allowSpike = false,
        CancellationToken cancellationToken = default)
    {
        roundedRate = Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(roundedRate);

        // S4: this service exclusively writes the USD/VES (BCV) history; under any other profile
        // the write is a clean no-op (no persistence, recalculation or broadcast).
        if (!await IsBcvProfileAsync(cancellationToken))
        {
            _logger?.LogInformation(
                "[BCV Rate] Escritura omitida: el perfil monetario activo no es Dual USD/VES (fecha {Date}, tasa {Rate}).",
                effectiveDate,
                roundedRate);
            return new ExchangeRateWriteResult(ExchangeRateWriteOutcome.Unchanged, effectiveDate, roundedRate);
        }

        if (!IsValidRoundedRate(roundedRate))
        {
            _logger?.LogWarning(
                "[BCV Rate] Tasa {Rate} rechazada por fuera del rango válido (0, 1000000). Fecha efectiva {Date}.",
                roundedRate,
                effectiveDate);
            return new ExchangeRateWriteResult(ExchangeRateWriteOutcome.InvalidRate, effectiveDate, roundedRate);
        }

        var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
        var existing = await _context.ExchangeRateHistory
            .FirstOrDefaultAsync(r => r.Date == effectiveDate, cancellationToken);

        bool existingIsManual = existing != null && existing.IsManualOverride;

        if (existingIsManual && !isManualOverride)
        {
            _logger?.LogInformation(
                "[BCV Rate] La fecha {Date} está protegida por una tasa manual del Admin ({Rate}). La sincronización automática se omite.",
                effectiveDate,
                existing!.Rate);
            return new ExchangeRateWriteResult(
                ExchangeRateWriteOutcome.ManualOverrideProtected,
                effectiveDate,
                existing!.Rate);
        }

        decimal? previousRate = null;
        if (!isManualOverride && !allowSpike)
        {
            previousRate = existing?.Rate;

            if (!previousRate.HasValue)
            {
                previousRate = await _context.ExchangeRateHistory
                    .AsNoTracking()
                    .Where(r => r.Date < effectiveDate)
                    .OrderByDescending(r => r.Date)
                    .Select(r => (decimal?)r.Rate)
                    .FirstOrDefaultAsync(cancellationToken);
            }

            if (previousRate is > 0m)
            {
                decimal relativeJump = Math.Abs(roundedRate - previousRate.Value) / previousRate.Value;
                if (relativeJump > MaxAutomaticRelativeJump)
                {
                    _logger?.LogError(
                        "[BCV Rate ALERT] Salto automático rechazado: {NewRate} vs última tasa {PreviousRate} ({Jump:P2} > {Limit:P0}) para la fecha {Date}. Se requiere confirmación explícita de un Admin.",
                        roundedRate,
                        previousRate.Value,
                        relativeJump,
                        MaxAutomaticRelativeJump,
                        effectiveDate);
                    _syncStatusTracker?.RecordSpikeRejection(roundedRate, DateTime.UtcNow);
                    return new ExchangeRateWriteResult(
                        ExchangeRateWriteOutcome.SpikeRejected,
                        effectiveDate,
                        roundedRate,
                        previousRate);
                }
            }
        }

        bool wasManual = existingIsManual;
        bool changed;
        if (existing != null)
        {
            changed = existing.Rate != roundedRate || (isManualOverride && !existingIsManual);
            existing.Rate = roundedRate;
            existing.UpdatedAt = DateTime.UtcNow;
            existing.IsManualOverride = isManualOverride || existingIsManual;
        }
        else
        {
            var entry = new ExchangeRateHistory
            {
                Date = effectiveDate,
                Rate = roundedRate,
                IsManualOverride = isManualOverride,
                UpdatedAt = DateTime.UtcNow
            };
            _context.ExchangeRateHistory.Add(entry);
            changed = true;
        }

        if (!changed)
        {
            if (_recalculationState.IsDirty && await ContributesToActiveRateAsync(effectiveDate, today, cancellationToken))
            {
                _logger?.LogInformation(
                    "[BCV Rate] Reintentando recálculo de ventas en espera y difusión SignalR pendiente para {Date} (tasa {Rate}).",
                    effectiveDate,
                    roundedRate);
                await PropagateActiveRateAsync(roundedRate, cancellationToken);
            }

            _syncStatusTracker?.Reset();
            return new ExchangeRateWriteResult(
                ExchangeRateWriteOutcome.Unchanged,
                effectiveDate,
                roundedRate,
                previousRate);
        }

        await _context.SaveChangesAsync(cancellationToken);
        _syncStatusTracker?.Reset();

        if (await ContributesToActiveRateAsync(effectiveDate, today, cancellationToken))
        {
            await PropagateActiveRateAsync(roundedRate, cancellationToken);
        }

        _logger?.LogInformation(
            "[BCV Rate] Tasa {Rate} persistida para {Date} (manual={Manual}, antes manual={WasManual}).",
            roundedRate,
            effectiveDate,
            isManualOverride,
            wasManual);

        return new ExchangeRateWriteResult(
            ExchangeRateWriteOutcome.Updated,
            effectiveDate,
            roundedRate,
            previousRate);
    }

    private async Task PropagateActiveRateAsync(decimal roundedRate, CancellationToken cancellationToken)
    {
        try
        {
            _inventoryService.InvalidateTodayExchangeRateCache();

            if (_salesService != null)
            {
                await _salesService.RecalculateOnHoldSalesAsync(roundedRate, cancellationToken);
            }

            if (_hubContext != null)
            {
                await _hubContext.Clients.All.SendAsync("ReceiveRateUpdate", roundedRate, cancellationToken);

                // Lote 11 (S3): la actualización de pedidos en espera es un broadcast de ventas y no
                // debe llegar al rol Driver; la tasa sí es información general del hub. El guard
                // mantiene compatibles los mocks históricos que solo configuran Clients.All.
                var nonDriverGroup = _hubContext.Clients.Group(ExchangeRateHub.NonDriverGroup);
                if (nonDriverGroup != null)
                {
                    await nonDriverGroup.SendAsync("OnHoldSalesUpdated", cancellationToken);
                }
            }

            _recalculationState.ClearDirty();
        }
        catch (OperationCanceledException)
        {
            _recalculationState.MarkDirty();
            throw;
        }
        catch (Exception ex)
        {
            _recalculationState.MarkDirty();
            _logger?.LogWarning(
                ex,
                "[BCV Rate] Tasa {Rate} guardada, pero falló la propagación posterior (recálculo o difusión SignalR); se reintentará en la próxima sincronización.",
                roundedRate);
        }
    }

    private async Task<bool> IsBcvProfileAsync(CancellationToken cancellationToken)
    {
        if (_monetaryProfileService is null)
        {
            return true;
        }

        var profile = await _monetaryProfileService.GetAsync(cancellationToken);
        return profile.Mode == MonetaryMode.Dual
            && string.Equals(CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode), "USD", StringComparison.Ordinal)
            && string.Equals(CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode), "VES", StringComparison.Ordinal);
    }

    private async Task<bool> ContributesToActiveRateAsync(
        DateOnly effectiveDate,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        if (effectiveDate > today)
        {
            return false;
        }

        if (effectiveDate == today)
        {
            return true;
        }

        return !await _context.ExchangeRateHistory
            .AsNoTracking()
            .AnyAsync(r => r.Date > effectiveDate && r.Date <= today, cancellationToken);
    }
}

public static class ExchangeRateResolver
{
    public static async Task<decimal> ReadEffectiveTodayRateAsync(
        InventoryDbContext inventoryContext,
        ICashDrawerService cashDrawerService,
        CancellationToken cancellationToken)
    {
        var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
        var minDate = Core.Helpers.ExchangeRateFreshnessPolicy.GetMinAcceptedDate(today);

        // Lote 12 (S5): la tasa activa es siempre la última con fecha efectiva <= hoy dentro de
        // la ventana de frescura; filas futuras o expiradas (> MaxRateAgeDays) no participan.
        var record = await inventoryContext.ExchangeRateHistory
            .AsNoTracking()
            .Where(r => r.Date >= minDate && r.Date <= today && r.Rate > 0m)
            .OrderByDescending(r => r.Date)
            .FirstOrDefaultAsync(cancellationToken);

        if (record != null && record.Rate > 0)
            return Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(record.Rate);

        var activeSession = await cashDrawerService.GetActiveSessionHeaderAsync(cancellationToken);
        if (activeSession != null && activeSession.OpeningExchangeRate > 0 && activeSession.OpenedAt != default)
        {
            var openedDate = DateOnly.FromDateTime(Core.Helpers.TimeZoneHelper.ToVenezuelaTime(activeSession.OpenedAt));
            if (Core.Helpers.ExchangeRateFreshnessPolicy.IsWithinMaxAge(openedDate, today))
            {
                return Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(activeSession.OpeningExchangeRate);
            }
        }

        return 0m;
    }
}
