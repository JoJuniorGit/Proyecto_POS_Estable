using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace UpdaterService;

public static class UpdatePackageExtractor
{
    private const int UnixSymlinkMask = 0xF000;
    private const int UnixSymlinkFlag = 0xA000;

    /// <summary>
    /// Extrae un paquete de actualización ZIP aplicando controles de seguridad:
    /// - Extracción a staging con verificación previa al reemplazo en el destino.
    /// - Reemplazo con respaldo del contenido previo y restauración ante fallo.
    /// - Prevención contra Zip Slip / Path Traversal (rutas relativas ../ y rutas absolutas).
    /// - Detección y rechazo de enlaces simbólicos (Symlinks / Reparse Points) y nombres ADS (':').
    /// - Preservation of user-owned configuration/secret files only at the package root
    ///   (appsettings.json, appsettings.Production.json, appsettings.Development.json, secrets.json, .env)
    ///   and of every file under the certs/ directory.
    /// - Rejection, before any mutation, of a target that looks like the install root ({app}) and of
    ///   packages without Backend.API.exe or Backend.API.dll at their root.
    /// - Pruning of obsolete destination files after a fully successful commit: obsolete files are
    ///   moved into the backup directory so a post-start rollback can restore them, with a
    ///   conservative case-insensitive allowlist for user-owned and updater files.
    /// - Devuelve una <see cref="UpdatePackageTransaction"/> con el journal del commit y el respaldo
    ///   temporal. El llamador elimina el respaldo solo cuando el nuevo servicio arranca sano; así un
    ///   fallo de arranque puede restaurar los binarios previos (LOTE 22B, S6).
    /// - Registro y auditoría en consola o delegado de log de cualquier intento sospechoso.
    /// </summary>
    public static UpdatePackageTransaction Extract(
        string packagePath,
        string targetDir,
        Action<string>? logAction = null,
        long maxTotalUncompressedBytes = 1L * 1024 * 1024 * 1024,
        int maxEntries = 10_000,
        string? backupBaseDirectory = null,
        string? sourceVersion = null,
        string? targetVersion = null,
        DateTimeOffset? createdAtUtc = null)
        => ExtractCore(
            packagePath: packagePath,
            targetDir: targetDir,
            logAction: logAction,
            maxTotalUncompressedBytes: maxTotalUncompressedBytes,
            maxEntries: maxEntries,
            backupBaseDirectory: backupBaseDirectory,
            sourceVersion: sourceVersion,
            targetVersion: targetVersion,
            createdAtUtc: createdAtUtc,
            saveJournal: RollbackJournal.SaveAtomic,
            pruneObsoleteFiles: PruneObsoleteFiles);

    internal static UpdatePackageTransaction ExtractWithHooks(
        string packagePath,
        string targetDir,
        string? backupBaseDirectory,
        Action<string, RollbackJournal>? saveJournal = null,
        Action<string, List<(string RelativePath, long Length)>, Action<string>, UpdatePackageTransaction>? pruneObsoleteFiles = null)
        => ExtractCore(
            packagePath: packagePath,
            targetDir: targetDir,
            logAction: null,
            maxTotalUncompressedBytes: 1L * 1024 * 1024 * 1024,
            maxEntries: 10_000,
            backupBaseDirectory: backupBaseDirectory,
            sourceVersion: null,
            targetVersion: null,
            createdAtUtc: null,
            saveJournal: saveJournal ?? RollbackJournal.SaveAtomic,
            pruneObsoleteFiles: pruneObsoleteFiles ?? PruneObsoleteFiles);

