using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Client.Services;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;

namespace CommandCenter.Wpf.E2ETests.Fixtures;

/// <summary>
/// Harness E2E full-stack: extiende <see cref="FullStackBackendFixture"/> (backend real + base
/// PostgreSQL aislada <c>pos_e2e_&lt;run&gt;</c> + bootstrap por API) añadiendo la neutralización
/// del settings persistido del cliente (backup/restore), el pin TLS temporal y el lanzamiento de
/// <c>Desktop.Client.exe</c> SIN <c>--e2e</c> apuntado al backend por variable de entorno. El
/// teardown es idempotente y corre en <c>finally</c>: detiene el cliente, restaura el pin TLS,
/// detiene el backend, dropea la base y restaura el settings del equipo.
/// </summary>
public sealed class FullStackFixture : FullStackBackendFixture
{
    private const string ClientSettingsRelativePath = "SolucionesPOS\\client_settings.json";

    private WpfAppFixture? _clientFixture;
    private bool _clientSettingsNeutralized;

    public FullStackFixture()
    {
        ClientSettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ClientSettingsRelativePath);
    }

    public string ClientSettingsPath { get; }

    /// <summary>
    /// 8.148-T7: sidecar persistente con el estado ORIGINAL del settings del cliente. Si el
    /// testhost muere entre la neutralización y el teardown (kill duro), la próxima corrida
    /// restaura el estado real del equipo antes de tocar nada (RecoverStrandedClientSettings).
    /// </summary>
    private string ClientSettingsBackupPath => ClientSettingsPath + ".e2e-backup";

    /// <summary>Snapshot serializable del estado original del settings (existed/content).</summary>
    private sealed record ClientSettingsSnapshot(bool Existed, string? Content);

    /// <summary>
    /// 19B: sidecar con el estado ORIGINAL del pin store TLS. Si el testhost muere entre la siembra
    /// y el teardown, la próxima corrida restaura el estado real del equipo antes de tocar nada.
    /// </summary>
    private string CertificatePinBackupPath => DpapiCertificatePinStore.DefaultFilePath + ".e2e-backup";

    /// <summary>Snapshot serializable del pin store TLS original (existed/raw bytes en base64).</summary>
    private sealed record CertificatePinStoreSnapshot(bool Existed, string? ContentBase64);

    public bool ClientSettingsExistedBefore { get; private set; }

    public string? ClientSettingsOriginalContent { get; private set; }

    /// <summary>true solo si el settings quedó exactamente como estaba antes de la corrida.</summary>
    public bool ClientSettingsRestored { get; private set; }

    public Window? ClientWindow { get; private set; }

    public Application? App => _clientFixture?.App;

    /// <summary>Diálogos de error de la app (mismo criterio que E2EAppHealthTests).</summary>
    public string[] FindErrorDialogs()
    {
        if (_clientFixture?.App is not { } app)
        {
            return Array.Empty<string>();
        }

        return app.GetAllTopLevelWindows(_clientFixture.Automation)
            .Where(window => (window.Properties.AutomationId.ValueOrDefault ?? string.Empty)
                .StartsWith("CustomDialogWindow_Error", StringComparison.Ordinal))
            .Select(window => window.Name)
            .ToArray();
    }

    protected override Task OnBeforeStartAsync(CancellationToken cancellationToken)
    {
        RecoverStrandedClientSettings();
        RecoverStrandedCertificatePinStore();
        return Task.CompletedTask;
    }

    protected override Task OnAfterBootstrapAsync(CancellationToken cancellationToken)
    {
        NeutralizeClientSettings();
        SeedCertificatePinForTestRun();
        LaunchClient();
        return Task.CompletedTask;
    }

    protected override Task OnBeforeTeardownBackendAsync()
    {
        StopClient();
        RestoreCertificatePinStore();
        return Task.CompletedTask;
    }

    protected override Task OnAfterTeardownBackendAsync()
    {
        RestoreClientSettings();
        return Task.CompletedTask;
    }

    private void NeutralizeClientSettings()
    {
        var directory = Path.GetDirectoryName(ClientSettingsPath)!;
        if (!Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        ClientSettingsExistedBefore = File.Exists(ClientSettingsPath);
        ClientSettingsOriginalContent = ClientSettingsExistedBefore ? File.ReadAllText(ClientSettingsPath) : null;

        // 8.148-T7: sidecar persistente con el estado original — si el testhost muere entre la
        // neutralización y el teardown, la próxima corrida restaura el settings real del equipo.
        File.WriteAllText(
            ClientSettingsBackupPath,
            JsonSerializer.Serialize(new ClientSettingsSnapshot(ClientSettingsExistedBefore, ClientSettingsOriginalContent)));
        _clientSettingsNeutralized = true;

        // 8.148-T2 (ajuste de campo): se ESCRIBE un settings persistido con la dirección del harness
        // en lugar de borrarlo. La lógica del cliente (App.xaml.cs:157-161) honra la dirección
        // persistida cuando NO es la default; esa precedencia es determinística y no depende del
        // fallback por variable de entorno, que en la máquina de desarrollo no sobrescribía el
        // appsettings del cliente (appsettings.json fija localhost:5000). El contenido original se
        // restaura en el teardown.
        File.WriteAllText(
            ClientSettingsPath,
            JsonSerializer.Serialize(
                new { ServerBaseAddress = BackendBaseAddress, AutoDiscoverOnFailure = false },
                new JsonSerializerOptions { WriteIndented = true }));
    }

    private void LaunchClient()
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["BackendSettings__BaseAddress"] = BackendBaseAddress,
            // 8.148-T2: permite lanzar el cliente real aunque haya otra instancia abierta en la
            // máquina de desarrollo (mutex global saltado solo en modo test; ver Program.cs).
            ["E2E_SKIP_SINGLE_INSTANCE"] = "1"
        };

        _clientFixture = new WpfAppFixture();
        try
        {
            ClientWindow = _clientFixture.Launch(environment: environment, arguments: string.Empty);
        }
        catch (Exception ex)
        {
            // El modo real (sin --e2e) usa un mutex GLOBAL de instancia única: si otra instancia
            // está abierta, el proceso sale sin ventana y FlaUI falla con un error críptico.
            var runningClients = Process.GetProcessesByName("Desktop.Client").Select(process => process.Id).ToArray();
            throw new InvalidOperationException(
                "El cliente WPF real no pudo iniciar con ventana. Causa probable: otra instancia de " +
                "Desktop.Client.exe en ejecución retiene el mutex de instancia única (el modo real no usa --e2e). " +
                $"Procesos Desktop.Client activos: {(runningClients.Length == 0 ? "ninguno" : string.Join(", ", runningClients))}. " +
                $"Detalle: {ex.Message}", ex);
        }
    }

    private void StopClient()
    {
        try
        {
            _clientFixture?.Dispose();
        }
        catch (Exception ex)
        {
            AddTeardownError($"client dispose: {ex.Message}");
        }
        finally
        {
            _clientFixture = null;
            ClientWindow = null;
        }
    }

    private void RestoreClientSettings()
    {
        if (!_clientSettingsNeutralized)
        {
            return;
        }

        try
        {
            if (ClientSettingsExistedBefore)
            {
                File.WriteAllText(ClientSettingsPath, ClientSettingsOriginalContent ?? string.Empty);
                ClientSettingsRestored = File.ReadAllText(ClientSettingsPath) == (ClientSettingsOriginalContent ?? string.Empty);
            }
            else
            {
                if (File.Exists(ClientSettingsPath))
                {
                    File.Delete(ClientSettingsPath);
                }

                ClientSettingsRestored = !File.Exists(ClientSettingsPath);
            }

            // 8.148-T7: el estado quedó consistente — el sidecar de recuperación ya no es necesario.
            File.Delete(ClientSettingsBackupPath);
        }
        catch (Exception ex)
        {
            AddTeardownError($"restore client settings: {ex.Message}");
        }
    }

    /// <summary>
    /// 19B: siembra el pin TLS de producción para el backend del harness (127.0.0.1 y localhost),
    /// equivalente a la confirmación única del operador (Case B). El cliente real lo lee al arrancar
    /// y acepta el certificado autofirmado sin prompt interactivo; el estado original se restaura en
    /// teardown.
    /// </summary>
    private void SeedCertificatePinForTestRun()
    {
        var certificatePath = ResolveBackendCertificatePath();
        using var certificate = X509CertificateLoader.LoadCertificateFromFile(certificatePath);
        var thumbprint = Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));

        var pinStore = new DpapiCertificatePinStore();
        var pinStorePath = DpapiCertificatePinStore.DefaultFilePath;
        var pinStoreDirectory = Path.GetDirectoryName(pinStorePath);
        if (!string.IsNullOrEmpty(pinStoreDirectory) && !Directory.Exists(pinStoreDirectory))
        {
            // En un runner limpio el directorio del store aún no existe: el sidecar vive ahí.
            Directory.CreateDirectory(pinStoreDirectory);
        }

        var existed = File.Exists(pinStorePath);
        var originalBytes = existed ? File.ReadAllBytes(pinStorePath) : null;

        File.WriteAllText(
            CertificatePinBackupPath,
            JsonSerializer.Serialize(new CertificatePinStoreSnapshot(
                existed,
                originalBytes is null ? null : Convert.ToBase64String(originalBytes))));

        var pins = new Dictionary<string, string>(pinStore.Load(), StringComparer.OrdinalIgnoreCase)
        {
            [BackendHost] = thumbprint,
            ["localhost"] = thumbprint
        };
        pinStore.Save(pins);

        // Save() es best-effort (loguea y no relanza): verificar que ambos hosts quedaron legibles
        // antes de lanzar el cliente; sin ellos el handshake TLS volvería a bloquearse en el prompt
        // interactivo.
        var persisted = pinStore.Load();
        if (!persisted.TryGetValue(BackendHost, out var savedBackendHost) ||
            !string.Equals(savedBackendHost, thumbprint, StringComparison.OrdinalIgnoreCase) ||
            !persisted.TryGetValue("localhost", out var savedLocalhost) ||
            !string.Equals(savedLocalhost, thumbprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"El harness E2E no pudo sembrar el pin TLS en '{pinStorePath}'. " +
                "Verifique que DPAPI (CurrentUser) esté disponible para el usuario que corre las pruebas.");
        }
    }

    private string ResolveBackendCertificatePath()
    {
        var backendDirectory = Path.GetDirectoryName(BackendExecutablePath ?? FindBackendExecutable())!;
        var certificatePath = Path.Combine(backendDirectory, "certs", "pos-https.cer");
        if (!File.Exists(certificatePath))
        {
            throw new FileNotFoundException(
                "Certificado público del backend no encontrado para sembrar el pin TLS del harness E2E. " +
                "Genérelo antes de correr el full-stack con: " +
                "scripts/create-https-cert.ps1 -CertOutputDir \"Backend.API/bin/Release/net10.0/certs\". " +
                $"Ruta esperada: {certificatePath}");
        }

        return certificatePath;
    }

    /// <summary>
    /// 19B: restaura el archivo exacto de pins TLS (o lo elimina si no existía) y borra el sidecar.
    /// Corre después de detener el cliente para que ningún proceso mantenga el archivo en uso.
    /// </summary>
    private void RestoreCertificatePinStore()
    {
        try
        {
            if (!File.Exists(CertificatePinBackupPath))
            {
                return;
            }

            var snapshot = JsonSerializer.Deserialize<CertificatePinStoreSnapshot>(File.ReadAllText(CertificatePinBackupPath));
            if (snapshot is not null)
            {
                RestoreCertificatePinStoreSnapshot(snapshot);
            }

            File.Delete(CertificatePinBackupPath);
        }
        catch (Exception ex)
        {
            AddTeardownError($"restore certificate pin store: {ex.Message}");
        }
    }

    /// <summary>
    /// 19B: recupera un kill duro de una corrida anterior (mismo patrón que el settings del
    /// cliente): restaura el pin store original ANTES de que la corrida actual siembre nada.
    /// </summary>
    private void RecoverStrandedCertificatePinStore()
    {
        try
        {
            if (!File.Exists(CertificatePinBackupPath))
            {
                return;
            }

            var snapshot = JsonSerializer.Deserialize<CertificatePinStoreSnapshot>(File.ReadAllText(CertificatePinBackupPath));
            if (snapshot is not null)
            {
                RestoreCertificatePinStoreSnapshot(snapshot);
            }

            File.Delete(CertificatePinBackupPath);
        }
        catch (Exception ex)
        {
            AddTeardownError($"recover certificate pin store: {ex.Message}");
        }
    }

    private static void RestoreCertificatePinStoreSnapshot(CertificatePinStoreSnapshot snapshot)
    {
        var pinStorePath = DpapiCertificatePinStore.DefaultFilePath;
        if (snapshot.Existed)
        {
            var directory = Path.GetDirectoryName(pinStorePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllBytes(pinStorePath, Convert.FromBase64String(snapshot.ContentBase64 ?? string.Empty));
        }
        else if (File.Exists(pinStorePath))
        {
            File.Delete(pinStorePath);
        }
    }

    /// <summary>
    /// 8.148-T7: recupera un kill duro de una corrida anterior. Si existe el sidecar, restaura el
    /// estado original del settings (o lo elimina si originalmente no existía) y borra el sidecar
    /// ANTES de que la corrida actual neutralice nada. Un fallo aquí se acumula como error de
    /// teardown en vez de romper el arranque.
    /// </summary>
    private void RecoverStrandedClientSettings()
    {
        try
        {
            if (!File.Exists(ClientSettingsBackupPath))
            {
                return;
            }

            var snapshot = JsonSerializer.Deserialize<ClientSettingsSnapshot>(File.ReadAllText(ClientSettingsBackupPath));
            if (snapshot is not null)
            {
                if (snapshot.Existed)
                {
                    File.WriteAllText(ClientSettingsPath, snapshot.Content ?? string.Empty);
                }
                else if (File.Exists(ClientSettingsPath))
                {
                    File.Delete(ClientSettingsPath);
                }
            }

            File.Delete(ClientSettingsBackupPath);
        }
        catch (Exception ex)
        {
            AddTeardownError($"recover client settings: {ex.Message}");
        }
    }
}
