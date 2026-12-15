using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Backend.API.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>Lote 12 (S7/S10): recuperación de la marca de reinicio y fallback sc.exe seguro.</summary>
public class Lote12ServiceRestartCoordinatorTests
{
    [Fact]
    public void TryScheduleRestart_WhenSchedulingThrows_ResetsFlagForNextAttempt()
    {
        var coordinator = new ThrowingScheduler();

        Assert.Throws<InvalidOperationException>(() => coordinator.TryScheduleRestart());

        // Si la marca no se hubiera liberado, el segundo intento devolvería false (409) sin lanzar.
        Assert.Throws<InvalidOperationException>(() => coordinator.TryScheduleRestart());
    }

    [Fact]
    public async Task RunDeferredRestart_WhenExecutionFails_ResetsFlagAndAllowsReschedule()
    {
        var coordinator = new FailingExecutionScheduler();

        Assert.True(coordinator.TryScheduleRestart());

        var deadline = DateTime.UtcNow.AddSeconds(5);
        bool rescheduled = false;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
            if (coordinator.TryScheduleRestart())
            {
                rescheduled = true;
                break;
            }
        }

        Assert.True(rescheduled, "El coordinador debe liberar _isScheduled tras un fallo del reinicio diferido.");
    }

    [Fact]
    public async Task ExecuteRestart_WhenProcessExitsNonZero_ResetsFlagAndAllowsReschedule()
    {
        var coordinator = new ProcessResultScheduler((Started: true, ExitCode: 1, TimedOut: false));

        Assert.True(coordinator.TryScheduleRestart());
        Assert.True(
            await WaitUntilRescheduledAsync(coordinator),
            "El coordinador debe liberar _isScheduled cuando el proceso auxiliar sale con código distinto de cero.");
    }

    [Fact]
    public async Task ExecuteRestart_WhenProcessTimesOut_ResetsFlagAndAllowsReschedule()
    {
        // ExitCode 0 a propósito: solo el TimedOut debe liberar la marca.
        var coordinator = new ProcessResultScheduler((Started: true, ExitCode: 0, TimedOut: true));

        Assert.True(coordinator.TryScheduleRestart());
        Assert.True(
            await WaitUntilRescheduledAsync(coordinator),
            "El coordinador debe liberar _isScheduled cuando el proceso auxiliar agota el timeout.");
    }

    [Fact]
    public void ScFallback_UsesAbsoluteSystemDirectoryPathAndWaitsForStopped()
    {
        string expectedSc = Path.Combine(Environment.SystemDirectory, "sc.exe");

        Assert.Equal(expectedSc, ServiceRestartCoordinator.ScExePath);

        string script = ServiceRestartCoordinator.BuildScFallbackScript("PosBackendService");
        Assert.Contains(expectedSc, script, StringComparison.Ordinal);
        Assert.Contains("STOPPED", script, StringComparison.Ordinal);
        Assert.Contains("sc start PosBackendService", script, StringComparison.Ordinal);
        Assert.Contains("exit 1", script, StringComparison.Ordinal);

        var startInfo = ServiceRestartCoordinator.CreateScFallbackStartInfo("PosBackendService");
        Assert.Contains("-NoProfile", startInfo.Arguments, StringComparison.Ordinal);
        Assert.Contains(expectedSc, startInfo.Arguments, StringComparison.Ordinal);
    }

    private sealed class ThrowingScheduler : ServiceRestartCoordinator
    {
        public ThrowingScheduler() : base(NullLogger<ServiceRestartCoordinator>.Instance)
        {
        }

        protected override void RunDeferredRestart()
            => throw new InvalidOperationException("fallo síncrono de programación");
    }

    private sealed class FailingExecutionScheduler : ServiceRestartCoordinator
    {
        public FailingExecutionScheduler() : base(NullLogger<ServiceRestartCoordinator>.Instance)
        {
        }

        protected override int GetDeferredRestartDelayMs() => 0;

        protected override void ExecuteRestart()
            => throw new InvalidOperationException("fallo del reinicio");
    }

    private static async Task<bool> WaitUntilRescheduledAsync(ServiceRestartCoordinator coordinator)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
            if (coordinator.TryScheduleRestart())
            {
                return true;
            }
        }

        return false;
    }

    // Seam de proceso: devuelve el resultado sin lanzar nssm.exe/sc.exe ni esperar timeouts reales.
    private sealed class ProcessResultScheduler : ServiceRestartCoordinator
    {
        private readonly (bool Started, int ExitCode, bool TimedOut) _result;

        public ProcessResultScheduler((bool Started, int ExitCode, bool TimedOut) result)
            : base(NullLogger<ServiceRestartCoordinator>.Instance)
        {
            _result = result;
        }

        protected override int GetDeferredRestartDelayMs() => 0;

        protected override (bool Started, int ExitCode, bool TimedOut) RunRestartProcess(ProcessStartInfo startInfo, TimeSpan timeout)
            => _result;
    }
}
