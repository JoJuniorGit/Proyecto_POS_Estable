using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Services;
using Backend.API.Startup;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// LOTE 22B (S4): el pipeline real debe respetar el <c>AuthRateLimit</c> declarado por
/// <c>AuthController</c> en lugar de reemplazarlo con el límite general. El límite es
/// configurable (<c>RateLimiting:AuthRateLimit</c>, default 60/min); este fixture lo fija
/// en 3 para ejercer el binding real de configuración sin emitir decenas de peticiones.
/// La inicialización de base se difiere y <c>IAuthService</c> se sustituye para no requerir
/// PostgreSQL: el rate limiter es el real del pipeline.
/// </summary>
[Collection(PostgresRealCollection.Name)]
public class AuthRateLimitTests
{
    private const string TestJwtKey = "POS_Test_Security_Key_At_Least_32_Characters_Long!";

    private static WebApplicationFactory<Program> CreateFactory()
        => new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Startup:DeferDatabaseInitialization", "true");
                builder.UseSetting("RateLimiting:AuthRateLimit", "3");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IAuthService>();
                    services.AddScoped<IAuthService, AlwaysInvalidAuthService>();
                });
            });

    [Fact]
    public async Task Login_WithConfiguredAuthRateLimit_FourthRequestInWindowReturns429()
    {
        using var factory = CreateFactory();

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Version", "1.0.0");
        StartupReadiness.MarkReady();

        var statuses = new List<HttpStatusCode>(4);
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            using var response = await client.PostAsJsonAsync(
                "/api/auth/login",
                new LoginRequest { Cedula = "V-00000001", Password = "intento" });
            statuses.Add(response.StatusCode);
        }

        for (int index = 0; index < 3; index++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, statuses[index]);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[3]);
    }

    [Fact]
    public void GeneralPolicy_IsConventionDefault_AndAuthControllerKeepsItsOwnPolicy()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        StartupReadiness.MarkReady();

        var endpoints = factory.Services
            .GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>()
            .Endpoints;

        var login = Assert.Single(endpoints, endpoint =>
            endpoint.DisplayName?.Contains("AuthController.LoginAsync", StringComparison.Ordinal) == true);
        var loginPolicies = login.Metadata
            .GetOrderedMetadata<Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute>();
        Assert.Single(loginPolicies);
        Assert.Equal("AuthRateLimit", loginPolicies[0].PolicyName);

        Assert.Contains(endpoints, endpoint => endpoint.Metadata
            .GetMetadata<Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute>()?.PolicyName == "GeneralApiRateLimit");
    }

    [Fact]
    public void ResolveRateLimitPartitionKey_AuthenticatedUsersSharingIp_ReturnDistinctUserKeys()
    {
        var sharedIp = IPAddress.Parse("192.168.1.50");
        var user1Context = CreateHttpContext(sharedIp, isAuthenticated: true, new Claim(ClaimTypes.NameIdentifier, "101"));
        var user2Context = CreateHttpContext(sharedIp, isAuthenticated: true, new Claim(ClaimTypes.NameIdentifier, "102"));

        var key1 = ServiceCollectionExtensions.ResolveRateLimitPartitionKey(user1Context);
        var key2 = ServiceCollectionExtensions.ResolveRateLimitPartitionKey(user2Context);

        Assert.Equal("user:101", key1);
        Assert.Equal("user:102", key2);
        Assert.NotEqual(key1, key2);
    }

    [Fact]
    public void ResolveRateLimitPartitionKey_AuthenticatedUserWithSubClaimFallback_ReturnsTrimmedUserKey()
    {
        var sharedIp = IPAddress.Parse("192.168.1.50");
        var subOnlyContext = CreateHttpContext(sharedIp, isAuthenticated: true, new Claim(JwtRegisteredClaimNames.Sub, " 205 "));
        var whitespaceNameIdContext = CreateHttpContext(
            sharedIp,
            isAuthenticated: true,
            new Claim(ClaimTypes.NameIdentifier, "   "),
            new Claim(JwtRegisteredClaimNames.Sub, "309"));

        Assert.Equal("user:205", ServiceCollectionExtensions.ResolveRateLimitPartitionKey(subOnlyContext));
        Assert.Equal("user:309", ServiceCollectionExtensions.ResolveRateLimitPartitionKey(whitespaceNameIdContext));
    }

    [Fact]
    public void ResolveRateLimitPartitionKey_AnonymousRequestsSharingIp_ReturnSameIpKey()
    {
        var sharedIp = IPAddress.Parse("192.168.1.50");
        var anonymous1 = CreateHttpContext(sharedIp, isAuthenticated: false);
        var anonymous2 = CreateHttpContext(sharedIp, isAuthenticated: false, new Claim(ClaimTypes.NameIdentifier, "999"));
        var unknownIp = CreateHttpContext(remoteIp: null, isAuthenticated: false);

        Assert.Equal("ip:192.168.1.50", ServiceCollectionExtensions.ResolveRateLimitPartitionKey(anonymous1));
        Assert.Equal("ip:192.168.1.50", ServiceCollectionExtensions.ResolveRateLimitPartitionKey(anonymous2));
        Assert.Equal("ip:unknown", ServiceCollectionExtensions.ResolveRateLimitPartitionKey(unknownIp));
    }

    [Fact]
    public void ResolveRateLimitPartitionKey_AuthenticatedWithoutUserIdClaim_FallsBackToIpKey()
    {
        var sharedIp = IPAddress.Parse("10.0.0.15");
        var context = CreateHttpContext(sharedIp, isAuthenticated: true, new Claim(ClaimTypes.Name, "Cashier"));

        Assert.Equal("ip:10.0.0.15", ServiceCollectionExtensions.ResolveRateLimitPartitionKey(context));
    }

    [Fact]
    public async Task GeneralApiRateLimit_AuthenticatedUsersSharingIp_HaveIndependentBucketsWhileAnonymousShareIpBucket()
    {
        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment(Environments.Development);
                builder.UseSetting("Startup:DeferDatabaseInitialization", "true");
                builder.UseSetting("RateLimiting:GeneralApiRateLimit", "2");
                builder.UseSetting("JWT_SETTINGS_KEY", TestJwtKey);
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<ISecurityStampValidator>();
                    services.AddScoped<ISecurityStampValidator, AlwaysValidSecurityStampValidator>();
                });
            });

        try
        {
            using var userAClient = factory.CreateClient();
            StartupReadiness.MarkReady();

            using var userBClient = factory.CreateClient();
            using var anonymousClient1 = factory.CreateClient();
            using var anonymousClient2 = factory.CreateClient();

            string tokenA;
            string tokenB;
            using (var scope = factory.Services.CreateScope())
            {
                var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
                tokenA = tokenService.GenerateToken(CreateTestUser(101, UserRole.Admin));
                tokenB = tokenService.GenerateToken(CreateTestUser(102, UserRole.Admin));
            }

            userAClient.DefaultRequestHeaders.Add("X-Client-Version", "1.0.0");
            userAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);

            userBClient.DefaultRequestHeaders.Add("X-Client-Version", "1.0.0");
            userBClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenB);

            anonymousClient1.DefaultRequestHeaders.Add("X-Client-Version", "1.0.0");
            anonymousClient2.DefaultRequestHeaders.Add("X-Client-Version", "1.0.0");

            Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(userAClient, "/api/health/metrics"));
            Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(userAClient, "/api/health/metrics"));
            Assert.Equal(HttpStatusCode.TooManyRequests, await GetStatusAsync(userAClient, "/api/health/metrics"));

            Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(userBClient, "/api/health/metrics"));
            Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(userBClient, "/api/health/metrics"));
            Assert.Equal(HttpStatusCode.TooManyRequests, await GetStatusAsync(userBClient, "/api/health/metrics"));

            Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(anonymousClient1, "/api/health/metrics"));
            Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(anonymousClient2, "/api/health/metrics"));
            Assert.Equal(HttpStatusCode.TooManyRequests, await GetStatusAsync(anonymousClient1, "/api/health/metrics"));
        }
        finally
        {
            StartupReadiness.MarkReady();
        }
    }

    [Fact]
    public void AppSettings_DoesNotSetSecuritySettingsRequireHttpsMetadataToFalse()
    {
        var appSettingsPath = Path.Combine(FindRepositoryRoot(), "Backend.API", "appsettings.json");
        using var document = JsonDocument.Parse(File.ReadAllText(appSettingsPath));

        if (document.RootElement.TryGetProperty("SecuritySettings", out var securitySettings)
            && securitySettings.TryGetProperty("RequireHttpsMetadata", out var requireHttpsMetadata))
        {
            Assert.NotEqual(JsonValueKind.False, requireHttpsMetadata.ValueKind);
        }
    }

    [Theory]
    [InlineData("Development", false)]
    [InlineData("Production", true)]
    public void JwtBearerOptions_RequireHttpsMetadata_DefaultsByEnvironment(
        string environmentName,
        bool expectedRequireHttpsMetadata)
    {
        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment(environmentName);
                builder.UseSetting("Startup:DeferDatabaseInitialization", "true");
                builder.UseSetting("ReverseProxy:Enabled", "true");
                builder.UseSetting("JWT_SETTINGS_KEY", TestJwtKey);
            });

        try
        {
            var options = factory.Services
                .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
                .Get(JwtBearerDefaults.AuthenticationScheme);

            Assert.Equal(expectedRequireHttpsMetadata, options.RequireHttpsMetadata);
        }
        finally
        {
            StartupReadiness.MarkReady();
        }
    }

    private static DefaultHttpContext CreateHttpContext(IPAddress? remoteIp, bool isAuthenticated, params Claim[] claims)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remoteIp;
        if (isAuthenticated || claims.Length > 0)
        {
            var identity = isAuthenticated
                ? new ClaimsIdentity(claims, "TestAuth")
                : new ClaimsIdentity(claims);
            context.User = new ClaimsPrincipal(identity);
        }

        return context;
    }

    private static async Task<HttpStatusCode> GetStatusAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        return response.StatusCode;
    }

    private static User CreateTestUser(int id, UserRole role) => new()
    {
        Id = id,
        Cedula = $"V-{id:D8}",
        Name = $"Usuario {id}",
        Username = $"usuario{id}",
        FullName = $"Usuario {id}",
        Role = role,
        IsActive = true,
        SecurityStamp = $"stamp-{id}"
    };

    private static string FindRepositoryRoot([CallerFilePath] string callerFilePath = "")
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(callerFilePath), Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(start))
            {
                continue;
            }

            var directory = new DirectoryInfo(start);
            while (directory is not null
                && !File.Exists(Path.Combine(directory.FullName, "CommandCenter.slnx")))
            {
                directory = directory.Parent;
            }

            if (directory is not null)
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Repository root with CommandCenter.slnx was not found.");
    }

    private sealed class AlwaysValidSecurityStampValidator : ISecurityStampValidator
    {
        public Task<bool> ValidateStampAsync(
            int userId,
            string tokenStamp,
            bool forceImmediateCheck = false,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public void InvalidateUserStamp(int userId) { }

        public Task RevokeUserStampAsync(int userId) => Task.CompletedTask;

        public Task InvalidateUserSessionsAsync(int userId) => Task.CompletedTask;
    }

    private sealed class AlwaysInvalidAuthService : IAuthService
    {
        public Task<AuthenticationResult> AuthenticateAsync(
            string cedula,
            string password,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new AuthenticationResult(AuthenticationOutcome.InvalidCredentials));

        public Task<PasswordChangeResult> ChangePasswordAsync(
            string cedula,
            string currentPassword,
            string newPassword,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new PasswordChangeResult(PasswordChangeOutcome.InvalidCredentials));

        public Task<UserDto?> GetCurrentUserAsync(int userId, CancellationToken cancellationToken = default)
            => Task.FromResult<UserDto?>(null);
    }
}
