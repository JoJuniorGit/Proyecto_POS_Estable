using System.Diagnostics;
using System.Text.Json;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;

namespace PilotUiAutomation;

public sealed class WpfSession : IDisposable
{
    private readonly PilotContext _ctx;
    private readonly string _clientSettingsPath;
    private readonly string _clientSettingsBackupPath;
    private readonly string _recoveryPath;
    private readonly string _recoveryBackupPath;
    private readonly string _pinStorePath;
    private readonly string _pinStoreBackupPath;
    private readonly List<(string Path, bool Existed, string? Base64)> _otherStateFiles = new();
    private bool _hadClientSettings;
    private string? _originalClientSettings;
    private bool _hadRecoveryFile;
    private string? _originalRecoveryContent;
    private bool _hadPinStore;
    private string? _originalPinStoreBase64;
    private bool _localStateBackedUp;
    private bool _disposed;

    public Application? App { get; private set; }
    public UIA3Automation Automation { get; }
    public Window? MainWindow { get; private set; }
    public int ProcessId => App?.ProcessId ?? 0;

    public WpfSession(PilotContext ctx)
    {
        _ctx = ctx;
        Automation = new UIA3Automation();
        _clientSettingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SolucionesPOS", "client_settings.json");
        _clientSettingsBackupPath = Path.Combine(ctx.WpfArtifactsDir, "client_settings.backup.json");
        _recoveryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProyectoPOS", "active_sale_recovery.json");
        _recoveryBackupPath = Path.Combine(ctx.WpfArtifactsDir, "active_sale_recovery.backup.json");
        var solucionesDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SolucionesPOS");
        _pinStorePath = Path.Combine(solucionesDir, "certificate-pins.dat");
        _pinStoreBackupPath = Path.Combine(solucionesDir, "certificate-pins.dat.pilot-backup");
    }

    public void Launch()
    {
        if (!_localStateBackedUp)
        {
            BackupLocalState();
            WriteProxyClientSettings();
            _localStateBackedUp = true;
        }
        StartAppProcess();
    }

