using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.DTOs;
using Backend.API.Services;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Integration;

// Handoff 05: contrato del vínculo remoto por internet. Los tests invocan el controlador con
// HttpContext explícito (IP/TLS) y usan SQLite/InMemory; el middleware de forwarded headers se
// ejercita con su implementación real para cubrir el spoofing.
public class PairingRemoteTests
{
    private const string DeviceName = "Caja secundaria";
    private const string Platform = "Windows";
    private const string Fingerprint = "fp-abc-123";

    private static InventoryDbContext CreateInMemoryDb()
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new InventoryDbContext(options);
    }

    private static NetworkDiscoveryService CreateDiscovery(
        int? ttlMinutes = null,
        int? maxUses = null,
        int? maxFailedAttempts = null)
    {
        var values = new Dictionary<string, string?>();
        if (ttlMinutes is not null) values["Pairing:CodeTtlMinutes"] = ttlMinutes.Value.ToString();
        if (maxUses is not null) values["Pairing:MaxUses"] = maxUses.Value.ToString();
        if (maxFailedAttempts is not null) values["Pairing:MaxFailedAttempts"] = maxFailedAttempts.Value.ToString();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new NetworkDiscoveryService(configuration);
    }

    private static Mock<IAuthService> CreateAuth(
        AuthenticationOutcome outcome = AuthenticationOutcome.Success,
        int userId = 7)
    {
        var auth = new Mock<IAuthService>();
        auth.Setup(service => service.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new AuthenticationResult(
                outcome,
                outcome == AuthenticationOutcome.Success ? new User { Id = userId, Name = "Cajero", Cedula = "12345678" } : null));
        return auth;
    }

    private static PairingController CreateController(
        INetworkDiscoveryService discovery,
        InventoryDbContext db,
        IAuthService auth,
        IPAddress remoteIp,
        bool httpsRuntimeEnabled = false,
        string scheme = "http",
        ISecurityStampValidator? stampValidator = null,
        ClaimsPrincipal? user = null)
    {
        var controller = new PairingController(
            discovery,
            new ConfigurationBuilder().Build(),
            new HttpsRuntimeInfo(httpsRuntimeEnabled, 5000, 5001),
            stampValidator,
            auth,
            db);

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remoteIp;
        context.Request.Scheme = scheme;
        context.Request.Host = new HostString("pos.local", 5001);
        if (user is not null)
        {
            context.User = user;
        }

        controller.ControllerContext = new ControllerContext { HttpContext = context };
        return controller;
    }

    private static ClaimPairingRequest ClaimRequest(string code, string cedula = "12345678", string password = "Clave#123")
        => new()
        {
            Code = code,
            DeviceName = DeviceName,
            Platform = Platform,
            Fingerprint = Fingerprint,
            Cedula = cedula,
            Password = password
        };

    [Fact]
    public async Task Claim_FromPublicIp_WithoutTls_Rejected()
    {
        var discovery = CreateDiscovery();
        var code = discovery.GetPairingInfo(5000, 5001, isHttpsEnabled: true).PairingCode;
        using var db = CreateInMemoryDb();
        var controller = CreateController(discovery, db, CreateAuth().Object, IPAddress.Parse("203.0.113.10"));

        var result = await controller.ClaimPairingToken(ClaimRequest(code));

        var unavailable = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, unavailable.StatusCode);
        Assert.Equal(0, await db.SyncDevices.CountAsync());
    }

    [Fact]
    public async Task Claim_FromPublicIp_WithTlsAndValidCode_Accepted()
    {
        var discovery = CreateDiscovery();
        var code = discovery.GetPairingInfo(5000, 5001, isHttpsEnabled: true).PairingCode;
        using var db = CreateInMemoryDb();
        var controller = CreateController(
            discovery,
            db,
            CreateAuth().Object,
            IPAddress.Parse("203.0.113.10"),
            httpsRuntimeEnabled: true,
            scheme: "https");

        var result = await controller.ClaimPairingToken(ClaimRequest(code));

        var ok = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<PairingClaimResponse>(ok.Value);
        Assert.True(response.Paired);
        Assert.NotEqual(Guid.Empty, response.DeviceId);

        var device = await db.SyncDevices.SingleAsync();
        Assert.Equal(response.DeviceId, device.Id);
        Assert.Equal(7, device.UserId);
        Assert.Equal(DeviceName, device.Name);
        Assert.Equal(Platform, device.Platform);
        Assert.Equal(Fingerprint, device.Fingerprint);
        Assert.Equal(SyncDeviceStatus.Active, device.Status);
        Assert.NotNull(device.LastSeenAtUtc);
    }

    [Fact]
    public async Task Claim_ExpiredToken_Rejected()
    {
        var discovery = CreateDiscovery(ttlMinutes: 0);
        var code = discovery.GetPairingInfo(5000, 5001, isHttpsEnabled: true).PairingCode;
        using var db = CreateInMemoryDb();
        var controller = CreateController(
            discovery,
            db,
            CreateAuth().Object,
            IPAddress.Parse("203.0.113.10"),
            httpsRuntimeEnabled: true,
            scheme: "https");

        var result = await controller.ClaimPairingToken(ClaimRequest(code));

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(0, await db.SyncDevices.CountAsync());
    }

    [Fact]
    public async Task Claim_SingleUse_SecondClaimRejected()
    {
        var discovery = CreateDiscovery();
        var code = discovery.GetPairingInfo(5000, 5001, isHttpsEnabled: true).PairingCode;
        using var db = CreateInMemoryDb();
        var controller = CreateController(
            discovery,
            db,
            CreateAuth().Object,
            IPAddress.Parse("203.0.113.10"),
            httpsRuntimeEnabled: true,
            scheme: "https");

        var first = await controller.ClaimPairingToken(ClaimRequest(code));
        var second = await controller.ClaimPairingToken(ClaimRequest(code, cedula: "87654321"));

        Assert.IsType<OkObjectResult>(first);
        Assert.IsType<BadRequestObjectResult>(second);
        Assert.Equal(1, await db.SyncDevices.CountAsync());
    }

    [Fact]
    public async Task Claim_RevokedDevice_Rejected()
    {
        var discovery = CreateDiscovery();
        var code = discovery.GetPairingInfo(5000, 5001, isHttpsEnabled: true).PairingCode;
        using var db = CreateInMemoryDb();
        var controller = CreateController(
            discovery,
            db,
            CreateAuth().Object,
            IPAddress.Parse("203.0.113.10"),
            httpsRuntimeEnabled: true,
            scheme: "https");

        var claimed = Assert.IsType<OkObjectResult>(await controller.ClaimPairingToken(ClaimRequest(code)));
        var deviceId = Assert.IsType<PairingClaimResponse>(claimed.Value).DeviceId;

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(user => user.UserId).Returns("7");
        currentUser.SetupGet(user => user.UserRole).Returns(UserRole.Admin);
        var sync = new Backend.API.Services.Sync.SyncService(db, Array.Empty<Backend.API.Services.Sync.ISyncEntityHandler>(), currentUser.Object);

        await sync.RevokeAsync(deviceId);

        var push = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sync.PushAsync(new SyncPushRequest
        {
            DeviceId = deviceId,
            Changes = new List<SyncPushItem>()
        }));
        var pull = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sync.PullAsync(deviceId, 0, 100));

        Assert.Equal(SyncDeviceMessages.Revoked, push.Message);
        Assert.Equal(SyncDeviceMessages.Revoked, pull.Message);
    }

    [Fact]
    public async Task PairingInfo_Remote_RequiresAdminAndStamp()
    {
        var discovery = new Mock<INetworkDiscoveryService>();
        discovery.Setup(service => service.GetPairingInfo(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>()))
            .Returns(new ServerPairingInfo());
        using var db = CreateInMemoryDb();
        var auth = CreateAuth().Object;

        var cashier = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "5"),
            new Claim("security_stamp", "stamp-ok"),
            new Claim(ClaimTypes.Role, "Cashier")
        }, "TestAuth"));

        var stampValidator = new Mock<ISecurityStampValidator>();
        stampValidator
            .Setup(validator => validator.ValidateStampAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(false);

        // Cashier con seguridad vigente: el rol no alcanza.
        var cashierController = CreateController(
            discovery.Object, db, auth, IPAddress.Parse("203.0.113.20"),
            httpsRuntimeEnabled: true, scheme: "https", user: cashier);
        var cashierResult = await cashierController.GetPairingInfo();
        var forbidden = Assert.IsType<ObjectResult>(cashierResult);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);

        // Admin con stamp revocado: la sesión no es válida.
        var admin = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "5"),
            new Claim("security_stamp", "stamp-viejo"),
            new Claim(ClaimTypes.Role, "Admin")
        }, "TestAuth"));
        var adminController = CreateController(
            discovery.Object, db, auth, IPAddress.Parse("203.0.113.20"),
            httpsRuntimeEnabled: true, scheme: "https", stampValidator: stampValidator.Object, user: admin);
        var adminResult = await adminController.GetPairingInfo();
        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(adminResult);
        Assert.Equal(StatusCodes.Status401Unauthorized, unauthorized.StatusCode);
    }

    [Fact]
    public async Task ForwardedHeaders_SpoofedByClient_StillForbidden()
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        };
        var middleware = new ForwardedHeadersMiddleware(
            next: _ => Task.CompletedTask,
            loggerFactory: NullLoggerFactory.Instance,
            options: Options.Create(options));

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.7");
        context.Request.Scheme = "http";
        context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        context.Request.Headers["X-Forwarded-Proto"] = "https";

        await middleware.Invoke(context);

        // El proxy no es confiable: la IP real no cambia y el esquema sigue siendo HTTP.
        Assert.Equal(IPAddress.Parse("198.51.100.7"), context.Connection.RemoteIpAddress);
        Assert.Equal("http", context.Request.Scheme);

        var discovery = CreateDiscovery();
        var code = discovery.GetPairingInfo(5000, 5001, isHttpsEnabled: true).PairingCode;
        using var db = CreateInMemoryDb();
        var controller = new PairingController(
            discovery,
            new ConfigurationBuilder().Build(),
            new HttpsRuntimeInfo(Enabled: false, HttpPort: 5000, HttpsPort: 5001),
            null,
            CreateAuth().Object,
            db)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };

        var infoResult = await controller.GetPairingInfo();
        var infoForbidden = Assert.IsType<ObjectResult>(infoResult);
        Assert.Equal(StatusCodes.Status403Forbidden, infoForbidden.StatusCode);

        var claimResult = await controller.ClaimPairingToken(ClaimRequest(code));
        var claimUnavailable = Assert.IsType<ObjectResult>(claimResult);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, claimUnavailable.StatusCode);
    }

    [Fact]
    public async Task RateLimit_Claim_BlocksBruteForce()
    {
        var discovery = CreateDiscovery(maxFailedAttempts: 5);
        var code = discovery.GetPairingInfo(5000, 5001, isHttpsEnabled: true).PairingCode;
        using var db = CreateInMemoryDb();
        var wrongAuth = CreateAuth(AuthenticationOutcome.InvalidCredentials);
        var controller = CreateController(
            discovery,
            db,
            wrongAuth.Object,
            IPAddress.Parse("203.0.113.30"),
            httpsRuntimeEnabled: true,
            scheme: "https");

        for (var attempt = 1; attempt <= 4; attempt++)
        {
            var rejected = await controller.ClaimPairingToken(ClaimRequest(code, password: "mala"));
            Assert.IsType<UnauthorizedObjectResult>(rejected);
        }

        var locked = await controller.ClaimPairingToken(ClaimRequest(code, password: "mala"));
        var tooMany = Assert.IsType<ObjectResult>(locked);
        Assert.Equal(StatusCodes.Status429TooManyRequests, tooMany.StatusCode);

        // Aun con credenciales válidas el código bloqueado no se puede consumir.
        var validController = CreateController(
            discovery,
            db,
            CreateAuth().Object,
            IPAddress.Parse("203.0.113.30"),
            httpsRuntimeEnabled: true,
            scheme: "https");
        var stillLocked = await validController.ClaimPairingToken(ClaimRequest(code));
        var stillTooMany = Assert.IsType<ObjectResult>(stillLocked);
        Assert.Equal(StatusCodes.Status429TooManyRequests, stillTooMany.StatusCode);
        Assert.Equal(0, await db.SyncDevices.CountAsync());
    }
}
