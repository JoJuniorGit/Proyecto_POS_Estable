using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Backend.API.Services;

public class NetworkInterfaceInfo
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string InterfaceType { get; set; } = string.Empty;
    public bool IsPrimary { get; set; }
}

public class ServerPairingInfo
{
    public string ServerName { get; set; } = string.Empty;
    public string MachineName { get; set; } = string.Empty;
    public string PrimaryIpAddress { get; set; } = string.Empty;
    public int HttpPort { get; set; } = 5000;
    public int HttpsPort { get; set; } = 5001;
    public string PrimaryHttpUrl { get; set; } = string.Empty;
    public string PrimaryHttpsUrl { get; set; } = string.Empty;
    public bool IsHttpsEnabled { get; set; }
    public List<NetworkInterfaceInfo> NetworkInterfaces { get; set; } = new();
    public string QrPayload { get; set; } = string.Empty;

    /// <summary>Handoff 05: código legible de 8 caracteres que resuelve al mismo secreto del QR.</summary>
    public string PairingCode { get; set; } = string.Empty;

    public DateTime? PairingCodeExpiresAtUtc { get; set; }

    /// <summary>Endpoint público configurado (Pairing:PublicEndpoint); vacío si solo hay LAN.</summary>
    public string RemoteEndpoint { get; set; } = string.Empty;
}

public enum PairingSecretStatus
{
    Invalid = 0,
    Ready = 1,
    Locked = 2,
    Expired = 3,
    Exhausted = 4
}

public interface INetworkDiscoveryService
{
    ServerPairingInfo GetPairingInfo(int httpPort = 5000, int httpsPort = 5001, bool isHttpsEnabled = true);
    List<NetworkInterfaceInfo> GetPhysicalIPv4Interfaces();

    /// <summary>Estado del secreto (token del QR o código corto) sin consumirlo.</summary>
    PairingSecretStatus InspectPairingSecret(string? secret);

    /// <summary>Consume un uso del secreto de forma atómica. Acepta token o código corto.</summary>
    bool TryClaimPairingSecret(string? secret);

    /// <summary>Registra un intento fallido contra el código; true cuando alcanza el bloqueo.</summary>
    bool RegisterFailedPairingAttempt(string? secret);
}

public class NetworkDiscoveryService : INetworkDiscoveryService
{
    private static readonly string[] VirtualKeywords = new[]
    {
        "virtual", "hyper-v", "wsl", "docker", "vmware", "vethernet",
        "default switch", "bluetooth", "npcap", "tailscale", "zerotier",
        "wireguard", "vpn", "loopback", "pseudo", "teredo", "isatap"
    };

    // 8.9-M4: token de emparejamiento efímero de un solo uso. El QR ya no es una URL estática:
    // incorpora un secreto aleatorio (192 bits) de corta vida y consumo único, de modo que un QR
    // fotografiado o capturado en la LAN no pueda reutilizarse para emparejar otro dispositivo.
    // Handoff 05: el mismo secreto se expone como código legible de 8 caracteres para el vínculo
    // manual por internet; ambos caminos consumen la misma sesión.
    private const int PairingTokenKeyBytes = 24;
    private const int PairingCodeLength = 8;
    private const string PairingCodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int DefaultPairingTtlMinutes = 10;
    private const int DefaultPairingMaxUses = 1;
    private const int DefaultPairingMaxFailedAttempts = 5;

    private readonly ConcurrentDictionary<string, PairingTokenEntry> _pairingTokens = new();
    private readonly TimeSpan _pairingTtl;
    private readonly int _pairingMaxUses;
    private readonly int _pairingMaxFailedAttempts;
    private readonly string _publicEndpoint;

    /// <summary>Constructor sin configuración para tests y usos directos (defaults seguros).</summary>
    public NetworkDiscoveryService()
        : this(null)
    {
    }

