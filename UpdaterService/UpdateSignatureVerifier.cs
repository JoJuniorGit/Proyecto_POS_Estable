using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace UpdaterService;

/// <summary>
/// Resultado tipado de la verificacion de firma de un paquete de actualizacion.
/// </summary>
public enum UpdateSignatureStatus
{
    Valid,
    PackageMissing,
    PackageUnreadable,
    ManifestMissing,
    ManifestInvalid,
    FileNameMismatch,
    HashMismatch,
    SignatureInvalid,
    PublicKeyUnavailable,
    PublicKeyPlaceholder,
    VerificationError,
}

/// <summary>
/// Resultado de <see cref="UpdateSignatureVerifier.Verify"/>: el estado tipado, el mensaje
/// de log asociado y el SHA-256 real del paquete (solo cuando la verificacion fue exitosa).
/// </summary>
public sealed class UpdateSignatureVerification
{
    internal UpdateSignatureVerification(
        UpdateSignatureStatus status,
        string message,
        string manifestPath,
        string? packageSha256 = null,
        string? version = null)
    {
        Status = status;
        Message = message;
        ManifestPath = manifestPath;
        PackageSha256 = packageSha256;
        Version = version;
    }

    public UpdateSignatureStatus Status { get; }

    public bool IsValid => Status == UpdateSignatureStatus.Valid;

    public string Message { get; }

    public string ManifestPath { get; }

    public string? PackageSha256 { get; }

    public string? Version { get; }
}

/// <summary>
/// Verifica el manifiesto firmado <c>&lt;paquete&gt;.sig.json</c> (ECDsa P-256 + SHA-256)
/// antes de detener el servicio o extraer binarios. Es fail-closed en todo entorno: sin
/// manifiesto, con hash distinto, con firma invalida o con la clave publica placeholder,
/// la actualizacion se aborta. La unica excepcion es el doble opt-in de pruebas
/// (<c>UPDATER_PUBLIC_KEY_PEM</c> + <c>UPDATER_ALLOW_PUBLIC_KEY_OVERRIDE=1</c>), que nunca
/// acepta la clave placeholder.
/// </summary>
public static class UpdateSignatureVerifier
{
    public const string PublicKeyOverrideVariable = "UPDATER_PUBLIC_KEY_PEM";
    public const string PublicKeyOverrideOptInVariable = "UPDATER_ALLOW_PUBLIC_KEY_OVERRIDE";
    public const string PlaceholderMarker = "PLACEHOLDER_REPLACE_WITH_RELEASE_PUBLIC_KEY";

    private const string CanonicalPayloadVersion = "v1";
    private const int Sha256HexLength = 64;
    private const string EmbeddedPublicKeyResourceName = "UpdaterService.Keys.updater-public.pem";

    public static string GetManifestPath(string packagePath) => packagePath + ".sig.json";

    /// <summary>
    /// Payload canonico deterministico: UTF-8, separado por '\n', sin salto final. Los
    /// valores se usan literales (incluido issuedAtUtc) para que el firmante PowerShell y
    /// este verificador produzcan exactamente los mismos bytes.
    /// </summary>
    public static byte[] BuildCanonicalPayload(string version, string fileName, string sha256, string issuedAtUtc)
    {
        string payload = string.Join("\n", new[] { CanonicalPayloadVersion, version, fileName, sha256, issuedAtUtc });
        return Encoding.UTF8.GetBytes(payload);
    }

