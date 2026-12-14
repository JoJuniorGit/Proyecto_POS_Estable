using Core.Common;
using Core.Entities;
using Core.Security;
using Microsoft.EntityFrameworkCore;
using Sales.Module.DTOs;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class AuthorizationService
{
    public async Task<ResolveAuthorizationResult> ResolveAsync(
        int requestId,
        int resolverUserId,
        string resolverName,
        bool approved,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resolverName);

        ResolveAuthorizationResult result = null!;

        await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();

            var now = UtcNowSeconds();
            await using var transaction = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(cancellationToken)
                : null;

            var request = await LoadRequestAsync(requestId, cancellationToken);
            if (request == null)
            {
                result = new ResolveAuthorizationResult(ResolveAuthorizationOutcome.NotFound, Message: AuthorizationMessages.RequestNotFound);
                return;
            }

            if (request.Status is AuthorizationStatus.Approved or AuthorizationStatus.Rejected or AuthorizationStatus.Cancelled)
            {
                result = AlreadyResolvedResult(request, now);
                return;
            }

            if (request.Status == AuthorizationStatus.Expired)
            {
                result = new ResolveAuthorizationResult(
                    ResolveAuthorizationOutcome.Expired,
                    ToDto(request, now),
                    AuthorizationMessages.RequestExpired);
                return;
            }

            if (now >= request.ExpiresAt)
            {
                if (await ClaimExpiryAsync(request.Id, now, cancellationToken) == 1)
                {
                    _db.AuthorizationAudits.Add(BuildAudit(request, AuthorizationStatus.Expired, null, null, null, null, now));
                    await _db.SaveChangesAsync(cancellationToken);
                    if (transaction != null)
                    {
                        await transaction.CommitAsync(cancellationToken);
                    }

                    result = new ResolveAuthorizationResult(
                        ResolveAuthorizationOutcome.Expired,
                        ToDto(request, now) with { Status = AuthorizationStatus.Expired, ResolvedAt = now },
                        AuthorizationMessages.RequestExpired);
                    return;
                }

                // W1 (8.151, design D3): el claim perdio (una resolucion concurrente gano); se
                // re-lee antes de clasificar para no reportar Expired sobre una fila ya resuelta.
                result = await MapCurrentResolveAsync(requestId, now, cancellationToken);
                return;
            }

            // Lote 10 (S11): guarda explicita de auto-aprobacion y re-validacion del resolutor en
            // BD (rol elevado + IsActive), sin confiar solo en el claim del JWT.
            if (request.RequestedByUserId == resolverUserId)
            {
                result = new ResolveAuthorizationResult(
                    ResolveAuthorizationOutcome.AlreadyResolved,
                    ToDto(request, now),
                    "Nadie puede autorizar su propia solicitud.");
                return;
            }

            var resolverState = await FindUserStateAsync(resolverUserId, cancellationToken);
            if (resolverState is null || !resolverState.Value.IsActive || !IsElevatedRole(resolverState.Value.Role))
            {
                result = new ResolveAuthorizationResult(
                    ResolveAuthorizationOutcome.AlreadyResolved,
                    ToDto(request, now),
                    "El usuario resolutor ya no está activo o no tiene rol de Administrador/Supervisor.");
                return;
            }

            // 8.188-H1: jerarquia del egreso de caja chica (regla action-specific).
            if (request.ActionType == AuthorizationActionType.PettyCashExpense)
            {
                string? pettyCashDenial = await ValidatePettyCashResolverAsync(request, resolverState.Value.Role, cancellationToken);
                if (pettyCashDenial is not null)
                {
                    result = new ResolveAuthorizationResult(
                        ResolveAuthorizationOutcome.AlreadyResolved,
                        ToDto(request, now),
                        pettyCashDenial);
                    return;
                }
            }

            if (request.ActionType == AuthorizationActionType.ManualPriceOverride)
            {
                var allowedRoles = await GetManualPriceAllowedRolesAsync(cancellationToken);
                if (!allowedRoles.Contains(resolverState.Value.Role))
                {
                    result = new ResolveAuthorizationResult(
                        ResolveAuthorizationOutcome.AlreadyResolved,
                        ToDto(request, now),
                        "Su rol no tiene permiso habilitado para aprobar cambios de precio manual.");
                    return;
                }
            }

            if (request.ActionType == AuthorizationActionType.CustomerAdvanceRefund
                && resolverState.Value.Role != UserRole.Admin)
            {
                result = new ResolveAuthorizationResult(
                    ResolveAuthorizationOutcome.AlreadyResolved,
                    ToDto(request, now),
                    "Solo un Administrador puede autorizar la devolución en efectivo de un anticipo.");
                return;
            }

            var targetStatus = approved ? AuthorizationStatus.Approved : AuthorizationStatus.Rejected;
            var claimed = await ClaimResolutionAsync(request.Id, targetStatus, AuthorizationResolutionMode.Remote, resolverUserId, resolverName, reason, now, cancellationToken);

            if (claimed == 1)
            {
                _db.AuthorizationAudits.Add(BuildAudit(request, targetStatus, AuthorizationResolutionMode.Remote, resolverUserId, resolverName, reason, now));
                await _db.SaveChangesAsync(cancellationToken);
                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                result = new ResolveAuthorizationResult(
                    ResolveAuthorizationOutcome.Resolved,
                    ToDto(request, now) with
                    {
                        Status = targetStatus,
                        ResolutionMode = AuthorizationResolutionMode.Remote,
                        ResolvedByUserId = resolverUserId,
                        ResolvedByName = resolverName,
                        ResolutionReason = reason,
                        ResolvedAt = now
                    });
                return;
            }

            result = await MapCurrentResolveAsync(requestId, now, cancellationToken);
        });

        return result;
    }

    public async Task<LocalResolveResult> ResolveLocalAsync(
        int requestId,
        string username,
        string password,
        string? reason = null,
        CancellationToken cancellationToken = default,
        int? callerUserId = null,
        bool callerIsElevated = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);

        LocalResolveResult result = null!;

        await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();

            var now = UtcNowSeconds();
            var request = await LoadRequestAsync(requestId, cancellationToken);
            if (request == null)
            {
                result = new LocalResolveResult(LocalResolveOutcome.NotFound, Message: AuthorizationMessages.RequestNotFound);
                return;
            }

            // SEC-15: un cajero solo puede resolver localmente una solicitud propia. Los roles
            // elevados conservan la capacidad de resolver solicitudes de cualquier terminal.
            if (callerUserId.HasValue
                && !callerIsElevated
                && request.RequestedByUserId != callerUserId.Value)
            {
                result = new LocalResolveResult(LocalResolveOutcome.NotFound, Message: AuthorizationMessages.RequestNotFound);
                return;
            }

            if (request.Status is AuthorizationStatus.Approved or AuthorizationStatus.Rejected or AuthorizationStatus.Cancelled)
            {
                result = new LocalResolveResult(
                    LocalResolveOutcome.AlreadyResolved,
                    ToDto(request, now),
                    Message: AuthorizationMessages.AlreadyResolvedBy(request.ResolvedByName ?? "otro usuario"));
                return;
            }

            if (request.Status == AuthorizationStatus.Expired)
            {
                result = new LocalResolveResult(
                    LocalResolveOutcome.Expired,
                    ToDto(request, now),
                    Message: AuthorizationMessages.RequestExpired);
                return;
            }

            if (now >= request.ExpiresAt)
            {
                await using var expireTransaction = _db.Database.IsRelational()
                    ? await _db.Database.BeginTransactionAsync(cancellationToken)
                    : null;

                if (await ClaimExpiryAsync(request.Id, now, cancellationToken) == 1)
                {
                    _db.AuthorizationAudits.Add(BuildAudit(request, AuthorizationStatus.Expired, null, null, null, null, now));
                    await _db.SaveChangesAsync(cancellationToken);
                    if (expireTransaction != null)
                    {
                        await expireTransaction.CommitAsync(cancellationToken);
                    }

                    result = new LocalResolveResult(
                        LocalResolveOutcome.Expired,
                        ToDto(request, now) with { Status = AuthorizationStatus.Expired, ResolvedAt = now },
                        Message: AuthorizationMessages.RequestExpired);
                    return;
                }

                // W1 (8.151, design D3): misma re-lectura que la resolucion remota.
                result = await MapCurrentLocalAsync(requestId, now, cancellationToken);
                return;
            }

            var user = await FindUserAsync(username, cancellationToken);
            if (user == null)
            {
                PasswordHasher.VerifyPassword(password, _dummyPasswordHash);
                result = new LocalResolveResult(LocalResolveOutcome.InvalidCredentials, ToDto(request, now), Message: AuthorizationMessages.InvalidCredentials);
                return;
            }

            var utcNow = DateTime.UtcNow;
            if (LoginLockoutPolicy.IsLockedOut(user, utcNow))
            {
                result = new LocalResolveResult(LocalResolveOutcome.LockedOut, ToDto(request, now), Message: AuthorizationMessages.InvalidCredentials);
                return;
            }

            LoginLockoutPolicy.ClearExpiredLockout(user, utcNow);

            if (!user.IsActive || string.IsNullOrWhiteSpace(user.PasswordHash))
            {
                result = new LocalResolveResult(LocalResolveOutcome.InvalidCredentials, ToDto(request, now), Message: AuthorizationMessages.InvalidCredentials);
                return;
            }

            // SEC-15: un supervisor con cambio de contraseña pendiente no puede aprobar
            // operaciones con su credencial temporal.
            if (user.MustChangePassword)
            {
                result = new LocalResolveResult(LocalResolveOutcome.InvalidCredentials, ToDto(request, now), Message: AuthorizationMessages.InvalidCredentials);
                return;
            }

            // PERF-01: Verificacion intensiva de password (PBKDF2) antes de abrir transaccion SQL
            if (string.IsNullOrWhiteSpace(password) || !PasswordHasher.VerifyPassword(password, user.PasswordHash))
            {
                // Lote 10 (S5): counter increment and lockout in a single atomic UPDATE. The
                // previous read-mutate-SaveChanges pattern lost increments under parallel
                // attempts and could bypass the lockout. An expired window restarts the counter
                // at 1 without re-locking (both SET expressions read the pre-update row).
                await _db.Users
                    .Where(candidate => candidate.Id == user.Id
                        && (candidate.LockoutEndUtc == null || candidate.LockoutEndUtc <= utcNow))
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(
                            candidate => candidate.AccessFailedCount,
                            candidate => candidate.LockoutEndUtc != null && candidate.LockoutEndUtc <= utcNow
                                ? 1
                                : candidate.AccessFailedCount + 1)
                        .SetProperty(
                            candidate => candidate.LockoutEndUtc,
                            candidate => candidate.LockoutEndUtc != null && candidate.LockoutEndUtc <= utcNow
                                ? (LoginLockoutPolicy.MaxFailedAttempts <= 1
                                    ? utcNow.AddMinutes(LoginLockoutPolicy.LockoutMinutes)
                                    : (DateTime?)null)
                                : (candidate.AccessFailedCount + 1 >= LoginLockoutPolicy.MaxFailedAttempts
                                    ? utcNow.AddMinutes(LoginLockoutPolicy.LockoutMinutes)
                                    : candidate.LockoutEndUtc)),
                        cancellationToken);

                // Se descarta cualquier mutacion en memoria (ClearExpiredLockout) para que un
                // SaveChanges posterior no pise el contador atomico.
                _db.ChangeTracker.Clear();

                result = new LocalResolveResult(LocalResolveOutcome.InvalidCredentials, ToDto(request, now), Message: AuthorizationMessages.InvalidCredentials);
                return;
            }

            if (!IsElevatedRole(user.Role))
            {
                result = new LocalResolveResult(LocalResolveOutcome.InvalidCredentials, ToDto(request, now), Message: AuthorizationMessages.InvalidCredentials);
                return;
            }

            // Lote 10 (S11): el supervisor no puede aprobar su propia solicitud con sus propias
            // credenciales (la identidad ya se valido contra la BD y esta activa).
            if (request.RequestedByUserId == user.Id)
            {
                result = new LocalResolveResult(
                    LocalResolveOutcome.InvalidCredentials,
                    ToDto(request, now),
                    Message: "Nadie puede autorizar su propia solicitud.");
                return;
            }

            // 8.188-H1: misma jerarquia action-specific que la resolucion remota. Las credenciales
            // eran validas, por lo que no se registra intento fallido ni se reclama la solicitud.
            if (request.ActionType == AuthorizationActionType.PettyCashExpense)
            {
                string? pettyCashDenial = await ValidatePettyCashResolverAsync(request, user.Role, cancellationToken);
                if (pettyCashDenial is not null)
                {
                    result = new LocalResolveResult(LocalResolveOutcome.InvalidCredentials, ToDto(request, now), Message: pettyCashDenial);
                    return;
                }
            }

            if (request.ActionType == AuthorizationActionType.ManualPriceOverride)
            {
                var allowedRoles = await GetManualPriceAllowedRolesAsync(cancellationToken);
                if (!allowedRoles.Contains(user.Role))
                {
                    result = new LocalResolveResult(
                        LocalResolveOutcome.InvalidCredentials,
                        ToDto(request, now),
                        Message: "Su rol no tiene permiso habilitado para aprobar cambios de precio manual.");
                    return;
                }
            }

            if (request.ActionType == AuthorizationActionType.CustomerAdvanceRefund
                && user.Role != UserRole.Admin)
            {
                result = new LocalResolveResult(
                    LocalResolveOutcome.InvalidCredentials,
                    ToDto(request, now),
                    Message: "Solo un Administrador puede autorizar la devolución en efectivo de un anticipo.");
                return;
            }

            // PERF-01: Apertura transaccional breve exclusiva para el claim y auditoria atomicos (<2ms)
            var resolutionNow = UtcNowSeconds();
            await using var transaction = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(cancellationToken)
                : null;

            var claimed = await ClaimResolutionAsync(request.Id, AuthorizationStatus.Approved, AuthorizationResolutionMode.Local, user.Id, user.Name, reason, resolutionNow, cancellationToken);

            if (claimed == 1)
            {
                // Lote 10 (S5): reset atomico del contador; se desacopla del SaveChanges de auditoria
                // para no pisar un incremento concurrente con el estado leido antes del claim.
                await _db.Users
                    .Where(candidate => candidate.Id == user.Id)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(candidate => candidate.AccessFailedCount, 0)
                        .SetProperty(candidate => candidate.LockoutEndUtc, (DateTime?)null),
                        cancellationToken);
                _db.Entry(user).State = EntityState.Detached;

                _db.AuthorizationAudits.Add(BuildAudit(request, AuthorizationStatus.Approved, AuthorizationResolutionMode.Local, user.Id, user.Name, reason, resolutionNow));
                await _db.SaveChangesAsync(cancellationToken);
                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                result = new LocalResolveResult(
                    LocalResolveOutcome.Resolved,
                    ToDto(request, resolutionNow) with
                    {
                        Status = AuthorizationStatus.Approved,
                        ResolutionMode = AuthorizationResolutionMode.Local,
                        ResolvedByUserId = user.Id,
                        ResolvedByName = user.Name,
                        ResolutionReason = reason,
                        ResolvedAt = resolutionNow
                    },
                    user.Id,
                    user.Name);
                return;
            }

            // Perdio la carrera: se descarta cualquier mutacion en memoria del usuario y la
            // transaccion se revierte al disponerse (nada se persistio).
            _db.ChangeTracker.Clear();
            result = await MapCurrentLocalAsync(requestId, resolutionNow, cancellationToken);
        });

        return result;
    }

    public async Task<ConsumeAuthorizationResult> TryConsumeAsync(
        int requestId,
        int userId,
        AuthorizationActionType actionType,
        int? saleId,
        string contextHash,
        CancellationToken cancellationToken = default)
    {
        var now = UtcNowSeconds();
        var tokenFloor = now.Subtract(_tokenTtl);

        // Lote 11 (S2): en PostgreSQL el UPDATE de ConsumedAt y la fila append-only de auditoria se
        // reclaman juntos cuando no hay una transaccion ambiente; dentro de una transaccion
        // financiera (los 5 flujos protegidos) el mismo contexto participa y el commit/rollback lo
        // decide el servicio. SQLite/test conserva autocommit para no interferir con los
        // interleavers deterministas (el esquema de test no ejecuta la migracion del trigger).
        await using var ownedTransaction = _db.Database.IsNpgsql() && _db.Database.CurrentTransaction == null
            ? await _db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        try
        {
            // W1 (8.151, design D2): el claim lleva TODAS las condiciones de binding en el WHERE;
            // validar en una pre-lectura y reclamar despues abria una ventana TOCTOU.
            var claim = _db.AuthorizationRequests
                .Where(candidate => candidate.Id == requestId
                    && candidate.Status == AuthorizationStatus.Approved
                    && candidate.ConsumedAt == null
                    && candidate.RequestedByUserId == userId
                    && candidate.ActionType == actionType
                    && candidate.ContextHash == contextHash
                    && candidate.ResolvedAt >= tokenFloor);

            // Comparacion explicita contra NULL (el operador SQL = no matchea NULL = NULL).
            claim = saleId.HasValue
                ? claim.Where(candidate => candidate.SaleId == saleId.Value)
                : claim.Where(candidate => candidate.SaleId == null);

            var claimed = await claim.ExecuteUpdateAsync(
                setters => setters.SetProperty(candidate => candidate.ConsumedAt, now),
                cancellationToken);

            if (claimed == 1)
            {
                var consumed = await LoadRequestAsync(requestId, cancellationToken);
                if (consumed is not null)
                {
                    _db.AuthorizationAudits.Add(BuildAudit(
                        consumed,
                        AuthorizationStatus.Approved,
                        consumed.ResolutionMode,
                        consumed.ResolvedByUserId,
                        consumed.ResolvedByName,
                        ConsumptionAuditReason,
                        now));
                    await _db.SaveChangesAsync(cancellationToken);
                }

                if (ownedTransaction != null)
                {
                    await ownedTransaction.CommitAsync(cancellationToken);
                }

                return new ConsumeAuthorizationResult(
                    ConsumeAuthorizationOutcome.Consumed,
                    RequestId: requestId,
                    AuthorizedByUserId: consumed?.ResolvedByUserId);
            }

            if (ownedTransaction != null)
            {
                // Clasificar antes de revertir conserva la foto de una mutacion concurrente que
                // compartio esta transaccion (tests de interleave); si la foto no explica el
                // fallo, se revierte y se re-clasifica contra el estado confirmado por el ganador.
                var failure = await ClassifyConsumeFailureAsync(requestId, userId, actionType, saleId, contextHash, cancellationToken);
                await ownedTransaction.RollbackAsync(cancellationToken);

                if (failure.Outcome == ConsumeAuthorizationOutcome.TokenExpired)
                {
                    return await ClassifyConsumeFailureAsync(requestId, userId, actionType, saleId, contextHash, cancellationToken);
                }

                return failure;
            }

            return await ClassifyConsumeFailureAsync(requestId, userId, actionType, saleId, contextHash, cancellationToken);
        }
        catch
        {
            if (ownedTransaction != null)
            {
                await ownedTransaction.RollbackAsync(CancellationToken.None);
            }

            throw;
        }
    }

    /// <summary>
    /// W1 (8.151, design D2): con 0 filas reclamadas la unica salida es una lectura de
    /// clasificacion; preserva los outcomes precisos del contrato de consumo.
    /// </summary>
    private async Task<ConsumeAuthorizationResult> ClassifyConsumeFailureAsync(
        int requestId,
        int userId,
        AuthorizationActionType actionType,
        int? saleId,
        string contextHash,
        CancellationToken cancellationToken)
    {
        var current = await LoadRequestAsync(requestId, cancellationToken);
        if (current == null)
        {
            return new ConsumeAuthorizationResult(ConsumeAuthorizationOutcome.NotFound);
        }

        if (current.Status != AuthorizationStatus.Approved)
        {
            return new ConsumeAuthorizationResult(ConsumeAuthorizationOutcome.NotApproved);
        }

        if (current.ConsumedAt.HasValue)
        {
            return new ConsumeAuthorizationResult(ConsumeAuthorizationOutcome.AlreadyConsumed);
        }

        if (current.RequestedByUserId != userId)
        {
            return new ConsumeAuthorizationResult(ConsumeAuthorizationOutcome.WrongUser);
        }

        if (current.ActionType != actionType)
        {
            return new ConsumeAuthorizationResult(ConsumeAuthorizationOutcome.WrongAction);
        }

        if (current.SaleId != saleId)
        {
            return new ConsumeAuthorizationResult(ConsumeAuthorizationOutcome.WrongSale);
        }

        if (!string.Equals(current.ContextHash, contextHash, StringComparison.Ordinal))
        {
            return new ConsumeAuthorizationResult(ConsumeAuthorizationOutcome.ContextMismatch);
        }

        return new ConsumeAuthorizationResult(ConsumeAuthorizationOutcome.TokenExpired);
    }

    public async Task<CancelAuthorizationResult> CancelAsync(
        int requestId,
        int requesterUserId,
        CancellationToken cancellationToken = default)
    {
        CancelAuthorizationResult result = null!;

        await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();

            var now = UtcNowSeconds();
            await using var transaction = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(cancellationToken)
                : null;

            var request = await LoadRequestAsync(requestId, cancellationToken);
            if (request == null)
            {
                result = new CancelAuthorizationResult(CancelAuthorizationOutcome.NotFound, Message: AuthorizationMessages.RequestNotFound);
                return;
            }

            if (request.RequestedByUserId != requesterUserId)
            {
                result = new CancelAuthorizationResult(
                    CancelAuthorizationOutcome.Forbidden,
                    ToDto(request, now),
                    AuthorizationMessages.CancelRequesterOnly);
                return;
            }

            if (request.Status is AuthorizationStatus.Approved or AuthorizationStatus.Rejected or AuthorizationStatus.Cancelled)
            {
                result = new CancelAuthorizationResult(
                    CancelAuthorizationOutcome.AlreadyResolved,
                    ToDto(request, now),
                    AuthorizationMessages.AlreadyResolvedBy(request.ResolvedByName ?? "otro usuario"));
                return;
            }

            if (request.Status == AuthorizationStatus.Expired)
            {
                result = new CancelAuthorizationResult(
                    CancelAuthorizationOutcome.Expired,
                    ToDto(request, now),
                    AuthorizationMessages.RequestExpired);
                return;
            }

            if (now >= request.ExpiresAt)
            {
                if (await ClaimExpiryAsync(request.Id, now, cancellationToken) == 1)
                {
                    _db.AuthorizationAudits.Add(BuildAudit(request, AuthorizationStatus.Expired, null, null, null, null, now));
                    await _db.SaveChangesAsync(cancellationToken);
                    if (transaction != null)
                    {
                        await transaction.CommitAsync(cancellationToken);
                    }

                    result = new CancelAuthorizationResult(
                        CancelAuthorizationOutcome.Expired,
                        ToDto(request, now) with { Status = AuthorizationStatus.Expired, ResolvedAt = now },
                        AuthorizationMessages.RequestExpired);
                    return;
                }

                result = await MapCurrentCancelAsync(requestId, requesterUserId, now, cancellationToken);
                return;
            }

            var claimed = await ClaimCancellationAsync(request.Id, requesterUserId, now, cancellationToken);
            if (claimed == 1)
            {
                _db.AuthorizationAudits.Add(BuildAudit(request, AuthorizationStatus.Cancelled, null, null, null, null, now));
                await _db.SaveChangesAsync(cancellationToken);
                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                result = new CancelAuthorizationResult(
                    CancelAuthorizationOutcome.Cancelled,
                    ToDto(request, now) with { Status = AuthorizationStatus.Cancelled, ResolvedAt = now });
                return;
            }

            result = await MapCurrentCancelAsync(requestId, requesterUserId, now, cancellationToken);
        });

        return result;
    }

    /// <summary>
    /// 8.188-H1 (Paso 13, S4): regla action-specific de resolucion del egreso de caja chica,
    /// derivada del rol PERSISTIDO porque la solicitud no snapshotea el rol del solicitante (sin
    /// migracion). Admin resuelve cualquiera; Manager solo solicitudes creadas por un cajero (una
    /// creada por un Manager exige Admin); cualquier otro rol, o un solicitante desconocido, falla
    /// cerrado.
    /// </summary>
    private async Task<string?> ValidatePettyCashResolverAsync(
        AuthorizationRequest request,
        UserRole? resolverRole,
        CancellationToken cancellationToken)
    {
        if (resolverRole == UserRole.Admin)
        {
            return null;
        }

        if (resolverRole != UserRole.Manager)
        {
            return "Solo un Administrador o Supervisor puede autorizar el gasto de caja chica.";
        }

        var requesterRole = await FindUserRoleAsync(request.RequestedByUserId, cancellationToken);
        if (requesterRole != UserRole.Cashier)
        {
            // Una solicitud creada por un Manager/Admin exige Admin; el mensaje refleja esa regla.
            return PettyCashAdminApproverRequiredMessage;
        }

        // Fail-closed sobre ContextJson: un Manager jamás puede aprobar una anulación de caja chica
        // ni un monto USD que supere el umbral operativo vigente. Audit Round 4 (#6): parser
        // compartido fail-closed (isCancellation requerido como boolean JSON, sin default fail-open).
        if (!Core.Security.PettyCashAuthorizationContextParser.TryParse(request.ContextJson, out decimal amountUsd, out bool isCancellation))
        {
            return "La solicitud de caja chica no tiene un contexto válido para ser autorizada.";
        }

        if (isCancellation)
        {
            return "Solo un Administrador puede autorizar la anulación de un gasto de caja chica.";
        }

        decimal thresholdUsd = await ResolvePettyCashThresholdAsync(cancellationToken);
        if (amountUsd > thresholdUsd)
        {
            return "Solo un Administrador puede autorizar un gasto de caja chica que supera el umbral operativo.";
        }

        return null;
    }

    private async Task<decimal> ResolvePettyCashThresholdAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_settingsService is null)
        {
            return PettyCashAuthorizationPolicy.DefaultThresholdUsd;
        }

        try
        {
            string? raw = await _settingsService.GetSettingAsync(PettyCashAuthorizationPolicy.ThresholdSettingKey);
            return PettyCashAuthorizationPolicy.ResolveThresholdUsd(raw);
        }
        catch
        {
            return PettyCashAuthorizationPolicy.DefaultThresholdUsd;
        }
    }

    private Task<int> ClaimResolutionAsync(
        int requestId,
        AuthorizationStatus targetStatus,
        AuthorizationResolutionMode mode,
        int resolverUserId,
        string resolverName,
        string? reason,
        DateTime resolvedAt,
        CancellationToken cancellationToken)
        => _db.AuthorizationRequests
            .Where(candidate => candidate.Id == requestId && candidate.Status == AuthorizationStatus.Pending)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(candidate => candidate.Status, targetStatus)
                .SetProperty(candidate => candidate.ResolutionMode, mode)
                .SetProperty(candidate => candidate.ResolvedByUserId, resolverUserId)
                .SetProperty(candidate => candidate.ResolvedByName, resolverName)
                .SetProperty(candidate => candidate.ResolutionReason, reason)
                .SetProperty(candidate => candidate.ResolvedAt, resolvedAt), cancellationToken);

    /// <summary>
    /// 8.151 (W1, design D4): transicion atomica Pending -> Cancelled restringida al solicitante;
    /// la auditoria con resolver nulo la agrega el llamador solo cuando este UPDATE afecta 1 fila.
    /// </summary>
    private Task<int> ClaimCancellationAsync(
        int requestId,
        int requesterUserId,
        DateTime now,
        CancellationToken cancellationToken)
        => _db.AuthorizationRequests
            .Where(candidate => candidate.Id == requestId
                && candidate.Status == AuthorizationStatus.Pending
                && candidate.RequestedByUserId == requesterUserId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(candidate => candidate.Status, AuthorizationStatus.Cancelled)
                .SetProperty(candidate => candidate.ResolvedAt, now), cancellationToken);

    private static ResolveAuthorizationResult AlreadyResolvedResult(AuthorizationRequest request, DateTime now)
        => new(
            ResolveAuthorizationOutcome.AlreadyResolved,
            ToDto(request, now),
            AuthorizationMessages.AlreadyResolvedBy(request.ResolvedByName ?? "otro usuario"));

    private async Task<ResolveAuthorizationResult> MapCurrentResolveAsync(int requestId, DateTime now, CancellationToken cancellationToken)
    {
        var current = await LoadRequestAsync(requestId, cancellationToken);
        return ClassifyCurrent(current, now) switch
        {
            CurrentRequestState.NotFound => new ResolveAuthorizationResult(ResolveAuthorizationOutcome.NotFound, Message: AuthorizationMessages.RequestNotFound),
            CurrentRequestState.Expired => new ResolveAuthorizationResult(
                ResolveAuthorizationOutcome.Expired,
                ToDto(current!, now) with { Status = AuthorizationStatus.Expired },
                AuthorizationMessages.RequestExpired),
            _ => AlreadyResolvedResult(current!, now)
        };
    }

    private async Task<LocalResolveResult> MapCurrentLocalAsync(int requestId, DateTime now, CancellationToken cancellationToken)
    {
        var current = await LoadRequestAsync(requestId, cancellationToken);
        return ClassifyCurrent(current, now) switch
        {
            CurrentRequestState.NotFound => new LocalResolveResult(LocalResolveOutcome.NotFound, Message: AuthorizationMessages.RequestNotFound),
            CurrentRequestState.Expired => new LocalResolveResult(
                LocalResolveOutcome.Expired,
                ToDto(current!, now) with { Status = AuthorizationStatus.Expired },
                Message: AuthorizationMessages.RequestExpired),
            _ => new LocalResolveResult(
                LocalResolveOutcome.AlreadyResolved,
                ToDto(current!, now),
                Message: AuthorizationMessages.AlreadyResolvedBy(current!.ResolvedByName ?? "otro usuario"))
        };
    }

    /// <summary>
    /// 8.151 (W1, design D4): clasifica un claim de cancelacion perdido (resolucion o
    /// cancelacion concurrente ganadora) preservando los outcomes del contrato.
    /// </summary>
    private async Task<CancelAuthorizationResult> MapCurrentCancelAsync(
        int requestId,
        int requesterUserId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var current = await LoadRequestAsync(requestId, cancellationToken);
        if (current is not null && current.RequestedByUserId != requesterUserId)
        {
            return new CancelAuthorizationResult(CancelAuthorizationOutcome.Forbidden, ToDto(current, now), AuthorizationMessages.CancelRequesterOnly);
        }

        return ClassifyCurrent(current, now) switch
        {
            CurrentRequestState.NotFound => new CancelAuthorizationResult(CancelAuthorizationOutcome.NotFound, Message: AuthorizationMessages.RequestNotFound),
            CurrentRequestState.Expired => new CancelAuthorizationResult(
                CancelAuthorizationOutcome.Expired,
                ToDto(current!, now) with { Status = AuthorizationStatus.Expired },
                AuthorizationMessages.RequestExpired),
            _ => new CancelAuthorizationResult(
                CancelAuthorizationOutcome.AlreadyResolved,
                ToDto(current!, now),
                AuthorizationMessages.AlreadyResolvedBy(current!.ResolvedByName ?? "otro usuario"))
        };
    }
}
