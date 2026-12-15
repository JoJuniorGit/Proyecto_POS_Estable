using System;
using Backend.API.DTOs;
using Core.Common;
using Core.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Backend.API.Controllers;

[AllowAnonymous]
[ApiController]
[Route("api/system")]
public class VersionCheckController : ControllerBase
{
    private readonly IOptionsMonitor<SystemSettingsOptions> _systemSettingsMonitor;

    public VersionCheckController(IOptionsMonitor<SystemSettingsOptions> systemSettingsMonitor)
    {
        _systemSettingsMonitor = systemSettingsMonitor;
    }

    [HttpGet("version-check")]
    public IActionResult CheckVersion([
        FromHeader(Name = "X-Client-Platform")] string? clientPlatform,
        [FromHeader(Name = "X-Client-Version")] string? clientVersion)
    {
        var settings = _systemSettingsMonitor.CurrentValue;

        // 8.9-L9: sin el marcador de plataforma de un cliente conocido, no se divulga la
        // versión exacta del servidor a peticiones anónimas (respuesta genérica no vinculante).
        // Los clientes nuevos (Desktop/Web) siempre envían X-Client-Platform.
        if (string.IsNullOrWhiteSpace(clientPlatform))
        {
            return Ok(new VersionCheckResponseDto
            {
                ServerVersion = "*",
                MinimumClientVersion = "*",
                UpdateServerUrl = null,
                ClientVersionReceived = clientVersion ?? "0.0.0",
                IsClientCompatible = true
            });
        }

        string minimumClientVersion = settings.MinimumClientVersion ?? string.Empty;
        bool isCompatible = true;
        if (!string.IsNullOrWhiteSpace(clientVersion))
        {
            isCompatible = SemVer.TryParse(clientVersion.Trim(), out var clientVer, allowFourPartVersion: true)
                && SemVer.TryParse(minimumClientVersion.Trim(), out var minVer, allowFourPartVersion: true)
                && clientVer >= minVer;
        }

        // Round 5 #6: ocultar versión exacta del servidor, mínimo requerido y URL de actualización
        // a invocadores no autenticados manteniendo IsClientCompatible exacto para el lockout pre-login.
        bool isAuthenticated = User?.Identity?.IsAuthenticated == true;
        string resolvedServerVersion =
            string.IsNullOrWhiteSpace(settings.ServerVersion) ||
            string.Equals(settings.ServerVersion.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
                ? AppVersionHelper.CurrentVersion
                : settings.ServerVersion.Trim();

        return Ok(new VersionCheckResponseDto
        {
            ServerVersion = isAuthenticated ? resolvedServerVersion : "*",
            MinimumClientVersion = isAuthenticated ? minimumClientVersion : "*",
            UpdateServerUrl = isAuthenticated ? settings.UpdateServerUrl : null,
            ClientVersionReceived = clientVersion ?? "0.0.0",
            IsClientCompatible = isCompatible
        });
    }
}
