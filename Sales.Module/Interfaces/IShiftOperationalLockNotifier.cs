using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Interfaces;

public interface IShiftOperationalLockNotifier
{
    Task NotifyShiftOperationalLocksChangedAsync(
        int sessionId,
        bool isCashOperationsLocked,
        bool isSalesLocked,
        CancellationToken cancellationToken = default);
}
