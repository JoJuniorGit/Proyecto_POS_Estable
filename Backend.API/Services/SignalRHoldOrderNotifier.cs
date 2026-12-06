using Backend.API.Hubs;
using Microsoft.AspNetCore.SignalR;
using Sales.Module.Interfaces;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Services;

public class SignalRHoldOrderNotifier : IHoldOrderNotifier
{
    private readonly IHubContext<ExchangeRateHub> _hubContext;

    public SignalRHoldOrderNotifier(IHubContext<ExchangeRateHub> hubContext)
    {
        _hubContext = hubContext;
    }

    public async Task NotifyHoldOrdersChangedAsync(CancellationToken cancellationToken = default)
    {
        // Lote 11 (S3): el rol Driver no opera ventas/pedidos; el broadcast de ventas en espera
        // viaja solo al grupo no-Driver del hub de tasa.
        await _hubContext.Clients.Group(ExchangeRateHub.NonDriverGroup)
            .SendAsync("OnHoldSalesUpdated", cancellationToken);
    }
}
