using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Services.Backup;

public sealed record ResolvedPostgresTool(
    string ExecutablePath,
    int MajorVersion,
    string VersionOutput,
    string ResolutionSource);

public sealed record ProcessExecutionResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut);

public interface IPostgresToolLocator
{
    Task<ResolvedPostgresTool> ResolveToolAsync(
        string toolFileName,
        string? configuredBinPath,
        int serverMajorVersion,
        CancellationToken cancellationToken = default);
}

public interface IBackupProcessRunner
{
    Task<ProcessExecutionResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? pgPassword,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

public sealed class BackupProcessRunner : IBackupProcessRunner
{
    private const int MaxCapturedBytes = 8 * 1024;

    public async Task<ProcessExecutionResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? pgPassword,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (!string.IsNullOrEmpty(pgPassword))
        {
            startInfo.Environment["PGPASSWORD"] = pgPassword;
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"No se pudo iniciar el proceso '{Path.GetFileName(executablePath)}'.");
        }

        var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxCapturedBytes);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaxCapturedBytes);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        bool timedOut = false;
        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            TryKillTree(process);
            if (!timedOut)
            {
                throw;
            }
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        int exitCode = timedOut ? -1 : process.ExitCode;
        return new ProcessExecutionResult(exitCode, stdout, stderr, timedOut);
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Process already exited or inaccessible.
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        var buffer = new char[1024];
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            if (sb.Length < maxChars)
            {
                int toAppend = Math.Min(read, maxChars - sb.Length);
                sb.Append(buffer, 0, toAppend);
            }
        }
        return sb.ToString().Trim();
    }
}

public sealed class PostgresToolLocator : IPostgresToolLocator
{
    private static readonly Regex VersionRegex = new(@"\b(\d+)(?:\.\d+)?\b", RegexOptions.Compiled);

    private readonly IBackupProcessRunner _processRunner;
    private readonly string _bundledToolsRoot;
    private readonly string _windowsPostgresRoot;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, string[]> _getDirectories;

    public PostgresToolLocator(
        IBackupProcessRunner processRunner,
        string? bundledToolsRoot = null,
        string? windowsPostgresRoot = null,
        Func<string, bool>? fileExists = null,
        Func<string, string[]>? getDirectories = null)
    {
        _processRunner = processRunner;
        _bundledToolsRoot = bundledToolsRoot ?? Path.Combine(AppContext.BaseDirectory, "tools", "postgres");
        _windowsPostgresRoot = windowsPostgresRoot ?? @"C:\Program Files\PostgreSQL";
        _fileExists = fileExists ?? File.Exists;
        _getDirectories = getDirectories ?? (dir => Directory.Exists(dir) ? Directory.GetDirectories(dir) : Array.Empty<string>());
    }

    public async Task<ResolvedPostgresTool> ResolveToolAsync(
        string toolFileName,
        string? configuredBinPath,
        int serverMajorVersion,
        CancellationToken cancellationToken = default)
    {
        var candidates = EnumerateCandidates(toolFileName, configuredBinPath).ToList();
        if (candidates.Count == 0)
        {
            throw new FileNotFoundException(
                $"No se encontró '{toolFileName}'. Configure Backup:PostgresBinPath o instale PostgreSQL / empaquete tools\\postgres.");
        }

        string? lastIncompatibleError = null;
        foreach (var (path, source) in candidates)
        {
            var versionResult = await _processRunner.RunAsync(
                path,
                new[] { "--version" },
                pgPassword: null,
                TimeSpan.FromSeconds(10),
                cancellationToken);

            if (versionResult.ExitCode != 0)
            {
                continue;
            }

            var output = !string.IsNullOrWhiteSpace(versionResult.StandardOutput)
                ? versionResult.StandardOutput
                : versionResult.StandardError;

            int toolMajor = ParseMajorVersion(output);
            if (toolMajor <= 0)
            {
                continue;
            }

            if (serverMajorVersion > 0 && toolMajor < serverMajorVersion)
            {
                lastIncompatibleError =
                    $"Binario incompatible ({source}): '{toolFileName}' versión {toolMajor} es menor que el servidor PostgreSQL {serverMajorVersion}.";
                continue;
            }

            return new ResolvedPostgresTool(path, toolMajor, output, source);
        }

        if (!string.IsNullOrEmpty(lastIncompatibleError))
        {
            throw new InvalidOperationException(lastIncompatibleError);
        }

        throw new InvalidOperationException(
            $"Se encontraron candidatos para '{toolFileName}', pero ninguno respondió correctamente a --version.");
    }

    private IEnumerable<(string Path, string Source)> EnumerateCandidates(string toolFileName, string? configuredBinPath)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Explicit configuration override
        if (!string.IsNullOrWhiteSpace(configuredBinPath))
        {
            var trimmed = configuredBinPath.Trim();
            var explicitCandidate = trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? trimmed
                : Path.Combine(trimmed, toolFileName);

            if (_fileExists(explicitCandidate) && seen.Add(explicitCandidate))
            {
                yield return (explicitCandidate, "ConfigOverride");
            }
        }

        // 2. Bundled installer tools ({AppContext.BaseDirectory}\tools\postgres\)
        var bundledCandidate = Path.Combine(_bundledToolsRoot, toolFileName);
        if (_fileExists(bundledCandidate) && seen.Add(bundledCandidate))
        {
            yield return (bundledCandidate, "BundledTools");
        }

        // 3. Windows PostgreSQL installations sorted descending by major version
        var pgDirs = _getDirectories(_windowsPostgresRoot)
            .Select(dir => new
            {
                Dir = dir,
                Version = int.TryParse(Path.GetFileName(dir), out var v) ? v : -1
            })
            .Where(x => x.Version > 0)
            .OrderByDescending(x => x.Version);

        foreach (var entry in pgDirs)
        {
            var candidate = Path.Combine(entry.Dir, "bin", toolFileName);
            if (_fileExists(candidate) && seen.Add(candidate))
            {
                yield return (candidate, $"WindowsProgramFiles-PG{entry.Version}");
            }
        }

        // 4. PATH environment variable
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var cleaned = dir.Trim().Trim('"');
                if (string.IsNullOrEmpty(cleaned)) continue;
                var candidate = Path.Combine(cleaned, toolFileName);
                if (_fileExists(candidate) && seen.Add(candidate))
                {
                    yield return (candidate, "PATH");
                }
            }
        }
    }

    public static int ParseMajorVersion(string? versionOutput)
    {
        if (string.IsNullOrWhiteSpace(versionOutput)) return 0;
        var match = VersionRegex.Match(versionOutput);
        return match.Success && int.TryParse(match.Groups[1].Value, out var major) ? major : 0;
    }
}
