using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Backend.API.Hubs;

[Authorize]
public class ExchangeRateHub : Hub
{
    // Hub protegido para emisión de tasas, notificaciones y cierres de venta ([8D-A1]).
    // Lote 11 (S3): los broadcasts exclusivos de ventas deben dirigirse a NonDriverGroup; Driver
    // queda excluido de ese grupo (RBAC: sin acceso a ventas/caja) y nunca lo recibe por rol.
    public const string NonDriverGroup = "role:non-driver";

    private static readonly HubConnectionTracker Tracker = new();

    public static string UserGroup(int userId) => $"user:{userId}";

    internal static System.Collections.Generic.IReadOnlyCollection<string> DrainUserConnections(int userId)
        => Tracker.DrainUser(userId);

    /// <summary>
    /// 8.157 (SEC-07): espejo de AuthorizationHub — cada conexión se agrupa por usuario (user:{id})
    /// para que la revocación de credenciales pueda expulsarla con un push a ese grupo.
    /// Lote 11 (S3): además se registra el grupo no-Driver para los broadcasts de ventas.
    /// </summary>
    public override async Task OnConnectedAsync()
    {
        var idClaim = Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
                   ?? Context.User?.FindFirst("sub")?.Value;

        if (int.TryParse(idClaim, out var userId) && userId > 0)
        {
            Tracker.Add(userId, Context.ConnectionId);
            await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(userId));

            if (!Context.User!.IsInRole("Driver"))
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, NonDriverGroup);
            }
        }

        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        Tracker.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}
