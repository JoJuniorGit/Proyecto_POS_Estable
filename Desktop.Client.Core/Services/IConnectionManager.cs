using System;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public enum ConnectionStatus
{
    Connected,
    Connecting,
    Disconnected,
    Scanning
}

public class ConnectionStatusEventArgs : EventArgs
{
    public ConnectionStatus Status { get; set; }
    public string ServerAddress { get; set; } = string.Empty;
    public string? MachineName { get; set; }
    public string? ErrorMessage { get; set; }
}

public interface IConnectionManager
{
    ConnectionStatus Status { get; }
    string CurrentServerAddress { get; }
    string? CurrentMachineName { get; }
    event EventHandler<ConnectionStatusEventArgs>? ConnectionStatusChanged;

    Task<bool> InitializeAsync();
    Task<bool> TestAndSetServerAddressAsync(string newAddress, bool savePermanent = true, string? expectedThumbprint = null);
    Task<bool> AutoRecoverAsync(CancellationToken ct = default);
    void NotifyConnectionFailed(string? error = null);
    void NotifyConnectionRestored();
}

public class ConnectionManager : IConnectionManager, IDisposable
{
    private readonly IClientSettingsStore _settingsStore;
    private readonly ISubnetScannerService _scannerService;
    private readonly IClientStateService? _clientStateService;
    private readonly object _lock = new object();
    private Timer? _heartbeatTimer;
    private int _isProbing;
    private bool _disposed;

    public ConnectionStatus Status { get; private set; } = ConnectionStatus.Connecting;
    public string CurrentServerAddress { get; private set; } = "https://localhost:5001/";
    public string? CurrentMachineName { get; private set; }

    public event EventHandler<ConnectionStatusEventArgs>? ConnectionStatusChanged;

    public ConnectionManager(IClientSettingsStore settingsStore, ISubnetScannerService scannerService, IClientStateService? clientStateService = null)
    {
        _settingsStore = settingsStore;
        _scannerService = scannerService;
        _clientStateService = clientStateService;

        var settings = _settingsStore.LoadSettings();
        CurrentServerAddress = settings.ServerBaseAddress;
        CurrentMachineName = settings.LastKnownServerMachineName;

        // Iniciar inmediatamente sondeo en segundo plano y temporizador periódico cada 4 segundos
        StartHeartbeat();
        // 8.7-M12: discard desnudo reemplazado por fire-and-forget controlado (captura y loguea excepciones).
        Core.Common.TaskExtensions.SafeFireAndForget(InitializeAsync(), "ConnectionManager.Initialize");
    }

    private void StartHeartbeat()
    {
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = new Timer(OnHeartbeatTick, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
    }

    private void OnHeartbeatTick(object? state)
    {
        Core.Common.TaskExtensions.SafeFireAndForget(HeartbeatTickAsync(), "ConnectionManager.Heartbeat");
    }

    private async Task HeartbeatTickAsync()
    {
        if (_disposed || Status == ConnectionStatus.Scanning) return;
        if (Interlocked.CompareExchange(ref _isProbing, 1, 0) != 0) return;

        try
        {
            var probe = await _scannerService.ProbeSingleHostAsync(CurrentServerAddress, ServerPortResolver.Resolve(CurrentServerAddress), 800);
            if (probe != null && probe.IsHealthy)
            {
                if (Status != ConnectionStatus.Connected || CurrentMachineName != probe.MachineName)
                {
                    lock (_lock)
                    {
                        Status = ConnectionStatus.Connected;
                        CurrentMachineName = probe.MachineName;
                    }
                    RaiseStatusChanged();
                }
            }
            else
            {
                if (Status == ConnectionStatus.Connected)
                {
                    lock (_lock)
                    {
                        Status = ConnectionStatus.Disconnected;
                    }
                    RaiseStatusChanged("Conexión perdida con el servidor.");
                }
                else if (Status == ConnectionStatus.Connecting)
                {
                    lock (_lock)
                    {
                        Status = ConnectionStatus.Disconnected;
                    }
                    RaiseStatusChanged("No se pudo conectar con el servidor.");
                }
            }
        }
        catch
        {
            // Ignorar excepciones transitorias en el temporizador
        }
        finally
        {
            Interlocked.Exchange(ref _isProbing, 0);
        }
    }

    public async Task<bool> InitializeAsync()
    {
        var settings = _settingsStore.LoadSettings();
        CurrentServerAddress = settings.ServerBaseAddress;
        CurrentMachineName = settings.LastKnownServerMachineName;

        // Probar si el servidor actual responde
        var probe = await _scannerService.ProbeSingleHostAsync(CurrentServerAddress, ServerPortResolver.Resolve(CurrentServerAddress), 800);
        if (probe != null && probe.IsHealthy)
        {
            lock (_lock)
            {
                Status = ConnectionStatus.Connected;
                CurrentMachineName = probe.MachineName;
            }
            RaiseStatusChanged();
            return true;
        }

        lock (_lock)
        {
            Status = ConnectionStatus.Disconnected;
        }
        RaiseStatusChanged("No se pudo conectar con el servidor configurado. Revise la red o reconfigure la conexión manualmente.");
        return false;
    }

    private static bool IsLoopbackOnly(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return uri.IsLoopback;
        }
        return false;
    }

