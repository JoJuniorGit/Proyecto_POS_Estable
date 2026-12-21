using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class AuthorizationService
{
    private const int ExpireBatchSize = 500;
    private const int DefaultPurgeBatchSize = 1000;

    public async Task<int> ExpireStaleAsync(CancellationToken cancellationToken = default)
    {
        var now = UtcNowSeconds();
        var tokenFloor = now.Subtract(_tokenTtl);
        var affected = 0;

        await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();

            await using var transaction = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(cancellationToken)
                : null;

            // Lote 11 (S3): ademas de las Pending vencidas, el barrido cierra las aprobaciones
            // abandonadas cuyo token single-use ya expiro sin consumirse. En ambos casos el UPDATE
            // condicional decide la carrera y solo la transicion efectiva agrega auditoria.
            var stale = await _db.AuthorizationRequests
                .AsNoTracking()
                .Where(candidate =>
                    (candidate.Status == AuthorizationStatus.Pending && candidate.ExpiresAt <= now)
                    || (candidate.Status == AuthorizationStatus.Approved
                        && candidate.ConsumedAt == null
                        && candidate.ResolvedAt != null
                        && candidate.ResolvedAt <= tokenFloor))
                .OrderBy(candidate => candidate.ExpiresAt)
                .ThenBy(candidate => candidate.Id)
                .Take(ExpireBatchSize)
                .ToListAsync(cancellationToken);

            var attemptAffected = 0;
            foreach (var request in stale)
            {
                // UPDATE condicional por fila: solo la transicion efectiva agrega auditoria.
                if (await ClaimExpiryAsync(request.Id, now, cancellationToken) == 1)
                {
                    _db.AuthorizationAudits.Add(BuildAudit(request, AuthorizationStatus.Expired, null, null, null, null, now));
                    attemptAffected++;
                }
            }

            await _db.SaveChangesAsync(cancellationToken);
            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            affected = attemptAffected;
        });

        return affected;
    }

    /// <summary>
    /// Deletes resolved/expired <see cref="AuthorizationRequest"/> rows older than
    /// <paramref name="cutoffUtc"/> in bounded batches. Never touches the append-only
    /// <see cref="AuthorizationAudit"/> table.
    /// </summary>
    public static async Task<int> PurgeResolvedOlderThanAsync(
        SalesDbContext db,
        DateTime cutoffUtc,
        int batchSize = DefaultPurgeBatchSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        int effectiveBatchSize = Math.Clamp(batchSize <= 0 ? DefaultPurgeBatchSize : batchSize, 1, 5000);
        int totalPurged = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            int deleted;
            if (db.Database.IsNpgsql())
            {
                deleted = await db.Database.ExecuteSqlRawAsync(
                    "DELETE FROM \"AuthorizationRequests\" WHERE \"Id\" IN (" +
                    "SELECT \"Id\" FROM \"AuthorizationRequests\" " +
                    "WHERE \"Status\" <> 0 AND COALESCE(\"ResolvedAt\", \"ExpiresAt\") < {0} " +
                    "ORDER BY COALESCE(\"ResolvedAt\", \"ExpiresAt\"), \"Id\" " +
                    "LIMIT {1} FOR UPDATE SKIP LOCKED);",
                    new object[] { cutoffUtc, effectiveBatchSize },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var ids = await db.AuthorizationRequests
                    .AsNoTracking()
                    .Where(r => r.Status != AuthorizationStatus.Pending
                        && (r.ResolvedAt ?? r.ExpiresAt) < cutoffUtc)
                    .OrderBy(r => r.ResolvedAt ?? r.ExpiresAt)
                    .ThenBy(r => r.Id)
                    .Take(effectiveBatchSize)
                    .Select(r => r.Id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (ids.Count == 0)
                {
                    break;
                }

                var rows = await db.AuthorizationRequests
                    .Where(r => ids.Contains(r.Id))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                db.AuthorizationRequests.RemoveRange(rows);
                deleted = await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            if (deleted == 0)
            {
                break;
            }

            totalPurged += deleted;
            if (deleted < effectiveBatchSize)
            {
                break;
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        return totalPurged;
    }

    public async Task<AuthorizationRequestDto?> GetAsync(
        int requestId,
        int viewerUserId,
        bool viewerIsElevated,
        CancellationToken cancellationToken = default)
    {
        var request = await LoadRequestAsync(requestId, cancellationToken);
        if (request == null || (!viewerIsElevated && request.RequestedByUserId != viewerUserId))
        {
            return null;
        }

        return ToDto(request, UtcNowSeconds());
    }

    /// <summary>
    /// Lote 11 (S3): solicitudes vigentes para supervisores que se conectan tarde. Incluye las
    /// Pending dentro de su ventana y las Approved aun no consumidas cuyo token single-use sigue
    /// vivo; una aprobacion vencida la cierra el barrido, no este listado.
    /// </summary>
    public async Task<IReadOnlyList<AuthorizationRequestDto>> GetPendingAsync(CancellationToken cancellationToken = default)
    {
        var now = UtcNowSeconds();
        var tokenFloor = now.Subtract(_tokenTtl);

        var requests = await _db.AuthorizationRequests
            .AsNoTracking()
            .Where(candidate =>
                (candidate.Status == AuthorizationStatus.Pending && candidate.ExpiresAt > now)
                || (candidate.Status == AuthorizationStatus.Approved
                    && candidate.ConsumedAt == null
                    && candidate.ResolvedAt != null
                    && candidate.ResolvedAt >= tokenFloor))
            .OrderBy(candidate => candidate.CreatedAt)
            .ThenBy(candidate => candidate.Id)
            .ToListAsync(cancellationToken);

        return requests.Select(request => ToDto(request, now)).ToList();
    }
}
