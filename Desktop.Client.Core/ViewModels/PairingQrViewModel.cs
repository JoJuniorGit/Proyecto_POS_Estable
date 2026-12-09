using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public class NetworkInterfaceItem
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string InterfaceType { get; set; } = string.Empty;
    public bool IsPrimary { get; set; }

    public string DisplayName => $"{InterfaceType}: {IpAddress} ({Name})";
}

/// <summary>Handoff 05: fila de la lista admin de dispositivos vinculados.</summary>
public class SyncDeviceItem
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTime? LastSeenAtUtc { get; set; }

    public string StatusText => string.Equals(Status, "Revoked", StringComparison.OrdinalIgnoreCase) ? "Revocado" : "Activo";

    public bool IsRevocable => string.Equals(Status, "Active", StringComparison.OrdinalIgnoreCase);

    public string LastSeenText => LastSeenAtUtc is null
        ? "Nunca sincronizó"
        : $"Última sync: {LastSeenAtUtc.Value.ToLocalTime():dd/MM/yyyy HH:mm}";

    public string DisplayName => string.IsNullOrWhiteSpace(Platform) ? Name : $"{Name} · {Platform}";
}

public partial class PairingQrViewModel : ObservableObject, IDisposable
{
    private readonly HttpClient _httpClient;

    [ObservableProperty]
    private string _serverName = Environment.MachineName;

    [ObservableProperty]
    private string _machineName = Environment.MachineName;

    [ObservableProperty]
    private string _ipAddress = "127.0.0.1";

    [ObservableProperty]
    private int _httpPort = 5000;

    [ObservableProperty]
    private int _httpsPort = 5001;

    [ObservableProperty]
    private bool _useHttps = true;

    public string HttpsStatusText => UseHttps
        ? $"HTTPS activo · Canal cifrado (puerto {HttpsPort})"
        : "HTTPS no disponible · QR remoto deshabilitado";

    [ObservableProperty]
    private string _fullUrl = "https://127.0.0.1:5001";

    [ObservableProperty]
    private string _qrPayload = "https://127.0.0.1:5001/?paired=true";

    /// <summary>Handoff 05: código legible para vincular desde internet (sin escanear el QR).</summary>
    [ObservableProperty]
    private string _pairingCode = string.Empty;

    [ObservableProperty]
    private DateTime? _pairingCodeExpiresAtUtc;

    /// <summary>Endpoint público configurado (Pairing:PublicEndpoint); vacío si solo hay LAN.</summary>
    [ObservableProperty]
    private string _remoteEndpoint = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isLoading = true;

    [ObservableProperty]
    private ObservableCollection<NetworkInterfaceItem> _availableInterfaces = new();

    [ObservableProperty]
    private NetworkInterfaceItem? _selectedInterface;

    [ObservableProperty]
    private bool _canManageDevices;

    [ObservableProperty]
    private string _devicesStatusMessage = string.Empty;

    public ObservableCollection<SyncDeviceItem> Devices { get; } = new();

    public event Action<string>? RequestClipboardCopy;

    public PairingQrViewModel(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
    }

    private string _pairingToken = string.Empty;

    public bool HasPairingCode => !string.IsNullOrWhiteSpace(PairingCode);

    public bool HasRemoteEndpoint => !string.IsNullOrWhiteSpace(RemoteEndpoint);

    public string PairingCodeStatusText => PairingCodeExpiresAtUtc is null
        ? string.Empty
        : $"Código activo · vence a las {PairingCodeExpiresAtUtc.Value.ToLocalTime():HH:mm}";

