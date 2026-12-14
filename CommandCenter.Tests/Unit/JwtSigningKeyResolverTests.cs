using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Backend.API.Services;
using Core.Entities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Auditoría #3: la clave JWT se resuelve una sola vez por proceso y es compartida por JwtBearer,
/// TokenService y AuthorizationTokenService. En Development, sin clave configurada, se usa una
/// clave aleatoria criptográfica — nunca la constante histórica hardcodeada.
/// </summary>
public class JwtSigningKeyResolverTests
{
    private static readonly string HistoricallyHardCodedDevelopmentKey = Encoding.UTF8.GetString(
        Convert.FromBase64String("UE9TX1N5c3RlbV9EZWZhdWx0X0RldmVsb3BtZW50X1NlY3JldF9LZXlfQXRfTGVhc3RfMzJfQ2hhcnMh"));
    private static readonly string HistoricallyLeakedHexKey = Encoding.UTF8.GetString(
        Convert.FromBase64String("ZGRmOTVjODNjMDEyMjQyMDI2ODFlZWU0NTI1MDg3NTEyZWNlMzM4ZTQ3ZjRjNDg5N2I2YzVkNzI0NTliODc5NQ=="));

    private static IConfiguration EmptyConfiguration() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>())
        .Build();

    private static IConfiguration ConfigurationWithKey(string key) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { { "JWT_SETTINGS_KEY", key } })
        .Build();

    private static User NewUser(int id) => new()
    {
        Id = id,
        Cedula = $"V-{id}",
        Name = $"User {id}",
        Role = UserRole.Admin
    };

    private static TokenValidationParameters ValidationParametersWith(byte[] keyBytes, string audience) => new()
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(keyBytes),
        ValidateIssuer = true,
        ValidIssuer = "SolucionesPos",
        ValidateAudience = true,
        ValidAudience = audience,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.Zero
    };

    [Fact]
    public void DevelopmentFallback_DoesNotReuseHistoricallyHardCodedKey()
    {
        var service = new TokenService(EmptyConfiguration(), new StubHostEnvironment(Environments.Development));
        var token = service.GenerateToken(NewUser(1));

        var handler = new JwtSecurityTokenHandler();
        var parameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(HistoricallyHardCodedDevelopmentKey)),
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = false,
            ClockSkew = TimeSpan.Zero
        };

        Assert.ThrowsAny<SecurityTokenException>(() => handler.ValidateToken(token, parameters, out _));
    }

    [Fact]
    public void DevelopmentFallback_TokenFromOneTokenService_ValidatesWithAnotherInstancesKeyBytes()
    {
        var configuration = EmptyConfiguration();
        var devHost = new StubHostEnvironment(Environments.Development);

        var first = new TokenService(configuration, devHost);
        var second = new TokenService(configuration, devHost);

        var expectedKeyBytes = JwtSigningKeyResolver.ResolveKeyBytes(configuration, isDevelopment: true);
        Assert.Equal(expectedKeyBytes, JwtSigningKeyResolver.ResolveKeyBytes(configuration, isDevelopment: true));

        var handler = new JwtSecurityTokenHandler();
        var firstToken = first.GenerateToken(NewUser(2));
        Assert.NotNull(handler.ValidateToken(firstToken, ValidationParametersWith(expectedKeyBytes, "PosClient"), out _));

        var secondToken = second.GenerateToken(NewUser(3));
        Assert.NotNull(handler.ValidateToken(secondToken, ValidationParametersWith(expectedKeyBytes, "PosClient"), out _));
    }

    [Fact]
    public void DevelopmentFallback_AuthorizationTokenService_SharesResolvedKeyBytes()
    {
        var configuration = EmptyConfiguration();
        var devHost = new StubHostEnvironment(Environments.Development);
        var authorizationService = new AuthorizationTokenService(configuration, TimeSpan.FromSeconds(60), devHost);

        var resolvedBytes = JwtSigningKeyResolver.ResolveKeyBytes(configuration, isDevelopment: true);
        var token = authorizationService.Issue(
            10,
            20,
            AuthorizationActionType.ManualPriceOverride,
            30,
            new string('a', 64),
            DateTime.UtcNow);

        var handler = new JwtSecurityTokenHandler();
        var principal = handler.ValidateToken(
            token,
            ValidationParametersWith(resolvedBytes, AuthorizationTokenService.AuthorizationAudience),
            out _);
        Assert.NotNull(principal);
    }

    [Fact]
    public void Production_WithoutConfiguredKey_ThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() =>
            JwtSigningKeyResolver.ResolveKeyBytes(EmptyConfiguration(), isDevelopment: false));
    }

    [Fact]
    public void Production_WithHistoricallyLeakedDevelopmentKey_ThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() =>
            JwtSigningKeyResolver.ResolveKeyBytes(ConfigurationWithKey(HistoricallyHardCodedDevelopmentKey), isDevelopment: false));

        Assert.Throws<InvalidOperationException>(() =>
            JwtSigningKeyResolver.ResolveKeyBytes(ConfigurationWithKey(HistoricallyLeakedHexKey), isDevelopment: false));

        Assert.Throws<InvalidOperationException>(() =>
            JwtSigningKeyResolver.ResolveKeyBytes(ConfigurationWithKey(HistoricallyLeakedHexKey.ToUpperInvariant()), isDevelopment: false));
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "CommandCenter.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
