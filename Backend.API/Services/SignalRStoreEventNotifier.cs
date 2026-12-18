using Backend.API.Hubs;
using Microsoft.AspNetCore.SignalR;
using Sales.Module.Interfaces;

namespace Backend.API.Services;

/// <summary>
/// 8.212-WU5: SignalR fan-out for committed cash drawer changes, payment-catalog updates,
/// hold-order changes and sales-claim changes through the exchange-rate hub. The caller invokes
/// the drawer notification only after the service operation returned, never while the session
/// advisory lock is held.
/// </summary>
public sealed class SignalRStoreEventNotifier :
    ICashDrawerChangedNotifier,
    IHoldOrderNotifier,
    IPaymentMethodNotifier,
    ISalesClaimNotifier,
    IShiftOperationalLockNotifier
{
    private readonly IHubContext<ExchangeRateHub> _hubContext;

    public SignalRStoreEventNotifier(IHubContext<ExchangeRateHub> hubContext)
    {
        _hubContext = hubContext;
    }

    public async Task NotifyCashDrawerChangedAsync(int sessionId, CancellationToken cancellationToken = default)
    {
        await _hubContext.Clients.All.SendAsync("CashDrawerChanged", sessionId, cancellationToken);
    }

    public async Task NotifyShiftOperationalLocksChangedAsync(
        int sessionId,
        bool isCashOperationsLocked,
        bool isSalesLocked,
        CancellationToken cancellationToken = default)
    {
        await _hubContext.Clients.All.SendCoreAsync(
            "ShiftOperationalLocksChanged",
            new object?[] { sessionId, isCashOperationsLocked, isSalesLocked },
            cancellationToken);
    }

    public async Task NotifyHoldOrdersChangedAsync(CancellationToken cancellationToken = default)
    {
        // Lote 11 (S3): el rol Driver no opera ventas/pedidos; el broadcast de ventas en espera
        // viaja solo al grupo no-Driver del hub de tasa.
        await _hubContext.Clients.Group(ExchangeRateHub.NonDriverGroup)
            .SendAsync("OnHoldSalesUpdated", cancellationToken);
    }

    public async Task NotifyPaymentMethodsUpdatedAsync()
    {
        await _hubContext.Clients.All.SendAsync("OnPaymentMethodsUpdated");
    }

    public async Task NotifyPendingPickupsChangedAsync(CancellationToken cancellationToken = default)
    {
        await _hubContext.Clients.All.SendAsync("PendingPickupsUpdated", cancellationToken);
    }

    public async Task NotifyCreditReceivablesChangedAsync(CancellationToken cancellationToken = default)
    {
        await _hubContext.Clients.All.SendAsync("CreditReceivablesUpdated", cancellationToken);
    }
}