    public async Task InitializeAsync()
    {
        IsLoading = true;
        StatusMessage = "Obteniendo información de red...";

        try
        {
            var response = await _httpClient.GetAsync("api/pairing/info");
            if (response.IsSuccessStatusCode)
            {
                var info = await response.Content.ReadFromJsonAsync<PairingApiResponse>();
                if (info != null)
                {
                    ServerName = info.ServerName;
                    MachineName = info.MachineName;
                    HttpPort = info.HttpPort;
                    HttpsPort = info.HttpsPort;
                    UseHttps = info.IsHttpsEnabled;
                    PairingCode = info.PairingCode ?? string.Empty;
                    PairingCodeExpiresAtUtc = info.PairingCodeExpiresAtUtc;
                    RemoteEndpoint = info.RemoteEndpoint ?? string.Empty;

                    if (!string.IsNullOrEmpty(info.QrPayload))
                    {
                        var parts = info.QrPayload.Split(new[] { "pair=" }, StringSplitOptions.None);
                        if (parts.Length > 1)
                        {
                            var tokenPart = parts[1];
                            var amp = tokenPart.IndexOf('&');
                            if (amp > -1) tokenPart = tokenPart.Substring(0, amp);
                            _pairingToken = tokenPart;
                        }
                    }

                    AvailableInterfaces.Clear();
                    if (info.NetworkInterfaces != null)
                    {
                        foreach (var iface in info.NetworkInterfaces)
                        {
                            AvailableInterfaces.Add(new NetworkInterfaceItem
                            {
                                Name = iface.Name,
                                Description = iface.Description,
                                IpAddress = iface.IpAddress,
                                InterfaceType = iface.InterfaceType,
                                IsPrimary = iface.IsPrimary
                            });
                        }
                    }

                    var primary = AvailableInterfaces.FirstOrDefault(i => i.IsPrimary) 
                                  ?? AvailableInterfaces.FirstOrDefault();

                    if (primary != null)
                    {
                        SelectedInterface = primary;
                    }
                    else
                    {
                        IpAddress = info.PrimaryIpAddress ?? "127.0.0.1";
                        UpdateUrls();
                    }

                    StatusMessage = string.Empty;
                }
            }
            else
            {
                IpAddress = "127.0.0.1";
                UpdateUrls();
                StatusMessage = "No se pudo obtener la configuración de red remota.";
            }
        }
        catch
        {
            IpAddress = "127.0.0.1";
            UpdateUrls();
            StatusMessage = "No se pudo obtener la configuración de red remota.";
        }
        finally
        {
            IsLoading = false;
            await LoadDevicesAsync();
        }
    }

    partial void OnSelectedInterfaceChanged(NetworkInterfaceItem? value)
    {
        if (value != null)
        {
            IpAddress = value.IpAddress;
            UpdateUrls();
        }
    }

    [ObservableProperty]
    private int _activePort = 5001;

    partial void OnUseHttpsChanged(bool value)
    {
        UpdateUrls();
        OnPropertyChanged(nameof(HttpsStatusText));
    }

    partial void OnPairingCodeChanged(string value)
    {
        OnPropertyChanged(nameof(HasPairingCode));
    }

    partial void OnRemoteEndpointChanged(string value)
    {
        OnPropertyChanged(nameof(HasRemoteEndpoint));
    }

    partial void OnPairingCodeExpiresAtUtcChanged(DateTime? value)
    {
        OnPropertyChanged(nameof(PairingCodeStatusText));
    }

    private void UpdateUrls()
    {
        if (!UseHttps)
        {
            ActivePort = HttpPort;
            FullUrl = string.Empty;
            QrPayload = string.Empty;
            return;
        }

        var scheme = UseHttps ? "https" : "http";
        var port = UseHttps ? HttpsPort : HttpPort;
        ActivePort = port;
        FullUrl = $"{scheme}://{IpAddress}:{port}";
        
        var payload = $"{FullUrl}/?paired=true";
        if (!string.IsNullOrEmpty(_pairingToken))
        {
            payload += $"&pair={_pairingToken}";
        }
        QrPayload = payload;
    }

    /// <summary>
    /// Handoff 05: la lista de dispositivos exige rol Admin. Sin autorización (login o rol
    /// insuficiente) la sección se oculta en lugar de mostrar un error al operador.
    /// </summary>
    public async Task LoadDevicesAsync()
    {
        try
        {
            using var response = await _httpClient.GetAsync("api/sync/devices");
            if (!response.IsSuccessStatusCode)
            {
                CanManageDevices = false;
                DevicesStatusMessage = string.Empty;
                return;
            }

            var devices = await response.Content.ReadFromJsonAsync<SyncDeviceItem[]>();
            Devices.Clear();
            foreach (var device in (devices ?? Array.Empty<SyncDeviceItem>()).Where(device => device != null))
            {
                Devices.Add(device);
            }

            CanManageDevices = true;
            DevicesStatusMessage = Devices.Count == 0
                ? "Todavía no hay dispositivos vinculados."
                : $"{Devices.Count} dispositivo(s) vinculado(s).";
        }
        catch
        {
            CanManageDevices = false;
            DevicesStatusMessage = string.Empty;
        }
    }

