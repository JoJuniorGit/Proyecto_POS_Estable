using Core.Common;
using Core.Entities;
using Core.Interfaces;
using Core.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sales.Module.Services;

/// <summary>
/// 8.150 (T2, design D2): maquina de estados de autorizaciones remotas. Toda transicion
/// terminal (Approved/Rejected/Expired) se reclama con un UPDATE condicional sobre
/// Status = Pending y agrega exactamente una fila AuthorizationAudit en la misma transaccion;
/// la primera respuesta gana y el consumo del token es single-use. 8.188-H1 agrega la jerarquia
/// del egreso de caja chica: un Manager puede emitir la solicitud (aprobador derivado Admin) y
/// solo un Admin resuelve las solicitudes creadas por un Manager.
/// </summary>
public class AuthorizationService : IAuthorizationService
{
    // Lote 10 residual: las devoluciones con muchas lineas no entran en 4 KB. 16 KB cubre
    // carritos grandes sin abrir un vector de payloads ilimitados.
    private const int MaxContextJsonBytes = 16384;

    // Lote 11 (S2): la auditoria de consumo reutiliza la fila append-only existente; el motivo
    // distingue el evento de consumo de la resolucion del supervisor que habilito el token.
    public const string ConsumptionAuditReason = "TokenConsumed";

    // 8.188-H1 (Paso 13, S4): negacion de autoridad al resolver el egreso de caja chica. El
    // contrato de ResolveAuthorizationOutcome solo expone desenlaces terminales y NotFound: la
    // negacion se reporta con el unico desenlace no terminal y con la solicitud SIN reclamar
    // (falla cerrado), de modo que un Admin todavia pueda aprobarla.
    private const string PettyCashAdminApproverRequiredMessage =
        "Esta solicitud de caja chica fue creada por un Supervisor: solo un Administrador puede autorizarla.";

    // W1: el indice unico parcial de dedupe y las dos formas de nombrarlo que exponen los
    // proveedores (Npgsql: constraint/indice; SQLite: columnas, nunca el nombre del indice).
    private const string PendingDedupeIndexName = "IX_AuthorizationRequests_PendingDedupe";
    private const string SqlitePendingDedupeViolation =
        "UNIQUE constraint failed: AuthorizationRequests.RequestedByUserId, AuthorizationRequests.SaleId, AuthorizationRequests.ActionType";

    private static readonly string _dummyPasswordHash = PasswordHasher.HashPassword("dummy-8.150-local");

    private readonly SalesDbContext _db;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeSpan _tokenTtl;
    private readonly ISystemSettingsService? _settingsService;

    public AuthorizationService(
        SalesDbContext db,
        TimeSpan? requestTimeout = null,
        TimeSpan? tokenTtl = null,
        ISystemSettingsService? settingsService = null)
    {
        ArgumentNullException.ThrowIfNull(db);

        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(60);
        _tokenTtl = tokenTtl ?? TimeSpan.FromSeconds(60);

        if (_requestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(requestTimeout), "El timeout de la solicitud debe ser positivo.");
        }

