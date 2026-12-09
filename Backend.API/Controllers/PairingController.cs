using System.Net;
using Backend.API.DTOs;
using Backend.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Backend.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class PairingController : ControllerBase
{
    private readonly INetworkDiscoveryService _networkDiscoveryService;
    private readonly Microsoft.Extensions.Configuration.IConfiguration _configuration;
    private readonly HttpsRuntimeInfo _httpsRuntimeInfo;
    private readonly TlsCertificateInfo? _tlsCertificateInfo;
    private readonly ISecurityStampValidator? _stampValidator;

    public PairingController(
        INetworkDiscoveryService networkDiscoveryService,
        Microsoft.Extensions.Configuration.IConfiguration configuration,
        HttpsRuntimeInfo httpsRuntimeInfo,
        ISecurityStampValidator? stampValidator = null,
        TlsCertificateInfo? tlsCertificateInfo = null)
    {
        _networkDiscoveryService = networkDiscoveryService;
        _configuration = configuration;
        _httpsRuntimeInfo = httpsRuntimeInfo;
        _stampValidator = stampValidator;
        _tlsCertificateInfo = tlsCertificateInfo;
    }

    /// <summary>
    /// Devuelve información de emparejamiento de red local (IPs físicas, puertos, URLs y QR payload).
    /// Por seguridad, este endpoint solo es accesible desde peticiones locales (localhost) o usuarios autenticados.
    /// </summary>
    [HttpGet("info")]
    [AllowAnonymous]
    public async System.Threading.Tasks.Task<IActionResult> GetPairingInfo()
    {
        // 1. Verificar si la petición es local (Loopback / Localhost)
        // Preferir HttpContext.Connection.LocalIpAddress si se usa X-Forwarded-For para evitar spoofing.
        var remoteIp = HttpContext.Connection.RemoteIpAddress;
        
        bool isLocal = remoteIp != null && (
                       IPAddress.IsLoopback(remoteIp) 
                       || (remoteIp.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(remoteIp.MapToIPv4()))
                       || remoteIp.ToString() == "127.0.0.1" 
                       || remoteIp.ToString() == "::1");

        // Si hay cabeceras de proxy, revocamos isLocal incondicionalmente (aun si LocalIpAddress
        // es loopback), impidiendo bypass de autenticación detrás de reverse proxy.
        if (isLocal && (Request.Headers.ContainsKey("X-Forwarded-For") || Request.Headers.ContainsKey("X-Forwarded-Host")))
        {
            isLocal = false;
        }

        // 2. Si no es local, verificar que el usuario esté autenticado con rol elevado (Admin/Manager).
        if (!isLocal && !(User.Identity?.IsAuthenticated ?? false))
        {
            return this.ApiForbidden("El acceso a la información de emparejamiento está restringido a la máquina local o usuarios autenticados.");
        }

        if (!isLocal)
        {
            if (string.Equals(User.FindFirst("must_change_password")?.Value, "true", System.StringComparison.OrdinalIgnoreCase))
            {
                return this.ApiUnauthorized("Debe cambiar su contraseña antes de continuar.");
            }

            var validator = _stampValidator
                ?? HttpContext?.RequestServices?.GetService(typeof(ISecurityStampValidator)) as ISecurityStampValidator;
            var stampClaim = User.FindFirst("security_stamp")?.Value;
            if (validator != null && !string.IsNullOrEmpty(stampClaim))
            {
                var idClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                           ?? User.FindFirst("sub")?.Value;
                if (!int.TryParse(idClaim, out int uid)
                    || !await validator.ValidateStampAsync(uid, stampClaim, forceImmediateCheck: true))
                {
                    return this.ApiUnauthorized("Sesión inválida o revocada.");
                }
            }

            if (!User.IsInRole("Admin") && !User.IsInRole("Manager"))
            {
                return this.ApiForbidden("El acceso a la información de emparejamiento requiere rol de Administrador o Supervisor.");
            }
        }

        if (!isLocal && !_httpsRuntimeInfo.Enabled && !Request.IsHttps)
        {
            return StatusCode(
                (int)HttpStatusCode.ServiceUnavailable,
                new ProblemDetails
                {
                    Status = (int)HttpStatusCode.ServiceUnavailable,
                    Title = "HTTPS requerido",
                    Detail = "El emparejamiento remoto está deshabilitado hasta que HTTPS esté configurado."
                });
        }

        bool isHttps = _httpsRuntimeInfo.Enabled || Request.IsHttps;

        int httpPort = _httpsRuntimeInfo.HttpPort;
        int httpsPort = _httpsRuntimeInfo.HttpsPort;
        if (_configuration != null) 
        {
            if (int.TryParse(_configuration["Ports:Http"], out int configHttp)) httpPort = configHttp;
            if (int.TryParse(_configuration["Ports:Https"], out int configHttps)) httpsPort = configHttps;
        }

        // 15C/S6: cuando el servicio soporta la huella TLS, se incluye en info y en el QR.
        // Los mocks/implementaciones que solo conocen la interfaz base siguen funcionando igual.
        var certThumbprint = _tlsCertificateInfo?.Sha256Thumbprint;
        var info = _networkDiscoveryService is ICertificateAwareNetworkDiscoveryService certificateAware
            ? certificateAware.GetPairingInfo(httpPort, httpsPort, isHttps, certThumbprint)
            : _networkDiscoveryService.GetPairingInfo(httpPort, httpsPort, isHttps);

        return Ok(info);
    }

    /// <summary>
    /// Reclama el secreto efímero de emparejamiento incorporado en el QR (single-use).
    /// Solo es válido desde red local/loopback y mientras no haya sido consumido ni haya expirado.
    /// </summary>
    [HttpPost("claim")]
    [AllowAnonymous]
    public IActionResult ClaimPairingToken([FromBody] ClaimPairingRequest? request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Token))
        {
            return this.ApiBadRequest("Falta el token de emparejamiento.");
        }

        // Defense in depth: el reclamo solo se admite desde hosts locales o IPs privadas de la LAN.
        var remoteIp = HttpContext.Connection.RemoteIpAddress;
        if (remoteIp == null || !Core.Helpers.PrivateNetworkAddress.IsPrivateOrLoopback(remoteIp))
        {
            return this.ApiForbidden("El emparejamiento solo se admite desde la red local del establecimiento.");
        }

        bool isLoopback = IPAddress.IsLoopback(remoteIp)
            || (remoteIp.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(remoteIp.MapToIPv4()));
        if (!isLoopback && !_httpsRuntimeInfo.Enabled && !Request.IsHttps)
        {
            return StatusCode(
                (int)HttpStatusCode.ServiceUnavailable,
                new ProblemDetails
                {
                    Status = (int)HttpStatusCode.ServiceUnavailable,
                    Title = "HTTPS requerido",
                    Detail = "El reclamo remoto de emparejamiento está deshabilitado hasta que HTTPS esté configurado."
                });
        }

        if (!_networkDiscoveryService.TryClaimPairingToken(request.Token))
        {
            return this.ApiBadRequest("Token de emparejamiento inválido, expirado o ya utilizado.");
        }

        return Ok(new { status = "ok", paired = true });
    }
}
