using System;

namespace Sales.Module.Exceptions;

/// <summary>
/// Indica que la sesión de caja activa no coincide con la sesión esperada por el cliente al cerrar.
/// </summary>
public class CashDrawerSessionConflictException : InvalidOperationException
{
    public int ExpectedSessionId { get; }
    public int? ActiveSessionId { get; }

    public CashDrawerSessionConflictException(int expectedSessionId, int? activeSessionId)
        : base(activeSessionId.HasValue
            ? $"La sesión de caja activa (#{activeSessionId.Value}) no coincide con la sesión esperada (#{expectedSessionId}). Recargue el estado de la caja e intente nuevamente."
            : $"No hay una sesión de caja activa que coincida con la sesión esperada (#{expectedSessionId}). Recargue el estado de la caja.")
    {
        ExpectedSessionId = expectedSessionId;
        ActiveSessionId = activeSessionId;
    }
}
