using Core.Common;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using System.Text;

namespace Sales.Module.Services;

public partial class AuthorizationService
{
    public async Task<CreateAuthorizationResult> CreateAsync(CreateAuthorizationRequestDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.ActionType == AuthorizationActionType.ManualPriceOverride)
        {
            if (request.RequesterRole == UserRole.Driver)
            {
                return new CreateAuthorizationResult(CreateAuthorizationOutcome.DriverBlocked, Message: AuthorizationMessages.DriverBlocked);
            }

            var allowedRoles = await GetManualPriceAllowedRolesAsync(cancellationToken);
            if (allowedRoles.Contains(request.RequesterRole))
            {
                return new CreateAuthorizationResult(CreateAuthorizationOutcome.ElevationNotRequired, Message: AuthorizationMessages.ElevationNotRequired);
            }
        }
        else if (IsElevatedRole(request.RequesterRole) && !AllowsElevatedRequester(request.RequesterRole, request.ActionType))
        {
            return new CreateAuthorizationResult(CreateAuthorizationOutcome.ElevationNotRequired, Message: AuthorizationMessages.ElevationNotRequired);
        }

        if (request.RequesterRole == UserRole.Driver)
        {
            return new CreateAuthorizationResult(CreateAuthorizationOutcome.DriverBlocked, Message: AuthorizationMessages.DriverBlocked);
        }

        if (!Enum.IsDefined(request.ActionType))
        {
            return new CreateAuthorizationResult(CreateAuthorizationOutcome.UnknownAction, Message: AuthorizationMessages.UnknownAction);
        }

        if (Encoding.UTF8.GetByteCount(request.ContextJson) > MaxContextJsonBytes)
        {
            return new CreateAuthorizationResult(CreateAuthorizationOutcome.ContextTooLarge, Message: AuthorizationMessages.ContextTooLarge);
        }

        if (!await CanRequestForSaleAsync(request, cancellationToken))
        {
            return new CreateAuthorizationResult(CreateAuthorizationOutcome.SaleAccessDenied, Message: AuthorizationMessages.SaleAccessDenied);
        }

        var now = UtcNowSeconds();
        CreateAuthorizationResult result = null!;
        DbUpdateException? pendingDedupeConflict = null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // La estrategia de reintento vuelve a ejecutar el lambda: se descarta el tracker
                    // para no duplicar inserciones de intentos previos.
                    _db.ChangeTracker.Clear();

                    await using var transaction = _db.Database.IsRelational()
                        ? await _db.Database.BeginTransactionAsync(cancellationToken)
                        : null;

                    var existing = await FindAnyPendingRequestAsync(request, cancellationToken);
                    if (existing != null && existing.ExpiresAt > now)
                    {
                        if (string.Equals(existing.ContextHash, request.ContextHash, StringComparison.Ordinal))
                        {
                            result = new CreateAuthorizationResult(CreateAuthorizationOutcome.Deduplicated, ToDto(existing, now));
                            if (transaction != null)
                            {
                                await transaction.CommitAsync(cancellationToken);
                            }

                            return;
                        }

                        // Lote 10 (S11): misma (usuario, venta, accion) pero contexto distinto: la
                        // Pending anterior queda superseded con auditoria antes de insertar la nueva
                        // (el indice unico parcial solo admite una Pending).
                        int superseded = await _db.AuthorizationRequests
                            .Where(candidate => candidate.Id == existing.Id && candidate.Status == AuthorizationStatus.Pending)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(candidate => candidate.Status, AuthorizationStatus.Cancelled)
                                .SetProperty(candidate => candidate.ResolvedAt, now),
                                cancellationToken);

