using System.Security.Cryptography;
using System.Text;

namespace Core.Common;

/// <summary>
/// Identidad global estable para entidades sin columna SyncId (settings). El SyncId se deriva
/// de la clave natural, de modo que todos los dispositivos calculan el mismo valor sin estado.
/// </summary>
public static class SyncIdentity
{
    public static Guid ForSystemSetting(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Deterministic($"SystemSetting:{key}");
    }

    private static Guid Deterministic(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        var bytes = hash[..16];
        // RFC 4122 variante/versión 5: el valor es estable, no aleatorio.
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }
}