    public async Task<bool> TestAndSetServerAddressAsync(string newAddress, bool savePermanent = true, string? expectedThumbprint = null)
    {
        if (string.IsNullOrWhiteSpace(newAddress)) return false;

        // 15C/S7-S8: una URL de emparejamiento pegada incluye query (?pair=&thumbprint=);
        // la dirección de transporte se normaliza sin ella y la huella se aplica como Case A.
        var rawAddress = StripQueryAndFragment(newAddress);
        var clean = ServerPortResolver.NormalizeHttpsAddress(rawAddress);

        if (clean.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !IsLoopbackOnly(clean))
        {
            Status = ConnectionStatus.Disconnected;
            RaiseStatusChanged("Por seguridad, no se permiten conexiones HTTP a hosts remotos. Use HTTPS.");
            return false;
        }

        if (!clean.EndsWith("/")) clean += "/";

        string? expectedHost = Uri.TryCreate(clean, UriKind.Absolute, out var parsedAddress) ? parsedAddress.Host : null;
        bool hasExpectedThumbprint = !string.IsNullOrWhiteSpace(expectedThumbprint)
            && !string.IsNullOrWhiteSpace(expectedHost);

        CertificatePinning.ClearLastFailure();
        if (hasExpectedThumbprint)
        {
            CertificatePinning.ExpectThumbprint(expectedHost!, expectedThumbprint!);
        }

        try
        {
            Status = ConnectionStatus.Connecting;
            RaiseStatusChanged();

            var probe = await _scannerService.ProbeSingleHostAsync(clean, ServerPortResolver.Resolve(clean), 1000);
            if (probe != null)
            {
                lock (_lock)
                {
                    CurrentServerAddress = probe.BaseUrl;
                    CurrentMachineName = probe.MachineName;
                    Status = ConnectionStatus.Connected;

                    if (savePermanent)
                    {
                        _settingsStore.UpdateServerAddress(probe.BaseUrl, probe.MachineName);
                    }
                }

                // Wave 3 #9: a successful test/switch against the new host must not
                // leave the resilience circuit breaker open on the old server.
                _clientStateService?.ResetFatalError();

                RaiseStatusChanged();
                return true;
            }

            Status = ConnectionStatus.Disconnected;
            var failure = CertificatePinning.LastFailure;
            RaiseStatusChanged(string.IsNullOrWhiteSpace(failure)
                ? "El servidor no respondió a la prueba de conexión o el certificado TLS no coincide."
                : failure);
            return false;
        }
        finally
        {
            if (hasExpectedThumbprint)
            {
                CertificatePinning.ClearExpectedThumbprint(expectedHost!);
            }
        }
    }

    private static string StripQueryAndFragment(string address)
    {
        int terminator = address.IndexOfAny(new[] { '?', '#' });
        var trimmed = terminator >= 0 ? address[..terminator] : address;
        return trimmed.Trim();
    }

    public async Task<bool> AutoRecoverAsync(CancellationToken ct = default)
    {
        // 8.16-ALTO-3: No auto-seleccionar servidores sin confirmación explícita del operador
        Status = ConnectionStatus.Disconnected;
        RaiseStatusChanged("Conexión perdida. Requiere acción manual del operador para re-descubrir el servidor por seguridad.");
        return await Task.FromResult(false);
    }

    public void NotifyConnectionFailed(string? error = null)
    {
        if (Status != ConnectionStatus.Disconnected)
        {
            Status = ConnectionStatus.Disconnected;
            RaiseStatusChanged(error ?? "Se perdió la conexión con el servidor.");
        }
    }

    public void NotifyConnectionRestored()
    {
        if (Status != ConnectionStatus.Connected)
        {
            Status = ConnectionStatus.Connected;
            RaiseStatusChanged();
        }
    }

    private void RaiseStatusChanged(string? error = null)
    {
        ConnectionStatusChanged?.Invoke(this, new ConnectionStatusEventArgs
        {
            Status = Status,
            ServerAddress = CurrentServerAddress,
            MachineName = CurrentMachineName,
            ErrorMessage = error
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
    }
}
