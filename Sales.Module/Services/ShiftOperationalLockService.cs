using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;

namespace Sales.Module.Services;

/// <summary>
/// Unified closure control center (S2): authoritative lock state of the active shift plus its
/// append-only audit trail. Permission and reason policy live at the HTTP boundary.
/// </summary>
public sealed class ShiftOperationalLockService : IShiftOperationalLockService
{
    public const string CashLockType = "Cash";
    public const string SalesLockType = "Sales";

    private readonly SalesDbContext _context;
    private readonly ICashDrawerService _cashDrawerService;

    public ShiftOperationalLockService(SalesDbContext context, ICashDrawerService? cashDrawerService = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _cashDrawerService = cashDrawerService ?? new CashDrawerService(_context);
    }

    public async Task<ShiftOperationalLocksDto> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        var session = await _context.CashDrawerSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Status == CashDrawerStatus.Open, cancellationToken);

        return session is null
            ? new ShiftOperationalLocksDto()
            : await MapAsync(session, cancellationToken);
    }

    public async Task<ShiftOperationalLockChangeResult?> SetAsync(
        string lockType,
        bool locked,
        string? reason,
        int userId,
        string userName,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(lockType, CashLockType, StringComparison.Ordinal)
            && !string.Equals(lockType, SalesLockType, StringComparison.Ordinal))
        {
            throw new ArgumentException("El tipo de bloqueo debe ser 'Cash' o 'Sales'.", nameof(lockType));
        }

        bool isCash = string.Equals(lockType, CashLockType, StringComparison.Ordinal);
        string? securityAuditMessage = null;
        ShiftOperationalLockChangeResult? result;

        if (_context.Database.CurrentTransaction is not null)
        {
            (result, securityAuditMessage) = await ApplySetAsync(
                lockType,
                isCash,
                locked,
                reason,
                userId,
                userName,
                cancellationToken);
        }
        else
        {
            int attempt = 0;
            (result, securityAuditMessage) = await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                if (attempt++ > 0 || _context.Database.IsRelational())
                {
                    _context.ChangeTracker.Clear();
                }

                await using var transaction = _context.Database.IsRelational()
                    ? await _context.Database.BeginTransactionAsync(cancellationToken)
                    : null;

                var applied = await ApplySetAsync(
                    lockType,
                    isCash,
                    locked,
                    reason,
                    userId,
                    userName,
                    cancellationToken);

                if (transaction is not null && applied.Result is { Changed: true })
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                return applied;
            });
        }

        if (securityAuditMessage is not null)
        {
            // Best-effort structured security audit; the persisted audit row is authoritative.
            try
            {
                Core.Logging.AppLogger.LogSecurityAudit(securityAuditMessage);
            }
            catch
            {
                // Never fail a committed transition because of logging.
            }
        }

        return result;
    }

    private async Task<(ShiftOperationalLockChangeResult? Result, string? AuditLogMessage)> ApplySetAsync(
        string lockType,
        bool isCash,
        bool locked,
        string? reason,
        int userId,
        string userName,
        CancellationToken cancellationToken)
    {
        int? openSessionId = await _context.CashDrawerSessions
            .AsNoTracking()
            .Where(candidate => candidate.Status == CashDrawerStatus.Open)
            .Select(candidate => (int?)candidate.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (!openSessionId.HasValue)
        {
            return (null, null);
        }

        // Session-only advisory lock preserves global ordering (sale/customer -> session) and
        // serializes flag changes against closing/checkout/cash advances.
        await _cashDrawerService.LockOpenSessionForWriteAsync(openSessionId.Value, cancellationToken);

        var session = await _context.CashDrawerSessions
            .FirstOrDefaultAsync(candidate => candidate.Id == openSessionId.Value, cancellationToken);
        if (session is null || session.Status != CashDrawerStatus.Open)
        {
            return (null, null);
        }

        bool currentState = isCash ? session.IsCashOperationsLocked : session.IsSalesLocked;
        if (currentState == locked)
        {
            // Already in the requested state: no duplicate audit row, no timestamp overwrite.
            return (new ShiftOperationalLockChangeResult(await MapAsync(session, cancellationToken), Changed: false), null);
        }

        DateTime timestampUtc = DateTime.UtcNow;
        string? trimmedReason = string.IsNullOrWhiteSpace(reason)
            ? null
            : Truncate(reason, 500);
        string auditAction = isCash
            ? (locked ? "SHIFT_CASH_LOCKED" : "SHIFT_CASH_UNLOCKED")
            : (locked ? "SHIFT_SALES_LOCKED" : "SHIFT_SALES_UNLOCKED");

        if (isCash)
        {
            session.IsCashOperationsLocked = locked;
            session.CashLockedAtUtc = locked ? timestampUtc : null;
            session.CashLockedByUserId = locked ? userId : null;
        }
        else
        {
            session.IsSalesLocked = locked;
            session.SalesLockedAtUtc = locked ? timestampUtc : null;
            session.SalesLockedByUserId = locked ? userId : null;
        }

        _context.ShiftOperationalLockAudits.Add(new ShiftOperationalLockAudit
        {
            UserId = userId,
            UserName = Truncate(userName, 150),
            TimestampUtc = timestampUtc,
            SessionId = session.Id,
            LockType = lockType,
            Action = auditAction,
            Reason = trimmedReason
        });
        await _context.SaveChangesAsync(cancellationToken);

        string auditMessage =
            $"[SHIFT_OPERATIONAL_LOCK] Action={auditAction} SessionId={session.Id} LockType={lockType} UserId={userId} UserName='{userName}' Reason='{trimmedReason ?? string.Empty}' TimestampUtc={timestampUtc:O}";
        return (new ShiftOperationalLockChangeResult(await MapAsync(session, cancellationToken), Changed: true), auditMessage);
    }

    private async Task<ShiftOperationalLocksDto> MapAsync(CashDrawerSession session, CancellationToken cancellationToken)
    {
        var userIds = new[] { session.CashLockedByUserId, session.SalesLockedByUserId }
            .Where(userId => userId.HasValue)
            .Select(userId => userId!.Value)
            .Distinct()
            .ToList();
        var names = userIds.Count == 0
            ? new Dictionary<int, string>()
            : await _context.Users
                .AsNoTracking()
                .Where(user => userIds.Contains(user.Id))
                .Select(user => new { user.Id, user.Name })
                .ToDictionaryAsync(user => user.Id, user => user.Name, cancellationToken);

        return new ShiftOperationalLocksDto
        {
            SessionId = session.Id,
            IsCashOperationsLocked = session.IsCashOperationsLocked,
            CashLockedAtUtc = session.CashLockedAtUtc,
            CashLockedByUserId = session.CashLockedByUserId,
            CashLockedByName = session.CashLockedByUserId.HasValue
                ? names.GetValueOrDefault(session.CashLockedByUserId.Value)
                : null,
            IsSalesLocked = session.IsSalesLocked,
            SalesLockedAtUtc = session.SalesLockedAtUtc,
            SalesLockedByUserId = session.SalesLockedByUserId,
            SalesLockedByName = session.SalesLockedByUserId.HasValue
                ? names.GetValueOrDefault(session.SalesLockedByUserId.Value)
                : null
        };
    }

    private static string Truncate(string? value, int maxLength)
    {
        string normalized = value?.Trim() ?? string.Empty;
        return normalized.Length <= maxLength ? normalized : normalized[..maxLength];
    }
}
