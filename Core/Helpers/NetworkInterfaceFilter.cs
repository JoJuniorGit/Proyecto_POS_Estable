using System.Net.NetworkInformation;

namespace Core.Helpers;

/// <summary>
/// Round 5 #3: filtro único de adaptadores virtuales/túneles compartido por el servidor
/// (descubrimiento LAN / QR pairing) y el cliente WPF (escaneo de subred).
/// </summary>
public static class NetworkInterfaceFilter
{
    public static readonly IReadOnlyList<string> VirtualAdapterKeywords =
    [
        "virtual", "hyper-v", "wsl", "docker", "vmware", "vbox", "vethernet",
        "default switch", "bluetooth", "npcap", "tailscale", "zerotier",
        "wireguard", "vpn", "loopback", "pseudo", "teredo", "isatap"
    ];

    public static bool IsVirtualAdapter(NetworkInterface adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        return IsVirtualAdapter(adapter.Name, adapter.Description);
    }

    public static bool IsVirtualAdapter(string? name, string? description)
    {
        foreach (var keyword in VirtualAdapterKeywords)
        {
            if ((name is not null && name.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                || (description is not null && description.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }
}
