using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Desktop.Client.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 15C/S7-S10: el pin TLS deja de ser TOFU silencioso. Case A exige la huella del QR
/// (emparejamiento), Case B exige confirmación explícita del operador y Case C rechaza
/// cualquier certificado distinto al pin persistido, incluso con cadena válida.
/// </summary>
public class CertificatePinningTests
{
    private const string PrivateHost = "192.168.1.50";

    [Fact]
    public void IsTrusted_ExpectedThumbprintMatch_PersistsPinAndAccepts()
    {
        var store = new InMemoryPinStore();
        using var certificate = CreateCertificate("server-a");
        var expected = Sha256Thumbprint(certificate);
        var validator = new CertificatePinValidator(store);
        validator.SetExpectedThumbprint(PrivateHost, expected);

        Assert.True(validator.IsTrusted(PrivateHost, certificate, SslPolicyErrors.RemoteCertificateChainErrors, 5001));

        Assert.Equal(1, store.SaveCount);
        Assert.Equal(expected, store.Pins[PrivateHost]);
        Assert.Null(validator.LastFailure);
    }

    [Fact]
    public void IsTrusted_ExpectedThumbprintMismatch_RejectsAndPersistsNothing()
    {
        var store = new InMemoryPinStore();
        using var presented = CreateCertificate("server-a");
        using var other = CreateCertificate("server-b");
        var validator = new CertificatePinValidator(store);
        validator.SetExpectedThumbprint(PrivateHost, Sha256Thumbprint(other));

        Assert.False(validator.IsTrusted(PrivateHost, presented, SslPolicyErrors.RemoteCertificateChainErrors, 5001));

        Assert.Equal(0, store.SaveCount);
        Assert.False(store.Pins.ContainsKey(PrivateHost));
        Assert.NotNull(validator.LastFailure);
        Assert.Contains(FormatThumbprint(Sha256Thumbprint(other)), validator.LastFailure);
        Assert.Contains(FormatThumbprint(Sha256Thumbprint(presented)), validator.LastFailure);
    }

    [Fact]
    public void IsTrusted_ExpectedThumbprintMismatch_WithMatchingOldPin_RejectsWithExpectedVsReceived()
    {
        var store = new InMemoryPinStore();
        using var pinned = CreateCertificate("server-a");
        using var qrExpected = CreateCertificate("server-b");
        var validator = new CertificatePinValidator(store, _ => true);

        Assert.True(validator.IsTrusted(PrivateHost, pinned, SslPolicyErrors.RemoteCertificateChainErrors, 5001));
        Assert.Equal(1, store.SaveCount);

        // N1: la huella esperada del QR manda sobre el pin persistido; un pin viejo
        // coincidente no puede aceptar un certificado distinto al de la nueva huella.
        validator.SetExpectedThumbprint(PrivateHost, Sha256Thumbprint(qrExpected));
        Assert.False(validator.IsTrusted(PrivateHost, pinned, SslPolicyErrors.RemoteCertificateChainErrors, 5001));

        Assert.Equal(1, store.SaveCount);
        Assert.Equal(Sha256Thumbprint(pinned), store.Pins[PrivateHost]);
        Assert.NotNull(validator.LastFailure);
        Assert.Contains(FormatThumbprint(Sha256Thumbprint(qrExpected)), validator.LastFailure);
        Assert.Contains(FormatThumbprint(Sha256Thumbprint(pinned)), validator.LastFailure);
    }

    [Fact]
    public void IsTrusted_ExpectedThumbprintMatchesExistingPin_Accepts()
    {
        var store = new InMemoryPinStore();
        using var certificate = CreateCertificate("server-a");
        var thumbprint = Sha256Thumbprint(certificate);
        var validator = new CertificatePinValidator(store, _ => true);

        Assert.True(validator.IsTrusted(PrivateHost, certificate, SslPolicyErrors.RemoteCertificateChainErrors, 5001));
        validator.SetExpectedThumbprint(PrivateHost, thumbprint);

        Assert.True(validator.IsTrusted(PrivateHost, certificate, SslPolicyErrors.RemoteCertificateChainErrors, 5001));
        Assert.Equal(1, store.SaveCount);
        Assert.Null(validator.LastFailure);
    }

