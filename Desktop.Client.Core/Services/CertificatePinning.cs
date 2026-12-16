using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using Core.Logging;

namespace Desktop.Client.Services;

public interface ICertificatePinStore
{
    IReadOnlyDictionary<string, string> Load();
    void Save(IReadOnlyDictionary<string, string> pins);
}

public sealed class DpapiCertificatePinStore : ICertificatePinStore
{
    public static readonly string DefaultFilePath = ClientDataPaths.GetDefaultFilePath("certificate-pins.dat");

    private readonly string _filePath;

    public DpapiCertificatePinStore(string? filePath = null)
    {
        _filePath = filePath ?? DefaultFilePath;
        if (filePath is null)
        {
            ClientDataPaths.MigrateLegacyFileIfNeeded(DefaultFilePath, "certificate-pins.dat");
        }
    }

    public IReadOnlyDictionary<string, string> Load()
    {
        var pins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (!File.Exists(_filePath))
            {
                return pins;
            }

            byte[] protectedBytes = File.ReadAllBytes(_filePath);
            byte[] plainBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(plainBytes);

            if (stored != null)
            {
                foreach (var pair in stored)
                {
                    pins[pair.Key] = pair.Value;
                }
            }
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"[SECURITY] Error al cargar pins TLS persistidos; se exige re-confirmación explícita: {ex.Message}", nameof(DpapiCertificatePinStore));
        }

        return pins;
    }

    public void Save(IReadOnlyDictionary<string, string> pins)
    {
        try
        {
            string? directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>(pins, StringComparer.OrdinalIgnoreCase));
            byte[] protectedBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(_filePath, protectedBytes);
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"[SECURITY] Error al persistir pins TLS con DPAPI; el pin queda activo solo en memoria: {ex.Message}", nameof(DpapiCertificatePinStore));
        }
    }
}

/// <summary>
/// Datos que se muestran al operador en el primer contacto manual con un servidor que presenta
/// un certificado no validado por la cadena del sistema (Case B). Nunca se persiste sin aprobación.
/// </summary>
public sealed record CertificatePromptInfo(
    string Host,
    int Port,
    string ThumbprintFormatted,
    string Issuer,
    DateTime NotAfterUtc)
{
    public string Endpoint => Port > 0 ? $"{Host}:{Port}" : Host;

    public string NotAfterDisplay => NotAfterUtc == DateTime.MinValue
        ? "Desconocida"
        : NotAfterUtc.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
}

public sealed class CertificatePinValidator
{
    private readonly ConcurrentDictionary<string, string> _knownThumbprints = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _expectedThumbprints = new(StringComparer.OrdinalIgnoreCase);
    private readonly ICertificatePinStore _store;
    private readonly object _sync = new();
    private volatile Func<CertificatePromptInfo, bool>? _confirmationPrompt;
    private string? _lastFailure;

    public CertificatePinValidator(ICertificatePinStore store, Func<CertificatePromptInfo, bool>? confirmationPrompt = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _confirmationPrompt = confirmationPrompt;

        foreach (var pair in store.Load())
        {
            var normalized = NormalizeThumbprint(pair.Value);
            if (normalized is null)
            {
                // Lote 15 cambió el pin a SHA-256; un pin con formato viejo (p. ej. SHA-1)
                // jamás puede coincidir y bloquearía el host para siempre. Se descarta y el
                // primer contacto vuelve a exigir confirmación explícita.
                ClientStateLogger.LogWarning(
                    $"[SECURITY] Pin TLS persistido con formato inválido u obsoleto descartado para {pair.Key}; se exigirá re-confirmación explícita.",
                    nameof(CertificatePinValidator));
                continue;
            }

            _knownThumbprints.TryAdd(pair.Key, normalized);
        }
    }

    /// <summary>Último rechazo TLS con detalle esperado vs recibido (para el estado de conexión).</summary>
    public string? LastFailure => Volatile.Read(ref _lastFailure);

    public void SetConfirmationPrompt(Func<CertificatePromptInfo, bool>? confirmationPrompt)
        => _confirmationPrompt = confirmationPrompt;

