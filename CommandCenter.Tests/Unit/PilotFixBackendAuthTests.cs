using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Middleware;
using Backend.API.Services;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Core.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Sales.Module.Data;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Bug 2.4 (S2): POST /api/auth/logout rotates the authenticated user's SecurityStamp
/// immediately so the old JWT is rejected (including on POST /api/sales/start), logout remains
/// idempotent, and an immediate re-login receives a token with the new stamp.
/// </summary>
public class PilotFixBackendAuthTests
{
    private const string Password = "PilotPass123!";

    private static IConfiguration BuildConfiguration()
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                { "JWT_SETTINGS_KEY", "POS_PilotFix_Test_Secret_Key_At_Least_32_Chars!" },
                { "JwtSettings:Issuer", "SolucionesPos" },
                { "JwtSettings:Audience", "PosClient" },
                { "JwtSettings:ExpiryMinutes", "60" }
            })
            .Build();
    }

    private static SalesDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new SalesDbContext(options);
    }

    private static string ReadStamp(string token)
    {
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        return jwt.Claims.Single(claim => claim.Type == "security_stamp").Value;
    }

    private static ClaimsPrincipal CreatePrincipal(int userId, string stamp)
    {
        return new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim("security_stamp", stamp)
        }, "TestAuth"));
    }

    private static async Task<(User User, string OldJwt, string OldStamp)> SeedUserAndTokenAsync(
        SalesDbContext db,
        TokenService tokenService)
    {
        var user = new User
        {
            Id = 77,
            Cedula = "V-77777777",
            Username = "pilot77",
            Name = "Pilot User",
            FullName = "Pilot User",
            Role = UserRole.Admin,
            IsActive = true,
            MustChangePassword = false,
            PasswordHash = TestPasswordHashes.GetOrCreate(Password),
            SecurityStamp = "pilot-initial-stamp"
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        string oldJwt = tokenService.GenerateToken(user);
        return (user, oldJwt, ReadStamp(oldJwt));
    }

    [Fact]
    public async Task Logout_RotatesStamp_OldJwtGets401OnSalesStart_IsIdempotent_AndReloginUsesNewStamp()
    {
        using var db = CreateDb();
        var tokenService = new TokenService(BuildConfiguration());
        var (user, oldJwt, oldStamp) = await SeedUserAndTokenAsync(db, tokenService);
        Assert.False(string.IsNullOrWhiteSpace(oldJwt));
        var validator = new SecurityStampValidator(db, new MemoryCache(new MemoryCacheOptions()));

        var logoutController = new AuthController(new AuthService(db), tokenService, validator);
        var logoutContext = new DefaultHttpContext();
        logoutContext.Response.Body = new MemoryStream();
        logoutContext.Request.Headers["X-Claim-Session"] = "pilot-session-a";
        logoutContext.User = CreatePrincipal(user.Id, oldStamp);
        logoutController.ControllerContext = new ControllerContext { HttpContext = logoutContext };

        var logoutResult = await logoutController.LogoutAsync();

        Assert.IsType<OkObjectResult>(logoutResult);
        Assert.Contains("pos_jwt=", logoutContext.Response.Headers.SetCookie.ToString());

        db.ChangeTracker.Clear();
        string rotatedStamp = (await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id)).SecurityStamp;
        Assert.NotEqual(oldStamp, rotatedStamp);
        Assert.False(await validator.ValidateStampAsync(user.Id, oldStamp, forceImmediateCheck: true));

        // Old JWT (old stamp) attempting POST /api/sales/start is stopped by the stamp middleware.
        var oldRequestContext = new DefaultHttpContext();
        oldRequestContext.Request.Method = HttpMethods.Post;
        oldRequestContext.Request.Path = "/api/sales/start";
        oldRequestContext.User = CreatePrincipal(user.Id, oldStamp);
        oldRequestContext.Response.Body = new MemoryStream();
        bool oldNextCalled = false;
        var middleware = new SecurityStampValidationMiddleware(_ =>
        {
            oldNextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(oldRequestContext, validator);

        Assert.False(oldNextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, oldRequestContext.Response.StatusCode);

        // Logout stays idempotent even when called again with the revoked token or without a user.
        var secondLogoutContext = new DefaultHttpContext();
        secondLogoutContext.Response.Body = new MemoryStream();
        secondLogoutContext.User = CreatePrincipal(user.Id, oldStamp);
        logoutController.ControllerContext = new ControllerContext { HttpContext = secondLogoutContext };
        Assert.IsType<OkObjectResult>(await logoutController.LogoutAsync());

        var anonymousController = new AuthController(new AuthService(db), tokenService, validator)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        Assert.IsType<OkObjectResult>(await anonymousController.LogoutAsync());

        // Immediate re-login issues a new token carrying the rotated stamp.
        var loginController = new AuthController(new AuthService(db), tokenService, validator)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var loginResponse = await loginController.LoginAsync(new LoginRequest
        {
            Cedula = user.Cedula,
            Password = Password,
            Platform = "Desktop"
        });
        var loginOk = Assert.IsType<OkObjectResult>(loginResponse.Result);
        var loginDto = Assert.IsType<LoginResultDto>(loginOk.Value);
        Assert.False(string.IsNullOrWhiteSpace(loginDto.Token));

        db.ChangeTracker.Clear();
        string currentStamp = (await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id)).SecurityStamp;
        string newStamp = ReadStamp(loginDto.Token!);
        Assert.NotEqual(oldStamp, newStamp);
        Assert.Equal(currentStamp, newStamp);
        Assert.True(await validator.ValidateStampAsync(user.Id, newStamp, forceImmediateCheck: true));

        var newRequestContext = new DefaultHttpContext();
        newRequestContext.Request.Method = HttpMethods.Post;
        newRequestContext.Request.Path = "/api/sales/start";
        newRequestContext.User = CreatePrincipal(user.Id, newStamp);
        bool newNextCalled = false;
        var newMiddleware = new SecurityStampValidationMiddleware(_ =>
        {
            newNextCalled = true;
            return Task.CompletedTask;
        });

        await newMiddleware.InvokeAsync(newRequestContext, validator);

        Assert.True(newNextCalled);
        Assert.NotEqual(StatusCodes.Status401Unauthorized, newRequestContext.Response.StatusCode);
    }
}