    /// <summary>
    /// Compara dos hashes SHA-256 hexadecimales en tiempo constante, normalizando a bytes.
    /// Devuelve false ante cualquier valor malformado.
    /// </summary>
    public static bool HashMatches(string expectedHex, string? actualSha256Hex)
    {
        if (!TryParseSha256Hex(expectedHex, out byte[] expected)) return false;
        if (!TryParseSha256Hex(actualSha256Hex, out byte[] actual)) return false;

        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    public static UpdateSignatureVerification Verify(string packagePath, Action<string>? logAction = null)
        => Verify(packagePath, logAction, testPublicKeyPemOverride: null);

    internal static UpdateSignatureVerification Verify(
        string packagePath,
        Action<string>? logAction,
        string? testPublicKeyPemOverride)
    {
        var log = logAction ?? Console.WriteLine;
        string manifestPath = string.Empty;

        try
        {
            if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
            {
                return Fail(
                    UpdateSignatureStatus.PackageMissing,
                    $"[Updater] ERROR CRITICO DE FIRMA: El paquete '{packagePath}' no existe o la ruta esta vacia. Actualizacion cancelada.",
                    manifestPath,
                    log);
            }

            manifestPath = GetManifestPath(packagePath);
            if (!File.Exists(manifestPath))
            {
                return Fail(
                    UpdateSignatureStatus.ManifestMissing,
                    $"[Updater] ERROR CRITICO DE FIRMA: Falta el manifiesto firmado '{manifestPath}'. Un sidecar .sha256 sin firma no es suficiente. Actualizacion cancelada.",
                    manifestPath,
                    log);
            }

            Manifest? manifest;
            try
            {
                string manifestJson = File.ReadAllText(manifestPath);
                manifest = ParseManifest(manifestJson);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException)
            {
                return Fail(
                    UpdateSignatureStatus.ManifestInvalid,
                    $"[Updater] ERROR CRITICO DE FIRMA: No se pudo leer o interpretar el manifiesto '{manifestPath}': {ex.Message}. Actualizacion cancelada.",
                    manifestPath,
                    log);
            }

            if (manifest is null
                || string.IsNullOrEmpty(manifest.Version)
                || string.IsNullOrEmpty(manifest.FileName)
                || string.IsNullOrEmpty(manifest.Sha256)
                || string.IsNullOrEmpty(manifest.IssuedAtUtc)
                || string.IsNullOrEmpty(manifest.SignatureBase64))
            {
                return Fail(
                    UpdateSignatureStatus.ManifestInvalid,
                    $"[Updater] ERROR CRITICO DE FIRMA: El manifiesto '{manifestPath}' no contiene todos los campos obligatorios (version, fileName, sha256, issuedAtUtc, signatureBase64). Actualizacion cancelada.",
                    manifestPath,
                    log);
            }

            if (ContainsLineBreak(manifest.Version)
                || ContainsLineBreak(manifest.FileName)
                || ContainsLineBreak(manifest.Sha256)
                || ContainsLineBreak(manifest.IssuedAtUtc))
            {
                return Fail(
                    UpdateSignatureStatus.ManifestInvalid,
                    $"[Updater] ERROR CRITICO DE FIRMA: El manifiesto '{manifestPath}' contiene saltos de linea en un campo canonico. Actualizacion cancelada.",
                    manifestPath,
                    log);
            }

            if (!SemVer.TryParse(manifest.Version, out _))
            {
                return Fail(
                    UpdateSignatureStatus.ManifestInvalid,
                    $"[Updater] ERROR CRITICO DE FIRMA: La version del manifiesto ('{manifest.Version}') no es un SemVer 2.0.0 valido. Actualizacion cancelada.",
                    manifestPath,
                    log);
            }

            string packageFileName = Path.GetFileName(packagePath);
            if (!string.Equals(manifest.FileName, packageFileName, StringComparison.Ordinal))
            {
                return Fail(
                    UpdateSignatureStatus.FileNameMismatch,
                    $"[Updater] ERROR CRITICO DE FIRMA: El fileName del manifiesto ('{manifest.FileName}') no coincide con el paquete ('{packageFileName}'). Actualizacion cancelada.",
                    manifestPath,
                    log);
            }

            if (!TryParseSha256Hex(manifest.Sha256, out _))
            {
                return Fail(
                    UpdateSignatureStatus.ManifestInvalid,
                    $"[Updater] ERROR CRITICO DE FIRMA: El sha256 del manifiesto no es un hexadecimal SHA-256 de 64 caracteres: '{manifest.Sha256}'. Actualizacion cancelada.",
                    manifestPath,
                    log);
            }

            string packageSha256;
            try
            {
                packageSha256 = ComputeSha256Hex(packagePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return Fail(
                    UpdateSignatureStatus.PackageUnreadable,
                    $"[Updater] ERROR CRITICO DE INTEGRIDAD: No se pudo leer el paquete '{packagePath}' para calcular su SHA-256: {ex.Message}. Actualizacion cancelada.",
                    manifestPath,
                    log);
            }

            if (!HashMatches(manifest.Sha256, packageSha256))
            {
                return Fail(
                    UpdateSignatureStatus.HashMismatch,
                    $"[Updater] ERROR CRITICO DE INTEGRIDAD: El SHA-256 real del paquete ({packageSha256}) no coincide con el del manifiesto firmado ({manifest.Sha256}). Actualizacion cancelada.",
                    manifestPath,
                    log,
                    packageSha256);
            }

            var (publicKeyPem, keyStatus, keyMessage) = ResolvePublicKeyPem(log, testPublicKeyPemOverride);
            if (publicKeyPem is null)
            {
                return Fail(keyStatus, keyMessage, manifestPath, log, packageSha256);
            }

            if (!TryVerifySignature(publicKeyPem, manifest, out string signatureError))
            {
                return Fail(
                    UpdateSignatureStatus.SignatureInvalid,
                    $"[Updater] ERROR CRITICO DE FIRMA: La firma ECDsa P-256 del manifiesto no es valida: {signatureError}. Actualizacion cancelada.",
                    manifestPath,
                    log,
                    packageSha256);
            }

            string successMessage =
                $"[Updater] Firma ECDsa P-256 (SHA-256) verificada correctamente: paquete '{manifest.FileName}', version '{manifest.Version}', sha256 {packageSha256}.";
            log(successMessage);
            return new UpdateSignatureVerification(UpdateSignatureStatus.Valid, successMessage, manifestPath, packageSha256, manifest.Version);
        }
        catch (Exception ex)
        {
            return Fail(
                UpdateSignatureStatus.VerificationError,
                $"[Updater] ERROR CRITICO DE FIRMA: Fallo inesperado al verificar '{packagePath}': {ex.Message}. Actualizacion cancelada.",
                manifestPath,
                log);
        }
    }

    private static (string? Pem, UpdateSignatureStatus Status, string Message) ResolvePublicKeyPem(
        Action<string> log,
        string? testPublicKeyPemOverride)
    {
        if (!string.IsNullOrWhiteSpace(testPublicKeyPemOverride))
        {
            if (testPublicKeyPemOverride.Contains(PlaceholderMarker, StringComparison.Ordinal))
            {
                return (
                    null,
                    UpdateSignatureStatus.PublicKeyPlaceholder,
                    $"[Updater] ERROR CRITICO DE FIRMA: La clave publica de prueba contiene el placeholder '{PlaceholderMarker}'. Actualizacion cancelada.");
            }

            return (testPublicKeyPemOverride, UpdateSignatureStatus.Valid, string.Empty);
        }

#if DEBUG
        // El override por variable de entorno solo existe en builds DEBUG para evitar que un entorno
        // modificado sustituya la clave publica de release en produccion.
        string? overridePem = Environment.GetEnvironmentVariable(PublicKeyOverrideVariable);
        bool overrideOptIn = string.Equals(
            Environment.GetEnvironmentVariable(PublicKeyOverrideOptInVariable),
            "1",
            StringComparison.Ordinal);

        if (!string.IsNullOrWhiteSpace(overridePem))
        {
            if (!overrideOptIn)
            {
                log($"[Updater] [AVISO] {PublicKeyOverrideVariable} esta definida pero {PublicKeyOverrideOptInVariable} no es '1'. Se ignora el override y se usa la clave publica embebida.");
            }
            else
            {
                log($"[Updater] [AVISO] CLAVE PUBLICA DE PRUEBAS/STAGING: usando {PublicKeyOverrideVariable} por doble opt-in ({PublicKeyOverrideOptInVariable}=1). No usar en produccion.");

                if (overridePem.Contains(PlaceholderMarker, StringComparison.Ordinal))
                {
                    return (
                        null,
                        UpdateSignatureStatus.PublicKeyPlaceholder,
                        $"[Updater] ERROR CRITICO DE FIRMA: {PublicKeyOverrideVariable} contiene el placeholder '{PlaceholderMarker}'. Actualizacion cancelada.");
                }

                return (overridePem, UpdateSignatureStatus.Valid, string.Empty);
            }
        }
#endif

        string? embeddedPem = ReadEmbeddedPublicKey();
        if (embeddedPem is null)
        {
            return (
                null,
                UpdateSignatureStatus.PublicKeyUnavailable,
                $"[Updater] ERROR CRITICO DE FIRMA: No se encontro el recurso embebido '{EmbeddedPublicKeyResourceName}'. Actualizacion cancelada.");
        }

        if (embeddedPem.Contains(PlaceholderMarker, StringComparison.Ordinal))
        {
            return (
                null,
                UpdateSignatureStatus.PublicKeyPlaceholder,
                $"[Updater] ERROR CRITICO DE FIRMA: La clave publica embebida es el placeholder '{PlaceholderMarker}'. Reemplace '{EmbeddedPublicKeyResourceName}' con la clave publica real de release antes de distribuir el updater. Actualizacion cancelada.");
        }

        return (embeddedPem, UpdateSignatureStatus.Valid, string.Empty);
    }

    private static string? ReadEmbeddedPublicKey()
    {
        using var stream = typeof(UpdateSignatureVerifier).Assembly.GetManifestResourceStream(EmbeddedPublicKeyResourceName);
        if (stream is null) return null;

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static bool TryVerifySignature(string publicKeyPem, Manifest manifest, out string error)
    {
        error = string.Empty;

        ECDsa? publicKey = null;
        try
        {
            publicKey = ECDsa.Create();
            publicKey.ImportFromPem(publicKeyPem);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            publicKey?.Dispose();
            error = $"no se pudo importar la clave publica ({ex.Message})";
            return false;
        }

        try
        {
            byte[] payload = BuildCanonicalPayload(
                manifest.Version!,
                manifest.FileName!,
                manifest.Sha256!,
                manifest.IssuedAtUtc!);
            byte[] signature = Convert.FromBase64String(manifest.SignatureBase64!);

            return publicKey.VerifyData(payload, signature, HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            publicKey.Dispose();
        }
    }

    private static string ComputeSha256Hex(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sha256 = SHA256.Create();
        return Convert.ToHexString(sha256.ComputeHash(stream));
    }

    private static bool TryParseSha256Hex(string? value, out byte[] hash)
    {
        hash = Array.Empty<byte>();

        if (string.IsNullOrEmpty(value) || value.Length != Sha256HexLength) return false;

        try
        {
            hash = Convert.FromHexString(value);
            return hash.Length == Sha256HexLength / 2;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool ContainsLineBreak(string value) => value.IndexOfAny(new[] { '\r', '\n' }) >= 0;

    private static UpdateSignatureVerification Fail(
        UpdateSignatureStatus status,
        string message,
        string manifestPath,
        Action<string> log,
        string? packageSha256 = null)
    {
        log(message);
        return new UpdateSignatureVerification(status, message, manifestPath, packageSha256);
    }

    private static Manifest? ParseManifest(string manifestJson)
    {
        using var document = JsonDocument.Parse(manifestJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return null;

        var root = document.RootElement;
        return new Manifest
        {
            Version = GetStringProperty(root, "version"),
            FileName = GetStringProperty(root, "fileName"),
            Sha256 = GetStringProperty(root, "sha256"),
            IssuedAtUtc = GetStringProperty(root, "issuedAtUtc"),
            SignatureBase64 = GetStringProperty(root, "signatureBase64"),
        };
    }

    private static string? GetStringProperty(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out JsonElement value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private sealed class Manifest
    {
        public string? Version { get; init; }

        public string? FileName { get; init; }

        public string? Sha256 { get; init; }

        public string? IssuedAtUtc { get; init; }

        public string? SignatureBase64 { get; init; }
    }
}
