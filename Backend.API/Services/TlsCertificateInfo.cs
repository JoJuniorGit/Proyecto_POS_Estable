using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Backend.API.Services;

/// <summary>
/// 15C/S6: huella SHA-256 del certificado TLS activo. Se publica en el emparejamiento para que
/// las terminales puedan fijar (pin) el certificado del servidor sin TOFU silencioso.
/// </summary>
public sealed class TlsCertificateInfo
{
    public TlsCertificateInfo(X509Certificate2? certificate)
    {
        Sha256Thumbprint = certificate is null
            ? null
            : Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));
        NotAfterUtc = certificate?.NotAfter.ToUniversalTime();
    }

    /// <summary>64 caracteres hexadecimales en mayúsculas, sin separadores; null sin TLS.</summary>
    public string? Sha256Thumbprint { get; }

    /// <summary>Fecha de expiración del certificado en UTC; null sin TLS.</summary>
    public DateTime? NotAfterUtc { get; }

    /// <summary>Huella legible para comparación visual: AB:CD:...</summary>
    public string? FormattedThumbprint => Sha256Thumbprint is null
        ? null
        : string.Join(':', Enumerable.Range(0, Sha256Thumbprint.Length / 2)
            .Select(index => Sha256Thumbprint.Substring(index * 2, 2)));
}
