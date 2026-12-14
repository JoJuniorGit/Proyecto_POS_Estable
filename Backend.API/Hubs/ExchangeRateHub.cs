using System.Security.Claims;
using Backend.API.Services;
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

    private readonly IUserRevocationTracker? _revocationTracker;

    public ExchangeRateHub(IUserRevocationTracker? revocationTracker = null)
    {
        _revocationTracker = revocationTracker;
    }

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
            // Audit Round 4 (#3): capture the pre-validation epoch (filter snapshot in
            // Context.Items, falling back to the tracker when invoked without the filter)
            // BEFORE registration/joins, then re-read after them: a revocation landing in
            // between must evict this connection instead of letting it linger in the groups.
            long? epochBeforeJoin = null;
            if (_revocationTracker is not null)
            {
                epochBeforeJoin = Context.Items.TryGetValue(UserRevocationTracker.EpochItemKey, out var snapshot)
                    && snapshot is long snapshotEpoch
                    ? snapshotEpoch
                    : _revocationTracker.GetEpoch(userId);
            }

            Tracker.Add(userId, Context.ConnectionId);
            await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(userId));

            bool joinedNonDriverGroup = false;
            if (!Context.User!.IsInRole("Driver"))
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, NonDriverGroup);
                joinedNonDriverGroup = true;
            }

            if (_revocationTracker is not null && _revocationTracker.GetEpoch(userId) != epochBeforeJoin)
            {
                Tracker.Remove(Context.ConnectionId);
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, UserGroup(userId));
                if (joinedNonDriverGroup)
                {
                    await Groups.RemoveFromGroupAsync(Context.ConnectionId, NonDriverGroup);
                }

                Context.Abort();
                return;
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
