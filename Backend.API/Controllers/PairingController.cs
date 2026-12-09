using System.Net;
using Backend.API.DTOs;
using Backend.API.Services;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Backend.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class PairingController : ControllerBase
{
    private readonly INetworkDiscoveryService _networkDiscoveryService;
    private readonly Microsoft.Extensions.Configuration.IConfiguration _configuration;
    private readonly HttpsRuntimeInfo _httpsRuntimeInfo;
    private readonly ISecurityStampValidator? _stampValidator;
    private readonly IAuthService? _authService;
    private readonly InventoryDbContext? _context;

    public PairingController(
        INetworkDiscoveryService networkDiscoveryService,
        Microsoft.Extensions.Configuration.IConfiguration configuration,
        HttpsRuntimeInfo httpsRuntimeInfo,
        ISecurityStampValidator? stampValidator = null,
        IAuthService? authService = null,
        InventoryDbContext? context = null)
    {
        _networkDiscoveryService = networkDiscoveryService;
        _configuration = configuration;
        _httpsRuntimeInfo = httpsRuntimeInfo;
        _stampValidator = stampValidator;
        _authService = authService;
        _context = context;
    }

    /// <summary>
    /// Devuelve información de emparejamiento de red local (IPs físicas, puertos, URLs y QR payload).
    /// Por seguridad, este endpoint solo es accesible desde peticiones locales (localhost) o usuarios autenticados.
    /// </summary>
    [HttpGet("info")]
    [AllowAnonymous]
    [EnableRateLimiting("PairingInfoRateLimit")]
    [ProducesResponseType(typeof(ServerPairingInfo), StatusCodes.Status200OK)]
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

        // Si hay cabeceras de proxy, usamos LocalIpAddress o Request.Host como validación adicional si es necesario, 
        // pero principalmente revocamos isLocal si detectamos spoofing.
        if (isLocal && (Request.Headers.ContainsKey("X-Forwarded-For") || Request.Headers.ContainsKey("X-Forwarded-Host")))
        {
            // Validar de forma más estricta con LocalIpAddress
            var localIp = HttpContext.Connection.LocalIpAddress;
            if (localIp == null || (!IPAddress.IsLoopback(localIp) && localIp.ToString() != "127.0.0.1" && localIp.ToString() != "::1"))
            {
                isLocal = false;
            }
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

        var info = _networkDiscoveryService.GetPairingInfo(httpPort: httpPort, httpsPort: httpsPort, isHttpsEnabled: isHttps);
        return Ok(info);
    }

    /// <summary>
    /// Reclama el secreto efímero de emparejamiento (token del QR o código corto). El código
    /// autoriza únicamente el alta del dispositivo: el rol proviene de las credenciales del
    /// usuario, que se validan en este mismo request. Requiere TLS fuera de loopback.
    /// </summary>
    [HttpPost("claim")]
    [AllowAnonymous]
    [EnableRateLimiting("PairingClaimRateLimit")]
    [ProducesResponseType(typeof(PairingClaimResponse), StatusCodes.Status200OK)]
    public async System.Threading.Tasks.Task<IActionResult> ClaimPairingToken(
        [FromBody] ClaimPairingRequest? request,
        CancellationToken cancellationToken = default)
    {
        if (request == null || (string.IsNullOrWhiteSpace(request.Token) && string.IsNullOrWhiteSpace(request.Code)))
        {
            return this.ApiBadRequest("Falta el token o el código de emparejamiento.");
        }

        var secret = !string.IsNullOrWhiteSpace(request.Token) ? request.Token : request.Code;
        var remoteIp = HttpContext.Connection.RemoteIpAddress;
        var isLoopback = IsLoopback(remoteIp);

        // Defense in depth: fuera de loopback el secreto solo viaja por TLS, sin importar si la
        // IP es privada o pública (handoff 05: el vínculo por internet usa el mismo camino).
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

        var deviceName = request.DeviceName?.Trim();
        var platform = string.IsNullOrWhiteSpace(request.Platform) ? "Unknown" : request.Platform.Trim();
        var fingerprint = request.Fingerprint?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(deviceName) || deviceName.Length > 150)
        {
            return this.ApiBadRequest("deviceName es obligatorio y no puede exceder 150 caracteres.");
        }

        if (platform.Length > 32)
        {
            return this.ApiBadRequest("platform no puede exceder 32 caracteres.");
        }

        if (fingerprint.Length > 128)
        {
            return this.ApiBadRequest("fingerprint no puede exceder 128 caracteres.");
        }

        var status = _networkDiscoveryService.InspectPairingSecret(secret);
        if (status == PairingSecretStatus.Locked)
        {
            AuditRejected(remoteIp, "locked");
            return ApiTooManyRequests("El código de emparejamiento está bloqueado por intentos fallidos.");
        }

        if (status != PairingSecretStatus.Ready)
        {
            AuditRejected(remoteIp, status == PairingSecretStatus.Exhausted ? "exhausted" : "invalid-secret");
            return this.ApiBadRequest("Token de emparejamiento inválido, expirado o ya utilizado.");
        }

        if (string.IsNullOrWhiteSpace(request.Cedula) || string.IsNullOrWhiteSpace(request.Password))
        {
            return this.ApiBadRequest("Usuario y contraseña son obligatorios para vincular el dispositivo.");
        }

        if (_authService is null || _context is null)
        {
            return this.ApiProblem("El alta de dispositivos no está disponible en este despliegue.", StatusCodes.Status503ServiceUnavailable, "No disponible");
        }

        var authResult = await _authService.AuthenticateAsync(request.Cedula.Trim(), request.Password, cancellationToken);
        if (authResult.Outcome == AuthenticationOutcome.PasswordChangeRequired)
        {
            AuditRejected(remoteIp, "password-change-required");
            return this.ApiPasswordChangeRequired("Debe cambiar su contraseña antes de vincular el dispositivo.");
        }

        if (authResult.Outcome != AuthenticationOutcome.Success || authResult.User is null)
        {
            var locked = _networkDiscoveryService.RegisterFailedPairingAttempt(secret);
            AuditRejected(remoteIp, locked ? "invalid-credentials-locked" : "invalid-credentials");
            return locked
                ? ApiTooManyRequests("Demasiados intentos fallidos; el código de emparejamiento quedó bloqueado.")
                : this.ApiUnauthorized("Credenciales inválidas.");
        }

        if (!_networkDiscoveryService.TryClaimPairingSecret(secret))
        {
            AuditRejected(remoteIp, "consume-race");
            return this.ApiBadRequest("Token de emparejamiento inválido, expirado o ya utilizado.");
        }

        var device = new SyncDevice
        {
            Name = deviceName,
            Platform = platform,
            Fingerprint = fingerprint,
            UserId = authResult.User.Id,
            Status = SyncDeviceStatus.Active,
            CreatedAtUtc = DateTime.UtcNow,
            LastSeenAtUtc = DateTime.UtcNow
        };

        _context.SyncDevices.Add(device);
        await _context.SaveChangesAsync(cancellationToken);

        Core.Logging.AppLogger.LogSecurityAudit(
            $"[PAIRING_CLAIM_SUCCESS] deviceId={device.Id} userId={device.UserId} platform={device.Platform} ip={remoteIp}.");

        return Ok(new PairingClaimResponse
        {
            DeviceId = device.Id,
            Device = new SyncDeviceDto
            {
                Id = device.Id,
                Name = device.Name,
                Platform = device.Platform,
                Fingerprint = device.Fingerprint,
                Status = device.Status.ToString(),
                UserId = device.UserId,
                CreatedAtUtc = device.CreatedAtUtc,
                LastSeenAtUtc = device.LastSeenAtUtc
            }
        });
    }

    private void AuditRejected(IPAddress? remoteIp, string reason)
        => Core.Logging.AppLogger.LogSecurityAudit($"[PAIRING_CLAIM_REJECTED] ip={remoteIp} reason={reason}.");

    private ObjectResult ApiTooManyRequests(string message)
        => this.ApiProblem(message, StatusCodes.Status429TooManyRequests, "Too Many Requests");

    private static bool IsLoopback(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address);
    }
}
