using Core.Entities;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;

namespace Backend.API.Services.Sync;

/// <summary>
/// Resolución y registro de alias id local (int) -> SyncId global. El handoff 02 lo usa para
/// enlazar entidades legadas y fusionar productos por SKU sin duplicar filas.
/// </summary>
public sealed class SyncAliasService
{
    private readonly InventoryDbContext _context;

    public SyncAliasService(InventoryDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    public async Task<Guid?> ResolveAsync(
        Guid deviceId,
        string entityType,
        int localId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityType);

        return await _context.SyncEntityAliases
            .AsNoTracking()
            .Where(alias => alias.DeviceId == deviceId
                && alias.EntityType == entityType
                && alias.LocalId == localId)
            .Select(alias => (Guid?)alias.GlobalSyncId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task RegisterAsync(
        Guid deviceId,
        string entityType,
        int localId,
        Guid globalSyncId,
        CancellationToken cancellationToken = default)
    {
        await RegisterTrackedAsync(deviceId, entityType, localId, globalSyncId, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Igual que <see cref="RegisterAsync"/> pero sin SaveChanges: el handler de sync lo usa para
    /// que el alias se persista en la misma transacción del ítem y de su SyncChange.
    /// </summary>
    public async Task RegisterTrackedAsync(
        Guid deviceId,
        string entityType,
        int localId,
        Guid globalSyncId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityType);
        if (globalSyncId == Guid.Empty)
        {
            throw new ArgumentException("globalSyncId es obligatorio.", nameof(globalSyncId));
        }

        var alias = await _context.SyncEntityAliases
            .FirstOrDefaultAsync(existing => existing.DeviceId == deviceId
                && existing.EntityType == entityType
                && existing.LocalId == localId,
                cancellationToken);

        if (alias is null)
        {
            _context.SyncEntityAliases.Add(new SyncEntityAlias
            {
                DeviceId = deviceId,
                EntityType = entityType,
                LocalId = localId,
                GlobalSyncId = globalSyncId
            });
        }
        else
        {
            alias.GlobalSyncId = globalSyncId;
        }
    }
}
