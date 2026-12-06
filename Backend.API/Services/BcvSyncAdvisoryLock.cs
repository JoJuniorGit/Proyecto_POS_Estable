using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Backend.API.Services;

/// <summary>
/// Lote 12 (S5): advisory lock compartido entre el job automático del BCV y el endpoint
/// <c>POST /api/exchange-rate/sync-bcv</c>. Una sola sincronización a la vez por instalación.
/// </summary>
public static class BcvSyncAdvisoryLock
{
    public const long LockId = 7483921048576102L;

    public static async Task<bool> TryAcquireAsync(InventoryDbContext context, CancellationToken cancellationToken)
    {
        if (!context.Database.IsNpgsql())
        {
            return true;
        }

        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            return await context.Database
                .SqlQueryRaw<bool>("SELECT pg_try_advisory_lock({0}) AS \"Value\"", LockId)
                .FirstOrDefaultAsync(cancellationToken);
        }
        catch
        {
            await context.Database.CloseConnectionAsync();
            throw;
        }
    }

    public static async Task ReleaseAsync(
        InventoryDbContext context,
        bool lockAcquired,
        ILogger? logger = null)
    {
        if (!context.Database.IsNpgsql())
        {
            return;
        }

        try
        {
            if (lockAcquired)
            {
                // Sin CancellationToken: el unlock debe ejecutarse aunque la operación se haya cancelado.
                await context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock({0})", new object[] { LockId });
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "[BCV Job] Advertencia al liberar el advisory lock del BCV.");
        }
        finally
        {
            try
            {
                await context.Database.CloseConnectionAsync();
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "[BCV Job] Advertencia al cerrar la conexión del advisory lock.");
            }
        }
    }
}
