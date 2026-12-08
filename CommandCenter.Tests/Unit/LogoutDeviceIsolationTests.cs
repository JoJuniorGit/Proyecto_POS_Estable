using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Core.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Moq;
using Sales.Module.Data;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 15B/S1-S2/S11: prueba a nivel de datos que el logout cierra solo la sesion del llamador (no rota
/// el SecurityStamp persistido ni invalida el JWT de otra terminal), mientras que cambio de clave,
/// baja y revocacion por Admin siguen rotando el sello y desconectando todas las sesiones.
/// </summary>
public class LogoutDeviceIsolationTests
{
    private const string SessionA = "device-a-session";
    private const string SessionB = "device-b-session";

    private static IConfiguration BuildConfiguration()
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
            {
                { "JWT_SETTINGS_KEY", "POS_Test_Super_Secret_Key_At_Least_32_Chars_Long!" },
                { "JwtSettings:Issuer", "SolucionesPos" },
                { "JwtSettings:Audience", "PosClient" },
                { "JwtSettings:ExpiryMinutes", "60" }
            })
            .Build();
    }

    private static TokenService CreateTokenService() => new(BuildConfiguration());

    private static string ReadSecurityStamp(string token)
    {
        var jwt = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(token);
        return jwt.Claims.Single(c => c.Type == "security_stamp").Value;
    }

    private static SecurityStampValidator CreateRealValidator(SalesDbContext db)
        => new(db, new MemoryCache(new MemoryCacheOptions()));

    private static AuthController CreateLogoutController(
        SalesDbContext db,
        TokenService tokenService,
        ISecurityStampValidator stampValidator,
        IManagementClaimService? claimService)
    {
        var controller = new AuthController(new AuthService(db), tokenService, stampValidator, claimService);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers["X-Claim-Session"] = SessionA;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    [Fact]
    public async Task Logout_OnDeviceA_KeepsDeviceBStampValid_AndReleasesOnlySessionA()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        var user = new User
        {
            Id = 501,
            Cedula = "V-50150150",
            Username = "V-50150150",
            Name = "Two Devices",
            FullName = "Two Devices",
            Role = UserRole.Cashier,
            IsActive = true,
            SecurityStamp = "shared-session-stamp"
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var tokenService = CreateTokenService();
        var tokenA = tokenService.GenerateToken(user);
        var tokenB = tokenService.GenerateToken(user);
        Assert.NotEqual(tokenA, tokenB);

        string stampA = ReadSecurityStamp(tokenA);
        string stampB = ReadSecurityStamp(tokenB);
        Assert.Equal(stampA, stampB);

        var realValidator = CreateRealValidator(db);
        var recordingValidator = new RecordingSecurityStampValidator(realValidator);
        var claimService = new Mock<IManagementClaimService>();
        claimService
            .Setup(s => s.ReleaseAllForSessionAsync(user.Id, SessionA, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        var controller = CreateLogoutController(db, tokenService, recordingValidator, claimService.Object);
        controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim("security_stamp", stampA)
        }, "TestAuth"));

        var result = await controller.LogoutAsync();

        Assert.IsType<OkObjectResult>(result);

        db.ChangeTracker.Clear();
        var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        Assert.Equal("shared-session-stamp", persisted.SecurityStamp);

        Assert.True(
            await realValidator.ValidateStampAsync(user.Id, stampB, forceImmediateCheck: true),
            "El sello embebido en el JWT de la terminal B debe seguir siendo valido tras el logout de A.");

        Assert.Equal(0, recordingValidator.RevokeCalls);
        Assert.Equal(0, recordingValidator.InvalidateSessionsCalls);

        claimService.Verify(
            s => s.ReleaseAllForSessionAsync(user.Id, SessionA, It.IsAny<CancellationToken>()),
            Times.Once);
        claimService.Verify(
            s => s.ReleaseAllForSessionAsync(It.IsAny<int>(), SessionB, It.IsAny<CancellationToken>()),
            Times.Never);

        var setCookieHeader = controller.ControllerContext.HttpContext.Response.Headers["Set-Cookie"].ToString();
        Assert.Contains("pos_jwt=", setCookieHeader);
        Assert.Contains("expires=", setCookieHeader, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChangePassword_RotatesPersistedStamp_SoDeviceBTokenIsRejected()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        string currentPassword = "CurrentPass123!";
        var user = new User
        {
            Id = 502,
            Cedula = "V-50250250",
            Username = "V-50250250",
            Name = "Password Rotator",
            FullName = "Password Rotator",
            PasswordHash = TestPasswordHashes.GetOrCreate(currentPassword),
            Role = UserRole.Cashier,
            IsActive = true,
            MustChangePassword = false,
            SecurityStamp = "stamp-before-password-change"
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var tokenService = CreateTokenService();
        string deviceBStamp = ReadSecurityStamp(tokenService.GenerateToken(user));

        var realValidator = CreateRealValidator(db);
        var recordingValidator = new RecordingSecurityStampValidator(realValidator);

        var controller = new AuthController(new AuthService(db), tokenService, recordingValidator);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var result = await controller.ChangePasswordAsync(new ChangePasswordRequest
        {
            Cedula = user.Cedula,
            CurrentPassword = currentPassword,
            NewPassword = "BrandNewPass123!"
        });

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(1, recordingValidator.InvalidateSessionsCalls);

        db.ChangeTracker.Clear();
        var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        Assert.NotEqual("stamp-before-password-change", persisted.SecurityStamp);
        Assert.False(
            await realValidator.ValidateStampAsync(user.Id, deviceBStamp, forceImmediateCheck: true),
            "El cambio de clave debe revocar el JWT emitido antes para la terminal B.");
    }

    [Fact]
    public async Task SoftDeleteUser_RotatesStamp_AndInvalidatesAllSessions()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        var target = new User
        {
            Id = 503,
            Cedula = "V-50350350",
            Username = "V-50350350",
            Name = "Deactivated User",
            FullName = "Deactivated User",
            Role = UserRole.Cashier,
            IsActive = true,
            SecurityStamp = "stamp-before-deactivation"
        };
        db.Users.Add(target);
        await db.SaveChangesAsync();

        var stampValidator = new RecordingSecurityStampValidator(CreateRealValidator(db));
        var controller = ControllerFactory.CreateUsersController(db, stampValidator: stampValidator);

        var result = await controller.SoftDeleteUserAsync(target.Id);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(1, stampValidator.InvalidateSessionsCalls);

        db.ChangeTracker.Clear();
        var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == target.Id);
        Assert.False(persisted.IsActive);
        Assert.NotEqual("stamp-before-deactivation", persisted.SecurityStamp);
    }

    [Fact]
    public async Task HardDeleteUser_InvalidatesAllSessions()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        var target = new User
        {
            Id = 504,
            Cedula = "V-50450450",
            Username = "V-50450450",
            Name = "Removed User",
            FullName = "Removed User",
            Role = UserRole.Cashier,
            IsActive = true,
            SecurityStamp = "stamp-before-deletion"
        };
        db.Users.Add(target);
        await db.SaveChangesAsync();

        var stampValidator = new RecordingSecurityStampValidator(CreateRealValidator(db));
        var controller = ControllerFactory.CreateUsersController(db, stampValidator: stampValidator);

        var result = await controller.HardDeleteUserAsync(target.Id);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(1, stampValidator.InvalidateSessionsCalls);

        db.ChangeTracker.Clear();
        Assert.False(await db.Users.AsNoTracking().AnyAsync(u => u.Id == target.Id));
    }

    [Fact]
    public async Task UpdateUser_RoleReset_InvalidatesAllSessions()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        var target = new User
        {
            Id = 505,
            Cedula = "V-50550550",
            Username = "V-50550550",
            Name = "Role Reset User",
            FullName = "Role Reset User",
            Role = UserRole.Cashier,
            IsActive = true,
            SecurityStamp = "stamp-before-role-reset"
        };
        db.Users.Add(target);
        await db.SaveChangesAsync();

        var stampValidator = new RecordingSecurityStampValidator(CreateRealValidator(db));
        var controller = ControllerFactory.CreateUsersController(db, stampValidator: stampValidator);

        var result = await controller.UpdateUserAsync(target.Id, new UpdateUserDto
        {
            Cedula = target.Cedula,
            Name = target.Name,
            Role = UserRole.Manager,
            IsActive = true
        });

        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        Assert.IsType<UserDto>(okResult.Value);
        Assert.Equal(1, stampValidator.InvalidateSessionsCalls);

        db.ChangeTracker.Clear();
        var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == target.Id);
        Assert.Equal(UserRole.Manager, persisted.Role);
        Assert.NotEqual("stamp-before-role-reset", persisted.SecurityStamp);
    }

    /// <summary>
    /// Decorador de prueba: ValidateStampAsync delega en el validador real (lee el SecurityStamp
    /// persistido), y los metodos de revocacion solo se cuentan para demostrar que el logout no
    /// los invoca. No delegan para que una regresion no mute la BD y oculte la asercion.
    /// </summary>
    private sealed class RecordingSecurityStampValidator(ISecurityStampValidator inner) : ISecurityStampValidator
    {
        public int RevokeCalls { get; private set; }
        public int InvalidateSessionsCalls { get; private set; }

        public Task<bool> ValidateStampAsync(
            int userId,
            string tokenStamp,
            bool forceImmediateCheck = false,
            CancellationToken cancellationToken = default)
            => inner.ValidateStampAsync(userId, tokenStamp, forceImmediateCheck, cancellationToken);

        public void InvalidateUserStamp(int userId) => inner.InvalidateUserStamp(userId);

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