    public async Task RevokeDeviceAsync(SyncDeviceItem device)
    {
        ArgumentNullException.ThrowIfNull(device);

        var revoked = false;
        try
        {
            using var response = await _httpClient.PostAsync($"api/sync/devices/{device.Id}/revoke", content: null);
            revoked = response.IsSuccessStatusCode;
        }
        catch
        {
            revoked = false;
        }

        await LoadDevicesAsync();
        DevicesStatusMessage = revoked
            ? $"Dispositivo '{device.Name}' revocado."
            : "No se pudo revocar el dispositivo.";
    }

    [ObservableProperty]
    private bool _isIpCopied;

    [ObservableProperty]
    private bool _isUrlCopied;

    [ObservableProperty]
    private bool _isCodeCopied;

    [ObservableProperty]
    private bool _isEndpointCopied;

    private CancellationTokenSource? _copyIpCts;
    private CancellationTokenSource? _copyUrlCts;
    private CancellationTokenSource? _copyCodeCts;
    private CancellationTokenSource? _copyEndpointCts;

    [RelayCommand]
    private async Task CopyIpAsync()
    {
        RequestClipboardCopy?.Invoke(IpAddress);
        IsIpCopied = true;
        _copyIpCts?.Cancel();
        _copyIpCts?.Dispose();
        _copyIpCts = new CancellationTokenSource();
        var token = _copyIpCts.Token;
        try
        {
            await Task.Delay(1800, token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsIpCopied = false;
            }
        }
    }

    [RelayCommand]
    private async Task CopyUrlAsync()
    {
        RequestClipboardCopy?.Invoke(FullUrl);
        IsUrlCopied = true;
        _copyUrlCts?.Cancel();
        _copyUrlCts?.Dispose();
        _copyUrlCts = new CancellationTokenSource();
        var token = _copyUrlCts.Token;
        try
        {
            await Task.Delay(1800, token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsUrlCopied = false;
            }
        }
    }

    [RelayCommand]
    private async Task CopyCodeAsync()
    {
        RequestClipboardCopy?.Invoke(PairingCode);
        IsCodeCopied = true;
        _copyCodeCts?.Cancel();
        _copyCodeCts?.Dispose();
        _copyCodeCts = new CancellationTokenSource();
        var token = _copyCodeCts.Token;
        try
        {
            await Task.Delay(1800, token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsCodeCopied = false;
            }
        }
    }

    [RelayCommand]
    private async Task CopyEndpointAsync()
    {
        RequestClipboardCopy?.Invoke(RemoteEndpoint);
        IsEndpointCopied = true;
        _copyEndpointCts?.Cancel();
        _copyEndpointCts?.Dispose();
        _copyEndpointCts = new CancellationTokenSource();
        var token = _copyEndpointCts.Token;
        try
        {
            await Task.Delay(1800, token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsEndpointCopied = false;
            }
        }
    }

    public void Dispose()
    {
        _copyIpCts?.Cancel();
        _copyIpCts?.Dispose();
        _copyIpCts = null;

        _copyUrlCts?.Cancel();
        _copyUrlCts?.Dispose();
        _copyUrlCts = null;

        _copyCodeCts?.Cancel();
        _copyCodeCts?.Dispose();
        _copyCodeCts = null;

        _copyEndpointCts?.Cancel();
        _copyEndpointCts?.Dispose();
        _copyEndpointCts = null;

        GC.SuppressFinalize(this);
    }

    private class PairingApiResponse
    {
        public string ServerName { get; set; } = string.Empty;
        public string MachineName { get; set; } = string.Empty;
        public string PrimaryIpAddress { get; set; } = string.Empty;
        public int HttpPort { get; set; } = 5000;
        public int HttpsPort { get; set; } = 5001;
        public bool IsHttpsEnabled { get; set; } = true;
        public string QrPayload { get; set; } = string.Empty;
        public string? PairingCode { get; set; }
        public DateTime? PairingCodeExpiresAtUtc { get; set; }
        public string? RemoteEndpoint { get; set; }
        public NetworkInterfaceItem[]? NetworkInterfaces { get; set; }
    }
}
