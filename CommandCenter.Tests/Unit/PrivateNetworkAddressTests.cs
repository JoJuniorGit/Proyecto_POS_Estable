using System.Net;
using Core.Helpers;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 15B/S5: una sola política de red local para CORS y Pairing. Cubre loopback, los tres rangos
/// RFC 1918, el link-local 169.254/16 y las direcciones IPv4 mapeadas a IPv6.
/// </summary>
public class PrivateNetworkAddressTests
{
    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.254")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.254")]
    [InlineData("192.168.0.1")]
    [InlineData("192.168.255.254")]
    [InlineData("169.254.0.1")]
    [InlineData("169.254.255.254")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:192.168.1.25")]
    [InlineData("::ffff:169.254.10.20")]
    [InlineData("::ffff:127.0.0.1")]
    public void IsPrivateOrLoopback_AcceptsLocalAndPrivateAddresses(string address)
    {
        Assert.True(PrivateNetworkAddress.IsPrivateOrLoopback(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.1")]
    [InlineData("11.0.0.1")]
    [InlineData("192.169.0.1")]
    [InlineData("169.253.0.1")]
    [InlineData("169.255.0.1")]
    [InlineData("8.8.8.8")]
    [InlineData("203.0.113.10")]
    [InlineData("2001:db8::1")]
    public void IsPrivateOrLoopback_RejectsNonPrivateAddresses(string address)
    {
        Assert.False(PrivateNetworkAddress.IsPrivateOrLoopback(IPAddress.Parse(address)));
    }

    [Fact]
    public void IsPrivateOrLoopback_RejectsNull()
    {
        Assert.False(PrivateNetworkAddress.IsPrivateOrLoopback(null));
    }
}
