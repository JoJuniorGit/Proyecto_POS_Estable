namespace Sales.Module.DTOs;

public sealed record ShiftOperationalLocksDto
{
    public int? SessionId { get; init; }
    public bool IsCashOperationsLocked { get; init; }
    public DateTime? CashLockedAtUtc { get; init; }
    public int? CashLockedByUserId { get; init; }
    public string? CashLockedByName { get; init; }
    public bool IsSalesLocked { get; init; }
    public DateTime? SalesLockedAtUtc { get; init; }
    public int? SalesLockedByUserId { get; init; }
    public string? SalesLockedByName { get; init; }
}

public sealed class SetShiftOperationalLockRequest
{
    /// <summary>"Cash" or "Sales" (case-insensitive).</summary>
    public string LockType { get; set; } = string.Empty;

    public bool Locked { get; set; }

    /// <summary>Mandatory non-whitespace reason for manual Admin unlock; optional for locking.</summary>
    public string? Reason { get; set; }
}
