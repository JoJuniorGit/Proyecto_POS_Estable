using Sales.Module.DTOs;

namespace Sales.Module.Interfaces;

/// <summary>
/// Result of a lock-state transition: the current payload plus whether the requested state
/// actually changed (false means it was already in that state, so no audit row was written).
/// </summary>
public sealed record ShiftOperationalLockChangeResult(ShiftOperationalLocksDto Locks, bool Changed);

/// <summary>
/// Unified closure control center (S2): reads and mutates the shift-scoped operational locks.
/// Kept out of the controller so HTTP controllers never hold a DbContext.
/// </summary>
public interface IShiftOperationalLockService
{
    Task<ShiftOperationalLocksDto> GetCurrentAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies the requested lock state to the active session and persists its audit row.
    /// Returns null when there is no active open session.
    /// </summary>
    Task<ShiftOperationalLockChangeResult?> SetAsync(
        string lockType,
        bool locked,
        string? reason,
        int userId,
        string userName,
        CancellationToken cancellationToken = default);
}
