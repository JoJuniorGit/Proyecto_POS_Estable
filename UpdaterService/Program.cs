using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace UpdaterService;

public class Program
{
    private static readonly TimeSpan DefaultBackupRetention = TimeSpan.FromHours(24);

    public static int Main(string[] args) => Run(args);

    internal static int Run(
        string[] args,
        string? testPublicKeyPemOverride = null,
        Func<string, string, string?, bool>? controlService = null,
        Func<string, bool>? waitForStopped = null,
        Func<string, bool>? waitForRunning = null,
        Action? stabilityDelay = null,
        Func<string, CancellationToken, Task<HttpStatusCode?>>? healthProbe = null,
        string? updaterDataRoot = null,
        TimeSpan? healthTimeout = null,
        TimeSpan? healthPollInterval = null,
        TimeSpan? backupRetention = null,
        Func<DateTimeOffset>? utcNowProvider = null)
    {
        Console.WriteLine("=== POS Backend Service Auto-Updater ===");

        if (!TryParseArguments(args, out UpdaterOptions options))
        {
            return 1;
        }

        Console.WriteLine($"[Updater] Service Name: {options.ServiceName}");
        Console.WriteLine($"[Updater] Health URL: {options.HealthUrl}");

        if (!ServiceNamePolicy.IsAllowed(options.ServiceName))
        {
            Console.WriteLine($"[Updater] ERROR CRÍTICO: Nombre de servicio no permitido: '{options.ServiceName}'. Cancelando la operación.");
            return 1;
        }

        if (!HealthProbe.IsValidHealthUrl(options.HealthUrl))
        {
            Console.WriteLine($"[Updater] ERROR CRÍTICO: URL de health inválida: '{options.HealthUrl}'. Cancelando la operación.");
            return 1;
        }

        string effectiveDataRoot = !string.IsNullOrWhiteSpace(updaterDataRoot)
            ? updaterDataRoot
            : UpdaterStateStore.GetDefaultDataRoot();
        string backupsRoot = UpdaterStateStore.GetBackupsDirectory(effectiveDataRoot);
        var serviceControl = controlService ?? ControlService;
        var stoppedWait = waitForStopped ?? (name => WaitForServiceStopped(name));
        var runningWait = waitForRunning ?? (name => WaitForServiceRunning(name));
        Func<bool> isServiceRunningForHealth = waitForRunning != null
            ? () => runningWait(options.ServiceName)
            : () => IsServiceCurrentlyRunning(options.ServiceName);
        Action<TimeSpan>? effectiveDelay = stabilityDelay != null ? _ => stabilityDelay() : null;
        TimeSpan effectiveHealthTimeout = healthTimeout ?? HealthProbe.DefaultTimeout;
        TimeSpan effectiveHealthPollInterval = healthPollInterval ?? HealthProbe.DefaultPollInterval;
        TimeSpan effectiveRetention = backupRetention ?? DefaultBackupRetention;
        Func<DateTimeOffset> nowProvider = utcNowProvider ?? (() => DateTimeOffset.UtcNow);

        if (options.IsRollbackMode)
        {
            return RunRollback(
                options,
                effectiveDataRoot,
                backupsRoot,
                serviceControl,
                stoppedWait,
                runningWait,
                isServiceRunningForHealth,
                healthProbe,
                effectiveHealthTimeout,
                effectiveHealthPollInterval,
                effectiveDelay,
                nowProvider);
        }

        Console.WriteLine($"[Updater] Target Directory: {options.TargetDir}");
        Console.WriteLine($"[Updater] Package Path: {options.PackagePath}");

        // Step 0: Verificacion fail-closed del paquete firmado (ECDsa P-256 + SHA-256).
        // Sin manifiesto .sig.json valido se ABORTA antes de detener el servicio o extraer
        // binarios. El sidecar .sha256 y --hash son comprobaciones adicionales, nunca un
        // sustituto de la firma (Lote 15C, S1/S2).
        if (string.IsNullOrWhiteSpace(options.PackagePath) || !File.Exists(options.PackagePath))
        {
            Console.WriteLine("[Updater] ERROR CRITICO: No se proporciono un paquete de actualizacion. Cancelando.");
            return 1;
        }

        var signatureVerification = UpdateSignatureVerifier.Verify(options.PackagePath, logAction: null, testPublicKeyPemOverride);
        if (!signatureVerification.IsValid)
        {
            Console.WriteLine($"[Updater] Actualizacion cancelada: firma del paquete no valida ({signatureVerification.Status}).");
            return 1;
        }

        if (!TryVerifyOperatorHash(options.PackagePath, options.ExpectedHash, signatureVerification.PackageSha256))
        {
            return 1;
        }

        // Anti-downgrade guard: se ejecuta antes de copiar el paquete, detener el servicio o extraer archivos.
        if (!TryValidateVersionTransition(
                signatureVerification.Version,
                effectiveDataRoot,
                options.TargetDir,
                out SemVer incomingVersion,
                out SemVer? installedVersion))
        {
            return 1;
        }

        string? verifiedPackagePath = VerifiedPackageCopy.CopyAndVerify(options.PackagePath, signatureVerification.PackageSha256!);
        if (verifiedPackagePath == null)
        {
            return 1;
        }

        try
        {
            // Step 1: Graceful Shutdown of Windows Service
            Console.WriteLine("[Updater] Performing Graceful Shutdown of Backend Service...");
            if (!serviceControl("stop", options.ServiceName, options.TargetDir))
            {
                Console.WriteLine($"[Updater] [AVISO] El comando de detención para '{options.ServiceName}' devolvió código distinto de 0; verificando si ya está detenido.");
            }
            if (!stoppedWait(options.ServiceName))
            {
                Console.WriteLine("[Updater] ERROR CRÍTICO: El servicio no se detuvo dentro del tiempo límite. Cancelando la actualización para no reemplazar binarios en ejecución.");
                return 1;
            }

            // Step 2: Replace Binaries preserving appsettings.Production.json safely.
            // The extractor writes the backup + rollback-journal.json outside targetDir so a failed
            // start or later --rollback can restore previous binaries (Wave 4 #11/#14).
            UpdatePackageTransaction transaction;
            try
            {
                transaction = UpdatePackageExtractor.Extract(
                    verifiedPackagePath,
                    options.TargetDir,
                    backupBaseDirectory: backupsRoot,
                    sourceVersion: installedVersion?.ToString(),
                    targetVersion: incomingVersion.Raw,
                    createdAtUtc: nowProvider());
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Updater] ERROR CRÍTICO durante la extracción del paquete: {ex.Message}");
                Console.WriteLine("[Updater] El extractor restauró los binarios previos (o conservó el respaldo si la restauración fue incompleta); reiniciando el servicio para no dejarlo detenido...");
                if (!serviceControl("start", options.ServiceName, options.TargetDir) || !runningWait(options.ServiceName))
                {
                    Console.WriteLine($"[Updater] ERROR CRÍTICO: El servicio '{options.ServiceName}' no pudo reiniciarse tras el fallo de extracción.");
                }
                return 1;
            }

            // Step 3: Restart Backend Service
            Console.WriteLine("[Updater] Restarting Backend Windows Service...");
            if (!serviceControl("start", options.ServiceName, options.TargetDir) || !runningWait(options.ServiceName))
            {
                Console.WriteLine($"[Updater] ERROR CRÍTICO: El servicio '{options.ServiceName}' no inició correctamente tras aplicar la actualización.");
                return RollbackAfterFailedStart(transaction, options.ServiceName, options.TargetDir, serviceControl, stoppedWait, runningWait);
            }

            // Step 4: Live /health readiness probe; timeout or service crash triggers automatic rollback.
            bool healthy = HealthProbe.WaitForHealthy(
                options.HealthUrl,
                isServiceRunningForHealth,
                effectiveHealthTimeout,
                effectiveHealthPollInterval,
                healthProbe,
                effectiveDelay,
                Console.WriteLine);
            if (!healthy)
            {
                Console.WriteLine($"[Updater] ERROR CRÍTICO: El servicio '{options.ServiceName}' no respondió saludable en '{options.HealthUrl}'.");
                return RollbackAfterFailedStart(transaction, options.ServiceName, options.TargetDir, serviceControl, stoppedWait, runningWait);
            }

            DateTimeOffset verifiedNow = nowProvider();
            transaction.MarkCommitVerified(verifiedNow);
            UpdaterStateStore.SaveState(effectiveDataRoot, new UpdaterState
            {
                InstalledVersion = incomingVersion.Raw,
                UpdatedAtUtc = verifiedNow,
                TargetDir = Path.GetFullPath(options.TargetDir),
                LastBackupDir = transaction.BackupDirectory
            });
            RollbackJournal.SweepExpiredBackups(
                backupsRoot,
                effectiveRetention,
                verifiedNow,
                preserveBackupDir: transaction.BackupDirectory,
                logAction: Console.WriteLine);

            Console.WriteLine("[Updater] Update process completed successfully.");
            return 0;
        }
        finally
        {
            VerifiedPackageCopy.TryDeleteFile(verifiedPackagePath);
        }
    }

    private static bool TryParseArguments(string[] args, out UpdaterOptions options)
    {
        options = new UpdaterOptions();
        var seenFlags = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--rollback-latest")
            {
                if (!seenFlags.Add(arg))
                {
                    Console.WriteLine($"[Updater] ERROR CRÍTICO: El argumento '{arg}' está duplicado.");
                    return false;
                }

                options.RollbackLatest = true;
                continue;
            }

            if (arg is "--targetDir" or "--serviceName" or "--package" or "--hash" or "--healthUrl" or "--rollback")
            {
                if (!seenFlags.Add(arg))
                {
                    Console.WriteLine($"[Updater] ERROR CRÍTICO: El argumento '{arg}' está duplicado.");
                    return false;
                }

                if (i + 1 >= args.Length
                    || string.IsNullOrWhiteSpace(args[i + 1])
                    || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    Console.WriteLine($"[Updater] ERROR CRÍTICO: El argumento '{arg}' requiere un valor.");
                    return false;
                }

                string value = args[++i];
                switch (arg)
                {
                    case "--targetDir":
                        options.TargetDir = value;
                        options.HasExplicitTargetDir = true;
                        break;
                    case "--serviceName":
                        options.ServiceName = value;
                        break;
                    case "--package":
                        options.PackagePath = value;
                        break;
                    case "--hash":
                        options.ExpectedHash = value;
                        break;
                    case "--healthUrl":
                        options.HealthUrl = value.Trim();
                        break;
                    case "--rollback":
                        options.RollbackDir = value;
                        break;
                }
            }
            else
            {
                Console.WriteLine($"[Updater] ERROR CRÍTICO: Argumento desconocido o inesperado: '{arg}'.");
                return false;
            }
        }

        if (options.RollbackLatest && !string.IsNullOrWhiteSpace(options.RollbackDir))
        {
            Console.WriteLine("[Updater] ERROR CRÍTICO: No se puede especificar '--rollback' y '--rollback-latest' simultáneamente.");
            return false;
        }

        if (options.IsRollbackMode && !string.IsNullOrWhiteSpace(options.PackagePath))
        {
            Console.WriteLine("[Updater] ERROR CRÍTICO: No se puede combinar '--rollback'/'--rollback-latest' con '--package'.");
            return false;
        }

        return true;
    }

    private static bool TryVerifyOperatorHash(string packagePath, string expectedHash, string? verifiedPackageSha256)
    {
        string? operatorHash = null;
        if (!string.IsNullOrWhiteSpace(expectedHash))
        {
            operatorHash = expectedHash.Trim();
        }
        else if (File.Exists(packagePath + ".sha256"))
        {
            try
            {
                operatorHash = File.ReadAllText(packagePath + ".sha256").Trim();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Updater] ERROR CRITICO DE INTEGRIDAD: No se pudo leer el sidecar '.sha256': {ex.Message}. Cancelando.");
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(operatorHash) &&
            !UpdateSignatureVerifier.HashMatches(operatorHash, verifiedPackageSha256))
        {
            Console.WriteLine("[Updater] ERROR CRITICO DE INTEGRIDAD: El hash adicional (--hash/sidecar .sha256) no coincide con el paquete firmado. Cancelando actualizacion.");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(operatorHash))
        {
            Console.WriteLine("[Updater] Comprobacion adicional de hash del operador verificada.");
        }

        return true;
    }

    private static bool TryValidateVersionTransition(
        string? manifestVersion,
        string dataRoot,
        string targetDir,
        out SemVer incomingVersion,
        out SemVer? installedVersion)
    {
        installedVersion = null;
        if (!SemVer.TryParse(manifestVersion, out incomingVersion))
        {
            Console.WriteLine($"[Updater] ERROR CRÍTICO: La versión del paquete ('{manifestVersion}') no es SemVer válido. Cancelando.");
            return false;
        }

        if (!UpdaterStateStore.TryReadInstalledVersion(dataRoot, targetDir, out installedVersion, out string? stateError))
        {
            Console.WriteLine(stateError ?? "[Updater] ERROR CRÍTICO: No se pudo validar la versión instalada.");
            return false;
        }

        if (installedVersion.HasValue)
        {
            int cmp = incomingVersion.CompareTo(installedVersion.Value);
            if (cmp < 0)
            {
                Console.WriteLine($"[Updater] ERROR CRÍTICO: Downgrade blocked: incoming version {incomingVersion} is older than installed version {installedVersion.Value}.");
                return false;
            }

            if (cmp == 0)
            {
                Console.WriteLine($"[Updater] Repair reinstall: incoming version {incomingVersion} matches installed version {installedVersion.Value}.");
            }
            else
            {
                Console.WriteLine($"[Updater] Upgrading installed version {installedVersion.Value} -> {incomingVersion}.");
            }
        }
        else
        {
            Console.WriteLine($"[Updater] Installing version {incomingVersion} (sin estado previo registrado).");
        }

        return true;
    }

    private static int RunRollback(
        UpdaterOptions options,
        string effectiveDataRoot,
        string backupsRoot,
        Func<string, string, string?, bool> serviceControl,
        Func<string, bool> stoppedWait,
        Func<string, bool> runningWait,
        Func<bool> isServiceRunningForHealth,
        Func<string, CancellationToken, Task<HttpStatusCode?>>? healthProbe,
        TimeSpan healthTimeout,
        TimeSpan healthPollInterval,
        Action<TimeSpan>? delay,
        Func<DateTimeOffset> nowProvider)
    {
        string? backupDir = options.RollbackLatest
            ? RollbackJournal.FindLatestBackupDirectory(backupsRoot)
            : Path.GetFullPath(options.RollbackDir!);

        if (string.IsNullOrWhiteSpace(backupDir))
        {
            Console.WriteLine($"[Updater] ERROR CRÍTICO: No se encontró un respaldo válido en '{backupsRoot}'.");
            return 1;
        }

        RollbackJournal journal;
        try
        {
            journal = RollbackJournal.Load(backupDir);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Updater] ERROR CRÍTICO: No se pudo cargar el journal de rollback desde '{backupDir}': {ex.Message}");
            return 1;
        }

        string effectiveTargetDir = options.HasExplicitTargetDir ? options.TargetDir : journal.TargetDir;
        Console.WriteLine($"[Updater] Target Directory: {effectiveTargetDir}");
        Console.WriteLine($"[Updater] Rollback Backup Directory: {backupDir}");

        if (!serviceControl("stop", options.ServiceName, effectiveTargetDir))
        {
            Console.WriteLine($"[Updater] [AVISO] El comando de detención para '{options.ServiceName}' devolvió código distinto de 0; verificando si ya está detenido.");
        }

        if (!stoppedWait(options.ServiceName))
        {
            Console.WriteLine("[Updater] ERROR CRÍTICO: El servicio no se detuvo dentro del tiempo límite. Abortando rollback manual.");
            return 1;
        }

        bool restored;
        try
        {
            (restored, _) = RollbackJournal.RestoreFromBackupDirectory(backupDir, effectiveTargetDir, Console.WriteLine);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Updater] ERROR CRÍTICO al restaurar respaldo '{backupDir}': {ex.Message}");
            return 1;
        }

        if (!restored)
        {
            Console.WriteLine($"[Updater] ERROR CRÍTICO: La restauración desde '{backupDir}' fue incompleta.");
            return 1;
        }

        if (!string.IsNullOrWhiteSpace(journal.SourceVersion))
        {
            if (!SemVer.TryParse(journal.SourceVersion, out _))
            {
                Console.WriteLine($"[Updater] ERROR CRÍTICO: SourceVersion '{journal.SourceVersion}' en '{backupDir}' no es SemVer válido.");
                return 1;
            }

            UpdaterStateStore.SaveState(effectiveDataRoot, new UpdaterState
            {
                InstalledVersion = journal.SourceVersion,
                UpdatedAtUtc = nowProvider(),
                TargetDir = Path.GetFullPath(effectiveTargetDir),
                LastBackupDir = backupDir
            });
        }
        else
        {
            UpdaterStateStore.ClearState(effectiveDataRoot);
        }

        if (!serviceControl("start", options.ServiceName, effectiveTargetDir) || !runningWait(options.ServiceName))
        {
            Console.WriteLine($"[Updater] ERROR CRÍTICO: El servicio '{options.ServiceName}' no inició correctamente tras el rollback.");
            return 1;
        }

        bool healthy = HealthProbe.WaitForHealthy(
            options.HealthUrl,
            isServiceRunningForHealth,
            healthTimeout,
            healthPollInterval,
            healthProbe,
            delay,
            Console.WriteLine);
        if (!healthy)
        {
            Console.WriteLine($"[Updater] ERROR CRÍTICO: El servicio '{options.ServiceName}' no respondió saludable en '{options.HealthUrl}' tras el rollback.");
            return 1;
        }

        Console.WriteLine($"[Updater] Rollback completado exitosamente desde '{backupDir}'.");
        return 0;
    }

    private sealed class UpdaterOptions
    {
        public string TargetDir { get; set; } = AppDomain.CurrentDomain.BaseDirectory;

        public bool HasExplicitTargetDir { get; set; }

        public string ServiceName { get; set; } = "PosBackendService";

        public string PackagePath { get; set; } = string.Empty;

        public string ExpectedHash { get; set; } = string.Empty;

        public string HealthUrl { get; set; } = HealthProbe.DefaultHealthUrl;

        public string? RollbackDir { get; set; }

        public bool RollbackLatest { get; set; }

        public bool IsRollbackMode => RollbackLatest || !string.IsNullOrWhiteSpace(RollbackDir);
    }

    // Restores the pre-update binaries (including files pruned from the package) and restarts the
    // previous service. The backup is deliberately kept for diagnosis after a rollback.
    private static int RollbackAfterFailedStart(
        UpdatePackageTransaction transaction,
        string serviceName,
        string targetDir,
        Func<string, string, string?, bool> serviceControl,
        Func<string, bool> stoppedWait,
        Func<string, bool> runningWait)
    {
        // Stop the failed service (and wait for it) BEFORE restoring binaries, so locked
        // .exe/.dll files from the crashed new version are released first.
        serviceControl("stop", serviceName, targetDir);
        stoppedWait(serviceName);

        Console.WriteLine($"[Updater] Restaurando binarios previos desde el respaldo '{transaction.BackupDirectory}'...");
        bool restored = transaction.Rollback();
        if (restored)
        {
            Console.WriteLine("[Updater] Binarios previos restaurados.");
        }
        else
        {
            Console.WriteLine("[Updater] [AVISO] La restauración de binarios fue incompleta.");
        }

        Console.WriteLine("[Updater] Reiniciando el servicio con los binarios previos...");
        if (!serviceControl("start", serviceName, targetDir) || !runningWait(serviceName))
        {
            Console.WriteLine($"[Updater] ERROR CRÍTICO: El servicio '{serviceName}' no pudo reiniciarse tras el rollback.");
        }
        else
        {
            Console.WriteLine("[Updater] Rollback completado: servicio reiniciado con los binarios previos.");
        }

        Console.WriteLine($"[Updater] Rollback registrado. Respaldo conservado para diagnóstico en: '{transaction.BackupDirectory}'");
        return 1;
    }

    static bool ControlService(string action, string serviceName, string? targetDir)
    {
        var (cmd, args) = ResolveServiceManagerCommand(action, serviceName, targetDir);
        var (exitCode, _) = RunCommand(cmd, args);
        return exitCode == 0;
    }

    public static (string fileName, string[] arguments) ResolveServiceManagerCommand(string action, string serviceName, string? targetDir)
    {
        // nssm.exe is only accepted from trusted roots (the updater's own directory or the
        // explicit --targetDir); the PATH lookup was removed so a planted binary cannot be
        // executed with service-replacement privileges.
        string baseDir = Path.GetFullPath(AppContext.BaseDirectory);
        string? normalizedTargetDir = NormalizeDirectory(targetDir);
        var candidates = new List<(string Path, string Root)>
        {
            (Path.Combine(baseDir, "nssm.exe"), baseDir)
        };
        if (normalizedTargetDir != null)
        {
            candidates.Add((Path.Combine(normalizedTargetDir, "nssm.exe"), normalizedTargetDir));
            candidates.Add((Path.Combine(normalizedTargetDir, "tools", "nssm.exe"), normalizedTargetDir));
        }

        foreach (var (candidate, root) in candidates)
        {
            var fullPath = Path.GetFullPath(candidate);
            if (!IsUnderRoot(fullPath, root))
            {
                continue;
            }

            if (File.Exists(fullPath) && !HasReparsePointInPath(fullPath, root))
            {
                return (fullPath, new[] { action, serviceName });
            }
        }

        if (string.IsNullOrWhiteSpace(Environment.SystemDirectory) || !File.Exists(ScExePath))
        {
            throw new InvalidOperationException(
                $"No se encontró un gestor de servicios confiable: nssm.exe no existe en '{AppContext.BaseDirectory}' ni en '{targetDir}', y sc.exe no existe en '{Environment.SystemDirectory}'.");
        }

        // Documented fallback: the native Windows sc.exe, resolved by absolute path (no PATH lookup).
        Console.WriteLine($"[Updater] [AVISO] nssm.exe no encontrado en ubicaciones confiables. Usando fallback nativo sc.exe ('{ScExePath}').");
        return (ScExePath, new[] { action, serviceName });
    }

    private static string ScExePath => Path.Combine(Environment.SystemDirectory, "sc.exe");

    private static string? NormalizeDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return null;

        try
        {
            var fullPath = Path.GetFullPath(directory);
            if (File.GetAttributes(fullPath).HasFlag(FileAttributes.ReparsePoint))
            {
                return null;
            }

            return fullPath;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool HasReparsePointInPath(string fullPath, string rootDir)
    {
        try
        {
            var normalizedRoot = Path.GetFullPath(rootDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? current = Path.GetFullPath(fullPath);

            while (!string.IsNullOrEmpty(current))
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                {
                    return true;
                }

                var trimmedCurrent = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(trimmedCurrent, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                current = Path.GetDirectoryName(current);
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
    }

    private static bool IsUnderRoot(string fullPath, string? rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory)) return false;

        var root = Path.GetFullPath(rootDirectory);
        if (!root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
        {
            root += Path.DirectorySeparatorChar;
        }

        return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    static (int ExitCode, string StdOut) RunCommand(string fileName, params string[] arguments)
    {
        string argumentsDisplay = string.Join(" ", arguments);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in arguments)
            {
                psi.ArgumentList.Add(argument);
            }

            using var p = Process.Start(psi);
            if (p == null)
            {
                Console.WriteLine($"[Updater] No se pudo iniciar el proceso ({fileName} {argumentsDisplay}).");
                return (-1, string.Empty);
            }

            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();

            if (!p.WaitForExit(20000))
            {
                Console.WriteLine($"[Updater] El comando excedió 20s y fue terminado ({fileName} {argumentsDisplay}).");
                try { p.Kill(entireProcessTree: true); }
                catch { }
                return (-1, string.Empty);
            }

            return DrainOutputAfterExit(
                stdoutTask,
                stderrTask,
                () => p.ExitCode,
                () => p.Kill(entireProcessTree: true),
                fileName,
                argumentsDisplay);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Updater] Command failed ({fileName} {argumentsDisplay}): {ex.Message}");
            return (-1, string.Empty);
        }
    }

    internal static (int ExitCode, string StdOut) DrainOutputAfterExit(
        Task<string> stdoutTask,
        Task<string> stderrTask,
        Func<int> exitCodeAccessor,
        Action killProcessTree,
        string fileName,
        string argumentsDisplay,
        TimeSpan? drainTimeout = null)
    {
        var timeout = drainTimeout ?? TimeSpan.FromSeconds(2);
        var drainTask = Task.WhenAll(stdoutTask, stderrTask);
        var completed = Task.WhenAny(drainTask, Task.Delay(timeout)).GetAwaiter().GetResult();
        if (!ReferenceEquals(completed, drainTask))
        {
            Console.WriteLine($"[Updater] [AVISO] El comando terminó pero stdout/stderr no se cerró en {timeout.TotalSeconds:0.#}s; se terminó el árbol de procesos ({fileName} {argumentsDisplay}).");
            try { killProcessTree(); }
            catch { }
            return (-1, string.Empty);
        }

        var stdout = stdoutTask.Result;
        var stderr = stderrTask.Result;

        if (!string.IsNullOrWhiteSpace(stdout))
        {
            Console.WriteLine($"[Updater] {fileName} {argumentsDisplay} -> {stdout.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(stderr))
        {
            Console.WriteLine($"[Updater] {fileName} {argumentsDisplay} (stderr) -> {stderr.Trim()}");
        }
        return (exitCodeAccessor(), stdout ?? string.Empty);
    }

    static bool WaitForServiceStopped(string serviceName, int timeoutMs = 20000)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return true;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var (_, status) = RunCommand(ScExePath, "query", serviceName);
            if (status.Contains("STOPPED", StringComparison.OrdinalIgnoreCase) ||
                status.Contains("SERVICE_NOT_FOUND", StringComparison.OrdinalIgnoreCase) ||
                status.Contains("1060", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            Thread.Sleep(500);
        }
        return false;
    }

    static bool WaitForServiceRunning(string serviceName, int timeoutMs = 15000)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return false;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (IsServiceCurrentlyRunning(serviceName))
            {
                return true;
            }
            Thread.Sleep(500);
        }
        return false;
    }

    private static bool IsServiceCurrentlyRunning(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return false;
        }

        var (exitCode, status) = RunCommand(ScExePath, "query", serviceName);
        return exitCode == 0 && status.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
    }
}
