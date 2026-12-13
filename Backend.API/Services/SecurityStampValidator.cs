using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Sales.Module.Data;
using Core.Logging;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CommandCenter.Tests")]

namespace Backend.API.Services;

/// <summary>
/// Validates user security stamps to enable immediate or micro-cached token revocation.
/// Two tiers:
///  - Standard reads: 10 s absolute micro-cache.
///  - Mutations / sensitive endpoints (<c>forceImmediateCheck</c>): ALWAYS query the database
///    (no grace window, 8.194 SEC-01) and cache the verified stamp for the strict 5 s window so
///    subsequent standard reads can reuse it. The parameter <c>forceImmediateCheck</c> never
///    skips the DB read.
/// 8.157 (SEC-07): además empuja "ForceDisconnect" a las conexiones SignalR del usuario
/// (grupos user:{id} de ambos hubs) cuando se revocan credenciales.
/// </summary>
public class SecurityStampValidator : ISecurityStampValidator
{
    private const string ForceDisconnectEvent = "ForceDisconnect";

    private readonly SalesDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly IHubContext<AuthorizationHub>? _authorizationHub;
    private readonly IHubContext<ExchangeRateHub>? _exchangeRateHub;
    private readonly IUserRevocationTracker? _revocationTracker;
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StrictWindow = TimeSpan.FromSeconds(5);
    private sealed record CachedStamp(string Value, DateTime IssuedAtUtc);

    /// <summary>
    /// Los IHubContexts son opcionales: las construcciones directas sin SignalR (tests unitarios
    /// del validador) siguen compilando y el push queda como no-op.
    /// </summary>
    public SecurityStampValidator(
        SalesDbContext db,
        IMemoryCache cache,
        IHubContext<AuthorizationHub>? authorizationHub = null,
        IHubContext<ExchangeRateHub>? exchangeRateHub = null,
        IUserRevocationTracker? revocationTracker = null)
    {
        _db = db;
        _cache = cache;
        _authorizationHub = authorizationHub;
        _exchangeRateHub = exchangeRateHub;
        _revocationTracker = revocationTracker;
    }