    public NetworkDiscoveryService(Microsoft.Extensions.Configuration.IConfiguration? configuration)
    {
        var ttlMinutes = configuration?.GetValue<int?>("Pairing:CodeTtlMinutes");
        _pairingTtl = TimeSpan.FromMinutes(ttlMinutes ?? DefaultPairingTtlMinutes);
        var maxUses = configuration?.GetValue<int?>("Pairing:MaxUses");
        _pairingMaxUses = Math.Max(1, maxUses ?? DefaultPairingMaxUses);
        var maxFailed = configuration?.GetValue<int?>("Pairing:MaxFailedAttempts");
        _pairingMaxFailedAttempts = Math.Max(1, maxFailed ?? DefaultPairingMaxFailedAttempts);
        _publicEndpoint = (configuration?["Pairing:PublicEndpoint"] ?? string.Empty).Trim().TrimEnd('/');
    }

    private sealed class PairingTokenEntry
    {
        public required DateTime CreatedUtc { get; init; }
        public required string Code { get; init; }
        public int UsesConsumed { get; init; }
        public int FailedAttempts { get; init; }
        public DateTime? LockedUntilUtc { get; init; }
    }

    private static string CreatePairingToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(PairingTokenKeyBytes));

    private static string CreatePairingCode()
    {
        Span<char> buffer = stackalloc char[PairingCodeLength + 1];
        for (var i = 0; i < PairingCodeLength; i++)
        {
            // El guion a mitad de código facilita la lectura sin cambiar el secreto.
            buffer[i < PairingCodeLength / 2 ? i : i + 1] = PairingCodeAlphabet[RandomNumberGenerator.GetInt32(PairingCodeAlphabet.Length)];
        }

        buffer[PairingCodeLength / 2] = '-';
        return new string(buffer);
    }

    private static string NormalizeCode(string code)
        => new string(code.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private void PrunePairingTokens()
    {
        var cutoff = DateTime.UtcNow - _pairingTtl;
        foreach (var kvp in _pairingTokens)
        {
            // Estrictamente anterior: con TTL 0 la entrada recién creada se conserva y el
            // estado reportado es Expired (no Invalid), lo que hace observable el vencimiento.
            if (kvp.Value.CreatedUtc < cutoff)
            {
                _pairingTokens.TryRemove(kvp.Key, out _);
            }
        }
    }

    private bool TryResolveSecret(string? secret, out string token, out PairingTokenEntry entry)
    {
        token = string.Empty;
        entry = null!;
        if (string.IsNullOrWhiteSpace(secret)) return false;

        var candidate = secret.Trim();
        if (_pairingTokens.TryGetValue(candidate, out var direct))
        {
            token = candidate;
            entry = direct;
            return true;
        }

        var normalized = NormalizeCode(candidate);
        if (normalized.Length == 0) return false;

        foreach (var kvp in _pairingTokens)
        {
            if (string.Equals(NormalizeCode(kvp.Value.Code), normalized, StringComparison.Ordinal))
            {
                token = kvp.Key;
                entry = kvp.Value;
                return true;
            }
        }

        return false;
    }

    private bool IsUsable(PairingTokenEntry entry, DateTime now)
        => now - entry.CreatedUtc < _pairingTtl
           && (entry.LockedUntilUtc is null || now >= entry.LockedUntilUtc)
           && entry.UsesConsumed < _pairingMaxUses;

    private (string Token, PairingTokenEntry Entry) GetOrCreatePairingSession()
    {
        PrunePairingTokens();
        var now = DateTime.UtcNow;

        // Reutilizar la sesión vigente: si el cajero reabre el diálogo QR o el cliente reintenta
        // GET /info, el código mostrado sigue siendo válido hasta agotar usos o vencer.
        foreach (var kvp in _pairingTokens)
        {
            if (IsUsable(kvp.Value, now))
            {
                return (kvp.Key, kvp.Value);
            }
        }

        var token = CreatePairingToken();
        var entry = new PairingTokenEntry
        {
            CreatedUtc = now,
            Code = CreatePairingCode()
        };
        _pairingTokens[token] = entry;
        Core.Logging.AppLogger.LogSecurityAudit(
            $"[PAIRING_CODE_ISSUED] session={SessionTag(token)} expiresAtUtc={now + _pairingTtl:O} maxUses={_pairingMaxUses}.");
        return (token, entry);
    }

    private static string SessionTag(string token)
        => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)))[..8];

    public PairingSecretStatus InspectPairingSecret(string? secret)
    {
        PrunePairingTokens();
        if (!TryResolveSecret(secret, out _, out var entry)) return PairingSecretStatus.Invalid;

        var now = DateTime.UtcNow;
        if (now - entry.CreatedUtc >= _pairingTtl) return PairingSecretStatus.Expired;
        if (entry.LockedUntilUtc is not null && now < entry.LockedUntilUtc) return PairingSecretStatus.Locked;
        if (entry.UsesConsumed >= _pairingMaxUses) return PairingSecretStatus.Exhausted;
        return PairingSecretStatus.Ready;
    }

    public bool TryClaimPairingSecret(string? secret)
    {
        PrunePairingTokens();
        if (!TryResolveSecret(secret, out var token, out var entry)) return false;

        while (true)
        {
            var now = DateTime.UtcNow;
            if (!IsUsable(entry, now)) return false;

            var updated = new PairingTokenEntry
            {
                CreatedUtc = entry.CreatedUtc,
                Code = entry.Code,
                UsesConsumed = entry.UsesConsumed + 1,
                FailedAttempts = entry.FailedAttempts,
                LockedUntilUtc = entry.LockedUntilUtc
            };

            if (_pairingTokens.TryUpdate(token, updated, entry)) return true;

            // Carrera perdida: otro reclamante consumió el secreto primero.
            if (!_pairingTokens.TryGetValue(token, out entry!)) return false;
        }
    }

    public bool RegisterFailedPairingAttempt(string? secret)
    {
        PrunePairingTokens();
        if (!TryResolveSecret(secret, out var token, out var entry)) return false;

        while (true)
        {
            var attempts = entry.FailedAttempts + 1;
            var locked = attempts >= _pairingMaxFailedAttempts;
            var updated = new PairingTokenEntry
            {
                CreatedUtc = entry.CreatedUtc,
                Code = entry.Code,
                UsesConsumed = entry.UsesConsumed,
                FailedAttempts = attempts,
                // El bloqueo dura lo que reste de la sesión: el código no se puede adivinar.
                LockedUntilUtc = locked ? entry.CreatedUtc + _pairingTtl : entry.LockedUntilUtc
            };

            if (_pairingTokens.TryUpdate(token, updated, entry))
            {
                if (locked)
                {
                    Core.Logging.AppLogger.LogSecurityAudit(
                        $"[PAIRING_CODE_LOCKED] session={SessionTag(token)} attempts={attempts}.");
                }

                return locked;
            }

            if (!_pairingTokens.TryGetValue(token, out entry!)) return false;
        }
    }

    public ServerPairingInfo GetPairingInfo(int httpPort = 5000, int httpsPort = 5001, bool isHttpsEnabled = true)
    {
        var machineName = Environment.MachineName;
        var interfaces = GetPhysicalIPv4Interfaces();

        // Elegir la interfaz primaria: preferir Wi-Fi o Ethernet activa con IP privada RFC 1918
        var primary = interfaces.FirstOrDefault(i => i.IsPrimary) 
                      ?? interfaces.FirstOrDefault() 
                      ?? new NetworkInterfaceInfo
                      {
                          Name = "Loopback",
                          Description = "Localhost",
                          IpAddress = "127.0.0.1",
                          InterfaceType = "Loopback",
                          IsPrimary = true
                      };

        var primaryIp = primary.IpAddress;
        var httpUrl = $"http://{primaryIp}:{httpPort}";
        var httpsUrl = isHttpsEnabled ? $"https://{primaryIp}:{httpsPort}" : string.Empty;

        // 8.9-M4: el QR incorpora el secreto efímero de emparejamiento (single-use). No se
        // publica un QR remoto cuando falta TLS: el claim remoto se rechaza por política.
        // Handoff 05: si hay endpoint público configurado, el QR apunta a internet; el vínculo
        // manual LAN sigue mostrando la URL privada en PrimaryHttpsUrl.
        var session = isHttpsEnabled ? GetOrCreatePairingSession() : ((string, PairingTokenEntry)?)null;
        var qrBase = !string.IsNullOrEmpty(_publicEndpoint) ? _publicEndpoint : httpsUrl;

        return new ServerPairingInfo
        {
            ServerName = machineName,
            MachineName = machineName,
            PrimaryIpAddress = primaryIp,
            HttpPort = httpPort,
            HttpsPort = httpsPort,
            PrimaryHttpUrl = httpUrl,
            PrimaryHttpsUrl = httpsUrl,
            IsHttpsEnabled = isHttpsEnabled,
            NetworkInterfaces = interfaces,
            QrPayload = isHttpsEnabled ? $"{qrBase}/?paired=true&pair={session!.Value.Item1}" : string.Empty,
            PairingCode = session?.Item2.Code ?? string.Empty,
            PairingCodeExpiresAtUtc = session is null ? null : session.Value.Item2.CreatedUtc + _pairingTtl,
            RemoteEndpoint = _publicEndpoint
        };
    }

    public List<NetworkInterfaceInfo> GetPhysicalIPv4Interfaces()
    {
        var results = new List<NetworkInterfaceInfo>();

        try
        {
            var allInterfaces = NetworkInterface.GetAllNetworkInterfaces();

            foreach (var adapter in allInterfaces)
            {
                if (adapter.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                var nameLower = adapter.Name.ToLowerInvariant();
                var descLower = adapter.Description.ToLowerInvariant();

                // Filtrar adaptadores virtuales
                if (VirtualKeywords.Any(k => nameLower.Contains(k) || descLower.Contains(k)))
                    continue;

                var ipProps = adapter.GetIPProperties();
                foreach (var unicast in ipProps.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var ip = unicast.Address.ToString();

                        // Ignorar loopback y APIPA (169.254.x.x)
                        if (ip.StartsWith("127.") || ip.StartsWith("169.254."))
                            continue;

                        // Verificar que sea una IP privada válida (RFC 1918)
                        if (IsPrivateIPv4(unicast.Address))
                        {
                            var typeStr = adapter.NetworkInterfaceType switch
                            {
                                NetworkInterfaceType.Wireless80211 => "Wi-Fi",
                                NetworkInterfaceType.Ethernet => "Ethernet",
                                _ => adapter.NetworkInterfaceType.ToString()
                            };

                            results.Add(new NetworkInterfaceInfo
                            {
                                Name = adapter.Name,
                                Description = adapter.Description,
                                IpAddress = ip,
                                InterfaceType = typeStr,
                                IsPrimary = false
                            });
                        }
                    }
                }
            }

            // Marcar la primaria (dar prioridad a Wi-Fi primero para comanderas móviles, luego Ethernet)
            var primaryCandidate = results.FirstOrDefault(r => r.InterfaceType == "Wi-Fi") 
                                   ?? results.FirstOrDefault(r => r.InterfaceType == "Ethernet") 
                                   ?? results.FirstOrDefault();

            if (primaryCandidate != null)
            {
                primaryCandidate.IsPrimary = true;
            }
        }
        catch (Exception ex)
        {
            // 8B-B4: catch vacío convertido en aviso (se devuelve lo recopilado hasta el fallo).
            Core.Logging.AppLogger.LogWarn($"[NETWORK_DISCOVERY] Error recopilando interfaces de red: {ex.Message}");
        }

        return results;
    }

    private static bool IsPrivateIPv4(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4) return false;

        // 10.0.0.0/8
        if (bytes[0] == 10) return true;

        // 172.16.0.0/12 (172.16.0.0 - 172.31.255.255)
        if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;

        // 192.168.0.0/16
        if (bytes[0] == 192 && bytes[1] == 168) return true;

        return false;
    }
}
