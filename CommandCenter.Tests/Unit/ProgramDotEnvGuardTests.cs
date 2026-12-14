using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Guard against reintroducing dev-only DotNetEnv / .env loading into Backend.API startup.
/// </summary>
public class ProgramDotEnvGuardTests
{
    [Fact]
    public void ProgramCs_DoesNotLoadDotEnvOrReferenceDotNetEnv()
    {
        var programPath = Path.Combine(FindRepositoryRoot(), "Backend.API", "Program.cs");
        var source = File.ReadAllText(programPath);

        Assert.DoesNotContain("DotNetEnv", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Env.Load", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ShouldSkipDotEnvLoad", source, StringComparison.OrdinalIgnoreCase);
        Assert.False(
            Regex.IsMatch(source, @"(?<![A-Za-z0-9_])\.env(?![A-Za-z0-9_])", RegexOptions.IgnoreCase),
            "Program.cs must not reference a .env file.");
    }

    [Fact]
    public void BackendProjectAndDirectoryPackages_DoNotReferenceDotNetEnv()
    {
        var repoRoot = FindRepositoryRoot();
        var backendCsproj = File.ReadAllText(Path.Combine(repoRoot, "Backend.API", "Backend.API.csproj"));
        var directoryPackages = File.ReadAllText(Path.Combine(repoRoot, "Directory.Packages.props"));

        Assert.DoesNotContain("DotNetEnv", backendCsproj, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DotNetEnv", directoryPackages, StringComparison.OrdinalIgnoreCase);
    }

    private static string FindRepositoryRoot([CallerFilePath] string callerFilePath = "")
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(callerFilePath), Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(start))
            {
                continue;
            }

            var directory = new DirectoryInfo(start);
            while (directory is not null
                && !File.Exists(Path.Combine(directory.FullName, "CommandCenter.slnx")))
            {
                directory = directory.Parent;
            }

            if (directory is not null)
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Repository root with CommandCenter.slnx was not found.");
    }
}
