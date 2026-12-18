namespace Sales.Module.Entities;

/// <summary>
/// Immutable audit trail for shift operational lock transitions (Cerrar ventas / cash lock).
/// No user navigation on purpose: UserName is snapshotted so renaming or disabling a user never
/// rewrites which actor locked or manually unlocked the shift.
/// </summary>
public class ShiftOperationalLockAudit
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string UserName { get; set; } = string.Empty;
    public DateTime TimestampUtc { get; set; }
    public int SessionId { get; set; }

    /// <summary>"Cash" or "Sales".</summary>
    public string LockType { get; set; } = string.Empty;

    /// <summary>SHIFT_CASH_LOCKED / SHIFT_CASH_UNLOCKED / SHIFT_SALES_LOCKED / SHIFT_SALES_UNLOCKED.</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Trimmed reason; mandatory for manual unlock, optional (null) for locking.</summary>
    public string? Reason { get; set; }
}
