using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public partial class ServerConnectionViewModel : ObservableObject, IDisposable
{
    private readonly IConnectionManager _connectionManager;
    private readonly ISubnetScannerService _scannerService;
    private CancellationTokenSource? _scanCts;
    private bool _disposed;
    private string? _pendingExpectedThumbprint;
    private string? _pendingThumbprintHost;

    [ObservableProperty]
    private bool _isLocalServerMode;

    [ObservableProperty]
    private bool _isRemoteServerMode = true;

    [ObservableProperty]
    private string _serverAddress = string.Empty;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private int _scanProgress;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _isTesting;

    [ObservableProperty]
    private bool? _testSuccess;

    [ObservableProperty]
    private bool _canForgetCertificate;

    [ObservableProperty]
    private ObservableCollection<DiscoveredServer> _discoveredServers = new();

    [ObservableProperty]
    private bool _hasDiscoveredServers;

    [ObservableProperty]
    private string _testResultMessage = string.Empty;

    [ObservableProperty]
    private DiscoveredServer? _selectedServer;

    public event Action<bool>? RequestClose;

    public ServerConnectionViewModel(IConnectionManager connectionManager, ISubnetScannerService scannerService)
    {
        ArgumentNullException.ThrowIfNull(connectionManager);
        ArgumentNullException.ThrowIfNull(scannerService);

        _connectionManager = connectionManager;
        _scannerService = scannerService;

        var current = _connectionManager.CurrentServerAddress ?? string.Empty;
        ServerAddress = current;
        IsLocalServerMode = current.Contains("localhost", StringComparison.OrdinalIgnoreCase) || current.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase);
        IsRemoteServerMode = !IsLocalServerMode;
    }

    partial void OnServerAddressChanged(string value)
    {
        TestResultMessage = string.Empty;
        TestSuccess = null;
        CanForgetCertificate = false;

        if (_pendingThumbprintHost is null)
        {
            return;
        }

        var host = TryGetHost(StripQuery(value));
        if (!string.Equals(host, _pendingThumbprintHost, StringComparison.OrdinalIgnoreCase))
        {
            _pendingExpectedThumbprint = null;
            _pendingThumbprintHost = null;
        }
    }

    partial void OnIsLocalServerModeChanged(bool value)
    {
        if (value)
        {
            ServerAddress = "https://localhost:5001/";
            IsRemoteServerMode = false;
        }
    }

    partial void OnIsRemoteServerModeChanged(bool value)
    {
        if (value)
        {
            IsLocalServerMode = false;
        }
    }

    partial void OnSelectedServerChanged(DiscoveredServer? value)
    {
        if (value != null)
        {
            ServerAddress = value.BaseUrl;
            IsRemoteServerMode = true;
            IsLocalServerMode = false;
        }
    }

    [RelayCommand]
    private async Task ScanNetworkAsync()
    {
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();

        IsScanning = true;
        ScanProgress = 0;
        StatusMessage = "Escaneando la subred local en busca de servidores POS...";
        ErrorMessage = string.Empty;
        DiscoveredServers.Clear();
        HasDiscoveredServers = false;

        var progress = new Progress<int>(pct => ScanProgress = pct);

        try
        {
            var servers = await _scannerService.ScanSubnetAsync(progress, force: true, _scanCts.Token);
            foreach (var s in servers)
            {
                DiscoveredServers.Add(s);
            }

            HasDiscoveredServers = DiscoveredServers.Any();

            if (servers.Any())
            {
                StatusMessage = servers.Count == 1
                    ? "Se encontró 1 servidor POS en la red."
                    : $"Se encontraron {servers.Count} servidores POS en la red.";
                SelectedServer = servers.First();
            }
            else
            {
                StatusMessage = "No se detectaron servidores POS activos en la subred local.";
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Búsqueda cancelada.";
        }
        catch (Exception)
        {
            ErrorMessage = "Error al escanear la subred local. Verifique la conexión de red.";
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        if (string.IsNullOrWhiteSpace(ServerAddress))
        {
            TestSuccess = false;
            TestResultMessage = "Ingrese una dirección de servidor.";
            ErrorMessage = TestResultMessage;
            return;
        }

        if (!TryParseServerAddress(ServerAddress, out var cleanAddress, out var parsedThumbprint, out var parseError))
        {
            TestSuccess = false;
            TestResultMessage = parseError;
            ErrorMessage = parseError;
            return;
        }

        var expectedThumbprint = ResolveExpectedThumbprint(cleanAddress, parsedThumbprint);
        ServerAddress = cleanAddress;

        IsTesting = true;
        TestSuccess = null;
        CanForgetCertificate = false;
        ErrorMessage = string.Empty;
        TestResultMessage = "Probando conexión con el servidor...";

        try
        {
            var success = await _connectionManager.TestAndSetServerAddressAsync(
                cleanAddress,
                savePermanent: false,
                expectedThumbprint: expectedThumbprint);
            if (success)
            {
                TestSuccess = true;
                var machineName = _connectionManager.CurrentMachineName;
                TestResultMessage = string.IsNullOrWhiteSpace(machineName)
                    ? "Conexión exitosa con el servidor."
                    : $"Conexión exitosa con {machineName}.";
                StatusMessage = TestResultMessage;
            }
            else
            {
                TestSuccess = false;
                CanForgetCertificate = true;
                // El detalle real (huella esperada vs recibida) permite distinguir un pin TLS
                // obsoleto de un servidor caído, y habilita la recuperación con "Olvidar certificado".
                var failure = CertificatePinning.LastFailure;
                TestResultMessage = string.IsNullOrWhiteSpace(failure)
                    ? "El servidor no respondió o el certificado TLS no coincide. Verifique la IP y que el servicio POS esté en ejecución."
                    : failure;
                ErrorMessage = TestResultMessage;
            }
        }
        catch (Exception)
        {
            TestSuccess = false;
            TestResultMessage = "Error de conexión con el servidor especificado.";
            ErrorMessage = TestResultMessage;
        }
        finally
        {
            IsTesting = false;
        }
    }

    [RelayCommand]
    private async Task ForgetCertificateAsync()
    {
        var host = TryGetHost(StripQuery(ServerAddress));
        if (host is null)
        {
            return;
        }

        // 15C: recuperación ante rotación del certificado del servidor (reinstalación o
        // regeneración del pfx). Sin esto, un pin obsoleto bloquea la terminal para siempre.
        CertificatePinning.ForgetHost(host);
        _pendingExpectedThumbprint = null;
        _pendingThumbprintHost = null;

        await TestConnectionAsync();
    }

    [RelayCommand]
    private async Task SaveAndConnectAsync()
    {
        if (string.IsNullOrWhiteSpace(ServerAddress))
        {
            ErrorMessage = "Ingrese o seleccione un servidor.";
            return;
        }

        if (!TryParseServerAddress(ServerAddress, out var cleanAddress, out var parsedThumbprint, out var parseError))
        {
            ErrorMessage = parseError;
            return;
        }

        var expectedThumbprint = ResolveExpectedThumbprint(cleanAddress, parsedThumbprint);
        ServerAddress = cleanAddress;

        IsTesting = true;
        TestResultMessage = string.Empty;
        TestSuccess = null;
        CanForgetCertificate = false;
        ErrorMessage = string.Empty;

        try
        {
            var success = await _connectionManager.TestAndSetServerAddressAsync(
                cleanAddress,
                savePermanent: true,
                expectedThumbprint: expectedThumbprint);
            if (success)
            {
                _pendingExpectedThumbprint = null;
                _pendingThumbprintHost = null;
                RequestClose?.Invoke(true);
            }
            else
            {
                CanForgetCertificate = true;
                var failure = CertificatePinning.LastFailure;
                ErrorMessage = string.IsNullOrWhiteSpace(failure)
                    ? "No se pudo establecer la conexión con la dirección especificada."
                    : failure;
            }
        }
        catch (Exception)
        {
            ErrorMessage = "Error al guardar y validar la dirección del servidor.";
        }
        finally
        {
            IsTesting = false;
        }
    }

    /// <summary>
    /// 15C/S7: una URL de emparejamiento pegada manualmente puede incluir
    /// <c>?paired=true&amp;pair=...&amp;thumbprint=...</c>. Devuelve la dirección base y la
    /// huella esperada para que la conexión aplique Case A en vez de Case B. Un escape
    /// percent mal formado devuelve un error claro en vez de propagar una excepción.
    /// </summary>
    private static bool TryParseServerAddress(
        string address,
        out string cleanAddress,
        out string? expectedThumbprint,
        out string error)
    {
        cleanAddress = string.Empty;
        expectedThumbprint = null;
        error = string.Empty;

        var trimmed = (address ?? string.Empty).Trim();
        int queryIndex = trimmed.IndexOf('?');
        if (queryIndex < 0)
        {
            cleanAddress = ServerPortResolver.NormalizeHttpsAddress(trimmed);
            return true;
        }

        var query = trimmed[(queryIndex + 1)..];
        int fragmentIndex = query.IndexOf('#');
        if (fragmentIndex >= 0)
        {
            query = query[..fragmentIndex];
        }

        foreach (var segment in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equalsIndex = segment.IndexOf('=');
            if (equalsIndex <= 0
                || !segment[..equalsIndex].Equals("thumbprint", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!TryUnescape(segment[(equalsIndex + 1)..], out var value))
            {
                error = "La dirección contiene una URL de emparejamiento mal formada. Verifique el código QR o péguelo nuevamente.";
                return false;
            }

            // 15C/N1: un thumbprint presente pero inválido se conserva como valor esperado
            // (el validador lo rechaza) en lugar de degradar a Case B sin huella.
            expectedThumbprint = string.IsNullOrWhiteSpace(value) ? "-" : value;
        }

        cleanAddress = ServerPortResolver.NormalizeHttpsAddress(trimmed[..queryIndex]);
        return true;
    }

    private static bool TryUnescape(string value, out string result)
    {
        for (int index = 0; index < value.Length; index++)
        {
            if (value[index] != '%')
            {
                continue;
            }

            if (index + 2 >= value.Length
                || !Uri.IsHexDigit(value[index + 1])
                || !Uri.IsHexDigit(value[index + 2]))
            {
                result = string.Empty;
                return false;
            }

            index += 2;
        }

        result = Uri.UnescapeDataString(value);
        return true;
    }

    private string? ResolveExpectedThumbprint(string cleanAddress, string? fromAddress)
    {
        if (!string.IsNullOrEmpty(fromAddress))
        {
            _pendingExpectedThumbprint = fromAddress;
            _pendingThumbprintHost = TryGetHost(cleanAddress);
            return fromAddress;
        }

        var host = TryGetHost(cleanAddress);
        return host is not null
            && string.Equals(host, _pendingThumbprintHost, StringComparison.OrdinalIgnoreCase)
            ? _pendingExpectedThumbprint
            : null;
    }

    private static string StripQuery(string? address)
    {
        var trimmed = (address ?? string.Empty).Trim();
        int terminator = trimmed.IndexOfAny(new[] { '?', '#' });
        return terminator >= 0 ? trimmed[..terminator] : trimmed;
    }

    private static string? TryGetHost(string address)
        => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.Host : null;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var oldCts = Interlocked.Exchange(ref _scanCts, null);
        try
        {
            oldCts?.Cancel();
            oldCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