        if (_tokenTtl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(tokenTtl), "El TTL del token debe ser positivo.");
        }

        _db = db;
        _settingsService = settingsService;
    }

    public static bool IsElevatedRole(UserRole role) => role is UserRole.Admin or UserRole.Manager;

    /// <summary>
    /// 8.188-H1 (Paso 13, S4): excepcion explicita por accion al cortocircuito historico de
    /// elevacion. La solicitud de caja chica creada por un Manager (sobre el umbral) debe poder
    /// emitirse: su aprobador derivado es un Admin y sin la solicitud la espera degrada a Failed.
    /// Admin conserva la auto-autorizacion (no requiere solicitud) y las acciones historicas
    /// (ManualPriceOverride/CreditOverLimit) mantienen la semantica intacta para todo rol elevado.
    /// </summary>
    private static bool AllowsElevatedRequester(UserRole role, AuthorizationActionType actionType)
        => role == UserRole.Manager && actionType is AuthorizationActionType.PettyCashExpense or AuthorizationActionType.CustomerAdvanceRefund;

    private async Task<IReadOnlyList<UserRole>> GetManualPriceAllowedRolesAsync(CancellationToken cancellationToken)
    {
        if (_settingsService is null)
        {
            return Core.Services.ManualPricePolicy.DefaultAllowedRoles;
        }

        var raw = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.ManualPriceOverrideAllowedRoles);
        return Core.Services.ManualPricePolicy.ParseStoredOrDefault(raw);
    }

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
        // ni un monto USD que supere el umbral operativo vigente.
        if (!TryParsePettyCashContextValues(request.ContextJson, out decimal amountUsd, out bool isCancellation))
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

    private static bool TryParsePettyCashContextValues(string? contextJson, out decimal amountUsd, out bool isCancellation)
    {
        amountUsd = 0m;
        isCancellation = false;

        if (string.IsNullOrWhiteSpace(contextJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(contextJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (TryGetJsonPropertyIgnoreCase(root, "isCancellation", out var cancelElement))
            {
                if (cancelElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return false;
                }

                isCancellation = cancelElement.GetBoolean();
            }

            if (!TryGetJsonPropertyIgnoreCase(root, "amountUsd", out var usdElement)
                || !TryReadDecimal(usdElement, out amountUsd)
                || amountUsd < 0m)
            {
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetJsonPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryReadDecimal(JsonElement element, out decimal value)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out value))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.String
            && decimal.TryParse(element.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0m;
        return false;
    }

    /// <summary>
    /// Rol persistido del usuario (fuente de verdad para la jerarquia de caja chica): la fila
    /// ausente devuelve null y la regla falla cerrado.
    /// </summary>
    /// <summary>
    /// Rol y estado activo persistidos del usuario (fuente de verdad para resolver): la fila
    /// ausente devuelve null y la regla falla cerrado.
    /// </summary>
    private async Task<(UserRole Role, bool IsActive)?> FindUserStateAsync(int userId, CancellationToken cancellationToken)
    {
        var user = await _db.Users
            .AsNoTracking()
            .Where(candidate => candidate.Id == userId)
            .Select(candidate => new { candidate.Role, candidate.IsActive })
            .FirstOrDefaultAsync(cancellationToken);

        return user is null ? null : (user.Role, user.IsActive);
    }

    private async Task<UserRole?> FindUserRoleAsync(int userId, CancellationToken cancellationToken)
    {
        var user = await _db.Users
            .AsNoTracking()
            .Where(candidate => candidate.Id == userId)
            .Select(candidate => new { candidate.Role })
            .FirstOrDefaultAsync(cancellationToken);

        return user?.Role;
    }

    private async Task<User?> FindUserAsync(string searchInput, CancellationToken cancellationToken)
    {
        var searchLower = searchInput.ToLower();
        var withV = searchInput.StartsWith("V-", StringComparison.OrdinalIgnoreCase) ? searchLower : "v-" + searchLower;
        var digitsOnly = Regex.Replace(searchInput, @"[^\d]", "");

        // Lote 10 (S4): igualdad exacta case-insensitive (aprovecha ix_users_username_lower).
        // ILIKE interpretaba % y _ como wildcards y permitia resolver un usuario arbitrario.
        return await _db.Users.FirstOrDefaultAsync(user =>
            user.Username.ToLower() == searchLower ||
            user.Cedula.ToLower() == searchLower ||
            user.Cedula.ToLower() == withV ||
            (digitsOnly.Length > 0 && (user.Cedula.ToLower() == "v-" + digitsOnly || user.Cedula == digitsOnly)),
            cancellationToken);
    }

    private Task<AuthorizationRequest?> LoadRequestAsync(int requestId, CancellationToken cancellationToken)
        => _db.AuthorizationRequests.AsNoTracking().FirstOrDefaultAsync(candidate => candidate.Id == requestId, cancellationToken);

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

    private Task<int> ClaimExpiryAsync(int requestId, DateTime now, CancellationToken cancellationToken)
    {
        var tokenFloor = now.Subtract(_tokenTtl);

        return _db.AuthorizationRequests
            .Where(candidate => candidate.Id == requestId
                && ((candidate.Status == AuthorizationStatus.Pending && candidate.ExpiresAt <= now)
                    || (candidate.Status == AuthorizationStatus.Approved
                        && candidate.ConsumedAt == null
                        && candidate.ResolvedAt != null
                        && candidate.ResolvedAt <= tokenFloor)))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(candidate => candidate.Status, AuthorizationStatus.Expired)
                .SetProperty(candidate => candidate.ResolvedAt, now), cancellationToken);
    }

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

    private static AuthorizationAudit BuildAudit(
        AuthorizationRequest request,
        AuthorizationStatus status,
        AuthorizationResolutionMode? mode,
        int? resolverUserId,
        string? resolverName,
        string? reason,
        DateTime resolvedAt)
        => new()
        {
            RequestId = request.Id,
            ActionType = request.ActionType,
            SaleId = request.SaleId,
            Terminal = request.Terminal,
            RequestedByUserId = request.RequestedByUserId,
            RequestedByName = request.RequestedByName,
            Status = status,
            ResolutionMode = mode,
            ResolvedByUserId = resolverUserId,
            ResolvedByName = resolverName,
            Reason = reason,
            ContextJson = request.ContextJson,
            RequestedAt = request.CreatedAt,
            ResolvedAt = resolvedAt
        };

    private static ResolveAuthorizationResult AlreadyResolvedResult(AuthorizationRequest request, DateTime now)
        => new(
            ResolveAuthorizationOutcome.AlreadyResolved,
            ToDto(request, now),
            AuthorizationMessages.AlreadyResolvedBy(request.ResolvedByName ?? "otro usuario"));

    private enum CurrentRequestState
    {
        NotFound,
        Terminal,
        Expired,
        Open
    }

    private static CurrentRequestState ClassifyCurrent(AuthorizationRequest? current, DateTime now)
    {
        if (current is null)
        {
            return CurrentRequestState.NotFound;
        }

        if (current.Status is AuthorizationStatus.Approved or AuthorizationStatus.Rejected or AuthorizationStatus.Cancelled)
        {
            return CurrentRequestState.Terminal;
        }

        return current.Status == AuthorizationStatus.Expired || now >= current.ExpiresAt
            ? CurrentRequestState.Expired
            : CurrentRequestState.Open;
    }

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

    private static AuthorizationRequestDto ToDto(AuthorizationRequest request, DateTime now)
    {
        var remainingLifetimeSeconds = request.Status == AuthorizationStatus.Pending
            ? (int)Math.Max(0, Math.Ceiling((request.ExpiresAt - now).TotalSeconds))
            : 0;

        return new AuthorizationRequestDto
        {
            Id = request.Id,
            ActionType = request.ActionType,
            SaleId = request.SaleId,
            RequestedByUserId = request.RequestedByUserId,
            RequestedByName = request.RequestedByName,
            Terminal = request.Terminal,
            Status = request.Status,
            RemainingLifetimeSeconds = remainingLifetimeSeconds,
            ResolutionMode = request.ResolutionMode,
            ResolvedByUserId = request.ResolvedByUserId,
            ResolvedByName = request.ResolvedByName,
            ResolutionReason = request.ResolutionReason,
            ContextJson = request.ContextJson,
            ContextHash = request.ContextHash,
            CreatedAt = request.CreatedAt,
            ExpiresAt = request.ExpiresAt,
            ResolvedAt = request.ResolvedAt,
            ConsumedAt = request.ConsumedAt
        };
    }

    private static DateTime UtcNowSeconds()
    {
        var utcNow = DateTime.UtcNow;
        return utcNow.AddTicks(-(utcNow.Ticks % TimeSpan.TicksPerSecond));
    }
}
