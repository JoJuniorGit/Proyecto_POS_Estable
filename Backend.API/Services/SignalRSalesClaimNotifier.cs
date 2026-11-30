using Backend.API.Hubs;
using Microsoft.AspNetCore.SignalR;
using Sales.Module.Interfaces;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Services;

public class SignalRSalesClaimNotifier : ISalesClaimNotifier
{
    private readonly IHubContext<ExchangeRateHub> _hubContext;

    public SignalRSalesClaimNotifier(IHubContext<ExchangeRateHub> hubContext)
    {
        _hubContext = hubContext;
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