    [Fact]
    public void IsTrusted_NewExpectedThumbprintOverDifferentPin_RejectsUntilAdminReset()
    {
        var store = new InMemoryPinStore();
        using var pinned = CreateCertificate("server-a");
        using var replacement = CreateCertificate("server-b");
        var validator = new CertificatePinValidator(store, _ => true);

        Assert.True(validator.IsTrusted(PrivateHost, pinned, SslPolicyErrors.RemoteCertificateChainErrors, 5001));
        validator.SetExpectedThumbprint(PrivateHost, Sha256Thumbprint(replacement));

        // Aun presentando el certificado de la nueva huella, el pin viejo exige reset administrativo.
        Assert.False(validator.IsTrusted(PrivateHost, replacement, SslPolicyErrors.RemoteCertificateChainErrors, 5001));

        Assert.Equal(1, store.SaveCount);
        Assert.Equal(Sha256Thumbprint(pinned), store.Pins[PrivateHost]);
        Assert.NotNull(validator.LastFailure);
        Assert.Contains(FormatThumbprint(Sha256Thumbprint(pinned)), validator.LastFailure);
        Assert.Contains(FormatThumbprint(Sha256Thumbprint(replacement)), validator.LastFailure);
    }

    [Fact]
    public void IsTrusted_ManualFirstContactWithoutPrompt_RejectsAndPersistsNothing()
    {
        var store = new InMemoryPinStore();
        using var certificate = CreateCertificate("server-a");
        var validator = new CertificatePinValidator(store);

        Assert.False(validator.IsTrusted(PrivateHost, certificate, SslPolicyErrors.RemoteCertificateChainErrors, 5001));

        Assert.Equal(0, store.SaveCount);
        Assert.False(store.Pins.ContainsKey(PrivateHost));
        Assert.NotNull(validator.LastFailure);
    }

    [Fact]
    public void IsTrusted_ManualFirstContactWithRejectedPrompt_RejectsAndPersistsNothing()
    {
        var store = new InMemoryPinStore();
        using var certificate = CreateCertificate("server-a");
        var validator = new CertificatePinValidator(store, _ => false);

        Assert.False(validator.IsTrusted(PrivateHost, certificate, SslPolicyErrors.RemoteCertificateChainErrors, 5001));

        Assert.Equal(0, store.SaveCount);
        Assert.False(store.Pins.ContainsKey(PrivateHost));
        Assert.NotNull(validator.LastFailure);
    }

    [Fact]
    public void IsTrusted_ManualFirstContactWithApproval_PersistsPinAndReportsCertificateDetails()
    {
        var store = new InMemoryPinStore();
        using var certificate = CreateCertificate("server-a");
        CertificatePromptInfo? prompt = null;
        var validator = new CertificatePinValidator(store, info =>
        {
            prompt = info;
            return true;
        });

        Assert.True(validator.IsTrusted(PrivateHost, certificate, SslPolicyErrors.RemoteCertificateChainErrors, 5001));

        Assert.NotNull(prompt);
        Assert.Equal(PrivateHost, prompt!.Host);
        Assert.Equal(5001, prompt.Port);
        Assert.Equal(FormatThumbprint(Sha256Thumbprint(certificate)), prompt.ThumbprintFormatted);
        Assert.False(string.IsNullOrWhiteSpace(prompt.Issuer));
        Assert.True(prompt.NotAfterUtc > DateTime.UtcNow);
        Assert.Equal(1, store.SaveCount);
        Assert.Equal(Sha256Thumbprint(certificate), store.Pins[PrivateHost]);
    }

    [Fact]
    public void IsTrusted_ExistingPinWithDifferentCertificate_RejectsWithExpectedVsReceived()
    {
        var store = new InMemoryPinStore();
        using var trusted = CreateCertificate("server-a");
        using var impostor = CreateCertificate("server-b");
        var validator = new CertificatePinValidator(store, _ => true);

        Assert.True(validator.IsTrusted(PrivateHost, trusted, SslPolicyErrors.RemoteCertificateChainErrors, 5001));
        Assert.Equal(1, store.SaveCount);

        // S9: una cadena válida (SslPolicyErrors.None) no puede saltarse el pin existente.
        Assert.False(validator.IsTrusted(PrivateHost, impostor, SslPolicyErrors.None, 5001));

        Assert.Equal(1, store.SaveCount);
        Assert.Equal(Sha256Thumbprint(trusted), store.Pins[PrivateHost]);
        Assert.NotNull(validator.LastFailure);
        Assert.Contains(FormatThumbprint(Sha256Thumbprint(trusted)), validator.LastFailure);
        Assert.Contains(FormatThumbprint(Sha256Thumbprint(impostor)), validator.LastFailure);
    }