    /// <summary>Case A: huella conocida de antemano (QR/emparejamiento).</summary>
    public void SetExpectedThumbprint(string host, string? thumbprint)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return;
        }

        // Un valor inválido se conserva como sentinel vacío para rechazar en vez de degradar a Case B.
        _expectedThumbprints[host] = NormalizeThumbprint(thumbprint) ?? string.Empty;
    }

    public void ClearExpectedThumbprint(string host)
    {
        if (!string.IsNullOrWhiteSpace(host))
        {
            _expectedThumbprints.TryRemove(host, out _);
        }
    }

    public void ClearLastFailure() => Volatile.Write(ref _lastFailure, null);

    /// <summary>
    /// 15C: rotación del certificado del servidor (reinstalación, cambio de contraseña del pfx
    /// o reset manual). Elimina el pin persistido y cualquier huella esperada del host para que
    /// el próximo contacto vuelva a exigir confirmación explícita en vez de quedar bloqueado.
    /// </summary>
    public bool ForgetHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        lock (_sync)
        {
            _expectedThumbprints.TryRemove(host, out _);
            if (!_knownThumbprints.TryRemove(host, out _))
            {
                return false;
            }

            _store.Save(new Dictionary<string, string>(_knownThumbprints, StringComparer.OrdinalIgnoreCase));
            return true;
        }
    }

    public bool IsTrusted(string host, X509Certificate? cert, SslPolicyErrors errors, int port = 0)
    {
        if (string.IsNullOrWhiteSpace(host) || cert is null)
        {
            SetFailure("[SECURITY] El servidor no presentó un certificado TLS válido; conexión rechazada.");
            return false;
        }

        var received = Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));

        // Case A / S7 + N1: la huella esperada del QR/emparejamiento manda sobre cualquier pin
        // persistido; un pin viejo coincidente no puede aceptar un certificado distinto.
        if (_expectedThumbprints.TryGetValue(host, out var expected))
        {
            if (!ThumbprintsMatch(expected, received))
            {
                SetFailure(
                    $"[SECURITY] El certificado TLS de {host} no coincide con la huella del emparejamiento. " +
                    $"Esperado: {FormatThumbprint(expected)}. Recibido: {FormatThumbprint(received)}. " +
                    "Re-paree la terminal o use 'Olvidar certificado' en Configuración de Servidor POS.");
                return false;
            }

            // Un pin existente debe coincidir también: un QR nuevo no puede re-pinear en silencio.
            if (_knownThumbprints.TryGetValue(host, out var pinnedForExpected))
            {
                if (!ThumbprintsMatch(pinnedForExpected, received))
                {
                    SetFailure(
                        $"[SECURITY] El certificado TLS de {host} no coincide con el pin guardado. " +
                        $"Esperado: {FormatThumbprint(pinnedForExpected)}. Recibido: {FormatThumbprint(received)}. " +
                        "Re-paree la terminal o use 'Olvidar certificado' en Configuración de Servidor POS.");
                    return false;
                }

                return true;
            }

            PersistPin(host, received);
            return true;
        }

        // Case C / S9: un pin persistido manda siempre; SslPolicyErrors.None no lo salta.
        if (_knownThumbprints.TryGetValue(host, out var pinned))
        {
            if (ThumbprintsMatch(pinned, received))
            {
                return true;
            }

            SetFailure(
                $"[SECURITY] El certificado TLS de {host} no coincide con el pin guardado. " +
                $"Esperado: {FormatThumbprint(pinned)}. Recibido: {FormatThumbprint(received)}. " +
                "Re-paree la terminal o use 'Olvidar certificado' en Configuración de Servidor POS.");
            return false;
        }

        // Cadena validada por el sistema operativo: no es TOFU, no se persiste pin.
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (!SubnetScannerService.IsPrivateOrLocalAddress(host))
        {
            SetFailure(
                $"[SECURITY] El certificado TLS de {host} no es de confianza. " +
                $"Emisor: {cert.Issuer}. Recibido: {FormatThumbprint(received)}.");
            return false;
        }

        // Case B / S8: primer contacto manual en LAN. Exige confirmación explícita; sin prompt se rechaza.
        var prompt = _confirmationPrompt;
        if (prompt is null)
        {
            SetFailure(
                $"[SECURITY] Primer contacto con {host} sin pin TLS y sin confirmación interactiva; " +
                $"conexión rechazada. Huella recibida: {FormatThumbprint(received)}.");
            return false;
        }

        var notAfter = cert is X509Certificate2 certificate2
            ? certificate2.NotAfter.ToUniversalTime()
            : DateTime.MinValue;
        var promptInfo = new CertificatePromptInfo(
            host,
            port,
            FormatThumbprint(received),
            cert.Issuer,
            notAfter);

        bool approved;
        try
        {
            approved = prompt(promptInfo);
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogWarning($"[SECURITY] La confirmación TLS del operador falló: {ex.Message}", nameof(CertificatePinValidator));
            approved = false;
        }

        if (!approved)
        {
            SetFailure(
                $"[SECURITY] El operador no confirmó la huella TLS de {host}; conexión rechazada. " +
                $"Recibido: {FormatThumbprint(received)}.");
            return false;
        }

        PersistPin(host, received);
        return true;
    }

    private void PersistPin(string host, string thumbprint)
    {
        lock (_sync)
        {
            _knownThumbprints[host] = thumbprint;
            _store.Save(new Dictionary<string, string>(_knownThumbprints, StringComparer.OrdinalIgnoreCase));
        }
    }

    private void SetFailure(string message) => Volatile.Write(ref _lastFailure, message);

    private static bool ThumbprintsMatch(string expected, string received)
    {
        try
        {
            var expectedBytes = Convert.FromHexString(expected);
            var receivedBytes = Convert.FromHexString(received);
            return expectedBytes.Length == receivedBytes.Length
                && CryptographicOperations.FixedTimeEquals(expectedBytes, receivedBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string? NormalizeThumbprint(string? thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return null;
        }

        var buffer = new StringBuilder(thumbprint.Length);
        foreach (var character in thumbprint)
        {
            if (character is ':' or '-' or ' ')
            {
                continue;
            }

            buffer.Append(char.ToUpperInvariant(character));
        }

        var normalized = buffer.ToString();
        return normalized.Length == 64 && normalized.All(Uri.IsHexDigit) ? normalized : null;
    }

    private static string FormatThumbprint(string thumbprint)
        => string.Join(':', Enumerable.Range(0, thumbprint.Length / 2)
            .Select(index => thumbprint.Substring(index * 2, 2)));
}

/// <summary>
/// Pinning TLS compartido para hosts privados/locales. La huella esperada de un emparejamiento
/// manda sobre el pin persistido y se persiste en el primer contacto (Case A); sin huella esperada,
/// un pin conocido manda siempre (Case C); el primer contacto manual en LAN exige confirmación
/// explícita del operador (Case B) y nunca cae en TOFU.
/// </summary>
public static class CertificatePinning
{
    private static readonly CertificatePinValidator Validator = new(new DpapiCertificatePinStore());

    public static void ConfigureConfirmationPrompt(Func<CertificatePromptInfo, bool>? confirmationPrompt)
        => Validator.SetConfirmationPrompt(confirmationPrompt);

    public static void ExpectThumbprint(string host, string thumbprint)
        => Validator.SetExpectedThumbprint(host, thumbprint);

    public static void ClearExpectedThumbprint(string host)
        => Validator.ClearExpectedThumbprint(host);

    public static void ClearLastFailure() => Validator.ClearLastFailure();

    /// <summary>Olvida el pin TLS del host para permitir re-confirmar la huella tras una rotación.</summary>
    public static bool ForgetHost(string host) => Validator.ForgetHost(host);

    public static string? LastFailure => Validator.LastFailure;

    public static HttpClientHandler CreateHttpClientHandler()
        => CreateHttpClientHandler(allowNullCertificateWhenPolicyClean: false);

    public static HttpClientHandler CreateHttpClientHandler(bool allowNullCertificateWhenPolicyClean = false)
    {
        var handler = new HttpClientHandler();
        handler.ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
        {
            var uri = request?.RequestUri;
            if (uri is null)
            {
                return errors == SslPolicyErrors.None;
            }

            if (certificate is null)
            {
                return allowNullCertificateWhenPolicyClean && errors == SslPolicyErrors.None;
            }

            return Validator.IsTrusted(uri.Host, certificate, errors, uri.Port);
        };
        return handler;
    }

    public static bool IsTrusted(string host, X509Certificate? cert, SslPolicyErrors errors)
    {
        return Validator.IsTrusted(host, cert, errors);
    }

    public static bool IsTrusted(string host, X509Certificate? cert, SslPolicyErrors errors, int port)
    {
        return Validator.IsTrusted(host, cert, errors, port);
    }
}
