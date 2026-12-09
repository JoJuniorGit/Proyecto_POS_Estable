using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public class DiscoveredServer
{
    public string IpAddress { get; set; } = string.Empty;
    public int Port { get; set; } = ServerPortResolver.HttpsPort;
    public string BaseUrl { get; set; } = string.Empty;
    public string MachineName { get; set; } = string.Empty;
    public string Service { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public bool IsHealthy { get; set; }
    public long ResponseTimeMs { get; set; }
    public string? CertThumbprint { get; set; }
    public string? CertIssuer { get; set; }
    public DateTime? CertNotAfterUtc { get; set; }

    public string DisplayTitle => string.IsNullOrWhiteSpace(MachineName) 
        ? $"Servidor POS ({IpAddress})" 
        : $"{MachineName} ({IpAddress})";
}

public interface ISubnetScannerService
{
    Task<DiscoveredServer?> ProbeSingleHostAsync(string hostOrIp, int port = 5001, int timeoutMs = 600, CancellationToken ct = default);
    Task<List<DiscoveredServer>> ScanSubnetAsync(IProgress<int>? progress = null, bool force = false, CancellationToken ct = default);
    Task<DiscoveredServer?> QuickDiscoverAsync(string? preferredHostOrIp = null, CancellationToken ct = default);
}

public class SubnetScannerService : ISubnetScannerService
{
    private static readonly HttpClient SharedScannerClient = new HttpClient(CreateScannerHandler())
    {
        Timeout = TimeSpan.FromSeconds(4)
    };

    // 15C/S7-S8: el descubrimiento solo observa el certificado presentado; jamás persiste ni
    // confirma pins. La decisión Case A/B se toma al conectar con el servidor elegido.
    private static readonly HttpClient DiscoveryClient = new HttpClient(CreateDiscoveryHandler())
    {
        Timeout = TimeSpan.FromSeconds(4)
    };

    private static readonly ConcurrentDictionary<string, CapturedCertificate> CapturedCertificates = new(StringComparer.OrdinalIgnoreCase);

    private sealed record CapturedCertificate(string Thumbprint, string Issuer, DateTime? NotAfterUtc);

    /// <summary>
    /// 8.212-WU6: the TLS callback must receive an <see cref="HttpRequestMessage"/> to resolve the
    /// host used by the TOFU pin. <c>SocketsHttpHandler.SslOptions</c> supplies an <c>SslStream</c>
    /// instead, so the previous callback never reached <see cref="CertificatePinning"/> and every
    /// self-signed local server failed the automatic/manual probe. HttpClientHandler preserves the
    /// request-aware callback contract.
    /// </summary>
    internal static HttpClientHandler CreateScannerHandler()
    {
        var handler = new HttpClientHandler();
        handler.ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
        {
            if (request?.RequestUri is not { } uri)
            {
                return errors == System.Net.Security.SslPolicyErrors.None;
            }

            // El callback TLS real siempre entrega certificado; el caso nulo conserva el contrato
            // request-aware del handler sin debilitar la validación de certificados presentados.
            if (certificate is null)
            {
                return errors == System.Net.Security.SslPolicyErrors.None;
            }

            return CertificatePinning.IsTrusted(uri.Host, certificate, errors, uri.Port);
        };
        return handler;
    }

    internal static HttpClientHandler CreateDiscoveryHandler()
    {
        var handler = new HttpClientHandler();
        handler.ServerCertificateCustomValidationCallback = (request, certificate, _, _) =>
        {
            if (request?.RequestUri is { } uri && certificate is not null)
            {
                var certificate2 = certificate as X509Certificate2;
                CapturedCertificates[BuildCertificateKey(uri.Host, uri.Port)] = new CapturedCertificate(
                    Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256)),
                    certificate2?.Issuer ?? certificate.Issuer,
                    certificate2?.NotAfter.ToUniversalTime());
            }

            // Sondeo de descubrimiento: acepta para leer /api/health y difiere la decisión de pin.
            return true;
        };
        return handler;
    }

    private static string BuildCertificateKey(string host, int port) => $"{host}:{port}";

    private static readonly string[] VirtualKeywords = new[]
    {
        "virtual", "hyper-v", "wsl", "docker", "vmware", "vethernet",
        "default switch", "bluetooth", "npcap", "tailscale", "zerotier",
        "wireguard", "vpn", "loopback"
    };

    private DateTime _lastScanUtc = DateTime.MinValue;
    private List<DiscoveredServer> _lastScanResults = new();
    private readonly object _lock = new object();

    public Task<DiscoveredServer?> ProbeSingleHostAsync(string hostOrIp, int port = 5001, int timeoutMs = 1500, CancellationToken ct = default)
        => ProbeSingleHostCoreAsync(hostOrIp, port, timeoutMs, SharedScannerClient, captureCertificate: false, ct);

    private async Task<DiscoveredServer?> ProbeSingleHostCoreAsync(
        string hostOrIp, int port, int timeoutMs, HttpClient client, bool captureCertificate, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(hostOrIp)) return null;

        var raw = hostOrIp.Trim();
        var scheme = "https";
        if (raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "https";
            raw = raw.Substring(8);
        }
        else if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "http";
            raw = raw.Substring(7);
        }

        int targetPort = port;
        string cleanHost = raw;
        if (cleanHost.Contains("/"))
        {
            cleanHost = cleanHost.Substring(0, cleanHost.IndexOf('/'));
        }

        if (cleanHost.Contains(":"))
        {
            var parts = cleanHost.Split(':');
            cleanHost = parts[0];
            if (parts.Length > 1 && int.TryParse(parts[1], out int parsedPort))
            {
                targetPort = parsedPort;
            }
        }

        // 8.16-ALTO-2: HTTP solo se admite hacia loopback (localhost/127.0.0.1/::1); todo host remoto exige HTTPS.
        bool isLoopback = cleanHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) || cleanHost.Equals("127.0.0.1");
        if (!isLoopback && IPAddress.TryParse(cleanHost, out var ipAddress))
        {
            isLoopback = IPAddress.IsLoopback(ipAddress);
        }

        if (scheme == "http" && !isLoopback)
        {
            return null;
        }

        var targetUrl = $"{scheme}://{cleanHost}:{targetPort}/api/health";
        var sw = Stopwatch.StartNew();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        try
        {
            if (captureCertificate)
            {
                CapturedCertificates.TryRemove(BuildCertificateKey(cleanHost, targetPort), out _);
            }

            using var response = await client.GetAsync(targetUrl, cts.Token).ConfigureAwait(false);
            sw.Stop();

            if (response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var machine = cleanHost;
                var version = "1.0.0";
                var status = "Healthy";
                var service = "Proyecto_POS_Server";

                if (!string.IsNullOrWhiteSpace(content))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(content);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("machineName", out var mElem)) machine = mElem.GetString() ?? cleanHost;
                        if (root.TryGetProperty("service", out var srvElem)) service = srvElem.GetString() ?? "Proyecto_POS_Server";
                        if (root.TryGetProperty("version", out var vElem)) version = vElem.GetString() ?? "1.0.0";
                        if (root.TryGetProperty("status", out var sElem)) status = sElem.GetString() ?? "Healthy";
                    }
                    catch { }
                }

                var discovered = new DiscoveredServer
                {
                    IpAddress = cleanHost,
                    Port = targetPort,
                    BaseUrl = $"{scheme}://{cleanHost}:{targetPort}/",
                    MachineName = machine,
                    Service = service,
                    Version = version,
                    IsHealthy = status.Equals("Healthy", StringComparison.OrdinalIgnoreCase),
                    ResponseTimeMs = sw.ElapsedMilliseconds
                };

                if (captureCertificate
                    && CapturedCertificates.TryRemove(BuildCertificateKey(cleanHost, targetPort), out var captured))
                {
                    discovered.CertThumbprint = captured.Thumbprint;
                    discovered.CertIssuer = captured.Issuer;
                    discovered.CertNotAfterUtc = captured.NotAfterUtc;
                }

                return discovered;
            }
        }
        catch
        {
            // Host unreachable or timeout
        }

        return null;
    }

    public async Task<DiscoveredServer?> QuickDiscoverAsync(string? preferredHostOrIp = null, CancellationToken ct = default)
    {
        // Paso 0: Probar IP preferida / anterior si existe
        if (!string.IsNullOrWhiteSpace(preferredHostOrIp))
        {
            var cachedProbe = await ProbeSingleHostCoreAsync(
                preferredHostOrIp, ServerPortResolver.Resolve(preferredHostOrIp), 400, DiscoveryClient, captureCertificate: true, ct).ConfigureAwait(false);
            if (cachedProbe != null)
                return cachedProbe;
        }

        // Paso 1: Probar localhost
        var localProbe = await ProbeSingleHostCoreAsync(
            "127.0.0.1", ServerPortResolver.HttpsPort, 400, DiscoveryClient, captureCertificate: true, ct).ConfigureAwait(false);
        if (localProbe != null)
            return localProbe;

        // Paso 2: Escanear subred
        var discovered = await ScanSubnetAsync(force: false, ct: ct).ConfigureAwait(false);
        return discovered.FirstOrDefault();
    }

    public async Task<List<DiscoveredServer>> ScanSubnetAsync(IProgress<int>? progress = null, bool force = false, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!force && DateTime.UtcNow - _lastScanUtc < TimeSpan.FromSeconds(60) && _lastScanResults.Any())
            {
                progress?.Report(100);
                return _lastScanResults.ToList();
            }
        }

        var candidateIps = GetLocalSubnetCandidateIps();
        if (!candidateIps.Any())
        {
            progress?.Report(100);
            return new List<DiscoveredServer>();
        }

        var foundServers = new ConcurrentBag<DiscoveredServer>();
        int total = candidateIps.Count;
        int completed = 0;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = 32,
            CancellationToken = ct
        };

        try
        {
            await Parallel.ForEachAsync(candidateIps, parallelOptions, async (ip, token) =>
            {
                var result = await ProbeSingleHostCoreAsync(
                    ip, ServerPortResolver.Resolve(ip), 500, DiscoveryClient, captureCertificate: true, token).ConfigureAwait(false);
                if (result != null)
                {
                    foundServers.Add(result);
                }

                var count = Interlocked.Increment(ref completed);
                var pct = (int)((count * 100.0) / total);
                progress?.Report(pct);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }

        var results = foundServers.OrderBy(s => s.ResponseTimeMs).ToList();
        lock (_lock)
        {
            _lastScanUtc = DateTime.UtcNow;
            _lastScanResults = results;
        }

        progress?.Report(100);
        return results;
    }

    private List<string> GetLocalSubnetCandidateIps()
    {
        var ips = new List<string>();

        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces();

            foreach (var adapter in interfaces)
            {
                if (adapter.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                var name = adapter.Name.ToLowerInvariant();
                var desc = adapter.Description.ToLowerInvariant();

                if (VirtualKeywords.Any(k => name.Contains(k) || desc.Contains(k)))
                    continue;

                var ipProps = adapter.GetIPProperties();
                foreach (var unicast in ipProps.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var ip = unicast.Address.ToString();
                        if (ip.StartsWith("127.") || ip.StartsWith("169.254."))
                            continue;

                        // Extraer prefijo de subred /24 estándar
                        var lastDot = ip.LastIndexOf('.');
                        if (lastDot > 0)
                        {
                            var subnetPrefix = ip.Substring(0, lastDot);
                            for (int i = 1; i <= 254; i++)
                            {
                                ips.Add($"{subnetPrefix}.{i}");
                            }
                        }
                    }
                }
            }
        }
        catch { }

        return ips.Distinct().ToList();
    }

    public static bool IsPrivateOrLocalAddress(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;

        if (System.Net.IPAddress.TryParse(host, out var ip))
        {
            if (System.Net.IPAddress.IsLoopback(ip)) return true;

            var bytes = ip.GetAddressBytes();
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                // 10.0.0.0/8
                if (bytes[0] == 10) return true;
                // 172.16.0.0/12
                if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
                // 192.168.0.0/16
                if (bytes[0] == 192 && bytes[1] == 168) return true;
                // 169.254.0.0/16 (Link Local)
                if (bytes[0] == 169 && bytes[1] == 254) return true;
            }
            else if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                // IPv6 link local (fe80::/10) or unique local (fc00::/7)
                if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (bytes[0] & 0xFE) == 0xFC) return true;
            }
        }

        return false;
    }
}
