using System.Net;
using System.Net.NetworkInformation;
using Core.Helpers;
using Desktop.Client.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class NetworkFilterAndAddressTests
{
    [Theory]
    [InlineData("WireGuard Tunnel", "WireGuard Tunnel")]
    [InlineData("Tailscale", "Tailscale Tunnel")]
    [InlineData("ZeroTier One", "ZeroTier Virtual Port")]
    [InlineData("Npcap Loopback Adapter", "Npcap Packet Driver")]
    [InlineData("vEthernet (DockerNAT)", "Hyper-V Virtual Ethernet Adapter")]
    [InlineData("VirtualBox Host-Only", "Oracle VM VirtualBox Ethernet Adapter")]
    [InlineData("VMware Network Adapter", "VMware Virtual Ethernet Adapter")]
    [InlineData("Corp VPN", "Company Remote Access")]
    [InlineData("Ethernet", "Hyper-V Virtual Switch Extension")]
    [InlineData("Adaptador WSL", "Microsoft Virtual Adapter")]
    [InlineData("Bluetooth Network Connection", "Bluetooth Device (Personal Area Network)")]
    [InlineData("Teredo Tunneling Pseudo-Interface", "Microsoft Teredo")]
    [InlineData("isatap.{1234}", "Microsoft ISATAP Adapter")]
    [InlineData("Loopback Pseudo-Interface 1", "Software Loopback")]
    public void IsVirtualAdapter_ReturnsTrue_ForVirtualAndTunnelAdapters(string name, string description)
    {
        Assert.True(NetworkInterfaceFilter.IsVirtualAdapter(name, description));
    }

    [Theory]
    [InlineData("WireGuard Tunnel")]
    [InlineData("Corp VPN")]
    [InlineData("Hyper-V Virtual Switch Extension")]
    [InlineData("ZeroTier One")]
    public void IsVirtualAdapter_MatchesTokenInEitherNameOrDescription(string tokenBearingText)
    {
        Assert.True(NetworkInterfaceFilter.IsVirtualAdapter(tokenBearingText, null));
        Assert.True(NetworkInterfaceFilter.IsVirtualAdapter(null, tokenBearingText));
    }

    [Theory]
    [InlineData("Ethernet", "Realtek PCIe GbE Family Controller")]
    [InlineData("Wi-Fi", "Intel(R) Wi-Fi 6 AX201 160MHz")]
    [InlineData("LAN Caja 1", "Broadcom NetXtreme Gigabit Ethernet")]
    public void IsVirtualAdapter_ReturnsFalse_ForPhysicalAdapters(string name, string description)
    {
        Assert.False(NetworkInterfaceFilter.IsVirtualAdapter(name, description));
    }

    [Fact]
    public void IsVirtualAdapter_HandlesNullInputsAndNullAdapter()
    {
        Assert.False(NetworkInterfaceFilter.IsVirtualAdapter(null, null));
        Assert.False(NetworkInterfaceFilter.IsVirtualAdapter(string.Empty, "   "));
        Assert.Throws<ArgumentNullException>(() => NetworkInterfaceFilter.IsVirtualAdapter((NetworkInterface)null!));
    }

    [Theory]
    [InlineData("10.0.0.1", true, true)]
    [InlineData("172.16.0.1", true, true)]
    [InlineData("172.31.255.254", true, true)]
    [InlineData("192.168.1.10", true, true)]
    [InlineData("::ffff:192.168.1.5", true, true)]
    [InlineData("127.0.0.1", false, true)]
    [InlineData("169.254.1.1", false, true)]
    [InlineData("172.32.0.1", false, false)]
    [InlineData("8.8.8.8", false, false)]
    [InlineData("2001:db8::1", false, false)]
    public void PrivateNetworkAddress_DistinguishesRfc1918FromLoopbackAndLinkLocal(
        string addressText,
        bool expectedRfc1918,
        bool expectedPrivateOrLoopback)
    {
        var address = IPAddress.Parse(addressText);
        Assert.Equal(expectedRfc1918, PrivateNetworkAddress.IsRfc1918IPv4(address));
        Assert.Equal(expectedPrivateOrLoopback, PrivateNetworkAddress.IsPrivateOrLoopback(address));
    }

    [Fact]
    public void IsRfc1918IPv4_Null_ReturnsFalse()
    {
        Assert.False(PrivateNetworkAddress.IsRfc1918IPv4(null));
    }

    [Theory]
    [InlineData("::ffff:192.168.1.5", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fd12:3456:789a::1", true)]
    [InlineData("2001:4860:4860::8888", false)]
    public void SubnetScannerService_IsPrivateOrLocalAddress_HandlesIpv6AndMappedIpv4(
        string host,
        bool expected)
    {
        Assert.Equal(expected, SubnetScannerService.IsPrivateOrLocalAddress(host));
    }
}
