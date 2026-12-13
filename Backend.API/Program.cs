using Core.Diagnostics;
using Core.Logging;
using Backend.API.Services;
using Backend.API.Startup;
using DotNetEnv;
using Microsoft.AspNetCore.HttpOverrides;
using Npgsql;

// Setup global unhandled exception logger for crash.log
AppDomain.CurrentDomain.UnhandledException += (s, e) =>
{
    if (e.ExceptionObject is Exception ex)
    {
        AppLogger.LogCrash(ex, "AppDomain.UnhandledException");
    }
};

try
{
    // 8.142: modo de diagnóstico del instalador (--check-db); no levanta el host web.
    if (args.Any(a => string.Equals(a, "--check-db", StringComparison.OrdinalIgnoreCase)))
    {
        Environment.ExitCode = await Backend.API.Startup.DatabaseProbe.RunAsync();
        return;
    }

    AppLogger.LogStart("Backend API initialization starting...");
    StartupTimeline.Mark("Backend.Program.Start");

    var builder = WebApplication.CreateBuilder(args);

    // 8U-M2: archivo de secretos protegido (secrets.json con ACL restrictiva creado por el
    // instalador). Se carga con máxima precedencia (al final de la cadena) y ANTES de
    // LoadHttpsCertificate, evitando exponer credenciales por línea de comandos
    // (AppEnvironmentExtra de NSSM / administrador de tareas).
    try
    {
        var secretsPaths = new[]
        {
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "secrets.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "secrets.json")
        };
        var secretsPath = Array.Find(secretsPaths, File.Exists);
        if (secretsPath != null)
        {
            builder.Configuration.AddJsonFile(secretsPath, optional: false, reloadOnChange: false);
            AppLogger.LogStart("[8U-M2] Secretos cargados desde secrets.json (ACL restrictiva).");
        }
    }
    catch (Exception ex)
    {
        // CLEAN-03 (8.158): fail-fast — un secrets.json presente pero ilegible (ACL/JSON inválido)
        // deja al servidor desconfigurado en silencio; se vuelca la traza completa y se aborta el arranque.
        AppLogger.LogCrash(ex, "Backend.API.Program.SecretsBootstrap");
        throw;
    }

    // HTTPS (contexto seguro requerido por el escáner de cámara desde dispositivos de la red local).
    // Intenta cargar el certificado HTTPS autofirmado para escuchar también en el puerto 5001.
    // Si el certificado falta, el servidor continúa sirviendo solo HTTP sin romper el arranque.
    var httpsCert = Backend.API.Startup.BackendHelpers.LoadHttpsCertificate(builder.Configuration, builder.Environment);

    // Limpia la configuración de 'urls' para evitar la advertencia de Kestrel (Overriding address(es)) al definir ListenAnyIP.
    builder.Configuration["urls"] = null;

    // 8.7-L2: AllowedHosts restringido — sin "*". Se permite localhost, el nombre del equipo y las
    // IPs locales de la máquina (LAN POS), preservando entradas explícitas de configuración/env.
    var rawAllowedHosts = builder.Configuration["AllowedHosts"] ?? "localhost";
    var computedAllowedHosts = string.IsNullOrWhiteSpace(rawAllowedHosts) || rawAllowedHosts == "*"
        ? Backend.API.Startup.BackendHelpers.BuildLanAllowedHosts()
        : Backend.API.Startup.BackendHelpers.BuildLanAllowedHosts() + ";" + rawAllowedHosts;
    builder.Configuration["AllowedHosts"] = computedAllowedHosts;
    AppLogger.LogStart($"[AllowedHosts] Whitelist de hosts permitidos calculada ({computedAllowedHosts.Split(';', StringSplitOptions.RemoveEmptyEntries).Length} hosts).");

    int httpPort = int.TryParse(Environment.GetEnvironmentVariable("PORT") ?? Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORT"), out int p) ? p : 5000;
    bool reverseProxyEnabled = builder.Configuration.GetValue<bool>("ReverseProxy:Enabled");
    int reverseProxyPort = builder.Configuration.GetValue<int?>("ReverseProxy:HttpsPort") ?? 8443;
    int httpsPort = reverseProxyEnabled ? reverseProxyPort : httpPort + 1;

    if (reverseProxyEnabled)
    {
        // D: TLS termina en Caddy/Nginx. Kestrel queda solo en loopback y no publica
        // el puerto HTTPS directo; el proxy reenvía X-Forwarded-For/Proto.
        builder.Configuration["Ports:Https"] = reverseProxyPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    builder.WebHost.ConfigureKestrel(kestrel =>
    {
        if (reverseProxyEnabled)
        {
            kestrel.ListenLocalhost(httpPort);
            return;
        }

        kestrel.ListenAnyIP(httpPort);
        if (httpsCert != null)
        {
            kestrel.ListenAnyIP(httpsPort, listen => listen.UseHttps(httpsCert));
        }
    });

    builder.Services.AddSingleton(new Backend.API.Services.HttpsRuntimeInfo(
        reverseProxyEnabled || httpsCert != null,
        httpPort,
        httpsPort));

    // 15C/S6: huella del certificado TLS activo para el pinning por QR/emparejamiento.
    builder.Services.AddSingleton(new Backend.API.Services.TlsCertificateInfo(httpsCert));

    if (reverseProxyEnabled)
    {
        AppLogger.LogStart($"HTTPS delegado al reverse proxy en el puerto {reverseProxyPort}; Kestrel escucha solo en loopback:{httpPort}.");
    }
    else if (httpsCert != null)
    {
        AppLogger.LogStart("HTTPS habilitado en https://0.0.0.0:5001 (certificado autofirmado)");
    }
    else
    {
        // 8.9-M7: en Producción un arranque sin HTTPS es un fallo de seguridad, no una advertencia.
        if (builder.Environment.IsProduction())
        {
            AppLogger.LogCrash(
                new InvalidOperationException(
                    "[FATAL] HTTPS no disponible en Producción. No se puede iniciar el backend sin canal cifrado. Configure HTTPS_CERT_THUMBPRINT (Windows Store) o genere el pfx por sitio (scripts/create-https-cert.ps1) y provea su HTTPS_CERT_PASSWORD."),
                "Backend.API.Program.Startup.HttpsRequired");
            throw new InvalidOperationException(
                "[FATAL] HTTPS no disponible en Producción. El backend se niega a arrancar sin canal cifrado. Consulte el log.");
        }

        AppLogger.LogStart("[AVISO] Certificado HTTPS no encontrado; el servidor solo escuchará en http://0.0.0.0:5000. Ejecute scripts/create-https-cert.ps1 para habilitar HTTPS.");
    }

    // Enable Windows Service integration (allows sc.exe to manage service natively without Error 1053)
    builder.Host.UseWindowsService();

    // 8.29-B4: carga de .env SOLO en Desarrollo. En Producción/Stage no se recorre el
    // directorio base en busca de .env: evita que un .env residual de un publish/build
    // viejos (o una carpeta de trabajo) inyecte conexiones/secretos en producción.
    if (builder.Environment.IsDevelopment() && !ShouldSkipDotEnvLoad())
    {
        try
        {
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (dir != null)
            {
                var envCandidate = Path.Combine(dir.FullName, ".env");
                if (File.Exists(envCandidate))
                {
                    Env.Load(envCandidate);
                    break;
                }
                dir = dir.Parent;
            }
        }
        catch (Exception ex)
        {
            // 8B-B4 / CLEAN-03 (8.158): no dejar el catch vacío; el .env es opcional en Desarrollo
            // (appsettings ya cargó), así que se registra el aviso sin abortar el arranque.
            AppLogger.LogWarn($"No se pudo recorrer el directorio base en busca de configuracion: {ex.Message}", "Backend.API.Program.DotEnvBootstrap");
        }
    }

    // Prioritize Connection String from appsettings.json / appsettings.Production.json
    var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
    var dbPasswordEnv = Environment.GetEnvironmentVariable("DB_PASSWORD");

    if (!string.IsNullOrEmpty(connectionString))
    {
        var csb = new NpgsqlConnectionStringBuilder(connectionString);
        if (!string.IsNullOrEmpty(dbPasswordEnv))
        {
            csb.Password = dbPasswordEnv;
        }
        connectionString = csb.ToString();
        // Propagar la cadena resuelta (con DB_PASSWORD) a IConfiguration para servicios como DatabaseBackupService.
        builder.Configuration["ConnectionStrings:DefaultConnection"] = connectionString;
        AppLogger.LogStart($"DB Connection configured: Host={csb.Host};Port={csb.Port};Database={csb.Database};Username={csb.Username}");
    }

    // Registro de servicios del backend (DI, EF, JWT, CORS, rate limiting, etc.)
    builder.AddBackendServices(connectionString);

    // Lote 12 (S9): TTL configurado de idempotencia compartido por los flujos que persisten
    // IdempotentRequests dentro de la transacción de negocio.
    var idempotencyTtlHours = builder.Configuration.GetValue<double?>("Idempotency:TtlHours") ?? 24.0;
    builder.Services.AddSingleton(new Sales.Module.Services.IdempotencyTtl(
        TimeSpan.FromHours(idempotencyTtlHours > 0 ? idempotencyTtlHours : 24.0)));

    var deferDatabaseInitialization = builder.Configuration.GetValue<bool>("Startup:DeferDatabaseInitialization");
    if (deferDatabaseInitialization)
    {
        StartupReadiness.MarkNotReady();
    }

    var app = builder.Build();
    StartupTimeline.Mark("Backend.Build.Done");

    // Composici�n del pipeline HTTP
    app.ConfigureBackendPipeline(httpsCert, httpsPort, reverseProxyEnabled);
    StartupTimeline.Mark("Backend.Pipeline.Done");

    // Ensure Database Exists, Migrations and Seed Data (fail-fast: abort startup on any failure)
    StartupTimeline.Mark("Backend.DatabaseInit.Start");
    if (!deferDatabaseInitialization)
    {
        if (!await Backend.API.Startup.DatabaseInitializer.InitializeAsync(app, connectionString, app.Environment))
        {
            return; // NO seguir arrancando: evita servir peticiones con estado inconsistente
        }

        StartupReadiness.MarkReady();
        StartupTimeline.Mark("Backend.DatabaseInit.Done");
        app.Lifetime.ApplicationStarted.Register(() => StartupTimeline.Mark("Backend.Kestrel.Ready"));
        AppLogger.LogStart("Backend API started successfully listening on configured ports.");
        app.Run();
        return;
    }

    // Arranque diferido (Producción): Kestrel abre ya; health/version-check responden y el
    // resto recibe 503 hasta que las migraciones, convergencia y seeds terminen.
    app.Lifetime.ApplicationStarted.Register(() => StartupTimeline.Mark("Backend.Kestrel.Ready"));
    await app.StartAsync();
    StartupTimeline.Mark("Backend.Kestrel.Started");
    AppLogger.LogStart("Kestrel escuchando; inicialización de base de datos en curso.");

    try
    {
        if (!await Backend.API.Startup.DatabaseInitializer.InitializeAsync(app, connectionString, app.Environment))
        {
            StartupReadiness.MarkFailed(new InvalidOperationException("La inicialización de base de datos falló."));
            await app.StopAsync();
            return;
        }

        StartupReadiness.MarkReady();
        StartupTimeline.Mark("Backend.DatabaseInit.Done");
        AppLogger.LogStart("Backend API started successfully listening on configured ports.");
        await app.WaitForShutdownAsync();
    }
    catch
    {
        StartupReadiness.MarkFailed(new InvalidOperationException("La inicialización de base de datos falló."));
        await app.StopAsync();
        throw;
    }
}
catch (Exception fatalEx)
{
    AppLogger.LogCrash(fatalEx, "Backend.API.Program.FatalStartup");
    throw;
}

// 8.6-B6: expone Program para WebApplicationFactory<Program> (clase pública requerida por el
// integrador de hosting de pruebas sin reescribir el entrypoint de producción).
public partial class Program
{
    // S4 (#13): skip the Development .env walk when a connection string already comes from the
    // process environment (E2E fixtures set ConnectionStrings__DefaultConnection); a stray .env
    // found walking up the base directory must not override it. Interactive runs keep Env.Load.
    internal static bool ShouldSkipDotEnvLoad()
        => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection"))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEST_POSTGRES_CONNECTION"));
}
