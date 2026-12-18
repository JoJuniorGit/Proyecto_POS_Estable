using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Interfaces;

/// <summary>
/// Authoritative shift-scoped operational lock guard. Evaluated server-side on every write path
/// regardless of role (Admin included); there is no role-based bypass.
/// </summary>
public interface IShiftOperationalLockGuard
{
    Task EnsureSalesOperationsAllowedAsync(CancellationToken cancellationToken = default);

    Task EnsureCashOperationsAllowedAsync(CancellationToken cancellationToken = default);

    Task EnsureCashOperationsAllowedForPaymentMethodsAsync(
        IEnumerable<int?> paymentMethodIds,
        CancellationToken cancellationToken = default);

    Task EnsureCashOperationsAllowedForPaymentMethodAsync(
        int? paymentMethodId,
        CancellationToken cancellationToken = default);
}
