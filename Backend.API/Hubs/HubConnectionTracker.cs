using System.Collections.Concurrent;

namespace Backend.API.Hubs;

/// <summary>
/// Lote 11 (S3): tracking compartido de conexiones SignalR por usuario para
/// <see cref="AuthorizationHub"/> y <see cref="ExchangeRateHub"/>. Poda el diccionario de usuario
/// cuando se va su ultima conexion y permite drenar todas las conexiones de un usuario durante la
/// revocacion de credenciales.
/// </summary>
internal sealed class HubConnectionTracker
{
    // Auditoría #15: un único lock serializa add/remove/poda/drenado; sin él, una conexión que
    // entra mientras sale la última del usuario podía quedar en un set ya desvinculado y escapar
    // del drenado de revocación. No hay llamadas externas dentro del lock.
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<string, byte>> _userConnections = new();
    private readonly ConcurrentDictionary<string, int> _connectionUsers = new();

    public void Add(int userId, string connectionId)
    {
        lock (_gate)
        {
            var userSet = _userConnections.GetOrAdd(userId, _ => new ConcurrentDictionary<string, byte>());
            userSet[connectionId] = 0;
            _connectionUsers[connectionId] = userId;
        }
    }

    public int? Remove(string connectionId)
    {
        lock (_gate)
        {
            if (!_connectionUsers.TryRemove(connectionId, out var userId))
            {
                return null;
            }

            if (_userConnections.TryGetValue(userId, out var userSet))
            {
                userSet.TryRemove(connectionId, out _);
                if (userSet.IsEmpty)
                {
                    _userConnections.TryRemove(new KeyValuePair<int, ConcurrentDictionary<string, byte>>(userId, userSet));
                }
            }

            return userId;
        }
    }

    public IReadOnlyCollection<string> DrainUser(int userId)
    {
        lock (_gate)
        {
            if (!_userConnections.TryRemove(userId, out var userSet))
            {
                return Array.Empty<string>();
            }

            foreach (var connectionId in userSet.Keys)
            {
                _connectionUsers.TryRemove(connectionId, out _);
            }

            return userSet.Keys.ToArray();
        }
    }
}
