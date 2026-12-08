using System;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Core.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Backend.API.Middleware;

public class VersionCheckMiddleware
{
    private readonly RequestDelegate _next;

    public VersionCheckMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, IOptionsMonitor<SystemSettingsOptions> optionsMonitor)
    {
        var path = context.Request.Path.Value ?? string.Empty;

        // Exempt non-API requests, Swagger, OpenAPI, SignalR hubs, version-check, health, and static files
        if (context.Request.Method == "OPTIONS" ||
            !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/health", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/api/health", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/system/version-check", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/openapi", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        // 14B/S5: el cliente Web embebido se despliega junto al servidor; un bundle
        // cacheado con una versión anterior no debe quedar bloqueado con 426.
        // Solo se omite la puerta de versión: autenticación y autorización no cambian.
        if (IsEmbeddedWebClient(context.Request))
        {
            await _next(context);
            return;
        }

        var settings = optionsMonitor.CurrentValue;
        var clientVersionHeader = context.Request.Headers["X-Client-Version"].ToString();
        
        if (string.IsNullOrWhiteSpace(clientVersionHeader))
        {
            if (!path.StartsWith("/api/pairing", StringComparison.OrdinalIgnoreCase) && 
                !path.StartsWith("/api/auth", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(JsonSerializer.Serialize(new { message = "El header X-Client-Version es obligatorio para esta ruta." }));
                return;
            }
            clientVersionHeader = settings.MinimumClientVersion;
        }

        bool isVersionOk = false;
        if (!string.IsNullOrWhiteSpace(clientVersionHeader) &&
            Version.TryParse(clientVersionHeader, out var clientVer) &&
            Version.TryParse(settings.MinimumClientVersion, out var minVer))
        {
            if (clientVer >= minVer)
            {
                isVersionOk = true;
            }
        }

        if (!isVersionOk)
        {
            context.Response.StatusCode = (int)HttpStatusCode.UpgradeRequired; // HTTP 426
            context.Response.ContentType = "application/json";

            var responsePayload = new
            {
                error = "ClientVersionObsolete",
                message = $"Su versión de cliente ({clientVersionHeader}) es obsoleta. Se requiere la versión {settings.MinimumClientVersion} o superior.",
                minimumClientVersion = settings.MinimumClientVersion,
                clientVersionReceived = string.IsNullOrWhiteSpace(clientVersionHeader) ? "0.0.0" : clientVersionHeader,
                updateServerUrl = settings.UpdateServerUrl
            };

            await context.Response.WriteAsync(JsonSerializer.Serialize(responsePayload));
            return;
        }

        await _next(context);
    }

    // 14B/S5: cliente Web embebido = plataforma declarada Web o navegador same-origin
    // servido por el propio backend. Un Desktop antiguo no envía ninguna de las dos señales.
    private static bool IsEmbeddedWebClient(HttpRequest request)
    {
        var platform = request.Headers["X-Client-Platform"].ToString();
        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        return string.Equals(platform, "Web", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase);
    }
}
