using System.Net;
using System.Net.Sockets;

namespace Core.Helpers;

/// <summary>
/// 15B/S5: politica unica de red local del POS para backend (CORS y Pairing). Acepta loopback,
/// los tres rangos RFC 1918 y el link-local 169.254/16; las IPv4 mapeadas a IPv6 se resuelven
/// antes de clasificar para que un listener dual-stack aplique la misma regla.
/// </summary>
public static class PrivateNetworkAddress
{
    public static bool IsRfc1918IPv4(IPAddress? address)
    {
        if (address is null)
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        return bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }

    public static bool IsPrivateOrLoopback(IPAddress? address)
    {
        if (address is null)
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (IsRfc1918IPv4(address))
        {
            return true;
        }

        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        return bytes[0] == 169 && bytes[1] == 254;
    }
}
