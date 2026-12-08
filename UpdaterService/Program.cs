using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace UpdaterService;

public class Program
{
    public static int Main(string[] args)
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

        // Step 0: SHA-256 Integrity Verification (fail-closed — 8.20-A03/8U-N2)
        // Sin paquete o sin hash esperado la actualización se ABORTA: nunca se extrae ni
        // se reinicia el servicio con binarios no verificados.
        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
        {
            Console.WriteLine("[Updater] ERROR CRÍTICO: No se proporcionó un paquete de actualización. Cancelando.");
            return 1;
        }

        if (string.IsNullOrWhiteSpace(expectedHash) && File.Exists(packagePath + ".sha256"))
        {
            expectedHash = File.ReadAllText(packagePath + ".sha256").Trim();
        }

        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            Console.WriteLine("[Updater] ERROR CRÍTICO DE INTEGRIDAD: No se proporcionó hash esperado (ni --hash ni sidecar .sha256). Fail-closed: cancelando la actualización.");
            return 1;
        }

        string? verifiedPackagePath = VerifiedPackageCopy.CopyAndVerify(packagePath, expectedHash);
        if (verifiedPackagePath == null)
        {
            return 1;
        }

        try
        {
            // Step 1: Graceful Shutdown of Windows Service
            Console.WriteLine("[Updater] Performing Graceful Shutdown of Backend Service...");
            ControlService("stop", serviceName, targetDir);
            if (!WaitForServiceStopped(serviceName))
            {
                Console.WriteLine("[Updater] ERROR CRÍTICO: El servicio no se detuvo dentro del tiempo límite. Cancelando la actualización para no reemplazar binarios en ejecución.");
                return 1;
            }

            // Step 2: Replace Binaries preserving appsettings.Production.json safely
            try
            {
                UpdatePackageExtractor.Extract(verifiedPackagePath, targetDir);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Updater] ERROR CRÍTICO durante la extracción del paquete: {ex.Message}");
                Console.WriteLine("[Updater] Restaurando binarios previos y reiniciando el servicio para no dejarlo detenido...");
                ControlService("start", serviceName, targetDir);
                return 1;
            }

            // Step 3: Restart Backend Service
            Console.WriteLine("[Updater] Restarting Backend Windows Service...");
            ControlService("start", serviceName, targetDir);
            Console.WriteLine("[Updater] Update process completed successfully.");
            return 0;
        }
        finally
        {
            VerifiedPackageCopy.TryDeleteFile(verifiedPackagePath);
        }
    }

    static void ControlService(string action, string serviceName, string? targetDir)
    {
        var (cmd, args) = ResolveServiceManagerCommand(action, serviceName, targetDir);
        RunCommand(cmd, args);
    }

    public static (string fileName, string[] arguments) ResolveServiceManagerCommand(string action, string serviceName, string? targetDir)
    {
        // nssm.exe is only accepted from trusted roots (the updater's own directory or the
        // explicit --targetDir); the PATH lookup was removed so a planted binary cannot be
        // executed with service-replacement privileges.
        string? normalizedTargetDir = NormalizeDirectory(targetDir);
        var candidates = new List<string> { Path.Combine(AppContext.BaseDirectory, "nssm.exe") };
        if (normalizedTargetDir != null)
        {
            candidates.Add(Path.Combine(normalizedTargetDir, "nssm.exe"));
            candidates.Add(Path.Combine(normalizedTargetDir, "tools", "nssm.exe"));
        }

        foreach (var candidate in candidates)
        {
            var fullPath = Path.GetFullPath(candidate);
            if (!IsUnderRoot(fullPath, AppContext.BaseDirectory) && !IsUnderRoot(fullPath, normalizedTargetDir))
            {
                continue;
            }

            if (File.Exists(fullPath))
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
            return Path.GetFullPath(directory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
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

    static string RunCommand(string fileName, params string[] arguments)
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
                return string.Empty;
            }

            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();

            if (!p.WaitForExit(20000))
            {
                Console.WriteLine($"[Updater] El comando excedió 20s y fue terminado ({fileName} {argumentsDisplay}).");
                try { p.Kill(entireProcessTree: true); }
                catch { }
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
            return stdout ?? string.Empty;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Updater] Command failed ({fileName} {argumentsDisplay}): {ex.Message}");
            return string.Empty;
        }
    }

    static bool WaitForServiceStopped(string serviceName, int timeoutMs = 20000)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return true;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var status = RunCommand(ScExePath, "query", serviceName);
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
}