    private static UpdatePackageTransaction ExtractCore(
        string packagePath,
        string targetDir,
        Action<string>? logAction,
        long maxTotalUncompressedBytes,
        int maxEntries,
        string? backupBaseDirectory,
        string? sourceVersion,
        string? targetVersion,
        DateTimeOffset? createdAtUtc,
        Action<string, RollbackJournal> saveJournal,
        Action<string, List<(string RelativePath, long Length)>, Action<string>, UpdatePackageTransaction> pruneObsoleteFiles)
    {
        var log = logAction ?? Console.WriteLine;

        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
        {
            throw new FileNotFoundException("El archivo de actualización no existe o la ruta está vacía.", packagePath);
        }

        string canonicalTargetDir = Path.GetFullPath(targetDir);
        if (!canonicalTargetDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
        {
            canonicalTargetDir += Path.DirectorySeparatorChar;
        }

        string effectiveBackupBaseDir = !string.IsNullOrWhiteSpace(backupBaseDirectory)
            ? Path.GetFullPath(backupBaseDirectory)
            : UpdaterStateStore.GetBackupsDirectory(UpdaterStateStore.GetDefaultDataRoot());
        DateTimeOffset effectiveCreatedAtUtc = createdAtUtc ?? DateTimeOffset.UtcNow;

        log($"[Updater] Iniciando extracción segura de '{packagePath}' en '{canonicalTargetDir}'...");

        string stagingDir = Path.Combine(Path.GetTempPath(), "PosUpdaterStaging_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        try
        {
            var stagedFiles = ExtractToStaging(packagePath, stagingDir, canonicalTargetDir, log, maxTotalUncompressedBytes, maxEntries);
            VerifyStaging(stagingDir, stagedFiles, log);
            EnsureSafeBackendDeployment(canonicalTargetDir, stagedFiles);
            var transaction = CommitStaging(
                stagingDir,
                canonicalTargetDir,
                effectiveBackupBaseDir,
                sourceVersion,
                targetVersion,
                effectiveCreatedAtUtc,
                log);

            // S6 (#10): persist the rollback journal before pruning, refresh it if pruning
            // records moved files, and roll back automatically if any post-commit step fails
            // so the target is never left half-moved without a recoverable journal.
            try
            {
                saveJournal(transaction.BackupDirectory, transaction.Journal);
                int prunedFileCountBefore = transaction.Journal.PrunedFiles.Count;
                pruneObsoleteFiles(canonicalTargetDir, stagedFiles, log, transaction);
                if (transaction.Journal.PrunedFiles.Count > prunedFileCountBefore)
                {
                    saveJournal(transaction.BackupDirectory, transaction.Journal);
                }

                log("[Updater] Extracción completada exitosamente.");
                return transaction;
            }
            catch (Exception ex)
            {
                RollbackFailedCommit(
                    transaction,
                    "durante los pasos posteriores al reemplazo de binarios",
                    ex,
                    log,
                    saveJournal);
                throw;
            }
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    private static void RollbackFailedCommit(
        UpdatePackageTransaction transaction,
        string context,
        Exception ex,
        Action<string> log,
        Action<string, RollbackJournal> saveJournal)
    {
        log($"[Updater] ERROR CRÍTICO {context}: {ex.Message}. Restaurando respaldo...");
        bool restored = transaction.Rollback(log);
        if (restored)
        {
            transaction.DeleteBackup(log);
            return;
        }

        try
        {
            saveJournal(transaction.BackupDirectory, transaction.Journal);
        }
        catch (Exception journalEx)
        {
            log($"[Updater] [AVISO] No se pudo guardar el journal tras restauración incompleta: {journalEx.Message}");
        }
        log($"[Updater] [AVISO] Restauración incompleta. Respaldo conservado en: '{transaction.BackupDirectory}'");
    }

    private static List<(string RelativePath, long Length)> ExtractToStaging(
        string packagePath, string stagingDir, string canonicalTargetDir, Action<string> log,
        long maxTotalUncompressedBytes, int maxEntries)
    {
        var stagedFiles = new List<(string RelativePath, long Length)>();
        // Audit Round 4 (#2): zip-bomb caps. Declared lengths are only a pre-check; the streamed
        // copy below counts ACTUAL bytes so forged ZIP headers cannot bypass the cumulative cap.
        long cumulativeDeclaredBytes = 0;
        long cumulativeActualBytes = 0;
        int stagedEntryCount = 0;

        using var archive = ZipFile.OpenRead(packagePath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Name)) continue; // Entrada de directorio

            // 1. Detección y rechazo de rutas absolutas
            if (Path.IsPathRooted(entry.FullName))
            {
                log($"[ZipSlip_AUDIT] Intento de extracción con ruta absoluta detectado: '{entry.FullName}'");
                throw new SecurityException($"[ZipSlip] Ruta absoluta no permitida en archivo ZIP: '{entry.FullName}'");
            }

            if (entry.FullName.Contains(':'))
            {
                log($"[ZipSlip_AUDIT] Nombre de entrada con ADS NTFS ':' detectado: '{entry.FullName}'");
                throw new SecurityException($"[ZipSlip] Nombre de entrada no permitido (ADS NTFS): '{entry.FullName}'");
            }

            // 2. Detección y mitigación de Symlinks / Reparse Points
            int unixMode = entry.ExternalAttributes >> 16;
            bool isUnixSymlink = (unixMode & UnixSymlinkMask) == UnixSymlinkFlag;
            bool isWindowsReparse = (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0;
            if (isUnixSymlink || isWindowsReparse)
            {
                log($"[ZipSlip_AUDIT] Enlace simbólico o Reparse Point omitido por seguridad: '{entry.FullName}'");
                continue;
            }

            // 3. Validación de escape de directorio (Zip Slip relativo ../)
            string destinationPath = Path.GetFullPath(Path.Combine(canonicalTargetDir, entry.FullName));
            if (!destinationPath.StartsWith(canonicalTargetDir, StringComparison.OrdinalIgnoreCase))
            {
                log($"[ZipSlip_AUDIT] Intento de evasión de directorio detectado: Archivo='{entry.FullName}', Destino Canónico='{canonicalTargetDir}', Calculado='{destinationPath}'");
                throw new SecurityException($"[ZipSlip] Intento de extracción fuera del directorio destino detectado: '{entry.FullName}'");
            }

            string relativePath = Path.GetRelativePath(canonicalTargetDir, destinationPath);

            // 4. Preserve user-owned configuration/secret files. Root files are matched by exact
            // name; certificates are preserved at any depth under the package certs/ directory.
            bool isRootConfigFile = relativePath.Equals("appsettings.json", StringComparison.OrdinalIgnoreCase)
                || relativePath.Equals("appsettings.Production.json", StringComparison.OrdinalIgnoreCase)
                || relativePath.Equals("appsettings.Development.json", StringComparison.OrdinalIgnoreCase)
                || relativePath.Equals("secrets.json", StringComparison.OrdinalIgnoreCase)
                || relativePath.Equals(".env", StringComparison.OrdinalIgnoreCase);

            bool isCertificateFile = relativePath.StartsWith(
                "certs" + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);

            if (isRootConfigFile || isCertificateFile)
            {
                log($"[Updater] Preservando archivo sensible existente del usuario: {relativePath}");
                continue;
            }

            EnsureNoReparsePointComponents(canonicalTargetDir, destinationPath, entry.FullName, log);

            // Audit Round 4 (#2): caps enforced AFTER the skip filters (symlink/reparse entries
            // and preserved config/certificate files never reach staging, so they do not count).
            stagedEntryCount++;
            if (stagedEntryCount > maxEntries)
            {
                log($"[Updater] [ZipBomb] Entry-count cap exceeded: '{entry.FullName}' (maxEntries={maxEntries}).");
                throw new InvalidDataException(
                    $"[Updater] Package rejected: number of entries exceeds the cap of {maxEntries} entries ('{entry.FullName}').");
            }

            if (entry.Length < 0 || entry.Length > maxTotalUncompressedBytes - cumulativeDeclaredBytes)
            {
                log($"[Updater] [ZipBomb] Declared uncompressed size cap exceeded at '{entry.FullName}': declared={entry.Length}, cumulativeDeclared={cumulativeDeclaredBytes}, maxTotalUncompressedBytes={maxTotalUncompressedBytes}.");
                throw new InvalidDataException(
                    $"[Updater] Package rejected: total uncompressed size exceeds the cap of {maxTotalUncompressedBytes} bytes ('{entry.FullName}').");
            }

            cumulativeDeclaredBytes += entry.Length;

            // 5. Extracción al staging (mismo layout relativo que el destino), counting actual
            // uncompressed bytes written so a forged declared length cannot smuggle a zip bomb.
            string stagedPath = Path.Combine(stagingDir, relativePath);
            string? stagedDirectory = Path.GetDirectoryName(stagedPath);
            if (stagedDirectory != null && !Directory.Exists(stagedDirectory))
            {
                Directory.CreateDirectory(stagedDirectory);
            }

            long entryActualBytes = 0;
            using (var entryStream = entry.Open())
            using (var destinationStream = new FileStream(stagedPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cumulativeActualBytes += read;
                    entryActualBytes += read;
                    if (cumulativeActualBytes > maxTotalUncompressedBytes)
                    {
                        log($"[Updater] [ZipBomb] Actual uncompressed size cap exceeded while streaming '{entry.FullName}': cumulativeActual={cumulativeActualBytes}, maxTotalUncompressedBytes={maxTotalUncompressedBytes}.");
                        throw new InvalidDataException(
                            $"[Updater] Package rejected: total uncompressed size exceeds the cap of {maxTotalUncompressedBytes} bytes while extracting '{entry.FullName}'.");
                    }

                    destinationStream.Write(buffer, 0, read);
                }
            }

            stagedFiles.Add((relativePath, entryActualBytes));
        }

        return stagedFiles;
    }

    private static void VerifyStaging(string stagingDir, List<(string RelativePath, long Length)> stagedFiles, Action<string> log)
    {
        foreach (var (relativePath, expectedLength) in stagedFiles)
        {
            var stagedFile = new FileInfo(Path.Combine(stagingDir, relativePath));
            if (!stagedFile.Exists || stagedFile.Length != expectedLength)
            {
                throw new IOException($"[Updater] Verificación de staging fallida para '{relativePath}'.");
            }
        }

        log($"[Updater] Staging verificado ({stagedFiles.Count} archivos).");
    }

    // Pruning assumes the target is the backend directory ({app}\BackendAPI) and the package is a
    // backend payload. A wrong --targetDir or package would delete install-root files, so both
    // are rejected before CommitStaging touches the destination.
    private static void EnsureSafeBackendDeployment(
        string canonicalTargetDir,
        List<(string RelativePath, long Length)> stagedFiles)
    {
        if (File.Exists(Path.Combine(canonicalTargetDir, "Desktop.Client.exe")))
        {
            throw new InvalidOperationException(
                $"[Updater] El directorio destino '{canonicalTargetDir}' parece ser la raíz de instalación ({{app}}); la poda espera el directorio del backend ({{app}}\\BackendAPI).");
        }

        // 8.80-L22B: production publishes Backend.API as a single-file .exe, while older or
        // framework-dependent packages still ship Backend.API.dll. Either one identifies a
        // backend package; the package is rejected only when neither exists at the root.
        bool containsBackendAssembly = stagedFiles.Any(file =>
        {
            string normalized = NormalizeRelativePath(file.RelativePath);
            return normalized.Equals("Backend.API.exe", StringComparison.OrdinalIgnoreCase)
                || normalized.Equals("Backend.API.dll", StringComparison.OrdinalIgnoreCase);
        });
        if (!containsBackendAssembly)
        {
            throw new InvalidOperationException(
                "[Updater] El paquete no contiene 'Backend.API.exe' ni 'Backend.API.dll' en su raíz; no parece un paquete del backend. Se aborta antes de reemplazar o podar archivos.");
        }
    }

    private static UpdatePackageTransaction CommitStaging(
        string stagingDir,
        string canonicalTargetDir,
        string backupBaseDirectory,
        string? sourceVersion,
        string? targetVersion,
        DateTimeOffset createdAtUtc,
        Action<string> log)
    {
        var stagedFiles = Directory.GetFiles(stagingDir, "*", SearchOption.AllDirectories);
        string sanitizedVersion = SanitizeVersionForDirectoryName(targetVersion);
        string backupFolderName = $"{createdAtUtc.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}_{sanitizedVersion}_{Guid.NewGuid().ToString("N")[..8]}";
        string backupDir = Path.Combine(backupBaseDirectory, backupFolderName);
        string normalizedTargetDir = canonicalTargetDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var transaction = new UpdatePackageTransaction(
            backupDir,
            normalizedTargetDir,
            sourceVersion,
            string.IsNullOrWhiteSpace(targetVersion) ? "unknown" : targetVersion,
            createdAtUtc);

        Directory.CreateDirectory(backupDir);
        try
        {
            foreach (var stagedFile in stagedFiles)
            {
                string relativePath = Path.GetRelativePath(stagingDir, stagedFile);
                string normalizedRelativePath = NormalizeRelativePath(relativePath);
                string destinationPath = Path.GetFullPath(Path.Combine(canonicalTargetDir, relativePath));
                if (!destinationPath.StartsWith(canonicalTargetDir, StringComparison.OrdinalIgnoreCase))
                {
                    throw new SecurityException($"[ZipSlip] Intento de extracción fuera del directorio destino detectado: '{relativePath}'");
                }

                EnsureNoReparsePointComponents(canonicalTargetDir, destinationPath, relativePath, log);

                string? destinationDirectory = Path.GetDirectoryName(destinationPath);
                if (destinationDirectory != null && !Directory.Exists(destinationDirectory))
                {
                    CreateDirectoriesWithJournal(canonicalTargetDir, destinationDirectory, transaction);
                }

                if (File.Exists(destinationPath))
                {
                    string backupPath = Path.Combine(backupDir, relativePath);
                    string? backupDirectory = Path.GetDirectoryName(backupPath);
                    if (backupDirectory != null && !Directory.Exists(backupDirectory))
                    {
                        Directory.CreateDirectory(backupDirectory);
                    }

                    File.Copy(destinationPath, backupPath, overwrite: true);
                    transaction.RegisterReplacedFile(destinationPath, backupPath, normalizedRelativePath);
                }
                else
                {
                    transaction.RegisterCreatedFile(destinationPath, normalizedRelativePath);
                }

                File.Copy(stagedFile, destinationPath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            RollbackFailedCommit(transaction, "durante el reemplazo de binarios", ex, log, RollbackJournal.SaveAtomic);
            throw;
        }

        log("[Updater] Binarios reemplazados con respaldo verificado del contenido previo.");
        log($"[Updater] Respaldo de binarios previos: '{backupDir}' (conservado según política de retención).");
        return transaction;
    }

    private static void CreateDirectoriesWithJournal(
        string canonicalTargetDir,
        string destinationDirectory,
        UpdatePackageTransaction transaction)
    {
        string relativeDir = Path.GetRelativePath(canonicalTargetDir, destinationDirectory);
        if (string.IsNullOrWhiteSpace(relativeDir) || relativeDir == ".")
        {
            return;
        }

        string currentPath = canonicalTargetDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (string segment in relativeDir.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            currentPath = Path.Combine(currentPath, segment);
            if (!Directory.Exists(currentPath))
            {
                Directory.CreateDirectory(currentPath);
                string normalizedRelativeDir = NormalizeRelativePath(Path.GetRelativePath(canonicalTargetDir, currentPath));
                transaction.RegisterCreatedDirectory(currentPath, normalizedRelativeDir);
            }
        }
    }

    private static string SanitizeVersionForDirectoryName(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return "unknown";
        }

        var builder = new StringBuilder(version.Length);
        foreach (char ch in version.Trim())
        {
            if (builder.Length >= 64)
            {
                break;
            }

            if (ch is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '.' or '-' or '_')
            {
                builder.Append(ch);
            }
            else
            {
                builder.Append('_');
            }
        }

        string sanitized = builder.ToString().Trim('.');
        return string.IsNullOrEmpty(sanitized) ? "unknown" : sanitized;
    }

    // Destination content that must survive an update even when it is not part of the API package:
    // installer-created files (secrets.json, appsettings.Production.json, logs/, certs/, nssm.exe),
    // operator-owned runtime data (backups/, tools/), and the updater itself when it lives under the
    // same destination. Derived from installer/setup.iss and Configure-PosService.ps1.
    private static readonly string[] PreservedDirectoryPrefixes =
    {
        "logs/",
        "certs/",
        "backups/",
        "tools/",
        "UpdaterService/"
    };

    private static void PruneObsoleteFiles(
        string canonicalTargetDir,
        List<(string RelativePath, long Length)> stagedFiles,
        Action<string> log,
        UpdatePackageTransaction transaction)
    {
        // When the updater runs in-place, its own runtime files (host, runtime, deps) are not part
        // of the API package; pruning them would brick the updater. Skip pruning entirely.
        string updaterBaseDirectory = Path.GetFullPath(AppContext.BaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedTargetDir = canonicalTargetDir
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(updaterBaseDirectory, normalizedTargetDir, StringComparison.OrdinalIgnoreCase))
        {
            log("[Updater] Target directory is the updater's own directory; obsolete-file pruning skipped.");
            return;
        }

        // A package that staged no files (malformed, or only preserved entries) must not wipe the
        // destination: every non-allowlisted file would look obsolete.
        if (stagedFiles.Count == 0)
        {
            log("[Updater] No package files were staged; obsolete-file pruning skipped.");
            return;
        }

        var stagedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relativePath, _) in stagedFiles)
        {
            stagedPaths.Add(NormalizeRelativePath(relativePath));
        }

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            // Never follow junctions/symlinks and never touch hidden/system entries.
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
        };

        int removed = 0;
        int preserved = 0;
        foreach (var filePath in Directory.EnumerateFiles(canonicalTargetDir, "*", enumerationOptions))
        {
            string relativePath = NormalizeRelativePath(Path.GetRelativePath(canonicalTargetDir, filePath));

            if (stagedPaths.Contains(relativePath))
            {
                continue;
            }

            if (IsPreservedPath(relativePath))
            {
                preserved++;
                log($"[Updater] Preserving non-package file: {relativePath}");
                continue;
            }

            // 8.80-L22B: no deleted outright. Moving the obsolete file into the backup directory
            // keeps it recoverable if the new binaries fail to start and the caller rolls back.
            try
            {
                string backupPath = Path.Combine(transaction.BackupDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
                string? backupDirectory = Path.GetDirectoryName(backupPath);
                if (backupDirectory != null && !Directory.Exists(backupDirectory))
                {
                    Directory.CreateDirectory(backupDirectory);
                }

                File.Move(filePath, backupPath);
                transaction.RegisterPrunedFile(filePath, backupPath, relativePath);
                removed++;
                log($"[Updater] Moved obsolete file to backup for potential rollback: {relativePath}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"[Updater] WARNING: could not move obsolete file '{relativePath}' to backup: {ex.Message}");
            }
        }

        log($"[Updater] Obsolete-file pruning completed: {removed} removed, {preserved} preserved.");
    }

    private static string NormalizeRelativePath(string relativePath)
        => relativePath.Replace('\\', '/');

    private static bool IsPreservedPath(string normalizedRelativePath)
    {
        foreach (var prefix in PreservedDirectoryPrefixes)
        {
            if (normalizedRelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string fileName = Path.GetFileName(normalizedRelativePath);
        return fileName.Equals("appsettings.json", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("appsettings.", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("secrets.json", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals(".env", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("updater-public.pem", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("nssm.exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("NSSM_LICENSE.txt", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("UpdaterService.", StringComparison.OrdinalIgnoreCase);
    }

    internal static void EnsureNoReparsePointComponents(string canonicalTargetDir, string destinationPath, string entryName, Action<string> log)
    {
        string relativePath = Path.GetRelativePath(canonicalTargetDir, destinationPath);
        var segments = relativePath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);

        string currentPath = canonicalTargetDir;
        foreach (var segment in segments)
        {
            currentPath = Path.Combine(currentPath, segment);

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(currentPath);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception ex)
            {
                log($"[ZipSlip_AUDIT] No se pudo verificar el componente de ruta '{currentPath}': {ex.Message}");
                throw new SecurityException($"[ZipSlip] Componente de ruta no verificable: '{currentPath}'", ex);
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                log($"[ZipSlip_AUDIT] Componente de ruta con Reparse Point detectado: '{currentPath}' (entrada='{entryName}')");
                throw new SecurityException($"[ZipSlip] Ruta con Reparse Point (junction/symlink) detectada en el destino: '{currentPath}'");
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }
}

/// <summary>
/// Journal de un commit de binarios ya aplicado: conserva el respaldo temporal de los archivos
/// reemplazados y podados, además de la lista de archivos/directorios creados por la actualización.
/// El llamador debe invocar <see cref="DeleteBackup"/> solo cuando el nuevo servicio arranca y se
/// mantiene saludable; si el arranque falla, <see cref="Rollback"/> restaura el estado previo
/// (LOTE 22B, S6). El respaldo permanece en disco para diagnóstico tras un rollback.
/// </summary>
public sealed class UpdatePackageTransaction
{
    private readonly List<(string Destination, string Backup)> _restorableFiles = new();
    private readonly List<string> _createdFiles = new();
    private readonly List<string> _createdDirectories = new();

    internal UpdatePackageTransaction(
        string backupDirectory,
        string targetDir,
        string? sourceVersion,
        string targetVersion,
        DateTimeOffset createdAtUtc)
    {
        BackupDirectory = backupDirectory;
        Journal = new RollbackJournal
        {
            SchemaVersion = RollbackJournal.CurrentSchemaVersion,
            SourceVersion = sourceVersion,
            TargetVersion = targetVersion,
            CreatedAtUtc = createdAtUtc,
            TargetDir = targetDir,
            CommitVerified = false
        };
    }

    public string BackupDirectory { get; }

    public IReadOnlyList<string> CreatedFiles => _createdFiles;

    public IReadOnlyList<string> CreatedDirectories => _createdDirectories;

    internal RollbackJournal Journal { get; }

    internal void RegisterReplacedFile(string destinationPath, string backupPath, string relativePath)
    {
        _restorableFiles.Add((destinationPath, backupPath));
        Journal.ReplacedFiles.Add(relativePath);
    }

    internal void RegisterPrunedFile(string destinationPath, string backupPath, string relativePath)
    {
        _restorableFiles.Add((destinationPath, backupPath));
        Journal.PrunedFiles.Add(relativePath);
    }

    internal void RegisterCreatedFile(string destinationPath, string relativePath)
    {
        _createdFiles.Add(destinationPath);
        Journal.CreatedFiles.Add(relativePath);
    }

    internal void RegisterCreatedDirectory(string directoryPath, string relativePath)
    {
        _createdDirectories.Add(directoryPath);
        Journal.CreatedDirectories.Add(relativePath);
    }

    public void MarkCommitVerified(DateTimeOffset verifiedAtUtc)
    {
        Journal.CommitVerified = true;
        Journal.VerifiedAtUtc = verifiedAtUtc;
        RollbackJournal.SaveAtomic(BackupDirectory, Journal);
    }

    /// <summary>
    /// Restaura los archivos reemplazados y podados desde el respaldo, elimina los archivos y
    /// directorios que la actualización creó, y devuelve <c>true</c> si toda la restauración
    /// terminó sin errores.
    /// </summary>
    public bool Rollback(Action<string>? logAction = null)
    {
        var log = logAction ?? Console.WriteLine;
        bool restored = true;

        foreach (var (destination, backup) in _restorableFiles)
        {
            try
            {
                string? destinationDirectory = Path.GetDirectoryName(destination);
                if (destinationDirectory != null && !Directory.Exists(destinationDirectory))
                {
                    Directory.CreateDirectory(destinationDirectory);
                }

                File.Copy(backup, destination, overwrite: true);
            }
            catch (Exception ex)
            {
                restored = false;
                log($"[Updater] ERROR al restaurar '{destination}' desde '{backup}': {ex.Message}");
            }
        }

        foreach (var createdFile in _createdFiles)
        {
            try
            {
                if (File.Exists(createdFile)) File.Delete(createdFile);
            }
            catch (Exception ex)
            {
                restored = false;
                log($"[Updater] ERROR al eliminar archivo nuevo '{createdFile}': {ex.Message}");
            }
        }

        foreach (var createdDirectory in _createdDirectories.OrderByDescending(dir => dir.Length))
        {
            try
            {
                if (Directory.Exists(createdDirectory) && !Directory.EnumerateFileSystemEntries(createdDirectory).Any())
                {
                    Directory.Delete(createdDirectory);
                }
            }
            catch (Exception ex)
            {
                restored = false;
                log($"[Updater] ERROR al eliminar directorio nuevo '{createdDirectory}': {ex.Message}");
            }
        }

        return restored;
    }

    /// <summary>
    /// Elimina el respaldo temporal una vez que el nuevo servicio confirmó un inicio saludable.
    /// </summary>
    public void DeleteBackup(Action<string>? logAction = null)
    {
        var log = logAction ?? Console.WriteLine;
        try
        {
            if (Directory.Exists(BackupDirectory))
            {
                Directory.Delete(BackupDirectory, recursive: true);
                log($"[Updater] Respaldo temporal eliminado: '{BackupDirectory}'");
            }
        }
        catch (Exception ex)
        {
            log($"[Updater] [AVISO] No se pudo eliminar el respaldo temporal '{BackupDirectory}': {ex.Message}");
        }
    }
}
