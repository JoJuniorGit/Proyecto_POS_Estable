using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Backend.API.Services;

public class ServiceRestartCoordinator : IServiceRestartCoordinator
{
    private const string ServiceName = "PosBackendService";
    private const int DeferredRestartDelayMs = 2000;
    private const int StopWaitSeconds = 60;
    private const int ProcessWaitTimeoutSeconds = 70;

    private readonly ILogger<ServiceRestartCoordinator> _logger;
    private int _isScheduled;

    public ServiceRestartCoordinator(ILogger<ServiceRestartCoordinator> logger)
    {
        _logger = logger;
    }

    public bool TryScheduleRestart()
    {
        if (Interlocked.CompareExchange(ref _isScheduled, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            RunDeferredRestart();
            return true;
        }
        catch
        {
            // Lote 12 (S7): un fallo al programar no puede dejar el endpoint en 409 permanente.
            Interlocked.Exchange(ref _isScheduled, 0);
            throw;
        }
    }

    /// <summary>Delay configurable para los tests; producción usa 2 s.</summary>
    protected virtual int GetDeferredRestartDelayMs() => DeferredRestartDelayMs;

    protected virtual void RunDeferredRestart()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(GetDeferredRestartDelayMs());
                ExecuteRestart();
            }
            catch (Exception ex)
            {
                // Lote 12 (S7): toda ruta de error libera la marca para permitir un nuevo intento.
                Interlocked.Exchange(ref _isScheduled, 0);
                _logger.LogError(ex, "No se pudo ejecutar el reinicio diferido del servicio {ServiceName}.", ServiceName);
            }
        });
    }

    protected virtual void ExecuteRestart()
    {
        try
        {
            var nssmPath = Path.Combine(AppContext.BaseDirectory, "nssm.exe");
            bool usedNssm = File.Exists(nssmPath);
            // Lote 12 (S7): sin nssm, un proceso desacoplado espera STOPPED antes de start.
            // sc.exe se resuelve por ruta absoluta (SystemDirectory), sin depender del PATH.
            ProcessStartInfo startInfo = usedNssm
                ? new ProcessStartInfo(nssmPath, $"restart {ServiceName}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
                : CreateScFallbackStartInfo(ServiceName);

            var (started, exitCode, timedOut) = RunRestartProcess(
                startInfo,
                TimeSpan.FromSeconds(ProcessWaitTimeoutSeconds));

            if (!started || timedOut || exitCode != 0)
            {
                // Un helper que no arranca, sale con error o no termina a tiempo nunca debe
                // dejar el botón de reinicio bloqueado en 409 permanente.
                Interlocked.Exchange(ref _isScheduled, 0);
                _logger.LogError(
                    "El proceso de reinicio del servicio {ServiceName} via {Via} falló (started={Started}, exitCode={ExitCode}, timedOut={TimedOut}); se liberó la marca para permitir un nuevo intento.",
                    ServiceName,
                    usedNssm ? "nssm" : "sc.exe",
                    started,
                    exitCode,
                    timedOut);
                return;
            }

            if (usedNssm)
            {
                _logger.LogInformation("Reinicio diferido del servicio {ServiceName} programado via nssm.", ServiceName);
            }
            else
            {
                _logger.LogInformation("Reinicio diferido del servicio {ServiceName} programado via sc.exe (stop -> STOPPED -> start).", ServiceName);
            }
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _isScheduled, 0);
            _logger.LogError(ex, "No se pudo ejecutar el reinicio del servicio {ServiceName}.", ServiceName);
        }
    }

    /// <summary>Arranca el proceso auxiliar y espera su salida con un timeout acotado; seam para tests.</summary>
    protected virtual (bool Started, int ExitCode, bool TimedOut) RunRestartProcess(ProcessStartInfo startInfo, TimeSpan timeout)
    {
        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return (false, -1, false);
        }

        if (!process.WaitForExit((int)timeout.TotalMilliseconds))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // El proceso ya había salido entre el timeout y el Kill.
            }

            return (true, -1, true);
        }

        return (true, process.ExitCode, false);
    }

    internal static string ScExePath => Path.Combine(Environment.SystemDirectory, "sc.exe");

    internal static ProcessStartInfo CreateScFallbackStartInfo(string serviceName)
        => new(GetPowerShellPath(), $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"{BuildScFallbackScript(serviceName)}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };

    internal static string BuildScFallbackScript(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        return "$sc = '" + ScExePath + "'; "
            + "& $sc stop " + serviceName + " | Out-Null; "
            + "$deadline = (Get-Date).AddSeconds(" + StopWaitSeconds + "); "
            + "do { Start-Sleep -Seconds 1; "
            + "$status = (& $sc query " + serviceName + " | Out-String); "
            + "if ($status -match 'STOPPED') { & $sc start " + serviceName + " | Out-Null; exit 0 } "
            + "} while ((Get-Date) -lt $deadline); "
            + "exit 1";
    }

    private static string GetPowerShellPath()
    {
        var systemPowerShell = Path.Combine(
            Environment.SystemDirectory,
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        return File.Exists(systemPowerShell) ? systemPowerShell : "powershell.exe";
    }
}
