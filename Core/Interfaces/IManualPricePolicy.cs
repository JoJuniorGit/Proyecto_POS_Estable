using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.Entities;

namespace Core.Interfaces;

/// <summary>
/// Política configurable de roles autorizados para edición de precio manual (ManualPriceOverride).
/// Fuente única de verdad compartida por controladores, servicios de autorización y hub SignalR.
/// </summary>
public interface IManualPricePolicy
{
    Task<IReadOnlyList<UserRole>> GetAllowedRolesAsync(CancellationToken cancellationToken = default);
    Task<bool> IsRoleAllowedDirectOverrideAsync(UserRole role, CancellationToken cancellationToken = default);
    Task<bool> IsRoleAllowedToApproveAsync(UserRole role, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<UserRole>> SetAllowedRolesAsync(IEnumerable<string> roles, CancellationToken cancellationToken = default);
}
