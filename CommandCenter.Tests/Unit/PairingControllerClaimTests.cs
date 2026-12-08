using System;
using System.Net;
using System.Reflection;
using Backend.API.Controllers;
using Backend.API.DTOs;
using Backend.API.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// POST /api/pairing/claim: el secreto del QR es de un solo uso, expira a los 10 minutos y el
/// reclamo solo se admite desde loopback o direcciones privadas de la LAN.
/// </summary>
public class PairingControllerClaimTests
{
    [Fact]
    public void ClaimPairingToken_FirstClaimSucceeds_SecondClaimRejectsSingleUse()
    {
        var discovery = new NetworkDiscoveryService();
        string token = ReadPairingToken(discovery);

        var first = CreateController(discovery, IPAddress.Loopback)
            .ClaimPairingToken(new ClaimPairingRequest { Token = token });
        Assert.IsType<OkObjectResult>(first);

        var second = CreateController(discovery, IPAddress.Loopback)
            .ClaimPairingToken(new ClaimPairingRequest { Token = token });

        AssertRejected(second);
    }

    [Fact]
    public void ClaimPairingToken_ExpiredToken_IsRejected()
    {
        var discovery = new NetworkDiscoveryService();
        string token = ReadPairingToken(discovery);
        BackdatePairingToken(discovery, token, TimeSpan.FromMinutes(11));

        var result = CreateController(discovery, IPAddress.Loopback)
            .ClaimPairingToken(new ClaimPairingRequest { Token = token });

        AssertRejected(result);
    }

    [Fact]
    public void ClaimPairingToken_NonPrivateRemoteAddress_IsRejectedBeforeConsumingTheToken()
    {
        var discovery = new NetworkDiscoveryService();
        string token = ReadPairingToken(discovery);

        var publicClient = CreateController(discovery, IPAddress.Parse("203.0.113.25"))
            .ClaimPairingToken(new ClaimPairingRequest { Token = token });

        var forbidden = Assert.IsType<ObjectResult>(publicClient);
        Assert.Equal((int)HttpStatusCode.Forbidden, forbidden.StatusCode);

        // El rechazo por red ocurre antes del reclamo: el token sigue disponible para la LAN.
        var local = CreateController(discovery, IPAddress.Loopback)
            .ClaimPairingToken(new ClaimPairingRequest { Token = token });
        Assert.IsType<OkObjectResult>(local);
    }

    [Fact]
    public void ClaimPairingToken_BlankToken_Returns400()
    {
        var discovery = new NetworkDiscoveryService();

        var result = CreateController(discovery, IPAddress.Loopback)
            .ClaimPairingToken(new ClaimPairingRequest { Token = "   " });

        AssertRejected(result);
    }

    private static PairingController CreateController(NetworkDiscoveryService discovery, IPAddress remoteIp)
    {
        var controller = new PairingController(
            discovery,
            new ConfigurationBuilder().Build(),
            new HttpsRuntimeInfo(Enabled: false, HttpPort: 5000, HttpsPort: 5001));

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remoteIp;
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        return controller;
    }

    private static string ReadPairingToken(NetworkDiscoveryService discovery)
    {
        var info = discovery.GetPairingInfo(isHttpsEnabled: true);
        const string marker = "pair=";
        int index = info.QrPayload.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(index >= 0, "El QR de emparejamiento debe incluir el secreto efímero.");
        return info.QrPayload[(index + marker.Length)..];
    }

    private static void AssertRejected(IActionResult result)
    {
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal((int)HttpStatusCode.BadRequest, badRequest.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(badRequest.Value);
        Assert.Contains("emparejamiento", problem.Detail);
    }

    /// <summary>
    /// Envejece el token dentro del diccionario privado del servicio: el TTL real es de 10
    /// minutos y no hay reloj inyectable, así que se reescribe CreatedUtc por reflexión.
    /// </summary>
    private static void BackdatePairingToken(NetworkDiscoveryService discovery, string token, TimeSpan age)
    {
        var field = typeof(NetworkDiscoveryService)
            .GetField("_pairingTokens", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);

        object entries = field!.GetValue(discovery)!;
        var indexer = entries.GetType().GetProperty("Item", new[] { typeof(string) });
        Assert.NotNull(indexer);

        object entry = indexer!.GetValue(entries, new object[] { token })!;
        Assert.NotNull(entry);

        var createdUtc = entry.GetType().GetProperty("CreatedUtc");
        Assert.NotNull(createdUtc);
        createdUtc!.SetValue(entry, DateTime.UtcNow - age);
    }
}
