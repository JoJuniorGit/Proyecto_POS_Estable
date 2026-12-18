using System;

namespace Desktop.Client.Services;

/// <summary>
/// S9/S10: shift-scoped operational lock snapshot returned by
/// GET /api/shifts/current/locks and POST /api/shifts/current/operational-locks.
/// No active session returns SessionId null and both locks false.
/// </summary>
public class ShiftOperationalLocksClientDto
{
    public int? SessionId { get; set; }
    public bool IsCashOperationsLocked { get; set; }
    public DateTime? CashLockedAtUtc { get; set; }
    public int? CashLockedByUserId { get; set; }
    public string? CashLockedByName { get; set; }
    public bool IsSalesLocked { get; set; }
    public DateTime? SalesLockedAtUtc { get; set; }
    public int? SalesLockedByUserId { get; set; }
    public string? SalesLockedByName { get; set; }
}

/// <summary>S9/S10: payload accepted by POST /api/shifts/current/operational-locks.</summary>
public sealed class ShiftOperationalLockRequest
{
    public string LockType { get; set; } = string.Empty;
    public bool Locked { get; set; }
    public string? Reason { get; set; }
}

/// <summary>
/// S9/S10: backend contract constants shared by the WPF client services and ViewModels.
/// </summary>
public static class ShiftOperationalLockConstants
{
    public const string LockTypeCash = "Cash";
    public const string LockTypeSales = "Sales";

    public const string AdminOnlyUnlockMessage = "Solo un Administrador puede desbloquear antes del cierre.";
    public const string AdminOnlyUnlockNotice = "Solo un Administrador puede desbloquear antes del cierre";
    public const string UnlockReasonRequiredMessage = "Debe indicar un motivo para desbloquear manualmente antes del cierre.";
    public const string CashOperationsLockedMessage = "Las operaciones en efectivo están bloqueadas en este turno desde la sección de Cierre.";
    public const string SalesLockedMessage = "Las ventas están cerradas temporalmente en este turno desde la sección de Cierre.";
}
