using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Sales.Module.DTOs;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class AuthorizationService
{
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
