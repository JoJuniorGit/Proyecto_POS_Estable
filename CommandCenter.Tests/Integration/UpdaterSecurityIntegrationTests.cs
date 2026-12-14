using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using CommandCenter.Tests.Unit;
using UpdaterService;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// La prueba de nssm manipula la variable PATH del proceso para demostrar que el updater no la
/// consulta; la colección deshabilita el paralelismo para que ningún otro test herede ese PATH.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class UpdaterSecuritySerialCollection
{
    public const string Name = "UpdaterSecuritySerial";
}

[Collection(UpdaterSecuritySerialCollection.Name)]
public class UpdaterSecurityIntegrationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _targetDir;
    private readonly string _outsideDir;
    private readonly string _updaterDataRoot;
    private readonly string _backupsRoot;
    private readonly HashSet<string> _existingBackupDirectories;

    public UpdaterSecurityIntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "UpdaterSecTests_" + Guid.NewGuid().ToString("N"));
        _targetDir = Path.Combine(_tempRoot, "Target");
        _outsideDir = Path.Combine(_tempRoot, "Outside");
        _updaterDataRoot = Path.Combine(_tempRoot, "UpdaterData");
        _backupsRoot = UpdaterStateStore.GetBackupsDirectory(_updaterDataRoot);
        _existingBackupDirectories = SnapshotBackupDirectories();

        Directory.CreateDirectory(_targetDir);
        Directory.CreateDirectory(_outsideDir);
        Directory.CreateDirectory(_updaterDataRoot);
    }

    public void Dispose()
    {
        // El extractor ahora conserva el respaldo hasta que el llamador confirma un inicio
        // saludable; las pruebas que dejan el respaldo (fallo posterior al commit) lo limpian aquí.
        foreach (var backupDirectory in CollectNewBackupDirectories())
        {
            try
            {
                Directory.Delete(backupDirectory, recursive: true);
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogWarn($"[UPDATER_TEST_CLEANUP] No se pudo eliminar {backupDirectory}: {ex.Message}");
            }
        }

        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        // 8.9-L3: no tragar en silencio: se registra el error de limpieza para diagnóstico,
        // aunque la prueba ya haya terminado (limpieza best-effort del directorio temporal).
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"[UPDATER_TEST_CLEANUP] No se pudo eliminar {_tempRoot}: {ex.Message}");
        }
    }

    private HashSet<string> SnapshotBackupDirectories()
        => Directory.Exists(_backupsRoot)
            ? Directory.EnumerateDirectories(_backupsRoot).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private List<string> CollectNewBackupDirectories()
        => Directory.Exists(_backupsRoot)
            ? Directory.EnumerateDirectories(_backupsRoot)
                .Where(directory => !_existingBackupDirectories.Contains(directory))
                .ToList()
            : new List<string>();

    [Fact]
    public void Extract_WithRelativePathTraversal_ThrowsSecurityException_AndDoesNotWriteOutside()
    {
        // Arrange
        string zipPath = Path.Combine(_tempRoot, "malicious_relative.zip");
        string outsideEscapedFile = Path.Combine(_tempRoot, "evil_relative.txt");

        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            var maliciousEntry = archive.CreateEntry("../evil_relative.txt");
            using var writer = new StreamWriter(maliciousEntry.Open());
            writer.Write("MALICIOUS CONTENT");
        }

        var loggedMessages = new System.Collections.Generic.List<string>();

        // Act & Assert
        var ex = Assert.Throws<SecurityException>(() =>
            UpdatePackageExtractor.Extract(zipPath, _targetDir, msg => loggedMessages.Add(msg), backupBaseDirectory: _backupsRoot));

        Assert.Contains("[ZipSlip]", ex.Message);
        Assert.False(File.Exists(outsideEscapedFile), "El archivo malicioso NO debe existir fuera del directorio de destino.");
        Assert.Contains(loggedMessages, m => m.Contains("[ZipSlip_AUDIT]"));
    }

    [Fact]
    public void Extract_WithRootedAbsolutePath_ThrowsSecurityException()
    {
        // Arrange
        string zipPath = Path.Combine(_tempRoot, "malicious_absolute.zip");

        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            var maliciousEntry = archive.CreateEntry(@"C:\Windows\System32\malicious_cmd.exe");
            using var writer = new StreamWriter(maliciousEntry.Open());
            writer.Write("MALICIOUS ABSOLUTE CONTENT");
        }

        var loggedMessages = new System.Collections.Generic.List<string>();

        // Act & Assert
        var ex = Assert.Throws<SecurityException>(() =>
            UpdatePackageExtractor.Extract(zipPath, _targetDir, msg => loggedMessages.Add(msg), backupBaseDirectory: _backupsRoot));

        Assert.Contains("[ZipSlip]", ex.Message);
        Assert.Contains(loggedMessages, m => m.Contains("[ZipSlip_AUDIT]"));
    }

    [Fact]
    public void Extract_PreservesRootAppSettingsProduction_DoesNotOverwriteExisting()
    {
        // Arrange
        string targetConfigFile = Path.Combine(_targetDir, "appsettings.Production.json");
        File.WriteAllText(targetConfigFile, "{ \"Preserved\": true }");

        string zipPath = Path.Combine(_tempRoot, "package_with_root_config.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            var configEntry = archive.CreateEntry("appsettings.Production.json");
            using (var writer = new StreamWriter(configEntry.Open()))
            {
                writer.Write("{ \"Overwritten\": true }");
            }

            var normalEntry = archive.CreateEntry("Backend.API.dll");
            using (var normalWriter = new StreamWriter(normalEntry.Open()))
            {
                normalWriter.Write("BINARY");
            }
        }

        // Act
        UpdatePackageExtractor.Extract(zipPath, _targetDir, backupBaseDirectory: _backupsRoot);

        // Assert
        string currentContent = File.ReadAllText(targetConfigFile);
        Assert.Contains("\"Preserved\": true", currentContent);
        Assert.True(File.Exists(Path.Combine(_targetDir, "Backend.API.dll")));
    }

    [Fact]
    public void Extract_ExtractsSubdirectoryAppSettingsProduction_BecauseNotAtRoot()
    {
        // Arrange: Subcarpeta legítima que contiene un archivo llamado appsettings.Production.json
        string zipPath = Path.Combine(_tempRoot, "package_with_sub_config.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            var subEntry = archive.CreateEntry("subdir/appsettings.Production.json");
            using (var writer = new StreamWriter(subEntry.Open()))
            {
                writer.Write("{ \"SubConfig\": true }");
            }

            WriteEntry(archive, "Backend.API.dll", "NEW-BINARY");
        }

        // Act
        UpdatePackageExtractor.Extract(zipPath, _targetDir, backupBaseDirectory: _backupsRoot);

        // Assert
        string extractedSubConfig = Path.Combine(_targetDir, "subdir", "appsettings.Production.json");
        Assert.True(File.Exists(extractedSubConfig), "El archivo en subcarpeta debe ser extraído normalmente.");
        Assert.Contains("\"SubConfig\": true", File.ReadAllText(extractedSubConfig));
    }

    [Fact]
    public void Extract_WithSymlinkAttributes_SkipsExtractionSafely()
    {
        // Arrange
        string zipPath = Path.Combine(_tempRoot, "package_with_symlink.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            var symlinkEntry = archive.CreateEntry("link_outside.txt");
            // Unix symlink mode: 0xA1FF0000
            symlinkEntry.ExternalAttributes = (int)(0xA1FF << 16);
            using (var writer = new StreamWriter(symlinkEntry.Open()))
            {
                writer.Write("/etc/passwd");
            }

            WriteEntry(archive, "Backend.API.dll", "NEW-BINARY");
        }

        var loggedMessages = new System.Collections.Generic.List<string>();

        // Act
        UpdatePackageExtractor.Extract(zipPath, _targetDir, msg => loggedMessages.Add(msg), backupBaseDirectory: _backupsRoot);

        // Assert
        string targetFile = Path.Combine(_targetDir, "link_outside.txt");
        Assert.False(File.Exists(targetFile), "El enlace simbólico debe ser omitido.");
        Assert.Contains(loggedMessages, m => m.Contains("Enlace simbólico"));
    }

    [Fact]
    public void Extract_WithAlternateDataStreamEntryName_ThrowsSecurityException()
    {
        string zipPath = Path.Combine(_tempRoot, "malicious_ads.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            var adsEntry = archive.CreateEntry("Backend.API.dll:hidden");
            using var writer = new StreamWriter(adsEntry.Open());
            writer.Write("ADS CONTENT");
        }

        var loggedMessages = new System.Collections.Generic.List<string>();

        var ex = Assert.Throws<SecurityException>(() =>
            UpdatePackageExtractor.Extract(zipPath, _targetDir, msg => loggedMessages.Add(msg), backupBaseDirectory: _backupsRoot));

        Assert.Contains("[ZipSlip]", ex.Message);
        Assert.Contains(loggedMessages, m => m.Contains("[ZipSlip_AUDIT]"));
        Assert.False(File.Exists(Path.Combine(_targetDir, "Backend.API.dll")));
    }

    [Fact]
    public void Extract_WithJunctionComponentInsideTarget_ThrowsSecurityException_AndDoesNotWriteOutside()
    {
        string junctionPath = Path.Combine(_targetDir, "linked");
        if (!TryCreateJunction(junctionPath, _outsideDir))
        {
            return;
        }

        string zipPath = Path.Combine(_tempRoot, "malicious_junction.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            var escapedEntry = archive.CreateEntry("linked/evil.dll");
            using var writer = new StreamWriter(escapedEntry.Open());
            writer.Write("MALICIOUS CONTENT");
        }

        var loggedMessages = new System.Collections.Generic.List<string>();

        try
        {
            var ex = Assert.Throws<SecurityException>(() =>
                UpdatePackageExtractor.Extract(zipPath, _targetDir, msg => loggedMessages.Add(msg), backupBaseDirectory: _backupsRoot));

            Assert.Contains("[ZipSlip]", ex.Message);
            Assert.Contains(loggedMessages, m => m.Contains("[ZipSlip_AUDIT]"));
            Assert.False(File.Exists(Path.Combine(_outsideDir, "evil.dll")), "No debe escribirse a través del junction.");
        }
        finally
        {
            TryDeleteJunction(junctionPath);
        }
    }

    [Fact]
    public void Extract_AfterSuccessfulCommit_DeletesObsoleteDllAbsentFromPackage()
    {
        string obsoleteRoot = Path.Combine(_targetDir, "Legacy.Module.dll");
        string obsoleteNested = Path.Combine(_targetDir, "legacy", "Old.Module.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(obsoleteNested)!);
        File.WriteAllText(obsoleteRoot, "OBSOLETE-ROOT");
        File.WriteAllText(obsoleteNested, "OBSOLETE-NESTED");

        string zipPath = Path.Combine(_tempRoot, "package_obsolete_prune.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "Backend.API.dll", "NEW-BINARY");
        }

        UpdatePackageExtractor.Extract(zipPath, _targetDir, backupBaseDirectory: _backupsRoot);

        Assert.False(File.Exists(obsoleteRoot), "Un .dll obsoleto ausente del paquete debe eliminarse.");
        Assert.False(File.Exists(obsoleteNested), "La poda debe alcanzar subdirectorios.");
        Assert.Equal("NEW-BINARY", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));
    }

    [Fact]
    public void Extract_AfterSuccessfulCommit_PreservesFullUserAndUpdaterAllowlist()
    {
        var preservedFiles = new[]
        {
            "secrets.json",
            ".env",
            "appsettings.json",
            "appsettings.Production.json",
            "appsettings.Development.json",
            "appsettings.Custom.json",
            "certs/server.pfx",
            "logs/app.log",
            "tools/helper.exe",
            "backups/db.bak",
            "UpdaterService.exe",
            "UpdaterService.dll",
            "UpdaterService.deps.json",
            "UpdaterService.runtimeconfig.json",
            "updater-public.pem",
            "nssm.exe",
            "NSSM_LICENSE.txt"
        };

        foreach (var relativePath in preservedFiles)
        {
            string fullPath = Path.Combine(_targetDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, "PRESERVE-" + relativePath);
        }

        string obsolete = Path.Combine(_targetDir, "Obsolete.dll");
        File.WriteAllText(obsolete, "OBSOLETE");

        string zipPath = Path.Combine(_tempRoot, "package_allowlist_prune.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "Backend.API.dll", "NEW-BINARY");
        }

        UpdatePackageExtractor.Extract(zipPath, _targetDir, backupBaseDirectory: _backupsRoot);

        foreach (var relativePath in preservedFiles)
        {
            string fullPath = Path.Combine(_targetDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"La poda no debe eliminar '{relativePath}'.");
            Assert.Equal("PRESERVE-" + relativePath, File.ReadAllText(fullPath));
        }

        Assert.False(File.Exists(obsolete), "Un archivo no allowlisted sí debe eliminarse.");
    }

    [Fact]
    public void Extract_WhenTargetDirLooksLikeInstallRoot_Throws_AndDoesNotPruneOrMutate()
    {
        // Arrange: --targetDir apunta a {app} (contiene el cliente WPF) en lugar de {app}\BackendAPI.
        string desktopClient = Path.Combine(_targetDir, "Desktop.Client.exe");
        File.WriteAllText(desktopClient, "DESKTOP-CLIENT");
        string obsolete = Path.Combine(_targetDir, "Obsolete.Module.dll");
        File.WriteAllText(obsolete, "OBSOLETE");

        string zipPath = Path.Combine(_tempRoot, "package_valid_backend.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "Backend.API.dll", "NEW-BINARY");
        }

        // Act
        var ex = Assert.Throws<InvalidOperationException>(() =>
            UpdatePackageExtractor.Extract(zipPath, _targetDir, backupBaseDirectory: _backupsRoot));

        // Assert
        Assert.Contains("raíz de instalación", ex.Message);
        Assert.Contains("{app}\\BackendAPI", ex.Message);
        Assert.True(File.Exists(desktopClient), "El cliente WPF no debe eliminarse cuando el target es {app}.");
        Assert.Equal("DESKTOP-CLIENT", File.ReadAllText(desktopClient));
        Assert.True(File.Exists(obsolete), "La poda no debe ejecutarse si el target apunta a {app}.");
        Assert.False(
            File.Exists(Path.Combine(_targetDir, "Backend.API.dll")),
            "El paquete no debe commitearse antes de abortar por target inválido.");
    }

    [Fact]
    public void Extract_WhenPackageLacksBackendApiAssemblyAtRoot_Throws_AndDoesNotMutateTarget()
    {
        // Arrange: Backend.API.dll existe pero no en la raíz del paquete.
        string existingFile = Path.Combine(_targetDir, "Existing.Module.dll");
        File.WriteAllText(existingFile, "KEEP-ME");

        string zipPath = Path.Combine(_tempRoot, "package_without_root_backend.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "subdir/Backend.API.dll", "NESTED-BINARY");
            WriteEntry(archive, "Other.Module.dll", "OTHER");
        }

        // Act
        var ex = Assert.Throws<InvalidOperationException>(() =>
            UpdatePackageExtractor.Extract(zipPath, _targetDir, backupBaseDirectory: _backupsRoot));

        // Assert
        Assert.Contains("Backend.API.exe", ex.Message);
        Assert.Contains("Backend.API.dll", ex.Message);
        Assert.Contains("raíz", ex.Message);
        Assert.Equal("KEEP-ME", File.ReadAllText(existingFile));
        Assert.False(File.Exists(Path.Combine(_targetDir, "Other.Module.dll")));
        Assert.False(Directory.Exists(Path.Combine(_targetDir, "subdir")));
    }

    [Fact]
    public void Extract_WithSingleFileExePackage_CommitsBackendExe()
    {
        // 8.80-L22B: el publish de producción es single-file (Backend.API.exe), sin .dll.
        string zipPath = Path.Combine(_tempRoot, "single_file_exe_package.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "Backend.API.exe", "SINGLE-FILE-BINARY");
        }

        var transaction = UpdatePackageExtractor.Extract(zipPath, _targetDir, backupBaseDirectory: _backupsRoot);
        try
        {
            Assert.Equal("SINGLE-FILE-BINARY", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.exe")));
            Assert.False(File.Exists(Path.Combine(_targetDir, "Backend.API.dll")));
        }
        finally
        {
            transaction.DeleteBackup();
        }
    }

    [Fact]
    public void Extract_WithDllOnlyPackage_StillCommitsBackendDll()
    {
        // Paquetes framework-dependent (o anteriores al single-file) siguen siendo válidos.
        string zipPath = Path.Combine(_tempRoot, "dll_only_package.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "Backend.API.dll", "DLL-BINARY");
        }

        var transaction = UpdatePackageExtractor.Extract(zipPath, _targetDir, backupBaseDirectory: _backupsRoot);
        try
        {
            Assert.Equal("DLL-BINARY", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));
            Assert.False(File.Exists(Path.Combine(_targetDir, "Backend.API.exe")));
        }
        finally
        {
            transaction.DeleteBackup();
        }
    }

    [Fact]
    public void Extract_WhenCommitFails_RestoresReplacedBinaries_AndLogsRollback()
    {
        string replacementTarget = Path.Combine(_targetDir, "aaa_payload.dll");
        File.WriteAllText(replacementTarget, "ORIGINAL-BINARY");

        string collisionTarget = Path.Combine(_targetDir, "zzz_collision.dll");
        Directory.CreateDirectory(collisionTarget);

        string obsoleteTarget = Path.Combine(_targetDir, "obsolete_keep.dll");
        File.WriteAllText(obsoleteTarget, "KEEP-ME");

        string zipPath = Path.Combine(_tempRoot, "package_commit_failure.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            var firstEntry = archive.CreateEntry("aaa_payload.dll");
            using (var firstWriter = new StreamWriter(firstEntry.Open()))
            {
                firstWriter.Write("UPDATED-BINARY");
            }

            var collidingEntry = archive.CreateEntry("zzz_collision.dll");
            using (var collidingWriter = new StreamWriter(collidingEntry.Open()))
            {
                collidingWriter.Write("SHOULD-NOT-REPLACE-DIRECTORY");
            }

            WriteEntry(archive, "Backend.API.dll", "NEW-BINARY");
        }

        var loggedMessages = new System.Collections.Generic.List<string>();

        var ex = Record.Exception(() =>
            UpdatePackageExtractor.Extract(zipPath, _targetDir, msg => loggedMessages.Add(msg), backupBaseDirectory: _backupsRoot));

        Assert.NotNull(ex);
        Assert.Equal("ORIGINAL-BINARY", File.ReadAllText(replacementTarget));
        Assert.True(Directory.Exists(collisionTarget), "El directorio preexistente no debe ser reemplazado por un archivo.");
        Assert.True(File.Exists(obsoleteTarget), "Sin commit completo no debe ejecutarse la poda de archivos obsoletos.");
        Assert.Equal("KEEP-ME", File.ReadAllText(obsoleteTarget));
        Assert.Contains(loggedMessages, m => m.Contains("Restaurando respaldo"));
    }

    [Fact]
    public void Extract_PreservesSecretsEnvironmentAppSettingsAndCertificates()
    {
        // Arrange: archivos propiedad del usuario que el paquete no debe sobrescribir.
        string secretsPath = Path.Combine(_targetDir, "secrets.json");
        string envPath = Path.Combine(_targetDir, ".env");
        string appSettingsPath = Path.Combine(_targetDir, "appsettings.json");
        string certsDir = Path.Combine(_targetDir, "certs");
        string existingCertPath = Path.Combine(certsDir, "server.pfx");

        File.WriteAllText(secretsPath, "USER-SECRET");
        File.WriteAllText(envPath, "DB_PASSWORD=USER");
        File.WriteAllText(appSettingsPath, "{ \"User\": true }");
        Directory.CreateDirectory(certsDir);
        File.WriteAllText(existingCertPath, "USER-CERT");

        string zipPath = Path.Combine(_tempRoot, "package_with_user_files.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "secrets.json", "PACKAGE-SECRET");
            WriteEntry(archive, ".env", "DB_PASSWORD=PACKAGE");
            WriteEntry(archive, "appsettings.json", "{ \"User\": false }");
            WriteEntry(archive, "certs/server.pfx", "PACKAGE-CERT");
            WriteEntry(archive, "certs/new-ca.pfx", "PACKAGE-NEW-CERT");
            WriteEntry(archive, "Backend.API.dll", "NEW-BINARY");
        }

        // Act
        UpdatePackageExtractor.Extract(zipPath, _targetDir, backupBaseDirectory: _backupsRoot);

        // Assert
        Assert.Equal("USER-SECRET", File.ReadAllText(secretsPath));
        Assert.Equal("DB_PASSWORD=USER", File.ReadAllText(envPath));
        Assert.Contains("\"User\": true", File.ReadAllText(appSettingsPath));
        Assert.Equal("USER-CERT", File.ReadAllText(existingCertPath));
        Assert.False(File.Exists(Path.Combine(certsDir, "new-ca.pfx")), "certs/ debe preservarse completo.");
        Assert.Equal("NEW-BINARY", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));
    }

    [Fact]
    public void ResolveServiceManagerCommand_RejectsPlantedNssmOutsideTrustedRoots()
    {
        string scExePath = Path.Combine(Environment.SystemDirectory, "sc.exe");
        if (!File.Exists(scExePath))
        {
            return; // Host sin sc.exe: no hay fallback que afirmar.
        }

        string plantedDir = Path.Combine(_tempRoot, "planted");
        Directory.CreateDirectory(plantedDir);
        string plantedNssm = Path.Combine(plantedDir, "nssm.exe");
        File.WriteAllText(plantedNssm, "MALICIOUS");

        string? originalPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable(
                "PATH",
                plantedDir + Path.PathSeparator + (originalPath ?? string.Empty));

            var (fileName, arguments) = UpdaterService.Program.ResolveServiceManagerCommand(
                "stop",
                "PosBackendService",
                _targetDir);

            Assert.NotEqual(plantedNssm, fileName, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(scExePath, fileName, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(new[] { "stop", "PosBackendService" }, arguments);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
        }
    }

    [Fact]
    public void ResolveServiceManagerCommand_UsesNssmFromExplicitTargetDirectory()
    {
        string targetNssm = Path.Combine(_targetDir, "nssm.exe");
        File.WriteAllText(targetNssm, "TRUSTED");

        var (fileName, arguments) = UpdaterService.Program.ResolveServiceManagerCommand(
            "start",
            "PosBackendService",
            _targetDir);

        Assert.Equal(Path.GetFullPath(targetNssm), fileName, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(new[] { "start", "PosBackendService" }, arguments);
    }

    [Fact]
    public void ResolveServiceManagerCommand_RejectsToolsJunctionNssmAndFallsBackToSc()
    {
        string scExePath = Path.Combine(Environment.SystemDirectory, "sc.exe");
        if (!File.Exists(scExePath))
        {
            return; // Host sin sc.exe: no hay fallback que afirmar.
        }

        string outsideNssm = Path.Combine(_outsideDir, "nssm.exe");
        File.WriteAllText(outsideNssm, "MALICIOUS");

        string toolsJunction = Path.Combine(_targetDir, "tools");
        if (!TryCreateJunction(toolsJunction, _outsideDir))
        {
            return;
        }

        try
        {
            var (fileName, arguments) = UpdaterService.Program.ResolveServiceManagerCommand(
                "stop",
                "PosBackendService",
                _targetDir);

            Assert.NotEqual(Path.Combine(toolsJunction, "nssm.exe"), fileName, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(scExePath, fileName, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(new[] { "stop", "PosBackendService" }, arguments);
        }
        finally
        {
            TryDeleteJunction(toolsJunction);
        }
    }

    [Fact]
    public void ProgramMain_RejectsTamperedSignedPackage_BeforeStoppingServiceOrExtracting()
    {
        using var releaseKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, releaseKey);

        byte[] packageBytes = File.ReadAllBytes(packagePath);
        packageBytes[^1] ^= 0x01;
        File.WriteAllBytes(packagePath, packageBytes);

        int exitCode = UpdaterService.Program.Run(
            new[]
            {
                "--serviceName", "PosBackendService",
                "--targetDir", _targetDir,
                "--package", packagePath
            },
            testPublicKeyPemOverride: releaseKey.ExportSubjectPublicKeyInfoPem(),
            updaterDataRoot: _updaterDataRoot);

        Assert.NotEqual(0, exitCode);
        Assert.Empty(Directory.GetFiles(_targetDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void ProgramMain_RejectsPackageSignedByUnknownKey_AndDoesNotExtract()
    {
        using var releaseKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, releaseKey);

        string? originalPem = Environment.GetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideVariable);
        string? originalOptIn = Environment.GetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideOptInVariable);
        try
        {
            Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideVariable, null);
            Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideOptInVariable, null);

            int exitCode = UpdaterService.Program.Main(new[]
            {
                "--serviceName", "PosBackendService",
                "--targetDir", _targetDir,
                "--package", packagePath
            });

            Assert.NotEqual(0, exitCode);
            Assert.Empty(Directory.GetFiles(_targetDir, "*", SearchOption.AllDirectories));
        }
        finally
        {
            Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideVariable, originalPem);
            Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideOptInVariable, originalOptIn);
        }
    }

    [Fact]
    public void ProgramMain_RejectsHashSidecarWithoutSignature_AndDoesNotExtract()
    {
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        File.WriteAllText(packagePath + ".sha256", UpdaterSignatureTestFactory.ComputeSha256(packagePath));

        int exitCode = UpdaterService.Program.Main(new[]
        {
            "--serviceName", "PosBackendService",
            "--targetDir", _targetDir,
            "--package", packagePath
        });

        Assert.NotEqual(0, exitCode);
        Assert.Empty(Directory.GetFiles(_targetDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void ProgramMain_WithValidSignatureButMismatchedOperatorHash_RejectsBeforeExtraction()
    {
        using var releaseKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, releaseKey);

        int exitCode = UpdaterService.Program.Run(
            new[]
            {
                "--serviceName", "PosBackendService",
                "--targetDir", _targetDir,
                "--package", packagePath,
                "--hash", new string('0', 64)
            },
            testPublicKeyPemOverride: releaseKey.ExportSubjectPublicKeyInfoPem(),
            updaterDataRoot: _updaterDataRoot);

        Assert.NotEqual(0, exitCode);
        Assert.Empty(Directory.GetFiles(_targetDir, "*", SearchOption.AllDirectories));
    }

#if !DEBUG
    [Fact]
    public void ProgramMain_InRelease_IgnoresEnvVarOverrideEvenWithDoubleOptIn()
    {
        using var releaseKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, releaseKey);

        string? originalPem = Environment.GetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideVariable);
        string? originalOptIn = Environment.GetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideOptInVariable);
        try
        {
            Environment.SetEnvironmentVariable(
                UpdateSignatureVerifier.PublicKeyOverrideVariable,
                releaseKey.ExportSubjectPublicKeyInfoPem());
            Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideOptInVariable, "1");

            int exitCode = UpdaterService.Program.Main(new[]
            {
                "--serviceName", "PosBackendService",
                "--targetDir", _targetDir,
                "--package", packagePath
            });

            Assert.NotEqual(0, exitCode);
            Assert.Empty(Directory.GetFiles(_targetDir, "*", SearchOption.AllDirectories));
        }
        finally
        {
            Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideVariable, originalPem);
            Environment.SetEnvironmentVariable(UpdateSignatureVerifier.PublicKeyOverrideOptInVariable, originalOptIn);
        }
    }