    [Fact]
    public void IsTrusted_ValidChainWithoutPin_IsAcceptedWithoutPersisting()
    {
        var store = new InMemoryPinStore();
        using var certificate = CreateCertificate("public-ca");
        var validator = new CertificatePinValidator(store);

        Assert.True(validator.IsTrusted(PrivateHost, certificate, SslPolicyErrors.None, 5001));

        Assert.Equal(0, store.SaveCount);
        Assert.Null(validator.LastFailure);
    }

    [Theory]
    [InlineData("NOT_HEX_AT_ALL")]
    [InlineData("ABCDEF1234")]
    [InlineData("-")]
    public void IsTrusted_InvalidNon64HexExpectedThumbprint_RejectsWithoutPromptOrPersistence(string invalidThumbprint)
    {
        var store = new InMemoryPinStore();
        using var certificate = CreateCertificate("server-a");
        bool promptInvoked = false;
        var validator = new CertificatePinValidator(store, _ =>
        {
            promptInvoked = true;
            return true;
        });
        validator.SetExpectedThumbprint(PrivateHost, invalidThumbprint);

        Assert.False(validator.IsTrusted(PrivateHost, certificate, SslPolicyErrors.RemoteCertificateChainErrors, 5001));
        Assert.False(promptInvoked);
        Assert.Equal(0, store.SaveCount);
        Assert.NotNull(validator.LastFailure);
    }

    [Fact]
    public void ForgetHost_RemovesPinAndNextContactRequiresPromptAgain()
    {
        var store = new InMemoryPinStore();
        using var oldCertificate = CreateCertificate("server-a");
        using var rotatedCertificate = CreateCertificate("server-b");
        var validator = new CertificatePinValidator(store, _ => true);

        Assert.True(validator.IsTrusted(PrivateHost, oldCertificate, SslPolicyErrors.RemoteCertificateChainErrors, 5001));
        Assert.False(validator.IsTrusted(PrivateHost, rotatedCertificate, SslPolicyErrors.None, 5001));

        Assert.True(validator.ForgetHost(PrivateHost));
        Assert.False(store.Pins.ContainsKey(PrivateHost));

        // Tras olvidar el pin, el certificado rotado vuelve a exigir confirmación y se re-pinea.
        Assert.True(validator.IsTrusted(PrivateHost, rotatedCertificate, SslPolicyErrors.RemoteCertificateChainErrors, 5001));
        Assert.Equal(Sha256Thumbprint(rotatedCertificate), store.Pins[PrivateHost]);
    }

    [Fact]
    public void ForgetHost_UnknownHost_ReturnsFalseAndPersistsNothing()
    {
        var store = new InMemoryPinStore();
        var validator = new CertificatePinValidator(store);

        Assert.False(validator.ForgetHost(PrivateHost));
        Assert.Equal(0, store.SaveCount);
    }

    [Fact]
    public void ForgetHost_ThenRejectedPrompt_RejectsAndPersistsNothing()
    {
        var store = new InMemoryPinStore();
        using var oldCertificate = CreateCertificate("server-a");
        using var rotatedCertificate = CreateCertificate("server-b");
        bool approve = true;
        var validator = new CertificatePinValidator(store, _ => approve);

        Assert.True(validator.IsTrusted(PrivateHost, oldCertificate, SslPolicyErrors.RemoteCertificateChainErrors, 5001));
        Assert.True(validator.ForgetHost(PrivateHost));

        approve = false;
        Assert.False(validator.IsTrusted(PrivateHost, rotatedCertificate, SslPolicyErrors.RemoteCertificateChainErrors, 5001));
        Assert.False(store.Pins.ContainsKey(PrivateHost));
        Assert.Equal(2, store.SaveCount); // pin inicial + olvido; el prompt rechazado no persiste nada
    }

    private sealed class InMemoryPinStore : ICertificatePinStore
    {
        public Dictionary<string, string> Pins { get; } = new(StringComparer.OrdinalIgnoreCase);

        public int SaveCount { get; private set; }

        public IReadOnlyDictionary<string, string> Load()
            => new Dictionary<string, string>(Pins, StringComparer.OrdinalIgnoreCase);

        public void Save(IReadOnlyDictionary<string, string> pins)
        {
            SaveCount++;
            Pins.Clear();
            foreach (var pair in pins)
            {
                Pins[pair.Key] = pair.Value;
            }
        }
    }

    private static X509Certificate2 CreateCertificate(string subject)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={subject}", ecdsa, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static string Sha256Thumbprint(X509Certificate2 certificate)
        => Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));

    private static string FormatThumbprint(string thumbprint)
        => string.Join(':', Enumerable.Range(0, thumbprint.Length / 2)
            .Select(index => thumbprint.Substring(index * 2, 2)));
}