    private void StartAppProcess()
    {
        foreach (var existing in Process.GetProcessesByName("Desktop.Client"))
        {
            try { existing.Kill(entireProcessTree: true); existing.WaitForExit(3000); } catch { }
        }
        foreach (var fileName in new[] { "session.dat", "entropy.dat" })
        {
            try
            {
                var path = Path.Combine(Path.GetDirectoryName(_pinStorePath)!, fileName);
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        var exe = Path.Combine(_ctx.RepoRoot, "Desktop.Client", "bin", "Release", "net10.0-windows", "Desktop.Client.exe");
        if (!File.Exists(exe))
        {
            exe = Path.Combine(_ctx.RepoRoot, "Desktop.Client", "bin", "Debug", "net10.0-windows", "Desktop.Client.exe");
        }
        if (!File.Exists(exe)) throw new FileNotFoundException("Desktop.Client.exe not found", exe);

        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
        };
        psi.Environment["E2E_SKIP_SINGLE_INSTANCE"] = "1";
        psi.Environment["BackendSettings__BaseAddress"] = _ctx.WpfProxyBase;
        var app = Application.Launch(psi);
        App = app;
        MainWindow = app.GetMainWindow(Automation, TimeSpan.FromSeconds(25))
            ?? throw new InvalidOperationException("Desktop.Client main window did not appear");
        try { MainWindow.SetForeground(); } catch { }
        Thread.Sleep(500);
    }

    public void Relaunch(string username, string password)
    {
        try
        {
            if (App != null && !App.HasExited)
            {
                App.Close(killIfCloseFails: true);
                if (!App.HasExited) App.Kill();
            }
            App?.Dispose();
        }
        catch { }
        App = null;
        MainWindow = null;
        Thread.Sleep(500);
        StartAppProcess();
        Login(username, password);
    }

    private void BackupLocalState()
    {
        Directory.CreateDirectory(_ctx.WpfArtifactsDir);
        _hadClientSettings = File.Exists(_clientSettingsPath);
        _originalClientSettings = _hadClientSettings ? File.ReadAllText(_clientSettingsPath) : null;
        File.WriteAllText(_clientSettingsBackupPath, JsonSerializer.Serialize(new { existed = _hadClientSettings, content = _originalClientSettings }));

        _hadRecoveryFile = File.Exists(_recoveryPath);
        _originalRecoveryContent = _hadRecoveryFile ? File.ReadAllText(_recoveryPath) : null;
        File.WriteAllText(_recoveryBackupPath, JsonSerializer.Serialize(new { existed = _hadRecoveryFile, content = _originalRecoveryContent }));

        _hadPinStore = File.Exists(_pinStorePath);
        _originalPinStoreBase64 = _hadPinStore ? Convert.ToBase64String(File.ReadAllBytes(_pinStorePath)) : null;
        SeedCertificatePin();

        // Force a fresh login on every run by moving persisted session tokens aside.
        var solucionesDir = Path.GetDirectoryName(_pinStorePath)!;
        foreach (var fileName in new[] { "session.dat", "entropy.dat" })
        {
            var path = Path.Combine(solucionesDir, fileName);
            var existed = File.Exists(path);
            var content = existed ? Convert.ToBase64String(File.ReadAllBytes(path)) : null;
            _otherStateFiles.Add((path, existed, content));
            if (existed)
            {
                try { File.Delete(path); } catch { }
            }
        }
    }

    private void SeedCertificatePin()
    {
        var certPath = Path.Combine(_ctx.RepoRoot, "Backend.API", "bin", "Release", "net10.0", "certs", "pos-https.cer");
        if (!File.Exists(certPath))
        {
            Console.WriteLine("  [WARN] backend cert .cer not found; WPF TLS pin not seeded");
            return;
        }
        using var cert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(certPath);
        var thumbprint = Convert.ToHexString(cert.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256));
        var pins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_hadPinStore && !string.IsNullOrEmpty(_originalPinStoreBase64))
        {
            try
            {
                var plain = System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(_originalPinStoreBase64), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
                var existing = JsonSerializer.Deserialize<Dictionary<string, string>>(plain);
                if (existing != null)
                {
                    foreach (var pair in existing) pins[pair.Key] = pair.Value;
                }
            }
            catch { }
        }
        pins["127.0.0.1"] = thumbprint;
        pins["localhost"] = thumbprint;
        var bytes = System.Security.Cryptography.ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(pins), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(_pinStorePath)!);
        File.WriteAllBytes(_pinStorePath, bytes);
    }

    private void WriteProxyClientSettings()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_clientSettingsPath)!);
        File.WriteAllText(_clientSettingsPath, JsonSerializer.Serialize(new
        {
            ServerBaseAddress = _ctx.WpfProxyBase,
            AutoDiscoverOnFailure = false,
        }, new JsonSerializerOptions { WriteIndented = true }));

        // Start from a clean sale recovery snapshot for this run.
        if (File.Exists(_recoveryPath))
        {
            try { File.Delete(_recoveryPath); } catch { }
        }
    }

    public void Login(string username, string password)
    {
        var window = MainWindow ?? throw new InvalidOperationException("Main window not launched");
        var usernameBox = Uia.WaitById(window, "Login_Username", 15000)?.AsTextBox()
            ?? throw new InvalidOperationException("Login username field did not appear");
        Uia.SetText(usernameBox, username);
        var passwordEl = Uia.WaitById(window, "Login_Password", 8000)
            ?? throw new InvalidOperationException("Login password field did not appear");
        try
        {
            passwordEl.AsTextBox().Text = password;
        }
        catch
        {
            passwordEl.Focus();
            Keyboard.Type(password);
        }
        var submit = Uia.ById(window, "Login_SubmitButton")?.AsButton()
            ?? throw new InvalidOperationException("Login submit button missing");
        Uia.Invoke(submit);
        var dismissed = Uia.WaitUntil(() => Uia.ById(window, "Login_Username") == null, 20000);
        if (!dismissed)
        {
            var error = Uia.ById(window, "Login_ErrorMessage")?.Name ?? "(sin mensaje)";
            throw new InvalidOperationException($"Login failed for {username}: {error}");
        }
        Thread.Sleep(700);
        DismissStaleRecoveryPromptIfPresent();
    }

    public void DismissStaleRecoveryPromptIfPresent()
    {
        var window = MainWindow!;
        var prompt = Uia.WaitFor(() => Uia.RetryUia(() =>
        {
            var confirm = Uia.ById(window, "CustomDialogWindow_Confirm");
            if (confirm == null) return null;
            var isRecovery = confirm.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                .Any(t => (t.Name ?? string.Empty).Contains("Recuperar venta sin finalizar", StringComparison.OrdinalIgnoreCase));
            return isRecovery ? confirm : null;
        }), 1800);
        if (prompt == null) return;
        var no = Uia.ById(prompt, "BtnNo") ?? Uia.FindButtonByText(prompt, "No", 1500);
        if (no != null) Uia.Invoke(no);
        Thread.Sleep(400);
    }

    public void Logout()
    {
        var window = MainWindow ?? throw new InvalidOperationException("Main window not launched");
        try { window.SetForeground(); } catch { }

        // Open the right drawer so the logout button is on-screen and interactable.
        foreach (var menuId in new[] { "Pos_OpenMenuButton", "Shell_OpenMenuButton" })
        {
            var menu = Uia.ById(window, menuId)?.AsButton();
            if (menu is { IsEnabled: true })
            {
                Uia.Invoke(menu);
                Thread.Sleep(550);
                break;
            }
        }

        Button? FindLogout(bool visibleOnly) => Uia.WaitFor(() => Uia.RetryUia(() =>
        {
            var candidates = window.FindAllDescendants(cf => cf.ByControlType(ControlType.Button));
            return candidates.FirstOrDefault(b =>
            {
                var help = b.Properties.HelpText.ValueOrDefault ?? string.Empty;
                var name = b.Name ?? string.Empty;
                var id = b.Properties.AutomationId.ValueOrDefault ?? string.Empty;
                bool matches = help.Contains("Cerrar Sesi", StringComparison.OrdinalIgnoreCase)
                               || name.Contains("Cerrar Sesi", StringComparison.OrdinalIgnoreCase)
                               || id.Contains("Logout", StringComparison.OrdinalIgnoreCase);
                if (!matches) return false;
                if (visibleOnly && b.Properties.IsOffscreen.ValueOrDefault) return false;
                return true;
            })?.AsButton();
        }), 3000);

        var logout = FindLogout(visibleOnly: true) ?? FindLogout(visibleOnly: false);
        if (logout == null) throw new InvalidOperationException("Logout button not found");
        Console.WriteLine($"  [debug] logout button: name='{logout.Name}' help='{logout.Properties.HelpText.ValueOrDefault}' id='{logout.Properties.AutomationId.ValueOrDefault}' enabled={logout.IsEnabled} offscreen={logout.Properties.IsOffscreen.ValueOrDefault} bounds={logout.BoundingRectangle}");
        if (!Uia.Invoke(logout))
        {
            Uia.ClickCenter(logout);
        }
        if (!Uia.WaitUntil(() => Uia.ById(window, "Login_Username") != null, 15000))
        {
            throw new InvalidOperationException("Logout did not return to login view");
        }
        Thread.Sleep(500);
    }

    public void NavigateTo(string navAutomationId)
    {
        var window = MainWindow ?? throw new InvalidOperationException("Main window not launched");
        bool openedDrawer = false;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var button = Uia.ById(window, navAutomationId)?.AsButton();
            if (button != null && button.IsEnabled)
            {
                try
                {
                    if (Uia.Invoke(button))
                    {
                        Thread.Sleep(700);
                        if (openedDrawer) CloseSidebar();
                        return;
                    }
                }
                catch { }
            }
            foreach (var menuId in new[] { "Pos_OpenMenuButton", "Shell_OpenMenuButton" })
            {
                var menu = Uia.ById(window, menuId)?.AsButton();
                if (menu is { IsEnabled: true })
                {
                    Uia.Invoke(menu);
                    openedDrawer = true;
                    Thread.Sleep(450);
                    break;
                }
            }
            Thread.Sleep(300);
        }
        var found = Uia.WaitById(window, navAutomationId, 5000);
        if (found != null && Uia.Invoke(found))
        {
            Thread.Sleep(700);
            if (openedDrawer) CloseSidebar();
            return;
        }
        throw new InvalidOperationException($"Could not navigate to {navAutomationId}");
    }

    public void CloseSidebar()
    {
        try
        {
            var window = MainWindow!;
            Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.ESCAPE);
            Thread.Sleep(200);
            var rect = window.BoundingRectangle;
            if (!rect.IsEmpty)
            {
                // Click on the harmless header title area outside the drawer to dismiss the overlay.
                FlaUI.Core.Input.Mouse.Click(new System.Drawing.Point(rect.Left + (int)(rect.Width * 0.40), rect.Top + 55));
                Thread.Sleep(350);
            }
        }
        catch { }
    }

    public bool HasNavButton(string navAutomationId)
    {
        var window = MainWindow!;
        var el = Uia.ById(window, navAutomationId);
        return el != null && !el.Properties.IsOffscreen.ValueOrDefault;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Automation.Dispose(); } catch { }
        try
        {
            if (App != null && !App.HasExited)
            {
                App.Close(killIfCloseFails: true);
                if (!App.HasExited) App.Kill();
            }
            App?.Dispose();
        }
        catch { }
        RestoreLocalState();
    }

    private void RestoreLocalState()
    {
        try
        {
            if (_hadClientSettings)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_clientSettingsPath)!);
                File.WriteAllText(_clientSettingsPath, _originalClientSettings ?? string.Empty);
            }
            else if (File.Exists(_clientSettingsPath))
            {
                File.Delete(_clientSettingsPath);
            }
        }
        catch { }
        try
        {
            if (_hadRecoveryFile)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_recoveryPath)!);
                File.WriteAllText(_recoveryPath, _originalRecoveryContent ?? string.Empty);
            }
            else if (File.Exists(_recoveryPath))
            {
                File.Delete(_recoveryPath);
            }
        }
        catch { }
        try
        {
            if (_hadPinStore && !string.IsNullOrEmpty(_originalPinStoreBase64))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_pinStorePath)!);
                File.WriteAllBytes(_pinStorePath, Convert.FromBase64String(_originalPinStoreBase64));
            }
            else if (File.Exists(_pinStorePath))
            {
                File.Delete(_pinStorePath);
            }
            if (File.Exists(_pinStoreBackupPath)) File.Delete(_pinStoreBackupPath);
            foreach (var (path, existed, base64) in _otherStateFiles)
            {
                if (existed && !string.IsNullOrEmpty(base64))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, Convert.FromBase64String(base64));
                }
                else if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
        catch { }
    }
}
