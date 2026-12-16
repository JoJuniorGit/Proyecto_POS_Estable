using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace CommandCenter.Wpf.E2ETests.Fixtures;

/// <summary>
/// Harness E2E full-stack headless (sin UI de escritorio): levanta <c>Backend.API</c> real contra
/// una base PostgreSQL aislada (<c>pos_e2e_&lt;run&gt;</c>) en un puerto libre, espera <c>/health</c>
/// Healthy y prepara el estado por la API real (rota la clave forzada del admin sembrado, fija la
/// tasa y crea un producto de prueba). Las subclases (p. ej. <c>FullStackFixture</c>) pueden
/// acoplar el cliente WPF mediante los hooks protegidos del ciclo de vida. El teardown es idempotente:
/// mata el proceso del backend y dropea la base aislada.
/// </summary>
public class FullStackBackendFixture : IDisposable
{
    /// <summary>Usuario/contraseña semilla que <c>DatabaseInitializer</c> siembra con MustChangePassword=true.</summary>
    public const string SeedUsername = "admin";
    public const string SeedPassword = "E2eSeed!2026";

    /// <summary>Clave rotada por el bootstrap (pasa la política de contraseñas) y usada por la UI real.</summary>
    public const string RotatedPassword = "E2eRotated!2026";

    public const decimal BootstrapExchangeRate = 50.00m;

    /// <summary>
    /// 8.212-WU6: the method-aware cash advance requires an explicit transfer commission in
    /// SystemSettings. The isolated E2E database is created from scratch, so the harness seeds
    /// the same 7% default used by the production settings before exercising the flow.
    /// </summary>
    public const decimal BootstrapTransferCommissionPct = 7m;

    protected const string BackendHost = "127.0.0.1";
    private const int HealthTimeoutSeconds = 90;
    private const int BackendOutputTailChars = 8000;

    private readonly string? _baseConnectionString;
    private readonly string _backendBaseAddress;
    private readonly string _derivedConnectionString = string.Empty;
    private readonly StringBuilder _backendOutput = new();
    private readonly object _backendOutputLock = new();
    private readonly List<string> _teardownErrors = new();

    private Process? _backendProcess;
    private string? _backendExecutablePath;
    private bool _databaseCreated;
    private bool _initialized;
    private bool _teardownCompleted;

    public FullStackBackendFixture()
    {
        _baseConnectionString = Environment.GetEnvironmentVariable(FullStackGating.ConnectionStringEnvironmentVariable);

        IsAvailable = FullStackGating.Evaluate(
            _baseConnectionString,
            Environment.GetEnvironmentVariable(FullStackGating.GitHubActionsEnvironmentVariable)) == FullStackGatingDecision.Proceed;

        BackendPort = FindFreePort();
        _backendBaseAddress = $"http://{BackendHost}:{BackendPort}/";

        if (IsAvailable)
        {
            DatabaseName = BuildDatabaseName();
            _derivedConnectionString = BuildDerivedConnectionString(_baseConnectionString!, DatabaseName);
        }
    }

    public bool IsAvailable { get; }

    public int BackendPort { get; }

    public string? DatabaseName { get; }

    /// <summary>Conexión a la base AISLADA del test (solo válida después de InitializeAsync).</summary>
    public string DatabaseConnectionString => string.IsNullOrWhiteSpace(_derivedConnectionString)
        ? throw new InvalidOperationException("La base aislada del harness no está inicializada.")
        : _derivedConnectionString;

    public string BackendBaseAddress => _backendBaseAddress;

    /// <summary>Credenciales efectivas para la API/UI real: usuario semilla con la clave ya rotada.</summary>
    public string AdminUsername => SeedUsername;

    public string AdminPassword => RotatedPassword;

    public E2eBootstrapState? Bootstrap { get; private set; }

    /// <summary>
    /// Token real del admin sembrado (rotado por el bootstrap). Lo consumen tests sin UI que
    /// necesitan la API autenticada (p. ej. el E2E de WebSockets, 8.151-W5).
    /// </summary>
    public string? AdminToken { get; private set; }

