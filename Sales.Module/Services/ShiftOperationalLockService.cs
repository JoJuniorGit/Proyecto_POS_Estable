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

    public ShiftOperationalLockService(SalesDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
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

        var session = await _context.CashDrawerSessions
            .FirstOrDefaultAsync(candidate => candidate.Status == CashDrawerStatus.Open, cancellationToken);
        if (session is null)
        {
            return null;
        }

        bool isCash = string.Equals(lockType, CashLockType, StringComparison.Ordinal);
        bool currentState = isCash ? session.IsCashOperationsLocked : session.IsSalesLocked;
        if (currentState == locked)
        {
            // Already in the requested state: no duplicate audit row, no timestamp overwrite.
            return new ShiftOperationalLockChangeResult(await MapAsync(session, cancellationToken), Changed: false);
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

        // Best-effort structured security audit; the persisted audit row is authoritative.
        try
        {
            Core.Logging.AppLogger.LogSecurityAudit(
                $"[SHIFT_OPERATIONAL_LOCK] Action={auditAction} SessionId={session.Id} LockType={lockType} UserId={userId} UserName='{userName}' Reason='{trimmedReason ?? string.Empty}' TimestampUtc={timestampUtc:O}");
        }
        catch
        {
            // Never fail a committed transition because of logging.
        }

        return new ShiftOperationalLockChangeResult(await MapAsync(session, cancellationToken), Changed: true);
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
