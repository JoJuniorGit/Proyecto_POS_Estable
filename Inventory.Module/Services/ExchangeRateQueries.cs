using Core.Entities;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Module.Services;

/// <summary>
/// Handoff 02 (D11): resolución determinista de la tasa vigente sobre el historial append-only.
/// Misma precedencia en todos los lectores: EffectiveAtUtc, luego CreatedAtUtc, luego Id.
/// </summary>
public static class ExchangeRateQueries
{
    public static IQueryable<ExchangeRateHistory> LatestEffectiveForDate(
        IQueryable<ExchangeRateHistory> query,
        DateOnly date)
        => query
            .Where(record => record.Date == date)
            .OrderByDescending(record => record.EffectiveAtUtc)
            .ThenByDescending(record => record.CreatedAtUtc)
            .ThenByDescending(record => record.Id);

    public static IQueryable<ExchangeRateHistory> LatestEffectiveBefore(
        IQueryable<ExchangeRateHistory> query,
        DateOnly date)
        => query
            .Where(record => record.Date < date)
            .OrderByDescending(record => record.Date)
            .ThenByDescending(record => record.EffectiveAtUtc)
            .ThenByDescending(record => record.CreatedAtUtc)
            .ThenByDescending(record => record.Id);

    public static IQueryable<ExchangeRateHistory> LatestEffectiveUpTo(
        IQueryable<ExchangeRateHistory> query,
        DateOnly date)
        => query
            .Where(record => record.Date <= date)
            .OrderByDescending(record => record.Date)
            .ThenByDescending(record => record.EffectiveAtUtc)
            .ThenByDescending(record => record.CreatedAtUtc)
            .ThenByDescending(record => record.Id);

    public static async Task<ExchangeRateHistory?> ReadEffectiveAsync(
        InventoryDbContext context,
        DateOnly date,
        bool requirePositive,
        CancellationToken cancellationToken = default)
    {
        var baseQuery = context.ExchangeRateHistory.AsNoTracking();
        if (requirePositive)
        {
            baseQuery = baseQuery.Where(record => record.Rate > 0m);
        }

        var today = await LatestEffectiveForDate(baseQuery, date).FirstOrDefaultAsync(cancellationToken);
        if (today is not null)
        {
            return today;
        }

        return await LatestEffectiveBefore(baseQuery, date).FirstOrDefaultAsync(cancellationToken);
    }

    public static async Task<ExchangeRateHistory?> ReadLatestAsync(
        InventoryDbContext context,
        CancellationToken cancellationToken = default)
        => await context.ExchangeRateHistory
            .AsNoTracking()
            .OrderByDescending(record => record.Date)
            .ThenByDescending(record => record.EffectiveAtUtc)
            .ThenByDescending(record => record.CreatedAtUtc)
            .ThenByDescending(record => record.Id)
            .FirstOrDefaultAsync(cancellationToken);
}