    public IReadOnlyList<string> TeardownErrors => _teardownErrors;

    protected string? BackendExecutablePath => _backendExecutablePath;

    public static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || _initialized)
        {
            return;
        }

        _initialized = true;

        try
        {
            await OnBeforeStartAsync(cancellationToken);
            await CreateDatabaseAsync(cancellationToken);
            StartBackend();
            await WaitForBackendHealthyAsync(cancellationToken);
            await VerifyIsolatedDatabaseInitializedAsync(cancellationToken);
            await EnsureCashAdvanceCommissionAsync(cancellationToken);
            Bootstrap = await BootstrapStateAsync(cancellationToken);
            await OnAfterBootstrapAsync(cancellationToken);
        }
        catch
        {
            await TeardownAsync();
            throw;
        }
    }

    public async Task TeardownAsync()
    {
        if (_teardownCompleted)
        {
            return;
        }

        _teardownCompleted = true;

        await OnBeforeTeardownBackendAsync();
        StopBackend();
        await DropDatabaseAsync();
        await OnAfterTeardownBackendAsync();
    }

    public void Dispose()
    {
        try
        {
            TeardownAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _teardownErrors.Add($"dispose: {ex.Message}");
        }
    }

    public async Task<bool> DatabaseExistsAsync()
    {
        if (string.IsNullOrWhiteSpace(_baseConnectionString) || string.IsNullOrWhiteSpace(DatabaseName))
        {
            return false;
        }

        await using var connection = new NpgsqlConnection(BuildMaintenanceConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM pg_database WHERE datname = @db";
        command.Parameters.AddWithValue("db", DatabaseName);
        return await command.ExecuteScalarAsync() != null;
    }

    protected virtual Task OnBeforeStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected virtual Task OnAfterBootstrapAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected virtual Task OnBeforeTeardownBackendAsync() => Task.CompletedTask;

    protected virtual Task OnAfterTeardownBackendAsync() => Task.CompletedTask;

    protected void AddTeardownError(string error) => _teardownErrors.Add(error);

    protected static string FindBackendExecutable()
    {
        // Raíz por marcador: el harness también se ejecuta desde CommandCenter.Tests (WU1).
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "CommandCenter.slnx")))
        {
            root = root.Parent;
        }

        var baseDir = root?.FullName ?? AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, @"Backend.API\bin\Release\net10.0\Backend.API.exe"),
            Path.Combine(baseDir, @"Backend.API\bin\Debug\net10.0\Backend.API.exe")
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(
            "Backend.API.exe no encontrado. Compile la solución (Release) antes de correr el E2E full-stack. " +
            $"Rutas probadas: {string.Join(" | ", candidates)}");
    }

    private static string BuildDatabaseName()
    {
        return $"pos_e2e_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}".Substring(0, 40).ToLowerInvariant();
    }

    private static string BuildDerivedConnectionString(string baseConnectionString, string databaseName)
    {
        try
        {
            return new NpgsqlConnectionStringBuilder(baseConnectionString) { Database = databaseName }.ConnectionString;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"{FullStackGating.ConnectionStringEnvironmentVariable} no es una cadena Npgsql válida: {ex.Message}", ex);
        }
    }

    private string BuildMaintenanceConnectionString()
    {
        // Conexión a nivel servidor (base de mantenimiento estándar) para CREATE/DROP DATABASE.
        return new NpgsqlConnectionStringBuilder(_baseConnectionString!) { Database = "postgres" }.ConnectionString;
    }

    private async Task CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(BuildMaintenanceConnectionString());
        try
        {
            await connection.OpenAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"No se pudo conectar a PostgreSQL con {FullStackGating.ConnectionStringEnvironmentVariable} " +
                $"(Host={new NpgsqlConnectionStringBuilder(_baseConnectionString!).Host}). " +
                $"Verifique el servicio y las credenciales: {ex.Message}", ex);
        }

        await ExecuteNonQueryAsync(connection, $"DROP DATABASE IF EXISTS \"{DatabaseName}\" WITH (FORCE)", cancellationToken);
        await ExecuteNonQueryAsync(connection, $"CREATE DATABASE \"{DatabaseName}\"", cancellationToken);
        _databaseCreated = true;
    }

    private static async Task ExecuteNonQueryAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private void StartBackend()
    {
        var executablePath = FindBackendExecutable();
        _backendExecutablePath = executablePath;
        var startInfo = new ProcessStartInfo(executablePath)
        {
            WorkingDirectory = Path.GetDirectoryName(executablePath),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        // Program.cs ignora ASPNETCORE_URLS (nullifica la key "urls") y arma Kestrel con
        // PORT/ASPNETCORE_HTTP_PORT; se setean ambos para que el puerto libre sea el efectivo.
        startInfo.Environment["ASPNETCORE_URLS"] = $"http://{BackendHost}:{BackendPort}";
        startInfo.Environment["ASPNETCORE_HTTP_PORT"] = BackendPort.ToString(CultureInfo.InvariantCulture);
        startInfo.Environment["ConnectionStrings__DefaultConnection"] = _derivedConnectionString;
        startInfo.Environment["SystemSettings__AdminSeedPassword"] = SeedPassword;
        // El job de sincronización BCV no debe pisar la tasa fijada por el bootstrap durante el
        // test: el harness necesita una tasa determinística para precios y arqueos.
        startInfo.Environment["BcvSettings__AutoSyncIntervalMinutes"] = "0";

        // En Development Program.cs carga Backend.API/.env (DotNetEnv) y ese archivo puede pisar
        // variables del proceso; se setea DB_PASSWORD con el valor de la cadena base para que la
        // contraseña efectiva coincida cuando el .env no la defina. La verificación de base aislada
        // posterior detecta cualquier override de ConnectionStrings__DefaultConnection.
        var basePassword = new NpgsqlConnectionStringBuilder(_baseConnectionString!).Password;
        if (!string.IsNullOrEmpty(basePassword))
        {
            startInfo.Environment["DB_PASSWORD"] = basePassword;
        }

        var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, e) => AppendBackendOutput(e.Data);
        process.ErrorDataReceived += (_, e) => AppendBackendOutput(e.Data);

        if (!process.Start())
        {
            throw new InvalidOperationException($"No se pudo iniciar el proceso del backend '{executablePath}'.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _backendProcess = process;
    }

    private async Task WaitForBackendHealthyAsync(CancellationToken cancellationToken)
    {
        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        var deadline = DateTime.UtcNow.AddSeconds(HealthTimeoutSeconds);

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_backendProcess!.HasExited)
            {
                throw new InvalidOperationException(
                    $"Backend.API terminó con código {_backendProcess.ExitCode} antes de reportar salud.{Environment.NewLine}" +
                    $"Salida del backend:{Environment.NewLine}{GetBackendOutputTail()}");
            }

            try
            {
                using var response = await httpClient.GetAsync($"{_backendBaseAddress}health", cancellationToken);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    using var json = JsonDocument.Parse(body);
                    if (json.RootElement.TryGetProperty("status", out var status) &&
                        string.Equals(status.GetString(), "Healthy", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                // El backend aún no escucha: seguir reintentando hasta el deadline.
            }

            await Task.Delay(500, cancellationToken);
        }

        throw new InvalidOperationException(
            $"Timeout de {HealthTimeoutSeconds}s esperando /health Healthy en {_backendBaseAddress}.{Environment.NewLine}" +
            $"Salida del backend:{Environment.NewLine}{GetBackendOutputTail()}");
    }

    private async Task VerifyIsolatedDatabaseInitializedAsync(CancellationToken cancellationToken)
    {
        // Backend.API/.env (DotNetEnv) puede pisar ConnectionStrings__DefaultConnection en Development.
        // Si el backend migró otra base, health responde igual: esta verificación evita un falso verde
        // operando contra la base de desarrollo.
        await using var connection = new NpgsqlConnection(_derivedConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT to_regclass('public.\"Users\"') IS NOT NULL";
        var initialized = (bool)(await command.ExecuteScalarAsync(cancellationToken) ?? false);

        if (!initialized)
        {
            throw new InvalidOperationException(
                $"El backend respondió Healthy pero la base aislada '{DatabaseName}' no tiene el esquema migrado. " +
                "Posible override de ConnectionStrings__DefaultConnection en Backend.API\\.env (DotNetEnv pisa las " +
                "variables del proceso en Development).");
        }
    }

    private async Task EnsureCashAdvanceCommissionAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_derivedConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO "SystemSettings" ("Key", "Value", "LastUpdated")
            VALUES ('CashAdvance.TransferCommissionPct', @value, NOW())
            ON CONFLICT ("Key") DO UPDATE
            SET "Value" = EXCLUDED."Value", "LastUpdated" = EXCLUDED."LastUpdated";
            """;
        command.Parameters.AddWithValue(
            "value",
            BootstrapTransferCommissionPct.ToString(CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<E2eBootstrapState> BootstrapStateAsync(CancellationToken cancellationToken)
    {
        using var api = new E2eApiClient(_backendBaseAddress);

        var login = await api.LoginAsync(SeedUsername, SeedPassword, cancellationToken);
        string token;
        if (!login.RequiresPasswordChange && !string.IsNullOrWhiteSpace(login.Token))
        {
            token = login.Token;
        }
        else
        {
            // El admin sembrado nace con MustChangePassword=true: rota la clave forzada por la API
            // real antes de cualquier login de UI (D4).
            await api.ChangePasswordAsync(SeedUsername, SeedPassword, RotatedPassword, cancellationToken);
            var reLogin = await api.LoginAsync(SeedUsername, RotatedPassword, cancellationToken);
            token = reLogin.Token ?? throw new InvalidOperationException(
                "El re-login del bootstrap no devolvió token tras rotar la contraseña forzada.");
        }

        AdminToken = token;

        await api.SetExchangeRateAsync(token, BootstrapExchangeRate, cancellationToken);
        var product = await api.CreateTestProductAsync(token, cancellationToken);
        return new E2eBootstrapState(product.Name, product.Sku, BootstrapExchangeRate);
    }

    private void StopBackend()
    {
        try
        {
            if (_backendProcess is { HasExited: false })
            {
                _backendProcess.Kill(entireProcessTree: true);
                _backendProcess.WaitForExit(10000);
            }
        }
        catch (Exception ex)
        {
            _teardownErrors.Add($"backend kill: {ex.Message}");
        }
        finally
        {
            _backendProcess?.Dispose();
            _backendProcess = null;
        }
    }

    private async Task DropDatabaseAsync()
    {
        if (!_databaseCreated || string.IsNullOrWhiteSpace(DatabaseName))
        {
            return;
        }

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await using var connection = new NpgsqlConnection(BuildMaintenanceConnectionString());
                await connection.OpenAsync();
                await ExecuteNonQueryAsync(
                    connection,
                    $"DROP DATABASE IF EXISTS \"{DatabaseName}\" WITH (FORCE)",
                    CancellationToken.None);
                return;
            }
            catch (Exception ex)
            {
                if (attempt == 3)
                {
                    _teardownErrors.Add($"drop database '{DatabaseName}': {ex.Message}");
                }
                else
                {
                    await Task.Delay(500);
                }
            }
        }
    }

    private void AppendBackendOutput(string? line)
    {
        if (line == null)
        {
            return;
        }

        lock (_backendOutputLock)
        {
            _backendOutput.AppendLine(line);
            if (_backendOutput.Length > BackendOutputTailChars * 3)
            {
                _backendOutput.Remove(0, _backendOutput.Length - BackendOutputTailChars * 2);
            }
        }
    }

    private string GetBackendOutputTail()
    {
        lock (_backendOutputLock)
        {
            var output = _backendOutput.ToString();
            return output.Length <= BackendOutputTailChars
                ? output
                : output[^BackendOutputTailChars..];
        }
    }
}
