using System;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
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
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var discovery = new NetworkDiscoveryService(clock);
        string token = ReadPairingToken(discovery);
        clock.Advance(TimeSpan.FromMinutes(11));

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
    public void ClaimPairingToken_LinkLocalRemoteAddress_PassesPrivateNetworkGate()
    {
        var discovery = new NetworkDiscoveryService();
        string token = ReadPairingToken(discovery);

        var result = CreateController(discovery, IPAddress.Parse("169.254.10.20"))
            .ClaimPairingToken(new ClaimPairingRequest { Token = token });

        // 15B/S5: 169.254/16 cuenta como LAN; el rechazo restante es por HTTPS, no por red.
        var unavailable = Assert.IsType<ObjectResult>(result);
        Assert.Equal((int)HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
    }

    [Fact]
    public void ClaimPairingToken_BlankToken_Returns400()
    {
        var discovery = new NetworkDiscoveryService();

        var result = CreateController(discovery, IPAddress.Loopback)
            .ClaimPairingToken(new ClaimPairingRequest { Token = "   " });

        AssertRejected(result);
    }

    [Fact]
    public async Task GetPairingInfo_WithTlsCertificate_ExposesNormalizedThumbprintInPayloadAndQr()
    {
        using var certificate = CreateCertificate();
        var expectedThumbprint = Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));
        var tlsCertificateInfo = new TlsCertificateInfo(certificate);
        var discovery = new NetworkDiscoveryService();

        var controller = CreateController(
            discovery,
            IPAddress.Loopback,
            httpsRuntimeInfo: new HttpsRuntimeInfo(Enabled: true, HttpPort: 5000, HttpsPort: 5001),
            tlsCertificateInfo: tlsCertificateInfo);

        var ok = Assert.IsType<OkObjectResult>(await controller.GetPairingInfo());
        var info = Assert.IsType<ServerPairingInfo>(ok.Value);

        Assert.NotNull(info.CertThumbprint);
        Assert.Equal(64, info.CertThumbprint!.Length);
        Assert.Matches("^[0-9A-F]{64}$", info.CertThumbprint);
        Assert.Equal(expectedThumbprint, info.CertThumbprint);
        Assert.Contains($"&thumbprint={expectedThumbprint}", info.QrPayload, StringComparison.Ordinal);

        // Lote 20: la expiración se toma del certificado realmente cargado y se normaliza a UTC.
        Assert.Equal(certificate.NotAfter.ToUniversalTime(), tlsCertificateInfo.NotAfterUtc);
        Assert.Equal(DateTimeKind.Utc, tlsCertificateInfo.NotAfterUtc!.Value.Kind);
    }

    [Fact]
    public async Task GetPairingInfo_ParallelCalls_AllReceiveTheSameSingleLivePairingToken()
    {
        // Audit Round 4 (#5): concurrent check-or-create of the pairing token is serialized,
        // so every parallel caller observes the exact same single live token.
        var discovery = new NetworkDiscoveryService();
        using var barrier = new System.Threading.Barrier(participantCount: 16);

        var tokens = System.Linq.Enumerable.Range(0, 16)
            .Select(_ => System.Threading.Tasks.Task.Run(() =>
            {
                barrier.SignalAndWait();
                return ReadPairingToken(discovery);
            }))
            .ToArray();

        string[] results = await System.Threading.Tasks.Task.WhenAll(tokens);

        Assert.All(results, token => Assert.Equal(results[0], token));
        Assert.False(string.IsNullOrWhiteSpace(results[0]));
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=pairing-test", ecdsa, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static PairingController CreateController(
        NetworkDiscoveryService discovery,
        IPAddress remoteIp,
        HttpsRuntimeInfo? httpsRuntimeInfo = null,
        TlsCertificateInfo? tlsCertificateInfo = null)
    {
        var controller = new PairingController(
            discovery,
            new ConfigurationBuilder().Build(),
            httpsRuntimeInfo ?? new HttpsRuntimeInfo(Enabled: false, HttpPort: 5000, HttpsPort: 5001),
            stampValidator: null,
            tlsCertificateInfo: tlsCertificateInfo);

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

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
