using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Exceptions;
using Sales.Module.Interfaces;

namespace Sales.Module.Services;

/// <summary>
/// Servicio unificado de reclamo exclusivo de gestión (lease con terminal, sesión, TTL,
/// heartbeat, liberación forzada auditada y verificación transaccional en PostgreSQL).
/// </summary>
public sealed class ManagementClaimService : IManagementClaimService
{
    public static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromSeconds(90);

    private const int PickupClaimAdvisoryClass = 4;
    private const int CreditCustomerClaimAdvisoryClass = 5;

    private readonly SalesDbContext _context;
    private readonly ISalesClaimNotifier? _notifier;
    private readonly ILogger<ManagementClaimService>? _logger;
    private readonly TimeSpan _leaseDuration;
    private readonly Func<DateTime> _utcNow;

    public ManagementClaimService(
        SalesDbContext context,
        ISalesClaimNotifier? notifier = null,
        ILogger<ManagementClaimService>? logger = null,
        TimeSpan? leaseDuration = null,
        Func<DateTime>? utcNow = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _notifier = notifier;
        _logger = logger;
        _leaseDuration = leaseDuration is { TotalMilliseconds: > 0 } duration
            ? duration
            : DefaultLeaseDuration;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public async Task<ResourceClaimDto> ClaimAsync(
        string resourceType,
        int resourceId,
        int actingUserId,
        ClaimResourceRequestDto? request,
        bool canForce,
        CancellationToken cancellationToken = default)
    {
        ValidateResourceArgs(resourceType, resourceId, actingUserId);

        if (request?.Takeover == true && !canForce)
        {
            throw new UnauthorizedAccessException("Solo Administradores o Supervisores pueden tomar el control de otro cajero.");
        }

        string terminal = NormalizeTerminal(request?.Terminal);
        string sessionId = NormalizeSessionId(request?.SessionId, actingUserId, terminal);
        string action = NormalizeAction(request?.Action, resourceType);
        string? reason = NormalizeReason(request?.Reason);

        ResourceClaimDto result = null!;
        var strategy = _context.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            try
            {
                await AcquireResourceClaimAdvisoryLockAsync(_context, resourceType, resourceId, cancellationToken);
                await EnsureResourceExistsAndEligibleAsync(resourceType, resourceId, cancellationToken);

                DateTime now = _utcNow();
                DateTime expiresAt = now.Add(_leaseDuration);
                string actorName = await ResolveUserNameAsync(_context, actingUserId, cancellationToken);

                var existing = await LoadClaimForUpdateAsync(_context, resourceType, resourceId, cancellationToken);

                if (existing != null && existing.ExpiresAtUtc > now)
                {
                    bool sameOwner = IsSameSession(existing, actingUserId, sessionId, terminal);
                    if (sameOwner)
                    {
                        existing.ClaimAction = action;
                        existing.ClaimedByUserName = actorName;
                        existing.ClaimedByTerminal = terminal;
                        existing.LastHeartbeatAtUtc = now;
                        existing.ExpiresAtUtc = expiresAt;
                    }
                    else if (request?.Takeover == true && canForce)
                    {
                        RecordAudit(
                            _context,
                            resourceType,
                            resourceId,
                            "Takeover",
                            actingUserId,
                            actorName,
                            terminal,
                            existing,
                            reason ?? "Toma de control administrativa",
                            now);

                        existing.ClaimToken = Guid.NewGuid();
                        existing.SessionId = sessionId;
                        existing.ClaimedByUserId = actingUserId;
                        existing.ClaimedByUserName = actorName;
                        existing.ClaimedByTerminal = terminal;
                        existing.ClaimAction = action;
                        existing.ClaimedAtUtc = now;
                        existing.LastHeartbeatAtUtc = now;
                        existing.ExpiresAtUtc = expiresAt;
                    }
                    else
                    {
                        throw BuildLockedException(existing, isLostClaim: false);
                    }
                }
                else if (existing != null)
                {
                    existing.ClaimToken = Guid.NewGuid();
                    existing.SessionId = sessionId;
                    existing.ClaimedByUserId = actingUserId;
                    existing.ClaimedByUserName = actorName;
                    existing.ClaimedByTerminal = terminal;
                    existing.ClaimAction = action;
                    existing.ClaimedAtUtc = now;
                    existing.LastHeartbeatAtUtc = now;
                    existing.ExpiresAtUtc = expiresAt;
                }
                else
                {
                    existing = new ManagementClaim
                    {
                        ResourceType = resourceType,
                        ResourceId = resourceId,
                        ClaimToken = Guid.NewGuid(),
                        SessionId = sessionId,
                        ClaimedByUserId = actingUserId,
                        ClaimedByUserName = actorName,
                        ClaimedByTerminal = terminal,
                        ClaimAction = action,
                        ClaimedAtUtc = now,
                        LastHeartbeatAtUtc = now,
                        ExpiresAtUtc = expiresAt
                    };
                    _context.ManagementClaims.Add(existing);
                }

                await _context.SaveChangesAsync(cancellationToken);
                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                result = ToDto(existing, isOwnedByCurrentSession: true, includeToken: true);
            }
            catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }

                _context.ChangeTracker.Clear();
                var holder = await _context.ManagementClaims
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.ResourceType == resourceType && c.ResourceId == resourceId, cancellationToken);
                throw holder != null
                    ? BuildLockedException(holder, isLostClaim: false)
                    : new ResourceLockedException(resourceType, resourceId, null, null, null, action, null, null, isLostClaim: false);
            }
            catch (DbUpdateConcurrencyException)
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }

                _context.ChangeTracker.Clear();
                var holder = await _context.ManagementClaims
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.ResourceType == resourceType && c.ResourceId == resourceId, cancellationToken);
                throw holder != null
                    ? BuildLockedException(holder, isLostClaim: false)
                    : new ResourceLockedException(resourceType, resourceId, null, null, null, action, null, null, isLostClaim: false);
            }
            catch
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                throw;
            }
        });

        await NotifyChangedAsync(resourceType, cancellationToken);
        return result;
    }

    public async Task<ResourceClaimDto> HeartbeatAsync(
        string resourceType,
        int resourceId,
        int actingUserId,
        HeartbeatClaimRequestDto? request,
        CancellationToken cancellationToken = default)
    {
        ValidateResourceArgs(resourceType, resourceId, actingUserId);

        string terminal = NormalizeTerminal(request?.Terminal);
        string sessionId = NormalizeSessionId(request?.SessionId, actingUserId, terminal);
        Guid? claimToken = request?.ClaimToken;

        ResourceClaimDto result = null!;
        var strategy = _context.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            try
            {
                await AcquireResourceClaimAdvisoryLockAsync(_context, resourceType, resourceId, cancellationToken);

                DateTime now = _utcNow();
                var existing = await LoadClaimForUpdateAsync(_context, resourceType, resourceId, cancellationToken);

                if (existing == null || existing.ExpiresAtUtc <= now)
                {
                    if (existing != null)
                    {
                        _context.ManagementClaims.Remove(existing);
                        await _context.SaveChangesAsync(cancellationToken);
                        if (transaction != null)
                        {
                            await transaction.CommitAsync(cancellationToken);
                        }
                    }

                    throw new ResourceLockedException(
                        resourceType,
                        resourceId,
                        existing?.ClaimedByUserId,
                        existing?.ClaimedByUserName,
                        existing?.ClaimedByTerminal,
                        existing?.ClaimAction ?? "None",
                        existing?.ClaimedAtUtc,
                        existing?.ExpiresAtUtc,
                        isLostClaim: true);
                }

                bool matchesOwner = IsCallerOwnerForMutation(existing, actingUserId, claimToken, sessionId);
                if (!matchesOwner)
                {
                    throw BuildLockedException(existing, isLostClaim: claimToken.HasValue);
                }

                existing.LastHeartbeatAtUtc = now;
                existing.ExpiresAtUtc = now.Add(_leaseDuration);

                await _context.SaveChangesAsync(cancellationToken);
                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                result = ToDto(existing, isOwnedByCurrentSession: true, includeToken: true);
            }
            catch
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                throw;
            }
        });

        return result;
    }

    public async Task<ResourceClaimDto?> ReleaseAsync(
        string resourceType,
        int resourceId,
        int actingUserId,
        bool force,
        bool canForce,
        ReleaseClaimRequestDto? request,
        CancellationToken cancellationToken = default)
    {
        ValidateResourceArgs(resourceType, resourceId, actingUserId);

        if (force && !canForce)
        {
            throw new UnauthorizedAccessException("Solo Administradores o Supervisores pueden liberar el bloqueo de otro cajero.");
        }

        string terminal = NormalizeTerminal(request?.Terminal);
        string? sessionId = string.IsNullOrWhiteSpace(request?.SessionId) ? null : request.SessionId.Trim();
        Guid? claimToken = request?.ClaimToken;
        string? reason = NormalizeReason(request?.Reason);

        bool released = false;
        var strategy = _context.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            try
            {
                await AcquireResourceClaimAdvisoryLockAsync(_context, resourceType, resourceId, cancellationToken);

                DateTime now = _utcNow();
                var existing = await LoadClaimForUpdateAsync(_context, resourceType, resourceId, cancellationToken);

                if (existing == null)
                {
                    if (transaction != null)
                    {
                        await transaction.CommitAsync(cancellationToken);
                    }
                    return;
                }

                if (existing.ExpiresAtUtc > now && !force)
                {
                    bool matchesOwner = IsCallerOwnerForRelease(existing, actingUserId, claimToken, sessionId);
                    if (!matchesOwner)
                    {
                        throw BuildLockedException(existing, isLostClaim: false);
                    }
                }
                else if (force && existing.ExpiresAtUtc > now)
                {
                    string actorName = await ResolveUserNameAsync(_context, actingUserId, cancellationToken);
                    RecordAudit(
                        _context,
                        resourceType,
                        resourceId,
                        "ForceRelease",
                        actingUserId,
                        actorName,
                        terminal,
                        existing,
                        reason ?? "Liberación forzada por supervisor",
                        now);
                }

                _context.ManagementClaims.Remove(existing);
                await _context.SaveChangesAsync(cancellationToken);
                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }
                released = true;
            }
            catch
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                throw;
            }
        });

        if (released)
        {
            await NotifyChangedAsync(resourceType, cancellationToken);
        }

        return null;
    }

    public async Task<int> ReleaseAllForSessionAsync(
        int actingUserId,
        string? sessionId,
        CancellationToken cancellationToken = default)
    {
        if (actingUserId <= 0) return 0;

        var query = _context.ManagementClaims
            .Where(c => c.ClaimedByUserId == actingUserId);

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            string trimmedSession = sessionId.Trim();
            query = query.Where(c => c.SessionId == trimmedSession);
        }

        var claims = await query.ToListAsync(cancellationToken);
        if (claims.Count == 0) return 0;

        var affectedTypes = claims.Select(c => c.ResourceType).Distinct(StringComparer.Ordinal).ToList();
        _context.ManagementClaims.RemoveRange(claims);
        await _context.SaveChangesAsync(cancellationToken);

        foreach (var resourceType in affectedTypes)
        {
            await NotifyChangedAsync(resourceType, cancellationToken);
        }

        return claims.Count;
    }

    public async Task<Dictionary<int, ResourceClaimDto>> GetActiveClaimsMapAsync(
        string resourceType,
        IReadOnlyCollection<int> resourceIds,
        int? currentUserId,
        string? currentSessionId,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<int, ResourceClaimDto>();
        if (resourceIds == null || resourceIds.Count == 0)
        {
            return result;
        }

        DateTime now = _utcNow();
        var ids = resourceIds.Distinct().ToList();
        var claims = await _context.ManagementClaims
            .AsNoTracking()
            .Where(c => c.ResourceType == resourceType
                && ids.Contains(c.ResourceId)
                && c.ExpiresAtUtc > now)
            .ToListAsync(cancellationToken);

        foreach (var claim in claims)
        {
            bool owned = currentUserId.HasValue
                && claim.ClaimedByUserId == currentUserId.Value
                && (string.IsNullOrWhiteSpace(currentSessionId)
                    || string.Equals(claim.SessionId, currentSessionId.Trim(), StringComparison.Ordinal));

            result[claim.ResourceId] = ToDto(claim, owned, includeToken: false);
        }

        return result;
    }

    /// <summary>
    /// Valida dentro de la transacción de negocio (después de adquirir pg_advisory_xact_lock sobre
    /// el recurso) que la sesión solicitante posea el reclamo activo o que el recurso esté libre
    /// para una acción directa sin token previo. Si el token presentado expiró o fue liberado,
    /// rechaza con ResourceLockedException (IsLostClaim = true).
    /// </summary>
    public static async Task ValidateAndConsumeInContextAsync(
        SalesDbContext context,
        string resourceType,
        int resourceId,
        ClaimExecutionContext? claimContext,
        bool consumeOnCommit,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        DateTime now = nowUtc ?? DateTime.UtcNow;
        var existing = await LoadClaimForUpdateAsync(context, resourceType, resourceId, cancellationToken);

        if (existing != null && existing.ExpiresAtUtc > now)
        {
            bool isOwned = claimContext != null && IsCallerOwnerForMutation(
                existing,
                claimContext.ActingUserId,
                claimContext.ClaimToken,
                claimContext.SessionId);

            if (!isOwned)
            {
                bool lostByTakeover = claimContext?.ClaimToken.HasValue == true
                    || claimContext?.RequireActiveClaim == true;
                throw BuildLockedException(existing, isLostClaim: lostByTakeover);
            }

            if (consumeOnCommit)
            {
                context.ManagementClaims.Remove(existing);
            }
            return;
        }

        if (existing != null)
        {
            // Reclamo expirado: si el caller traía ClaimToken o exigía reclamo activo, perdió el control.
            if (claimContext?.ClaimToken.HasValue == true || claimContext?.RequireActiveClaim == true)
            {
                throw BuildLockedException(existing, isLostClaim: true);
            }

            context.ManagementClaims.Remove(existing);
            return;
        }

        if (claimContext?.ClaimToken.HasValue == true || claimContext?.RequireActiveClaim == true)
        {
            throw new ResourceLockedException(
                resourceType,
                resourceId,
                null,
                null,
                null,
                "None",
                null,
                null,
                isLostClaim: true);
        }
    }

    private async Task EnsureResourceExistsAndEligibleAsync(
        string resourceType,
        int resourceId,
        CancellationToken cancellationToken)
    {
        if (string.Equals(resourceType, ClaimResourceTypes.PendingPickup, StringComparison.Ordinal))
        {
            var sale = await _context.Sales
                .AsNoTracking()
                .Where(s => s.Id == resourceId)
                .Select(s => new { s.Id, s.Status, s.DeliveryStatus })
                .FirstOrDefaultAsync(cancellationToken);

            if (sale == null)
            {
                throw new KeyNotFoundException($"Venta con ID {resourceId} no encontrada.");
            }

            if (sale.Status != SaleStatus.Completed
                || (sale.DeliveryStatus != SaleDeliveryStatus.PendingPickup
                    && sale.DeliveryStatus != SaleDeliveryStatus.PartiallyDelivered))
            {
                throw new InvalidOperationException("La venta no se encuentra en estado de retiro pendiente.");
            }

            return;
        }

        if (string.Equals(resourceType, ClaimResourceTypes.CreditCustomer, StringComparison.Ordinal))
        {
            bool exists = await _context.Customers
                .AsNoTracking()
                .AnyAsync(c => c.Id == resourceId, cancellationToken);

            if (!exists)
            {
                throw new KeyNotFoundException($"Cliente {resourceId} no encontrado.");
            }

            return;
        }

        throw new ArgumentException($"Tipo de recurso de reclamo desconocido: '{resourceType}'.");
    }

    private static async Task AcquireResourceClaimAdvisoryLockAsync(
        SalesDbContext context,
        string resourceType,
        int resourceId,
        CancellationToken cancellationToken)
    {
        if (!context.Database.IsNpgsql()) return;

        int classId = string.Equals(resourceType, ClaimResourceTypes.PendingPickup, StringComparison.Ordinal)
            ? PickupClaimAdvisoryClass
            : CreditCustomerClaimAdvisoryClass;

        await context.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock({0}, {1})",
            new object[] { classId, resourceId },
            cancellationToken);
    }

    private static async Task<ManagementClaim?> LoadClaimForUpdateAsync(
        SalesDbContext context,
        string resourceType,
        int resourceId,
        CancellationToken cancellationToken)
    {
        if (context.Database.IsNpgsql())
        {
            await context.Database.ExecuteSqlRawAsync(
                "SELECT 1 FROM \"ManagementClaims\" WHERE \"ResourceType\" = {0} AND \"ResourceId\" = {1} FOR UPDATE",
                new object[] { resourceType, resourceId },
                cancellationToken);
        }

        return await context.ManagementClaims
            .FirstOrDefaultAsync(
                c => c.ResourceType == resourceType && c.ResourceId == resourceId,
                cancellationToken);
    }

    private void RecordAudit(
        SalesDbContext context,
        string resourceType,
        int resourceId,
        string eventType,
        int actorUserId,
        string actorName,
        string actorTerminal,
        ManagementClaim previousClaim,
        string? reason,
        DateTime occurredAtUtc)
    {
        context.ManagementClaimAudits.Add(new ManagementClaimAudit
        {
            ResourceType = resourceType,
            ResourceId = resourceId,
            EventType = eventType,
            ActorUserId = actorUserId,
            ActorUserName = actorName,
            ActorTerminal = actorTerminal,
            PreviousUserId = previousClaim.ClaimedByUserId,
            PreviousUserName = previousClaim.ClaimedByUserName,
            PreviousTerminal = previousClaim.ClaimedByTerminal,
            Reason = reason,
            OccurredAtUtc = occurredAtUtc
        });

        _logger?.LogInformation(
            "[CLAIM_AUDIT] Event={EventType} ResourceType={ResourceType} ResourceId={ResourceId} ActorUserId={ActorUserId} ActorName={ActorName} ActorTerminal={ActorTerminal} PreviousUserId={PreviousUserId} PreviousName={PreviousName} PreviousTerminal={PreviousTerminal} Reason={Reason}",
            eventType,
            resourceType,
            resourceId,
            actorUserId,
            actorName,
            actorTerminal,
            previousClaim.ClaimedByUserId,
            previousClaim.ClaimedByUserName,
            previousClaim.ClaimedByTerminal,
            reason);

        AppLogger.LogSecurityAudit(
            $"[CLAIM_{eventType.ToUpperInvariant()}] Resource={resourceType}:{resourceId} Actor={actorUserId}:{actorName}@{actorTerminal} Previous={previousClaim.ClaimedByUserId}:{previousClaim.ClaimedByUserName}@{previousClaim.ClaimedByTerminal} Reason={reason ?? "N/A"} At={occurredAtUtc:O}");
    }

    private async Task NotifyChangedAsync(string resourceType, CancellationToken cancellationToken)
    {
        if (_notifier == null) return;

        try
        {
            if (string.Equals(resourceType, ClaimResourceTypes.PendingPickup, StringComparison.Ordinal))
            {
                await _notifier.NotifyPendingPickupsChangedAsync(cancellationToken);
            }
            else if (string.Equals(resourceType, ClaimResourceTypes.CreditCustomer, StringComparison.Ordinal))
            {
                await _notifier.NotifyCreditReceivablesChangedAsync(cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[ManagementClaimService] Falló la notificación SignalR para {ResourceType}.", resourceType);
        }
    }

    private static async Task<string> ResolveUserNameAsync(
        SalesDbContext context,
        int userId,
        CancellationToken cancellationToken)
    {
        var user = await context.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        if (user == null) return "Usuario Desconocido";
        if (!string.IsNullOrWhiteSpace(user.Name)) return user.Name;
        if (!string.IsNullOrWhiteSpace(user.FullName)) return user.FullName;
        return string.IsNullOrWhiteSpace(user.Cedula) ? "Usuario Desconocido" : user.Cedula;
    }

    private static bool IsSameSession(ManagementClaim existing, int actingUserId, string sessionId, string terminal)
    {
        if (existing.ClaimedByUserId != actingUserId) return false;
        if (!string.IsNullOrWhiteSpace(existing.SessionId) && !string.IsNullOrWhiteSpace(sessionId))
        {
            return string.Equals(existing.SessionId, sessionId, StringComparison.Ordinal);
        }

        return string.Equals(existing.ClaimedByTerminal, terminal, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCallerOwnerForMutation(
        ManagementClaim existing,
        int? actingUserId,
        Guid? claimToken,
        string? sessionId)
    {
        if (actingUserId.HasValue && existing.ClaimedByUserId != actingUserId.Value)
        {
            return false;
        }

        if (claimToken.HasValue)
        {
            return existing.ClaimToken == claimToken.Value;
        }

        if (!string.IsNullOrWhiteSpace(sessionId) && !string.IsNullOrWhiteSpace(existing.SessionId))
        {
            return string.Equals(existing.SessionId, sessionId.Trim(), StringComparison.Ordinal);
        }

        // Si el reclamo fue adquirido con token/sesión explícita de UI, un caller sin token ni sesión
        // (petición directa externa) no puede saltarse el bloqueo.
        return false;
    }

    private static bool IsCallerOwnerForRelease(
        ManagementClaim existing,
        int actingUserId,
        Guid? claimToken,
        string? sessionId)
    {
        if (existing.ClaimedByUserId != actingUserId) return false;

        if (claimToken.HasValue)
        {
            return existing.ClaimToken == claimToken.Value;
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            return string.Equals(existing.SessionId, sessionId, StringComparison.Ordinal);
        }

        return true;
    }

    private static ResourceClaimDto ToDto(ManagementClaim claim, bool isOwnedByCurrentSession, bool includeToken)
    {
        return new ResourceClaimDto
        {
            ResourceType = claim.ResourceType,
            ResourceId = claim.ResourceId,
            ClaimToken = includeToken ? claim.ClaimToken : null,
            SessionId = includeToken ? claim.SessionId : null,
            ClaimedByUserId = claim.ClaimedByUserId,
            ClaimedByUser = claim.ClaimedByUserName,
            ClaimedByTerminal = claim.ClaimedByTerminal,
            ClaimAction = claim.ClaimAction,
            ClaimedAt = claim.ClaimedAtUtc,
            ExpiresAt = claim.ExpiresAtUtc,
            IsOwnedByCurrentSession = isOwnedByCurrentSession,
            IsActive = true
        };
    }

    private static ResourceLockedException BuildLockedException(ManagementClaim claim, bool isLostClaim) =>
        new(
            claim.ResourceType,
            claim.ResourceId,
            claim.ClaimedByUserId,
            claim.ClaimedByUserName,
            claim.ClaimedByTerminal,
            claim.ClaimAction,
            claim.ClaimedAtUtc,
            claim.ExpiresAtUtc,
            isLostClaim);

    private static void ValidateResourceArgs(string resourceType, int resourceId, int actingUserId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceType);
        if (resourceId <= 0) throw new ArgumentException("El identificador del recurso debe ser mayor a cero.");
        if (actingUserId <= 0) throw new ArgumentException("Se requiere un usuario autenticado válido.");
    }

    private static string NormalizeTerminal(string? terminal)
    {
        if (string.IsNullOrWhiteSpace(terminal)) return "Terminal POS";
        var trimmed = terminal.Trim();
        return trimmed.Length > 120 ? trimmed[..120] : trimmed;
    }

    private static string NormalizeSessionId(string? sessionId, int userId, string terminal)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            var trimmed = sessionId.Trim();
            return trimmed.Length > 120 ? trimmed[..120] : trimmed;
        }

        return $"u{userId}:{terminal}";
    }

    private static string NormalizeAction(string? action, string resourceType)
    {
        if (!string.IsNullOrWhiteSpace(action))
        {
            var trimmed = action.Trim();
            return trimmed.Length > 40 ? trimmed[..40] : trimmed;
        }

        return string.Equals(resourceType, ClaimResourceTypes.PendingPickup, StringComparison.Ordinal)
            ? "Delivery"
            : "CreditManagement";
    }

    private static string? NormalizeReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return null;
        var trimmed = reason.Trim();
        return trimmed.Length > 300 ? trimmed[..300] : trimmed;
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        return ex.InnerException is PostgresException pg && pg.SqlState == "23505";
    }
}
