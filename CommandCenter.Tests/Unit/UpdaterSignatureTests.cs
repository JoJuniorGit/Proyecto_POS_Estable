using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using CommandCenter.Tests.Integration;
using UpdaterService;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Verificacion fail-closed de la firma ECDsa P-256 de los paquetes de actualizacion.
/// La coleccion serial es compartida con las pruebas del UpdaterService porque el override
/// de clave publica usa variables de entorno del proceso.
/// </summary>
[Collection(UpdaterSecuritySerialCollection.Name)]
public class UpdaterSignatureTests : IDisposable
{
    private const string PlaceholderPem =
        "-----BEGIN PUBLIC KEY-----\nPLACEHOLDER_REPLACE_WITH_RELEASE_PUBLIC_KEY\n-----END PUBLIC KEY-----";

    private readonly string _tempRoot;
    private readonly ECDsa _releaseKey;
    private readonly string _releasePublicKeyPem;
    private readonly string? _originalPublicKeyPem;
    private readonly string? _originalOverrideOptIn;

    public UpdaterSignatureTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "UpdaterSignatureTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);

        _releaseKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _releasePublicKeyPem = _releaseKey.ExportSubjectPublicKeyInfoPem();
        _originalPublicKeyPem = Environment.GetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideVariable);
        _originalOverrideOptIn = Environment.GetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideOptInVariable);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideVariable, _originalPublicKeyPem);
        Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideOptInVariable, _originalOverrideOptIn);
        _releaseKey.Dispose();

        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"[UPDATER_TEST_CLEANUP] No se pudo eliminar {_tempRoot}: {ex.Message}");
        }
    }

    [Fact]
    public void Verify_ValidSignedPackage_AcceptsAndReturnsManifestHash()
    {
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        string manifestHash = UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, _releaseKey);

        var result = UpdateSignatureVerifier.Verify(packagePath, logAction: null, testPublicKeyPemOverride: _releasePublicKeyPem);

        Assert.True(result.IsValid);
        Assert.Equal(UpdateSignatureStatus.Valid, result.Status);
        Assert.Equal(manifestHash, result.PackageSha256);
        Assert.True(File.Exists(result.ManifestPath));
    }

    [Fact]
    public void Verify_PackageTamperedAfterSigning_RejectsWithHashMismatch()
    {
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, _releaseKey);

        byte[] packageBytes = File.ReadAllBytes(packagePath);
        packageBytes[0] ^= 0xFF;
        File.WriteAllBytes(packagePath, packageBytes);

        var result = UpdateSignatureVerifier.Verify(packagePath, logAction: null, testPublicKeyPemOverride: _releasePublicKeyPem);

        Assert.False(result.IsValid);
        Assert.Equal(UpdateSignatureStatus.HashMismatch, result.Status);
    }

    [Fact]
    public void Verify_ManifestSignedByForeignPrivateKey_RejectsWithSignatureInvalid()
    {
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        using var foreignKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, foreignKey);

        var result = UpdateSignatureVerifier.Verify(packagePath, logAction: null, testPublicKeyPemOverride: _releasePublicKeyPem);

        Assert.False(result.IsValid);
        Assert.Equal(UpdateSignatureStatus.SignatureInvalid, result.Status);
    }

    [Fact]
    public void Verify_MissingSignatureManifest_RejectsFailClosed()
    {
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);

        var result = UpdateSignatureVerifier.Verify(packagePath, logAction: null, testPublicKeyPemOverride: _releasePublicKeyPem);

        Assert.False(result.IsValid);
        Assert.Equal(UpdateSignatureStatus.ManifestMissing, result.Status);
    }

    [Fact]
    public void Verify_ManifestFileNameDoesNotMatchPackage_Rejects()
    {
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, _releaseKey, fileNameOverride: "renamed-package.zip");

        var result = UpdateSignatureVerifier.Verify(packagePath, logAction: null, testPublicKeyPemOverride: _releasePublicKeyPem);

        Assert.False(result.IsValid);
        Assert.Equal(UpdateSignatureStatus.FileNameMismatch, result.Status);
    }

    [Fact]
    public void Verify_EmbeddedPlaceholderPublicKey_RejectsEvenWithValidSignature()
    {
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, _releaseKey);

        Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideVariable, null);
        Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideOptInVariable, null);

        var result = UpdateSignatureVerifier.Verify(packagePath);

        Assert.False(result.IsValid);
        Assert.Equal(UpdateSignatureStatus.PublicKeyPlaceholder, result.Status);
    }

    [Fact]
    public void Verify_OverridePlaceholderPublicKey_RejectsEvenWithOptIn()
    {
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, _releaseKey);

        var result = UpdateSignatureVerifier.Verify(packagePath, logAction: null, testPublicKeyPemOverride: PlaceholderPem);

        Assert.False(result.IsValid);
        Assert.Equal(UpdateSignatureStatus.PublicKeyPlaceholder, result.Status);
    }

#if DEBUG
    [Fact]
    public void Verify_OverrideWithoutDoubleOptIn_IsIgnoredAndEmbeddedPlaceholderRejects()
    {
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, _releaseKey);

        Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideVariable, _releasePublicKeyPem);
        Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideOptInVariable, null);

        var result = UpdateSignatureVerifier.Verify(packagePath);

        Assert.False(result.IsValid);
        Assert.Equal(UpdateSignatureStatus.PublicKeyPlaceholder, result.Status);
    }
#else
    [Fact]
    public void Verify_InRelease_IgnoresEnvVarOverrideEvenWithDoubleOptIn_AndRejectsWithPlaceholder()
    {
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, _releaseKey);

        Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideVariable, _releasePublicKeyPem);
        Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideOptInVariable, "1");

        var result = UpdateSignatureVerifier.Verify(packagePath);

        Assert.False(result.IsValid);
        Assert.Equal(UpdateSignatureStatus.PublicKeyPlaceholder, result.Status);
    }
#endif
}

/// <summary>
/// Fabrica compartida por las pruebas de firma del updater para construir paquetes y
/// manifiestos firmados reales con claves ECDsa P-256 en memoria.
/// </summary>
internal static class UpdaterSignatureTestFactory
{
    public static string CreatePackage(string directory, string fileName = "package.zip")
    {
        string packagePath = Path.Combine(directory, fileName);
        using var zipStream = new FileStream(packagePath, FileMode.Create);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry("Backend.API.dll").Open());
        writer.Write("SIGNED-PAYLOAD");
        return packagePath;
    }

    public static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha256 = SHA256.Create();
        return Convert.ToHexString(sha256.ComputeHash(stream));
    }

    public static string WriteSignedManifest(
        string packagePath,
        ECDsa signingKey,
        string? fileNameOverride = null,
        string? sha256Override = null,
        string version = "1.0.0")
    {
        string sha256 = sha256Override ?? ComputeSha256(packagePath);
        string fileName = fileNameOverride ?? Path.GetFileName(packagePath);
        string issuedAtUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        byte[] payload = UpdateSignatureVerifier.BuildCanonicalPayload(version, fileName, sha256, issuedAtUtc);
        byte[] signature = signingKey.SignData(payload, HashAlgorithmName.SHA256);

        string manifestJson = JsonSerializer.Serialize(new
        {
            version,
            fileName,
            sha256,
            issuedAtUtc,
            signatureBase64 = Convert.ToBase64String(signature)
        });
        File.WriteAllText(packagePath + ".sig.json", manifestJson);
        return sha256;
    }
}