#endif

    [Fact]
    public void ProgramRun_WhenStartCommandFails_ReturnsNonZero()
    {
        using var releaseKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, releaseKey);

        int exitCode = UpdaterService.Program.Run(
            new[]
            {
                "--serviceName", "PosBackendService",
                "--targetDir", _targetDir,
                "--package", packagePath
            },
            testPublicKeyPemOverride: releaseKey.ExportSubjectPublicKeyInfoPem(),
            controlService: (action, _, _) => !string.Equals(action, "start", StringComparison.OrdinalIgnoreCase),
            waitForStopped: _ => true,
            waitForRunning: _ => true,
            stabilityDelay: () => { },
            healthProbe: (_, _) => Task.FromResult<HttpStatusCode?>(HttpStatusCode.OK),
            updaterDataRoot: _updaterDataRoot);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public void ProgramRun_WhenServiceDoesNotReachRunning_ReturnsNonZero()
    {
        using var releaseKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, releaseKey);

        int exitCode = UpdaterService.Program.Run(
            new[]
            {
                "--serviceName", "PosBackendService",
                "--targetDir", _targetDir,
                "--package", packagePath
            },
            testPublicKeyPemOverride: releaseKey.ExportSubjectPublicKeyInfoPem(),
            controlService: (_, _, _) => true,
            waitForStopped: _ => true,
            waitForRunning: _ => false,
            stabilityDelay: () => { },
            healthProbe: (_, _) => Task.FromResult<HttpStatusCode?>(HttpStatusCode.OK),
            updaterDataRoot: _updaterDataRoot);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public void ProgramRun_WhenServiceStartsAndStaysRunning_RetainsBackupJournalAndState_AndReturnsZero()
    {
        using var releaseKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string packagePath = UpdaterSignatureTestFactory.CreatePackage(_tempRoot);
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, releaseKey);

        int exitCode = UpdaterService.Program.Run(
            new[]
            {
                "--serviceName", "PosBackendService",
                "--targetDir", _targetDir,
                "--package", packagePath
            },
            testPublicKeyPemOverride: releaseKey.ExportSubjectPublicKeyInfoPem(),
            controlService: (_, _, _) => true,
            waitForStopped: _ => true,
            waitForRunning: _ => true,
            stabilityDelay: () => { },
            healthProbe: (_, _) => Task.FromResult<HttpStatusCode?>(HttpStatusCode.OK),
            updaterDataRoot: _updaterDataRoot);

        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(Path.Combine(_targetDir, "Backend.API.dll")));

        var backupDirectories = CollectNewBackupDirectories();
        Assert.Single(backupDirectories);
        var journal = RollbackJournal.Load(backupDirectories[0]);
        Assert.True(journal.CommitVerified);
        Assert.NotNull(journal.VerifiedAtUtc);
        Assert.Equal("1.0.0", journal.TargetVersion);

        string statePath = UpdaterStateStore.GetStateFilePath(_updaterDataRoot);
        Assert.True(File.Exists(statePath));
        Assert.True(UpdaterStateStore.TryReadInstalledVersion(_updaterDataRoot, _targetDir, out var installed, out _));
        Assert.Equal("1.0.0", installed?.Raw);
    }

    [Fact]
    public void ProgramRun_WhenNewServiceCrashesAfterStart_RestoresPreviousBinaries_RestartsOldService_AndKeepsBackup()
    {
        using var releaseKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        string previousDll = Path.Combine(_targetDir, "Backend.API.dll");
        string prunedDll = Path.Combine(_targetDir, "Legacy.Module.dll");
        File.WriteAllText(previousDll, "PREVIOUS-BINARY");
        File.WriteAllText(prunedDll, "PREVIOUS-LEGACY");

        string packagePath = Path.Combine(_tempRoot, "crash_package.zip");
        using (var zipStream = new FileStream(packagePath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "Backend.API.exe", "NEW-SINGLE-FILE");
            WriteEntry(archive, "New.Module.dll", "NEW-MODULE");
        }
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, releaseKey);

        var serviceActions = new List<string>();
        int runningChecks = 0;
        var consoleOutput = new StringWriter();
        TextWriter originalOutput = Console.Out;
        int exitCode;
        try
        {
            Console.SetOut(consoleOutput);
            exitCode = UpdaterService.Program.Run(
                new[]
                {
                    "--serviceName", "PosBackendService",
                    "--targetDir", _targetDir,
                    "--package", packagePath
                },
                testPublicKeyPemOverride: releaseKey.ExportSubjectPublicKeyInfoPem(),
                controlService: (action, _, _) =>
                {
                    serviceActions.Add(action);
                    return true;
                },
                waitForStopped: _ => true,
                // 1er chequeo: arrancó. 2do (estabilidad): crasheó. 3ro: reinicio con binarios previos.
                waitForRunning: _ => ++runningChecks != 2,
                stabilityDelay: () => { },
                healthProbe: (_, _) => Task.FromResult<HttpStatusCode?>(HttpStatusCode.OK),
                updaterDataRoot: _updaterDataRoot);
        }
        finally
        {
            Console.SetOut(originalOutput);
        }

        Assert.NotEqual(0, exitCode);

        // Restauración completa: binarios reemplazados, archivos nuevos eliminados y podados recuperados.
        Assert.Equal("PREVIOUS-BINARY", File.ReadAllText(previousDll));
        Assert.False(File.Exists(Path.Combine(_targetDir, "Backend.API.exe")));
        Assert.False(File.Exists(Path.Combine(_targetDir, "New.Module.dll")));
        Assert.Equal("PREVIOUS-LEGACY", File.ReadAllText(prunedDll));

        // El servicio previo se reinició tras el rollback.
        Assert.Equal(2, serviceActions.Count(action => action == "start"));

        var backupDirectories = CollectNewBackupDirectories();
        Assert.Single(backupDirectories);
        string backupDirectory = backupDirectories[0];
        Assert.True(Directory.Exists(backupDirectory), "El respaldo debe conservarse para diagnóstico tras el rollback.");
        Assert.True(File.Exists(Path.Combine(backupDirectory, "Backend.API.dll")));
        var journal = RollbackJournal.Load(backupDirectory);
        Assert.False(journal.CommitVerified);
        Assert.False(File.Exists(UpdaterStateStore.GetStateFilePath(_updaterDataRoot)));

        string console = consoleOutput.ToString();
        Assert.Contains("Rollback", console);
        Assert.Contains(backupDirectory, console);
    }

    [Fact]
    public void ProgramRun_WhenNewServiceCrashesAfterStart_StopsServiceBeforeRollback()
    {
        using var releaseKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        string previousDll = Path.Combine(_targetDir, "Backend.API.dll");
        File.WriteAllText(previousDll, "PREVIOUS-BINARY");

        string packagePath = Path.Combine(_tempRoot, "crash_stop_package.zip");
        using (var zipStream = new FileStream(packagePath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "Backend.API.exe", "NEW-SINGLE-FILE");
            WriteEntry(archive, "New.Module.dll", "NEW-MODULE");
        }
        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, releaseKey);

        string newModuleDll = Path.Combine(_targetDir, "New.Module.dll");
        var events = new List<string>();
        int runningChecks = 0;
        int stoppedWaits = 0;
        bool? newModulePresentAtRollbackStop = null;

        int exitCode = UpdaterService.Program.Run(
            new[]
            {
                "--serviceName", "PosBackendService",
                "--targetDir", _targetDir,
                "--package", packagePath
            },
            testPublicKeyPemOverride: releaseKey.ExportSubjectPublicKeyInfoPem(),
            controlService: (action, _, _) =>
            {
                events.Add($"control:{action}");
                return true;
            },
            waitForStopped: _ =>
            {
                events.Add("waitStopped");
                stoppedWaits++;
                if (stoppedWaits > 1)
                {
                    // Segunda espera: la del rollback. Si el stop precede a Rollback(),
                    // los binarios nuevos aun estan en disco en este punto.
                    newModulePresentAtRollbackStop = File.Exists(newModuleDll);
                }
                return true;
            },
            // 1er chequeo: arrancó. 2do (estabilidad): crasheó. 3ro: reinicio con binarios previos.
            waitForRunning: _ => ++runningChecks != 2,
            stabilityDelay: () => { },
            healthProbe: (_, _) => Task.FromResult<HttpStatusCode?>(HttpStatusCode.OK),
            updaterDataRoot: _updaterDataRoot);

        Assert.NotEqual(0, exitCode);
        Assert.Equal("PREVIOUS-BINARY", File.ReadAllText(previousDll));

        // El rollback debe detener el servicio (liberando .exe/.dll bloqueados) y esperar
        // la detención completa ANTES de restaurar los binarios previos.
        Assert.True(stoppedWaits >= 2, "Se esperaba una espera de detención adicional antes del rollback.");
        int rollbackStopIndex = events.FindLastIndex(e => e == "control:stop");
        Assert.True(rollbackStopIndex >= 0, "No se registró el stop previo al rollback.");
        Assert.True(
            rollbackStopIndex + 1 < events.Count && events[rollbackStopIndex + 1] == "waitStopped",
            "El stop del rollback debe estar seguido inmediatamente de la espera de detención.");
        Assert.True(newModulePresentAtRollbackStop == true, "El stop del rollback debe ejecutarse antes de restaurar los binarios previos.");
        Assert.Equal(2, events.Count(e => e == "control:start"));
    }

    private static void WriteEntry(ZipArchive archive, string entryName, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(entryName).Open());
        writer.Write(content);
    }

    // Audit Round 4 (#2): uncompressed size / entry-count caps.

    [Fact]
    public void Extract_DeclaredUncompressedSizeExceedsCap_ThrowsInvalidData()
    {
        string zipPath = Path.Combine(_tempRoot, "declared_cap.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "Backend.API.dll", new string('A', 100));
        }

        var ex = Assert.Throws<InvalidDataException>(() =>
            UpdatePackageExtractor.Extract(zipPath, _targetDir, maxTotalUncompressedBytes: 10, backupBaseDirectory: _backupsRoot));

        Assert.Contains("uncompressed", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(_targetDir, "Backend.API.dll")));
    }

    [Fact]
    public void Extract_EntryCountExceedsCap_ThrowsInvalidData()
    {
        string zipPath = Path.Combine(_tempRoot, "entry_count_cap.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "Backend.API.dll", "BINARY");
            WriteEntry(archive, "extra.txt", "EXTRA");
        }

        var ex = Assert.Throws<InvalidDataException>(() =>
            UpdatePackageExtractor.Extract(zipPath, _targetDir, maxEntries: 1, backupBaseDirectory: _backupsRoot));

        Assert.Contains("entries", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Extract_ForgedDeclaredSizeButStreamedBytesExceedCap_ThrowsInvalidData()
    {
        string zipPath = Path.Combine(_tempRoot, "forged_header_cap.zip");
        using (var zipStream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            // Stored (uncompressed) entry: the reader streams by compressed size, so forging
            // the declared uncompressed size down cannot truncate the streamed bytes.
            var entry = archive.CreateEntry("Backend.API.dll", CompressionLevel.NoCompression);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(new string('A', 1000));
        }

        // Forge the declared uncompressed size (local header offset 22, central header
        // offset 24) down to 10 bytes: the declared pre-check passes, so only the streamed
        // byte counting can stop the zip-bomb payload.
        byte[] zipBytes = File.ReadAllBytes(zipPath);
        PatchDeclaredUncompressedSize(zipBytes, declaredSize: 10);
        File.WriteAllBytes(zipPath, zipBytes);

        var ex = Assert.Throws<InvalidDataException>(() =>
            UpdatePackageExtractor.Extract(zipPath, _targetDir, maxTotalUncompressedBytes: 100, backupBaseDirectory: _backupsRoot));

        Assert.Contains("uncompressed", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(_targetDir, "Backend.API.dll")));
    }

    private static void PatchDeclaredUncompressedSize(byte[] zipBytes, uint declaredSize)
    {
        // Local file headers: PK\x03\x04, uncompressed size at +22 (uint32 LE).
        for (int i = 0; i + 26 <= zipBytes.Length; i++)
        {
            if (zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x03 && zipBytes[i + 3] == 0x04)
            {
                BitConverter.TryWriteBytes(zipBytes.AsSpan(i + 22, 4), declaredSize);
            }
            // Central directory headers: PK\x01\x02, uncompressed size at +24 (uint32 LE).
            else if (i + 28 <= zipBytes.Length
                && zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x01 && zipBytes[i + 3] == 0x02)
            {
                BitConverter.TryWriteBytes(zipBytes.AsSpan(i + 24, 4), declaredSize);
            }
        }
    }

    private static bool TryCreateJunction(string junctionPath, string targetPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var process = Process.Start(psi);
        if (process == null) return false;
        if (!process.WaitForExit(10000)) return false;
        return process.ExitCode == 0 && Directory.Exists(junctionPath);
    }

    private static void TryDeleteJunction(string junctionPath)
    {
        try
        {
            if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath);
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"[UPDATER_TEST_CLEANUP] No se pudo eliminar el junction {junctionPath}: {ex.Message}");
        }
    }
}
