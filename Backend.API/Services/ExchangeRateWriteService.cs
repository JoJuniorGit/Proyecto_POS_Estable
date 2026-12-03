using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Hubs;
using Core.Common;
using Core.Entities;
using Core.Logging;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Interfaces;

namespace Backend.API.Services;

public class ExchangeRateWriteService : IExchangeRateWriteService
{
    private const decimal MaxRate = 1_000_000m;

    private readonly InventoryDbContext _context;
    private readonly Core.Interfaces.IInventoryService _inventoryService;
    private readonly ISalesService? _salesService;
    private readonly IHubContext<ExchangeRateHub>? _hubContext;
    private readonly Core.Interfaces.ICurrentUserService? _currentUserService;

    public ExchangeRateWriteService(
        InventoryDbContext context,
        Core.Interfaces.IInventoryService inventoryService,
        ISalesService? salesService = null,
        IHubContext<ExchangeRateHub>? hubContext = null,
        Core.Interfaces.ICurrentUserService? currentUserService = null)
    {
        _context = context;
        _inventoryService = inventoryService;
        _salesService = salesService;
        _hubContext = hubContext;
        _currentUserService = currentUserService;
    }

    public Task<bool> UpsertTodayRateAsync(decimal roundedRate, CancellationToken cancellationToken = default)
        => UpsertTodayRateAsync(roundedRate, "Manual", cancellationToken);

    public async Task<bool> UpsertTodayRateAsync(decimal roundedRate, string source, CancellationToken cancellationToken = default)
    {
        roundedRate = Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(roundedRate);
        if (roundedRate <= 0m || roundedRate > MaxRate)
        {
            throw new ArgumentException(
                $"La tasa de cambio debe ser mayor a cero y menor o igual a {MaxRate.ToString(System.Globalization.CultureInfo.InvariantCulture)}.",
                nameof(roundedRate));
        }

        source = NormalizeSource(source);
        var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();

        // Handoff 02 (D11): append-only e idempotente por valor vigente. Dos tasas distintas del
        // mismo día coexisten; la vigente se resuelve por EffectiveAtUtc/CreatedAtUtc.
        var latest = await ExchangeRateQueries.LatestEffectiveForDate(
                _context.ExchangeRateHistory,
                today)
            .FirstOrDefaultAsync(cancellationToken);

        if (latest is not null && latest.Rate == roundedRate)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        var record = new ExchangeRateHistory
        {
            SyncId = Guid.CreateVersion7(),
            Date = today,
            Rate = roundedRate,
            EffectiveAtUtc = now,
            CreatedAtUtc = now,
            Source = source,
            UpdatedAt = now
        };
        _context.ExchangeRateHistory.Add(record);

        // El evento sale por pull en la misma transacción que la fila del historial.
        _context.SyncChanges.Add(new SyncChange
        {
            DeviceId = Guid.Empty,
            ClientChangeId = Guid.CreateVersion7(),
            EntityType = SyncEntityTypes.ExchangeRate,
            EntitySyncId = record.SyncId,
            Operation = SyncOperation.Append,
            PayloadJson = JsonSerializer.Serialize(new
            {
                syncId = record.SyncId,
                rate = record.Rate,
                date = record.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                effectiveAtUtc = record.EffectiveAtUtc,
                source = record.Source
            }),
            AppliedAtUtc = now,
            AppliedByUserId = ProductPriceVersionWriter.ParseUserId(_currentUserService?.UserId)
        });

        await _context.SaveChangesAsync(cancellationToken);

        _inventoryService.InvalidateTodayExchangeRateCache();

        if (_salesService != null)
        {
            await _salesService.RecalculateOnHoldSalesAsync(roundedRate, cancellationToken);
        }

        if (_hubContext != null)
        {
            await _hubContext.Clients.All.SendAsync("ReceiveRateUpdate", roundedRate, cancellationToken);
            await _hubContext.Clients.All.SendAsync("OnHoldSalesUpdated", cancellationToken);
        }

        return true;
    }

    private static string NormalizeSource(string? source)
        => source switch
        {
            "Bcv" => "Bcv",
            "Legacy" => "Legacy",
            _ => "Manual"
        };
}

public static class ExchangeRateResolver
{
    public static async Task<decimal> ReadEffectiveTodayRateAsync(
        InventoryDbContext inventoryContext,
        ICashDrawerService cashDrawerService,
        CancellationToken cancellationToken)
    {
        var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
        var record = await ExchangeRateQueries.ReadEffectiveAsync(
            inventoryContext,
            today,
            requirePositive: true,
            cancellationToken);

        if (record is not null)
            return Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(record.Rate);

        var activeSession = await cashDrawerService.GetActiveSessionAsync(cancellationToken);
        if (activeSession != null && activeSession.OpeningExchangeRate > 0)
            return Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(activeSession.OpeningExchangeRate);

        return 0m;
    }
}
