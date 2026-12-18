using System;

namespace Sales.Module.Exceptions;

/// <summary>
/// Shift operational lock rejection. Derives directly from Exception (not InvalidOperationException)
/// so controller catch blocks for generic InvalidOperationException cannot swallow it; the global
/// exception handler maps it to HTTP 423 Locked problem+json.
/// </summary>
public class ShiftOperationalLockedException : Exception
{
    public const string CashOperationsLockedCode = "CASH_OPERATIONS_LOCKED";
    public const string SalesOperationsLockedCode = "SALES_OPERATIONS_LOCKED";
    public const string CashOperationsLockedMessage =
        "Las operaciones en efectivo están bloqueadas en este turno desde la sección de Cierre.";
    public const string SalesOperationsLockedMessage =
        "Las ventas están cerradas temporalmente en este turno desde la sección de Cierre.";

    public string Code { get; }

    public ShiftOperationalLockedException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public static ShiftOperationalLockedException CashLocked()
        => new(CashOperationsLockedCode, CashOperationsLockedMessage);

    public static ShiftOperationalLockedException SalesLocked()
        => new(SalesOperationsLockedCode, SalesOperationsLockedMessage);
}