    public async Task<bool> ValidateStampAsync(
        int userId,
        string tokenStamp,
        bool forceImmediateCheck = false,
        CancellationToken cancellationToken = default)
    {
        if (userId <= 0 || string.IsNullOrWhiteSpace(tokenStamp))
        {
            return false;
        }

        string cacheKey = $"sec_stamp_{userId}";

        // 8.194 (SEC-01): si se solicita verificación inmediata (mutaciones, endpoints protegidos o hubs SignalR),
        // se salta la micro-caché en memoria para garantizar revocación instantánea sin ventana de gracia.
        if (!forceImmediateCheck && _cache.TryGetValue(cacheKey, out CachedStamp? cached))
        {
            if (cached != null
                && string.Equals(cached.Value, tokenStamp, StringComparison.Ordinal)
                && DateTime.UtcNow - cached.IssuedAtUtc < CacheDuration)
            {
                return true;
            }
        }

        var user = await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.SecurityStamp, u.IsActive })
            .FirstOrDefaultAsync(cancellationToken);

        // Lote 10 (S5): el lockout de PIN/login NO revoca sesiones ya autenticadas. Un cajero que
        // falla 5 veces el PIN local no debe expulsar al supervisor de su JWT/SignalR vigente; la
        // revocacion sigue ocurriendo por SecurityStamp (cambio de credenciales/baja).
        if (user == null || !user.IsActive)
        {
            _cache.Remove(cacheKey);
            return false;
        }

        if (string.Equals(user.SecurityStamp, tokenStamp, StringComparison.Ordinal))
        {
            _cache.Set(cacheKey, new CachedStamp(user.SecurityStamp, DateTime.UtcNow), new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = ResolveCacheWindow(forceImmediateCheck),
                Size = 1
            });
            return true;
        }

        // Stamp mismatch: session has been revoked or credentials changed
        _cache.Remove(cacheKey);
        return false;
    }

    internal static TimeSpan ResolveCacheWindow(bool forceImmediateCheck)
        => forceImmediateCheck ? StrictWindow : CacheDuration;

    public void InvalidateUserStamp(int userId)
    {
        if (userId > 0)
        {
            try
            {
                _cache.Remove($"sec_stamp_{userId}");
            }
            catch (Exception ex)
            {
                AppLogger.LogWarn($"[CACHE] Failed to remove security stamp cache entry for userId={userId}: {ex.Message}");
            }
        }
    }

    public async Task RevokeUserStampAsync(int userId)
    {
        if (userId <= 0)
        {
            return;
        }

        // 8.7-B1: rota el stamp en BD → cualquier JWT emitido antes queda revocado (stamp mismatch).
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user != null)
        {
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            await _db.SaveChangesAsync();
        }

        InvalidateUserStamp(userId);

        // Audit Round 4 (#3): bump the revocation epoch so a hub connect racing this revocation
        // detects the change between its pre-validation capture and its post-join re-read.
        _revocationTracker?.BumpEpoch(userId);

        // 8.157 (SEC-07): la revocación también expulsa los sockets activos del usuario.
        await DisconnectUserSessionsAsync(userId);
    }

    /// <summary>
    /// 8.157 (SEC-07, REQ-HREV-01): invalida la caché del sello y empuja "ForceDisconnect"
    /// (sin payload) a las conexiones del usuario en ambos hubs.
    /// </summary>
    public async Task InvalidateUserSessionsAsync(int userId)
    {
        InvalidateUserStamp(userId);

        // Audit Round 4 (#3): bump the revocation epoch (see RevokeUserStampAsync).
        _revocationTracker?.BumpEpoch(userId);

        await DisconnectUserSessionsAsync(userId);
    }

    /// <summary>
    /// 8.157 (SEC-07): envía "ForceDisconnect" al grupo user:{id} de cada hub con contexto
    /// inyectado. Fail-soft (D4): el fallo del transporte se registra y NUNCA propaga, porque la
    /// revocación de credenciales no debe depender del canal en tiempo real.
    /// </summary>
    public async Task DisconnectUserSessionsAsync(int userId)
    {
        if (userId <= 0)
        {
            return;
        }

        string group = AuthorizationHub.UserGroup(userId);
        await TrySendForceDisconnectAsync(_authorizationHub, group, userId, nameof(AuthorizationHub));
        await TrySendForceDisconnectAsync(_exchangeRateHub, group, userId, nameof(ExchangeRateHub));

        await TryEvictConnectionsFromGroupsAsync(
            _authorizationHub,
            AuthorizationHub.DrainUserConnections(userId),
            new[] { group, AuthorizationHub.ElevatedGroup },
            userId,
            nameof(AuthorizationHub));
        await TryEvictConnectionsFromGroupsAsync(
            _exchangeRateHub,
            ExchangeRateHub.DrainUserConnections(userId),
            new[] { group },
            userId,
            nameof(ExchangeRateHub));
    }

    private static async Task TryEvictConnectionsFromGroupsAsync<T>(
        IHubContext<T>? hub,
        System.Collections.Generic.IReadOnlyCollection<string> connectionIds,
        string[] groups,
        int userId,
        string hubName) where T : Hub
    {
        if (hub?.Groups is null || connectionIds.Count == 0)
        {
            return;
        }

        try
        {
            foreach (var connectionId in connectionIds)
            {
                foreach (var group in groups)
                {
                    await hub.Groups.RemoveFromGroupAsync(connectionId, group);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.LogWarn(
                $"[SIGNALR] Group eviction failed for UserId={userId} on hub {hubName}: {ex.Message}",
                "SecurityStampValidator");
        }
    }

    private static async Task TrySendForceDisconnectAsync<T>(
        IHubContext<T>? hub,
        string group,
        int userId,
        string hubName) where T : Hub
    {
        if (hub is null)
        {
            return;
        }

        try
        {
            await hub.Clients.Group(group).SendAsync(ForceDisconnectEvent);
        }
        catch (Exception ex)
        {
            AppLogger.LogWarn(
                $"[SIGNALR] ForceDisconnect push failed for UserId={userId} on hub {hubName}: {ex.Message}",
                "SecurityStampValidator");
        }
    }
}