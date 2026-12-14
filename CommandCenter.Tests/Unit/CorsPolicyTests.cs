using System;
using System.Collections.Generic;
using Backend.API.Startup;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Valida la política de orígenes CORS por defecto en Producción y Desarrollo sin levantar el host HTTP.
/// </summary>
public class CorsPolicyTests
{
    private static readonly IReadOnlySet<string> EmptyOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("http://localhost:5173")]
    [InlineData("http://192.168.1.50:5000")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Production_WithEmptyAllowedOrigins_RejectsOrigin(string? origin)
    {
        Assert.False(ServiceCollectionExtensions.IsOriginAllowed(origin, EmptyOrigins, isDevelopment: false));
    }

    [Fact]
    public void Production_WithConfiguredAllowedOrigins_AllowsExactCaseInsensitiveAndRejectsOthers()
    {
        var configured = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "https://pos.miempresa.com",
            "https://caja.miempresa.com:8443"
        };

        Assert.True(ServiceCollectionExtensions.IsOriginAllowed("https://pos.miempresa.com", configured, isDevelopment: false));
        Assert.True(ServiceCollectionExtensions.IsOriginAllowed("HTTPS://POS.MIEMPRESA.COM", configured, isDevelopment: false));
        Assert.True(ServiceCollectionExtensions.IsOriginAllowed("https://caja.miempresa.com:8443", configured, isDevelopment: false));

        Assert.False(ServiceCollectionExtensions.IsOriginAllowed("https://evil.example", configured, isDevelopment: false));
        Assert.False(ServiceCollectionExtensions.IsOriginAllowed("http://localhost:5173", configured, isDevelopment: false));
        Assert.False(ServiceCollectionExtensions.IsOriginAllowed(null, configured, isDevelopment: false));
    }

    [Theory]
    [InlineData("http://localhost:5173")]
    [InlineData("http://127.0.0.1:5000")]
    [InlineData("http://[::1]:5000")]
    [InlineData("http://[::ffff:192.168.1.25]:5173")]
    [InlineData("http://192.168.1.25:5173")]
    [InlineData("http://10.0.0.5:5000")]
    [InlineData("http://169.254.10.20:5173")]
    [InlineData("http://169.254.255.254:5000")]
    public void Development_WithEmptyAllowedOrigins_AllowsLocalAndPrivateLanOrigins(string origin)
    {
        Assert.True(ServiceCollectionExtensions.IsOriginAllowed(origin, EmptyOrigins, isDevelopment: true));
    }

    [Theory]
    [InlineData("http://localhost:9999")]
    [InlineData("https://evil.example")]
    [InlineData("http://203.0.113.10:5173")]
    [InlineData(null)]
    [InlineData("")]
    public void Development_WithEmptyAllowedOrigins_RejectsDisallowedPortsAndExternalHosts(string? origin)
    {
        Assert.False(ServiceCollectionExtensions.IsOriginAllowed(origin, EmptyOrigins, isDevelopment: true));
    }
}
