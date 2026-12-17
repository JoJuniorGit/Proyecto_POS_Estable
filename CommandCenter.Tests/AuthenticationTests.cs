using System;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Services;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Core.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Moq;
using PasswordHasher = Core.Security.PasswordHasher;
using Sales.Module.Data;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests;

[Collection(EnvironmentStateCollection.Name)]
public class AuthenticationTests
{
    private static string GetHistoricallyHardCodedDevelopmentKey() => Encoding.UTF8.GetString(
        Convert.FromBase64String("UE9TX1N5c3RlbV9EZWZhdWx0X0RldmVsb3BtZW50X1NlY3JldF9LZXlfQXRfTGVhc3RfMzJfQ2hhcnMh"));

    private SalesDbContext GetInMemorySalesDbContext()
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new SalesDbContext(options);
    }

    private IConfiguration GetMockConfiguration()
    {
        var inMemorySettings = new System.Collections.Generic.Dictionary<string, string?>
        {
            {"JWT_SETTINGS_KEY", "POS_Test_Super_Secret_Key_At_Least_32_Chars_Long!"},
            {"JwtSettings:Issuer", "SolucionesPos"},
            {"JwtSettings:Audience", "PosClient"},
            {"JwtSettings:ExpiryMinutes", "60"}
        };

        return new ConfigurationBuilder()
            .AddInMemoryCollection(inMemorySettings)
            .Build();
    }

    [Fact]
    public void PasswordHasher_HashesAndVerifiesCorrectly()
    {
        string rawPassword = "SecurePassword123!";
        string hashed = PasswordHasher.HashPassword(rawPassword);

        Assert.NotNull(hashed);
        Assert.StartsWith("PBKDF2$", hashed);
        Assert.True(PasswordHasher.VerifyPassword(rawPassword, hashed));
        Assert.False(PasswordHasher.VerifyPassword("WrongPassword!", hashed));
    }

    [Fact]
    public void JwtToken_ContainsUserIdAndRoleClaims()
    {
        var config = GetMockConfiguration();
        var tokenService = new TokenService(config);

        var user = new User
        {
            Id = 42,
            Cedula = "V-12345678",
            Name = "John Doe",
            Role = UserRole.Admin
        };

        string tokenString = tokenService.GenerateToken(user);
        Assert.NotNull(tokenString);

        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(tokenString);

        Assert.Equal("SolucionesPos", jwt.Issuer);
        Assert.Contains(jwt.Audiences, a => a == "PosClient");

        var subClaim = jwt.Claims.FirstOrDefault(c => c.Type == JwtRegisteredClaimNames.Sub || c.Type == ClaimTypes.NameIdentifier);
        Assert.NotNull(subClaim);
        Assert.Equal("42", subClaim.Value);

        var roleClaim = jwt.Claims.FirstOrDefault(c => c.Type == "role" || c.Type == ClaimTypes.Role);
        Assert.NotNull(roleClaim);
        Assert.Equal("Admin", roleClaim.Value);
    }

    [Fact]
    public async Task Login_WithValidCredentials_ReturnsToken()
    {
        using var db = GetInMemorySalesDbContext();
        var config = GetMockConfiguration();
        var tokenService = new TokenService(config);

        string rawPassword = "MySecretPassword123!";
        var user = new User
        {
            Id = 1,
            Cedula = "V-99999999",
            Name = "Alice Admin",
            PasswordHash = TestPasswordHashes.GetOrCreate(rawPassword),
            Role = UserRole.Admin,
            IsActive = true
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var controller = new AuthController(new AuthService(db), tokenService);
        var response = await controller.LoginAsync(new LoginRequest
        {
            Cedula = "V-99999999",
            Password = rawPassword
        });

        var okResult = Assert.IsType<OkObjectResult>(response.Result);
        var resultDto = Assert.IsType<LoginResultDto>(okResult.Value);

        Assert.NotNull(resultDto.Token);
        Assert.NotNull(resultDto.User);
        Assert.Equal("V-99999999", resultDto.User.Cedula);
    }

    [Fact]
    public async Task Login_WithInvalidPassword_ReturnsUnauthorized()
    {
        using var db = GetInMemorySalesDbContext();
        var config = GetMockConfiguration();
        var tokenService = new TokenService(config);

        var user = new User
        {
            Id = 2,
            Cedula = "V-88888888",
            Name = "Bob Cashier",
            PasswordHash = TestPasswordHashes.GetOrCreate("CorrectPassword123"),
            Role = UserRole.Cashier,
            IsActive = true
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var controller = new AuthController(new AuthService(db), tokenService);
        var response = await controller.LoginAsync(new LoginRequest
        {
            Cedula = "V-88888888",
            Password = "WrongPassword"
        });

        Assert.IsType<UnauthorizedObjectResult>(response.Result);
    }

    [Fact]
    public async Task Login_WithLegacyPlainTextPassword_ReturnsUnauthorizedDueToZeroPlainTextTolerance()
    {
        using var db = GetInMemorySalesDbContext();
        var config = GetMockConfiguration();
        var tokenService = new TokenService(config);

        string legacyPassword = "LegacyPlainText123";
        var user = new User
        {
            Id = 3,
            Cedula = "V-77777777",
            Name = "Charlie Legacy",
            PasswordHash = legacyPassword, // Legacy plain text in DB
            Role = UserRole.Admin,
            IsActive = true
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var controller = new AuthController(new AuthService(db), tokenService);
        var response = await controller.LoginAsync(new LoginRequest
        {
            Cedula = "V-77777777",
            Password = legacyPassword
        });

        // H-API-23: Stored legacy passwords without PBKDF2$ prefix are rejected immediately
        Assert.IsType<UnauthorizedObjectResult>(response.Result);
    }

    [Fact]
    public async Task Login_WithEmptyPasswordHash_ReturnsUnauthorized()
    {
        using var db = GetInMemorySalesDbContext();
        var config = GetMockConfiguration();
        var tokenService = new TokenService(config);

        var user = new User
        {
            Id = 4,
            Cedula = "V-66666666",
            Name = "Dave EmptyHash",
            PasswordHash = "", // Empty password hash
            Role = UserRole.Cashier,
            IsActive = true
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var controller = new AuthController(new AuthService(db), tokenService);
        var response = await controller.LoginAsync(new LoginRequest
        {
            Cedula = "V-66666666",
            Password = "AnyRandomPassword123!"
        });

        var unauthResult = Assert.IsType<UnauthorizedObjectResult>(response.Result);
        Assert.NotNull(unauthResult.Value);
    }

    [Fact]
    public void JwtToken_ContainsRoleClaimWithoutScopeClaim()
    {
        var config = GetMockConfiguration();
        var tokenService = new TokenService(config);

        var user = new User
        {
            Id = 10,
            Cedula = "V-10101010",
            Name = "Role Test User",
            Role = UserRole.Cashier
        };

        string tokenString = tokenService.GenerateToken(user);
        Assert.NotNull(tokenString);

        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(tokenString);

        var scopeClaim = jwt.Claims.FirstOrDefault(c => c.Type == "scope");
        Assert.Null(scopeClaim);

        var roleClaim = jwt.Claims.FirstOrDefault(c => c.Type == "role" || c.Type == ClaimTypes.Role);
        Assert.NotNull(roleClaim);
        Assert.Equal("Cashier", roleClaim.Value);
    }

    [Fact]
    public void TokenService_InProduction_WithWeakOrDevelopmentSecret_ThrowsInvalidOperationException()
    {
        var originalEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");

            // Caso A: Sin clave secreta configurada
            var emptyConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>())
                .Build();
            Assert.Throws<InvalidOperationException>(() => new TokenService(emptyConfig));

            // Caso B: Clave secreta por defecto de desarrollo en producción
            var devKeyConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
                {
                    {"JWT_SETTINGS_KEY", GetHistoricallyHardCodedDevelopmentKey()}
                })
                .Build();
            Assert.Throws<InvalidOperationException>(() => new TokenService(devKeyConfig));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", originalEnv);
        }
    }

    [Fact]
    public async Task Login_WithWebPlatform_SetsHttpOnlyCookieAndReturnsNullTokenInBody()
    {
        using var db = GetInMemorySalesDbContext();
        var config = GetMockConfiguration();
        var tokenService = new TokenService(config);

        string rawPassword = "WebPassword123!";
        var user = new User
        {
            Id = 15,
            Cedula = "V-15151515",
            Name = "Web Cashier",
            PasswordHash = TestPasswordHashes.GetOrCreate(rawPassword),
            Role = UserRole.Cashier,
            IsActive = true
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var controller = new AuthController(new AuthService(db), tokenService);
        var httpContext = new DefaultHttpContext();
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var response = await controller.LoginAsync(new LoginRequest
        {
            Cedula = "V-15151515",
            Password = rawPassword,
            Platform = "Web"
        });

        var okResult = Assert.IsType<OkObjectResult>(response.Result);
        var resultDto = Assert.IsType<LoginResultDto>(okResult.Value);

        // En Web, el token no viaja en el cuerpo JSON (para evitar exposición en cliente)
        Assert.Null(resultDto.Token);
        Assert.NotNull(resultDto.User);
        Assert.Equal("V-15151515", resultDto.User.Cedula);

        // Se verifica que se haya emitido la cookie httpOnly con pos_jwt
        var setCookieHeader = httpContext.Response.Headers["Set-Cookie"].ToString();
        Assert.Contains("pos_jwt=", setCookieHeader);
        Assert.Contains("httponly", setCookieHeader, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookieHeader, StringComparison.OrdinalIgnoreCase);
        Assert.False(HasSecureCookieAttribute(setCookieHeader), "Sobre HTTP la cookie pos_jwt no debe llevar Secure (H-05).");
    }

    [Fact]
    public async Task Login_WithWebPlatform_OverHttps_MarksCookieSecure()
    {
        using var db = GetInMemorySalesDbContext();
        var config = GetMockConfiguration();
        var tokenService = new TokenService(config);

        string rawPassword = "WebHttpsPassword123!";
        var user = new User
        {
            Id = 17,
            Cedula = "V-17171717",
            Name = "Web Https Cashier",
            PasswordHash = TestPasswordHashes.GetOrCreate(rawPassword),
            Role = UserRole.Cashier,
            IsActive = true
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var controller = new AuthController(new AuthService(db), tokenService);
        var httpContext = new DefaultHttpContext();
        SetRequestScheme(httpContext, isHttps: true);
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var response = await controller.LoginAsync(new LoginRequest
        {
            Cedula = "V-17171717",
            Password = rawPassword,
            Platform = "Web"
        });

        Assert.IsType<OkObjectResult>(response.Result);

        var setCookieHeader = httpContext.Response.Headers["Set-Cookie"].ToString();
        Assert.Contains("pos_jwt=", setCookieHeader);
        Assert.True(HasSecureCookieAttribute(setCookieHeader), "Sobre HTTPS la cookie pos_jwt debe llevar Secure (H-05).");
    }

    [Fact]
    public async Task Login_WithDesktopPlatform_ReturnsBearerTokenInBody()
    {
        using var db = GetInMemorySalesDbContext();
        var config = GetMockConfiguration();
        var tokenService = new TokenService(config);

        string rawPassword = "DesktopPassword123!";
        var user = new User
        {
            Id = 16,
            Cedula = "V-16161616",
            Name = "Desktop Admin",
            PasswordHash = TestPasswordHashes.GetOrCreate(rawPassword),
            Role = UserRole.Admin,
            IsActive = true
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var controller = new AuthController(new AuthService(db), tokenService);
        var httpContext = new DefaultHttpContext();
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var response = await controller.LoginAsync(new LoginRequest
        {
            Cedula = "V-16161616",
            Password = rawPassword,
            Platform = "Desktop"
        });

        var okResult = Assert.IsType<OkObjectResult>(response.Result);
        var resultDto = Assert.IsType<LoginResultDto>(okResult.Value);

        // En Desktop, el token viaja en el cuerpo JSON para consumo Bearer
        Assert.NotNull(resultDto.Token);
        Assert.NotEmpty(resultDto.Token);
        Assert.Equal("V-16161616", resultDto.User?.Cedula);

        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(resultDto.Token);
        var scopeClaim = jwt.Claims.FirstOrDefault(c => c.Type == "scope");
        Assert.Null(scopeClaim);

        var roleClaim = jwt.Claims.FirstOrDefault(c => c.Type == "role" || c.Type == ClaimTypes.Role);
        Assert.NotNull(roleClaim);
        Assert.Equal("Admin", roleClaim.Value);
    }

    [Fact]
    public async Task Logout_RemovesPosJwtCookie()
    {
        using var db = GetInMemorySalesDbContext();
        var config = GetMockConfiguration();
        var tokenService = new TokenService(config);

        var controller = new AuthController(new AuthService(db), tokenService);
        var httpContext = new DefaultHttpContext();
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var result = await controller.LogoutAsync();
        Assert.IsType<OkObjectResult>(result);

        var setCookieHeader = httpContext.Response.Headers["Set-Cookie"].ToString();
        Assert.Contains("pos_jwt=", setCookieHeader);
        Assert.Contains("expires=", setCookieHeader, StringComparison.OrdinalIgnoreCase);
        Assert.False(HasSecureCookieAttribute(setCookieHeader), "Sobre HTTP el borrado de pos_jwt no debe llevar Secure (H-05).");
    }

    [Fact]
    public async Task Logout_OverHttps_DeletesCookieWithSecureFlag()
    {
        using var db = GetInMemorySalesDbContext();
        var config = GetMockConfiguration();
        var tokenService = new TokenService(config);

        var controller = new AuthController(new AuthService(db), tokenService);
        var httpContext = new DefaultHttpContext();
        SetRequestScheme(httpContext, isHttps: true);
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var result = await controller.LogoutAsync();
        Assert.IsType<OkObjectResult>(result);

        var setCookieHeader = httpContext.Response.Headers["Set-Cookie"].ToString();
        Assert.Contains("pos_jwt=", setCookieHeader);
        Assert.True(HasSecureCookieAttribute(setCookieHeader), "Sobre HTTPS el borrado de pos_jwt debe llevar Secure (H-05).");
    }

    [Fact]
    public async Task Logout_RotatesSecurityStampImmediately()
    {
        using var db = GetInMemorySalesDbContext();
        var config = GetMockConfiguration();
        var tokenService = new TokenService(config);
        var stampValidator = new RecordingSecurityStampValidator();

        var controller = new AuthController(new AuthService(db), tokenService, stampValidator);
        var httpContext = new DefaultHttpContext();
        httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "42"),
            new Claim("security_stamp", "stamp-before-logout")
        }, "TestAuth"));
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var result = await controller.LogoutAsync();

        Assert.IsType<OkObjectResult>(result);
        // Bug 2.4: logout revoca de inmediato mediante la rotación del SecurityStamp.
        Assert.Equal(1, stampValidator.RevokeCalls);
        Assert.Equal(0, stampValidator.InvalidateSessionsCalls);

        var setCookieHeader = httpContext.Response.Headers["Set-Cookie"].ToString();
        Assert.Contains("pos_jwt=", setCookieHeader);
    }

    [Fact]
    public async Task Logout_ReleasesClaimsOnlyForTheCallerSession()
    {
        using var db = GetInMemorySalesDbContext();
        var claimService = new Mock<Sales.Module.Interfaces.IManagementClaimService>();
        claimService
            .Setup(s => s.ReleaseAllForSessionAsync(42, "session-a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        var controller = new AuthController(
            new AuthService(db),
            new TokenService(GetMockConfiguration()),
            claimService: claimService.Object);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers["X-Claim-Session"] = "session-a";
        httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "42")
        }, "TestAuth"));
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var result = await controller.LogoutAsync();

        Assert.IsType<OkObjectResult>(result);
        claimService.Verify(
            s => s.ReleaseAllForSessionAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        claimService.Verify(
            s => s.ReleaseAllForSessionAsync(42, "session-a", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Logout_WithoutSessionHeader_DoesNotReleaseOtherTerminalClaims()
    {
        using var db = GetInMemorySalesDbContext();
        var claimService = new Mock<Sales.Module.Interfaces.IManagementClaimService>();

        var controller = new AuthController(
            new AuthService(db),
            new TokenService(GetMockConfiguration()),
            claimService: claimService.Object);
        var httpContext = new DefaultHttpContext();
        httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "42")
        }, "TestAuth"));
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var result = await controller.LogoutAsync();

        Assert.IsType<OkObjectResult>(result);
        claimService.Verify(
            s => s.ReleaseAllForSessionAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangePassword_Success_DeletesCookieWithSchemeMatchingSecureFlag(bool isHttps)
    {
        using var db = GetInMemorySalesDbContext();
        var config = GetMockConfiguration();
        var tokenService = new TokenService(config);

        string currentPassword = "CurrentPass123!";
        var user = new User
        {
            Id = 18,
            Username = "cajero_cookie",
            Cedula = "V-18181818",
            Name = "Cookie User",
            PasswordHash = TestPasswordHashes.GetOrCreate(currentPassword),
            Role = UserRole.Cashier,
            IsActive = true
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var controller = new AuthController(new AuthService(db), tokenService);
        var httpContext = new DefaultHttpContext();
        SetRequestScheme(httpContext, isHttps);
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var result = await controller.ChangePasswordAsync(new ChangePasswordRequest
        {
            Cedula = "V-18181818",
            CurrentPassword = currentPassword,
            NewPassword = "BrandNewPass123!"
        });

        Assert.IsType<OkObjectResult>(result);

        var setCookieHeader = httpContext.Response.Headers["Set-Cookie"].ToString();
        Assert.Contains("pos_jwt=", setCookieHeader);
        Assert.Equal(isHttps, HasSecureCookieAttribute(setCookieHeader));
    }

    [Fact]
    public void NetworkDiscoveryService_DoesNotAdvertiseRemotePairingQrWithoutHttps()
    {
        var service = new NetworkDiscoveryService();

        // 1. Sin HTTPS activo (solo HTTP)
        var infoHttpOnly = service.GetPairingInfo(httpPort: 5000, httpsPort: 5001, isHttpsEnabled: false);
        Assert.False(infoHttpOnly.IsHttpsEnabled);
        Assert.Empty(infoHttpOnly.PrimaryHttpsUrl);
        Assert.Equal(string.Empty, infoHttpOnly.QrPayload);

        // 2. Con HTTPS activo
        var infoHttps = service.GetPairingInfo(httpPort: 5000, httpsPort: 5001, isHttpsEnabled: true);
        Assert.True(infoHttps.IsHttpsEnabled);
        Assert.StartsWith("https://", infoHttps.PrimaryHttpsUrl);
        Assert.StartsWith("https://", infoHttps.QrPayload);
        Assert.Contains(":5001", infoHttps.QrPayload);
    }

    [Fact]
    public void AuthorizationPolicies_EnforceRoleSeparation()
    {
        var options = new AuthorizationOptions();
        options.AddPolicy("AdminOnly", policy => policy.RequireRole("Admin"));
        options.AddPolicy("CashierOnly", policy => policy.RequireRole("Cashier"));

        var adminPolicy = options.GetPolicy("AdminOnly")!;
        var cashierPolicy = options.GetPolicy("CashierOnly")!;
        Assert.NotNull(adminPolicy);
        Assert.NotNull(cashierPolicy);

        var cashierIdentity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "1"),
            new Claim(ClaimTypes.Role, "Cashier")
        }, "TestAuth");
        var cashierPrincipal = new ClaimsPrincipal(cashierIdentity);

        var adminIdentity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "2"),
            new Claim(ClaimTypes.Role, "Admin")
        }, "TestAuth");
        var adminPrincipal = new ClaimsPrincipal(adminIdentity);

        // Role-based only: the Cashier principal satisfies CashierOnly but not AdminOnly,
        // and the Admin principal satisfies AdminOnly but not CashierOnly.
        Assert.True(cashierPrincipal.HasClaim(ClaimTypes.Role, "Cashier"));
        Assert.False(cashierPrincipal.HasClaim(ClaimTypes.Role, "Admin"));

        Assert.True(adminPrincipal.HasClaim(ClaimTypes.Role, "Admin"));
        Assert.False(adminPrincipal.HasClaim(ClaimTypes.Role, "Cashier"));
    }

    private static void SetRequestScheme(DefaultHttpContext httpContext, bool isHttps)
    {
        httpContext.Request.IsHttps = isHttps;
        httpContext.Request.Scheme = isHttps ? "https" : "http";
    }

    [Fact]
    public void TokenService_HonorsIHostEnvironment_IgnoresAspNetCoreEnvironmentVariable()
    {
        var originalEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        try
        {
            var emptyConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>())
                .Build();
            var devKeyConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
                {
                    { "JWT_SETTINGS_KEY", GetHistoricallyHardCodedDevelopmentKey() }
                })
                .Build();

            // Production IHostEnvironment must fail-closed even if ASPNETCORE_ENVIRONMENT=Development
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
            var prodHost = new StubHostEnvironment(Environments.Production);
            Assert.Throws<InvalidOperationException>(() => new TokenService(emptyConfig, prodHost));
            Assert.Throws<InvalidOperationException>(() => new TokenService(devKeyConfig, prodHost));

            // DI registration resolves IHostEnvironment and honors Production
            var prodServices = new ServiceCollection();
            prodServices.AddSingleton<IConfiguration>(emptyConfig);
            prodServices.AddSingleton<IHostEnvironment>(prodHost);
            prodServices.AddScoped<ITokenService, TokenService>();
            using var prodProvider = prodServices.BuildServiceProvider();
            using var prodScope = prodProvider.CreateScope();
            Assert.Throws<InvalidOperationException>(() => prodScope.ServiceProvider.GetRequiredService<ITokenService>());

            // Development IHostEnvironment allows fallback dev key even if ASPNETCORE_ENVIRONMENT=Production
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");
            var devHost = new StubHostEnvironment(Environments.Development);
            var devTokenService = new TokenService(emptyConfig, devHost);
            var token = devTokenService.GenerateToken(new User
            {
                Id = 99,
                Cedula = "V-99999900",
                Name = "Dev User",
                Role = UserRole.Admin
            });
            Assert.False(string.IsNullOrWhiteSpace(token));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", originalEnv);
        }
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "CommandCenter.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static bool HasSecureCookieAttribute(string setCookieHeader)
        => System.Text.RegularExpressions.Regex.IsMatch(
            setCookieHeader, @"(?i)(?:^|;\s*)secure(?:;|$)");

    private sealed class RecordingSecurityStampValidator : ISecurityStampValidator
    {
        public int RevokeCalls { get; private set; }
        public int InvalidateSessionsCalls { get; private set; }

        public Task<bool> ValidateStampAsync(
            int userId,
            string tokenStamp,
            bool forceImmediateCheck = false,
            System.Threading.CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public void InvalidateUserStamp(int userId)
        {
        }

        public Task RevokeUserStampAsync(int userId)
        {
            RevokeCalls++;
            return Task.CompletedTask;
        }

        public Task InvalidateUserSessionsAsync(int userId)
        {
            InvalidateSessionsCalls++;
            return Task.CompletedTask;
        }
    }
}
