using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Startup;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