                        if (superseded == 1)
                        {
                            _db.AuthorizationAudits.Add(BuildAudit(
                                existing,
                                AuthorizationStatus.Cancelled,
                                null,
                                null,
                                null,
                                "SupersededByContextChange",
                                now));
                        }
                    }

                    if (existing != null)
                    {
                        // Dedupe contra una Pending ya vencida: se cierra como Expired (con auditoria)
                        // y se emite una solicitud nueva; devolverla con lifetime 0 bloquearia la terminal.
                        if (await ClaimExpiryAsync(existing.Id, now, cancellationToken) == 1)
                        {
                            _db.AuthorizationAudits.Add(BuildAudit(existing, AuthorizationStatus.Expired, null, null, null, null, now));
                        }
                    }

                    var entity = new AuthorizationRequest
                    {
                        ActionType = request.ActionType,
                        SaleId = request.SaleId,
                        RequestedByUserId = request.RequestedByUserId,
                        RequestedByName = request.RequestedByName,
                        Terminal = request.Terminal,
                        Status = AuthorizationStatus.Pending,
                        ContextJson = request.ContextJson,
                        ContextHash = request.ContextHash,
                        CreatedAt = now,
                        ExpiresAt = now.Add(_requestTimeout)
                    };

                    _db.AuthorizationRequests.Add(entity);
                    await _db.SaveChangesAsync(cancellationToken);

                    if (transaction != null)
                    {
                        await transaction.CommitAsync(cancellationToken);
                    }

                    result = new CreateAuthorizationResult(CreateAuthorizationOutcome.Created, ToDto(entity, now));
                });

                return result;
            }
            catch (DbUpdateException ex) when (IsPendingDedupeUniqueViolation(ex))
            {
                // W1: otra terminal gano la carrera de dedupe entre el pre-chequeo y el INSERT.
                // La transaccion se revirtio al desenrollar; se relee la Pending ganadora y se
                // devuelve como dedupe. Si desaparecio (resuelta o expirada en el interin), un
                // unico reintento deja que el pre-chequeo vuelva a decidir. Cualquier otro
                // DbUpdateException no coincide con el filtro y se propaga.
                pendingDedupeConflict = ex;
                _db.ChangeTracker.Clear();

                var winner = await FindAnyPendingRequestAsync(request, cancellationToken);
                if (winner is not null)
                {
                    if (string.Equals(winner.ContextHash, request.ContextHash, StringComparison.Ordinal))
                    {
                        return new CreateAuthorizationResult(CreateAuthorizationOutcome.Deduplicated, ToDto(winner, UtcNowSeconds()));
                    }

                    // Contexto distinto: el siguiente intento supersede la Pending ganadora y
                    // vuelve a insertar; si vuelve a perder, se propaga el conflicto original.
                    continue;
                }
            }
        }

        throw (Exception?)pendingDedupeConflict ?? new InvalidOperationException("No se pudo resolver la creación concurrente de la solicitud de autorización.");
    }

    private async Task<bool> CanRequestForSaleAsync(CreateAuthorizationRequestDto request, CancellationToken cancellationToken)
    {
        if (!request.SaleId.HasValue || IsElevatedRole(request.RequesterRole))
        {
            return true;
        }

        var sale = await _db.Sales
            .AsNoTracking()
            .Where(candidate => candidate.Id == request.SaleId.Value)
            .Select(candidate => new { candidate.Status, candidate.CashierId })
            .FirstOrDefaultAsync(cancellationToken);

        if (sale == null)
        {
            // Espeja IsAuthorizedForSaleAsync: venta inexistente (KeyNotFound) se tolera.
            return true;
        }

        if (sale.Status == SaleStatus.OnHold)
        {
            return true;
        }

        if (request.ActionType == AuthorizationActionType.SalesReturn)
        {
            return sale.Status == SaleStatus.Completed;
        }

        return sale.CashierId == request.RequestedByUserId;
    }

    private async Task<AuthorizationRequest?> FindPendingRequestAsync(CreateAuthorizationRequestDto request, CancellationToken cancellationToken)
    {
        var query = _db.AuthorizationRequests
            .AsNoTracking()
            .Where(candidate => candidate.RequestedByUserId == request.RequestedByUserId
                && candidate.ActionType == request.ActionType
                && candidate.ContextHash == request.ContextHash
                && candidate.Status == AuthorizationStatus.Pending);

        // Comparacion explicita contra NULL: el indice unico parcial no dedupe (user, NULL, action)
        // porque NULL nunca es igual a NULL; el servicio es dueno de ese caso (residual T1).
        query = request.SaleId.HasValue
            ? query.Where(candidate => candidate.SaleId == request.SaleId.Value)
            : query.Where(candidate => candidate.SaleId == null);

        return await query.FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Lote 10 (S11): lectura de la Pending ganadora sin filtrar por hash, usada al resolver la
    /// carrera del indice unico para decidir entre dedupe (mismo contexto) o supersede (distinto).
    /// </summary>
    private async Task<AuthorizationRequest?> FindAnyPendingRequestAsync(CreateAuthorizationRequestDto request, CancellationToken cancellationToken)
    {
        var query = _db.AuthorizationRequests
            .AsNoTracking()
            .Where(candidate => candidate.RequestedByUserId == request.RequestedByUserId
                && candidate.ActionType == request.ActionType
                && candidate.Status == AuthorizationStatus.Pending);

        query = request.SaleId.HasValue
            ? query.Where(candidate => candidate.SaleId == request.SaleId.Value)
            : query.Where(candidate => candidate.SaleId == null);

        return await query.FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// W1: identifica la violacion del indice unico parcial de dedupe sin tragarse ninguna otra
    /// violacion de unicidad (el mensaje/constraint de otros indices no coincide).
    /// </summary>
    private static bool IsPendingDedupeUniqueViolation(DbUpdateException ex)
    {
        if (ex.InnerException is Npgsql.PostgresException pg)
        {
            return pg.SqlState == "23505"
                && (string.Equals(pg.ConstraintName, PendingDedupeIndexName, StringComparison.Ordinal)
                    || NamesPendingDedupe(pg.Message));
        }

        // SQLite (tests deterministas) nombra la violacion por columnas, no por el indice parcial.
        return NamesPendingDedupe(ex.InnerException?.Message) || NamesPendingDedupe(ex.Message);
    }

    private static bool NamesPendingDedupe(string? message)
        => message?.Contains(PendingDedupeIndexName, StringComparison.Ordinal) == true
            || message?.Contains(SqlitePendingDedupeViolation, StringComparison.Ordinal) == true;
}
