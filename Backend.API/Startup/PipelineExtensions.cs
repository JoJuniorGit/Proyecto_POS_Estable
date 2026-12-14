using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Backend.API.Hubs;

namespace Backend.API.Startup;

/// <summary>
/// Configura el pipeline de middleware HTTP del backend. Se extrajo del monolito Program.cs
/// (hallazgo B11) para mantener el punto de entrada legible y separar la configuración de
/// servicios de la composición del pipeline de peticiones.
/// </summary>
public static class PipelineExtensions
{
    public static WebApplication ConfigureBackendPipeline(
        this WebApplication app,
        System.Security.Cryptography.X509Certificates.X509Certificate2? httpsCert,
        int httpsPort,
        bool behindReverseProxy = false)
    {
        // 8.7-L2: validación del encabezado Host contra la whitelist calculada (AllowedHosts).
        // Debe ejecutarse antes del manejo de encabezados reenviados para no confiar en Host externos.
        app.UseHostFiltering();

        // Normalizar encabezados reenviados (X-Forwarded-For / X-Forwarded-Proto) al inicio del pipeline
        app.UseForwardedHeaders();

        app.UseMiddleware<Backend.API.Middleware.RequestMetricsMiddleware>();

        // Global Unhandled Exception & DB Resilience Middleware
        app.UseMiddleware<Backend.API.Middleware.GlobalExceptionHandlerMiddleware>();

        // Security Headers (M-07)
        app.UseMiddleware<Backend.API.Middleware.SecurityHeadersMiddleware>();

        // Arranque diferido: Kestrel escucha antes de que la base esté lista.
        app.UseMiddleware<Backend.API.Middleware.StartupReadinessMiddleware>();

        // H-02: con certificado activo, toda conexión remota HTTP (Web y Desktop) recibe 307 a
        // HTTPS, que preserva método/body. HTTP queda permitido solo en loopback para desarrollo
        // y automatización local. Detrás de proxy, UseForwardedHeaders ya fijó el esquema real.
        if (httpsCert != null || behindReverseProxy)
        {
            if (!app.Environment.IsDevelopment())
            {
                app.UseHsts();
            }

            app.Use(async (context, next) =>
            {
                if (HttpsRedirectPolicy.ShouldRedirect(context))
                {
                    var target = HttpsRedirectPolicy.BuildTarget(context, httpsPort);
                    context.Response.StatusCode = Microsoft.AspNetCore.Http.StatusCodes.Status307TemporaryRedirect;
                    context.Response.Headers.Location = target.ToString();
                    return;
                }
                await next();
            });
        }

        // HTTP Response Compression (Brotli/Gzip)
        app.UseResponseCompression();

        // Serve static files for integrated React Frontend build (wwwroot)
        app.UseDefaultFiles();
        app.UseStaticFiles();

        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
            app.UseSwaggerUI(options =>
            {
                options.SwaggerEndpoint("/openapi/v1.json", "Administrador API v1");
            });
        }

        app.UseCors();

        // Version Compatibility Handshake Middleware
        app.UseMiddleware<Backend.API.Middleware.VersionCheckMiddleware>();

        // Security Audit Middleware for 401 & 403 events
        app.UseMiddleware<Backend.API.Middleware.SecurityAuditMiddleware>();

        app.UseAuthentication();
        // Run after authentication so verified callers partition by user:{id} before DB-backed stamp checks.
        app.UseRateLimiter();
        app.UseMiddleware<Backend.API.Middleware.SecurityStampValidationMiddleware>();
        app.UseAuthorization();
        app.UseMiddleware<Backend.API.Middleware.MustChangePasswordMiddleware>();

        // LOTE 22B (S4): el límite general (200 rpm) es el default para los endpoints sin política
        // propia. Se agrega como convención solo cuando el endpoint no declara ya
        // [EnableRateLimiting] ni [DisableRateLimiting]; antes RequireRateLimiting se añadía
        // después y reemplazaba la política AuthRateLimit de AuthController (configurable, default 60/min).
        app.MapControllers().Add(endpointBuilder =>
        {
            bool hasExplicitRateLimit =
                endpointBuilder.Metadata.OfType<Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute>().Any()
                || endpointBuilder.Metadata.OfType<Microsoft.AspNetCore.RateLimiting.DisableRateLimitingAttribute>().Any();
            if (!hasExplicitRateLimit)
            {
                endpointBuilder.Metadata.Add(new Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute("GeneralApiRateLimit"));
            }
        });
        app.MapHub<ExchangeRateHub>("/hubs/exchange-rate").RequireAuthorization();
        app.MapHub<AuthorizationHub>("/hubs/authorization").RequireAuthorization();

        // Fallback SPA routing with strict API 404 segregation (H-API-16)
        app.MapFallback(async context =>
        {
            if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/hubs"))
            {
                context.Response.StatusCode = Microsoft.AspNetCore.Http.StatusCodes.Status404NotFound;
                context.Response.ContentType = "application/problem+json";
                await context.Response.WriteAsJsonAsync(new Microsoft.AspNetCore.Mvc.ProblemDetails
                {
                    Status = Microsoft.AspNetCore.Http.StatusCodes.Status404NotFound,
                    Title = "Not Found",
                    Detail = $"Ruta de API no encontrada: {context.Request.Path}"
                });
                return;
            }

            var webRoot = app.Environment.WebRootPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "wwwroot");
            var indexPath = System.IO.Path.Combine(webRoot, "index.html");
            if (System.IO.File.Exists(indexPath))
            {
                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.SendFileAsync(indexPath);
            }
            else
            {
                context.Response.StatusCode = Microsoft.AspNetCore.Http.StatusCodes.Status404NotFound;
            }
        });

        return app;
    }
}
