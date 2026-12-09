using System;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Core.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Backend.API.Middleware;

public class VersionCheckMiddleware
{
    // 15B/S4: RFC 7807 body for the missing-header rejection; camelCase matches the API contract.
    private static readonly JsonSerializerOptions ProblemJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly RequestDelegate _next;

    public VersionCheckMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, IOptionsMonitor<SystemSettingsOptions> optionsMonitor)
    {
        var path = context.Request.Path.Value ?? string.Empty;

        // Exempt non-API requests, Swagger, OpenAPI, SignalR hubs, version-check, health,
        // the QR claim route and static files
        if (context.Request.Method == "OPTIONS" ||
            !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/health", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/api/health", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/system/version-check", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/api/pairing/claim", StringComparison.OrdinalIgnoreCase) ||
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
        // Lote 20: X-Client-Platform es falsificable por cualquier script; la única
        // señal confiable de navegador embebido es Sec-Fetch-Site, impuesta por el navegador.
        if (IsEmbeddedWebClient(context.Request))
        {
            await _next(context);
            return;
        }

        var settings = optionsMonitor.CurrentValue;
        var clientVersionHeader = context.Request.Headers["X-Client-Version"].ToString();
        
        if (string.IsNullOrWhiteSpace(clientVersionHeader))
        {
            // 15B/S4: no fallback to MinimumClientVersion; a non-embedded /api caller must
            // declare its version so the server can decide compatibility explicitly.
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            context.Response.ContentType = "application/problem+json";

            var problem = new ProblemDetails
            {
                Status = (int)HttpStatusCode.BadRequest,
                Title = "Header requerido",
                Detail = "El header X-Client-Version es obligatorio para esta ruta."
            };

            await context.Response.WriteAsync(JsonSerializer.Serialize(problem, ProblemJsonOptions));
            return;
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

    // 14B/S5 + Lote 20: cliente Web embebido = navegador servido por el propio backend.
    // Sec-Fetch-Site es una cabecera prohibida para scripts/fetch, así que no puede forjarse
    // desde otro origen; X-Client-Platform sí, por eso ya no concede la exención.
    private static bool IsEmbeddedWebClient(HttpRequest request)
    {
        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        return string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase);
    }
}
