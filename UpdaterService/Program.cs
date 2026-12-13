using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace UpdaterService;

public class Program
{
    // Ventana breve de estabilidad: un backend que crashea al arrancar puede reportar RUNNING
    // por unos instantes; antes de borrar el respaldo se confirma que sigue en ejecución.
    private const int StabilityCheckDelayMs = 2000;

    public static int Main(string[] args) => Run(args);

    internal static int Run(
        string[] args,
        string? testPublicKeyPemOverride = null,
        Func<string, string, string?, bool>? controlService = null,
        Func<string, bool>? waitForStopped = null,
        Func<string, bool>? waitForRunning = null,
        Action? stabilityDelay = null)
    {
        Console.WriteLine("=== POS Backend Service Auto-Updater ===");

        string targetDir = AppDomain.CurrentDomain.BaseDirectory;
        string serviceName = "PosBackendService";
        string packagePath = string.Empty;
        string expectedHash = string.Empty;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--targetDir" && i + 1 < args.Length) targetDir = args[i + 1];
            if (args[i] == "--serviceName" && i + 1 < args.Length) serviceName = args[i + 1];
            if (args[i] == "--package" && i + 1 < args.Length) packagePath = args[i + 1];
            if (args[i] == "--hash" && i + 1 < args.Length) expectedHash = args[i + 1];
        }

        Console.WriteLine($"[Updater] Service Name: {serviceName}");
        Console.WriteLine($"[Updater] Target Directory: {targetDir}");
        Console.WriteLine($"[Updater] Package Path: {packagePath}");

        if (!ServiceNamePolicy.IsAllowed(serviceName))
        {
            Console.WriteLine($"[Updater] ERROR CRÍTICO: Nombre de servicio no permitido: '{serviceName}'. Cancelando la actualización.");
            return 1;
        }

        // Step 0: Verificacion fail-closed del paquete firmado (ECDsa P-256 + SHA-256).
        // Sin manifiesto .sig.json valido se ABORTA antes de detener el servicio o extraer
        // binarios. El sidecar .sha256 y --hash son comprobaciones adicionales, nunca un
        // sustituto de la firma (Lote 15C, S1/S2).
        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
        {
            Console.WriteLine("[Updater] ERROR CRITICO: No se proporciono un paquete de actualizacion. Cancelando.");
            return 1;
        }

        var signatureVerification = UpdateSignatureVerifier.Verify(packagePath, logAction: null, testPublicKeyPemOverride);
        if (!signatureVerification.IsValid)
        {
            Console.WriteLine($"[Updater] Actualizacion cancelada: firma del paquete no valida ({signatureVerification.Status}).");
            return 1;
        }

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
                return 1;
            }
        }

        if (!string.IsNullOrWhiteSpace(operatorHash) &&
            !UpdateSignatureVerifier.HashMatches(operatorHash, signatureVerification.PackageSha256))
        {
            Console.WriteLine("[Updater] ERROR CRITICO DE INTEGRIDAD: El hash adicional (--hash/sidecar .sha256) no coincide con el paquete firmado. Cancelando actualizacion.");
            return 1;
        }

        if (!string.IsNullOrWhiteSpace(operatorHash))
        {
            Console.WriteLine("[Updater] Comprobacion adicional de hash del operador verificada.");
        }

        string? verifiedPackagePath = VerifiedPackageCopy.CopyAndVerify(packagePath, signatureVerification.PackageSha256!);
        if (verifiedPackagePath == null)
        {
            return 1;
        }

        var serviceControl = controlService ?? ControlService;
        var stoppedWait = waitForStopped ?? (name => WaitForServiceStopped(name));
        var runningWait = waitForRunning ?? (name => WaitForServiceRunning(name));
        var stabilityWait = stabilityDelay ?? (() => Thread.Sleep(StabilityCheckDelayMs));

        try
        {
            // Step 1: Graceful Shutdown of Windows Service
            Console.WriteLine("[Updater] Performing Graceful Shutdown of Backend Service...");
            if (!serviceControl("stop", serviceName, targetDir))
            {
                Console.WriteLine($"[Updater] [AVISO] El comando de detención para '{serviceName}' devolvió código distinto de 0; verificando si ya está detenido.");
            }
            if (!stoppedWait(serviceName))
            {
                Console.WriteLine("[Updater] ERROR CRÍTICO: El servicio no se detuvo dentro del tiempo límite. Cancelando la actualización para no reemplazar binarios en ejecución.");
                return 1;
            }

            // Step 2: Replace Binaries preserving appsettings.Production.json safely.
            // The extractor keeps the previous-binaries backup: it is only deleted after the new
            // service proves healthy so a failed start can roll back (LOTE 22B, S6).
            UpdatePackageTransaction transaction;
            try
            {
                transaction = UpdatePackageExtractor.Extract(verifiedPackagePath, targetDir);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Updater] ERROR CRÍTICO durante la extracción del paquete: {ex.Message}");
                Console.WriteLine("[Updater] Restaurando binarios previos y reiniciando el servicio para no dejarlo detenido...");
                if (!serviceControl("start", serviceName, targetDir) || !runningWait(serviceName))
                {
                    Console.WriteLine($"[Updater] ERROR CRÍTICO: El servicio '{serviceName}' no pudo reiniciarse tras el fallo de extracción.");
                }
                return 1;
            }

            // Step 3: Restart Backend Service
            Console.WriteLine("[Updater] Restarting Backend Windows Service...");
            if (!serviceControl("start", serviceName, targetDir) || !runningWait(serviceName))
            {
                Console.WriteLine($"[Updater] ERROR CRÍTICO: El servicio '{serviceName}' no inició correctamente tras aplicar la actualización.");
                return RollbackAfterFailedStart(transaction, serviceName, targetDir, serviceControl, stoppedWait, runningWait);
            }

            // Step 4: Brief stability check; an immediate crash means the new binaries are bad.
            stabilityWait();
            if (!runningWait(serviceName))
            {
                Console.WriteLine($"[Updater] ERROR CRÍTICO: El servicio '{serviceName}' dejó de ejecutarse inmediatamente después de iniciar.");
                return RollbackAfterFailedStart(transaction, serviceName, targetDir, serviceControl, stoppedWait, runningWait);
            }

            transaction.DeleteBackup();
            Console.WriteLine("[Updater] Update process completed successfully.");
            return 0;
        }
        finally
        {
            VerifiedPackageCopy.TryDeleteFile(verifiedPackagePath);
        }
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
            return (p.ExitCode, stdout ?? string.Empty);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Updater] Command failed ({fileName} {argumentsDisplay}): {ex.Message}");
            return (-1, string.Empty);
        }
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
            var (exitCode, status) = RunCommand(ScExePath, "query", serviceName);
            if (exitCode == 0 && status.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            Thread.Sleep(500);
        }
        return false;
    }
}
