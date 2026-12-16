using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using UpdaterService;
using Xunit;

namespace CommandCenter.Tests.Unit;

public sealed class UpdaterHardeningTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _targetDir;
    private readonly string _dataRoot;
    private readonly string _backupsRoot;
    private readonly ECDsa _releaseKey;
    private readonly string _publicKeyPem;

    public UpdaterHardeningTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "UpdaterHardeningTests_" + Guid.NewGuid().ToString("N"));
        _targetDir = Path.Combine(_tempRoot, "Target");
        _dataRoot = Path.Combine(_tempRoot, "UpdaterData");
        _backupsRoot = UpdaterStateStore.GetBackupsDirectory(_dataRoot);

        Directory.CreateDirectory(_targetDir);
        Directory.CreateDirectory(_dataRoot);

        _releaseKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _publicKeyPem = _releaseKey.ExportSubjectPublicKeyInfoPem();
    }

    public void Dispose()
    {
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

    [Theory]
    [InlineData("1.0.0", 1, 0, 0, null, null)]
    [InlineData("0.0.0", 0, 0, 0, null, null)]
    [InlineData("10.20.30", 10, 20, 30, null, null)]
    [InlineData("1.2.3-alpha.1", 1, 2, 3, "alpha.1", null)]
    [InlineData("1.2.3-01a", 1, 2, 3, "01a", null)]
    [InlineData("1.2.3+build.001", 1, 2, 3, null, "build.001")]
    [InlineData("1.2.3-rc.1+sha.abcdef", 1, 2, 3, "rc.1", "sha.abcdef")]
    public void SemVer_TryParse_ValidStrings_ParsesExpectedComponents(
        string input,
        int major,
        int minor,
        int patch,
        string? preRelease,
        string? buildMetadata)
    {
        bool parsed = SemVer.TryParse(input, out SemVer version);

        Assert.True(parsed);
        Assert.Equal(major, version.Major);
        Assert.Equal(minor, version.Minor);
        Assert.Equal(patch, version.Patch);
        Assert.Equal(preRelease, version.PreRelease);
        Assert.Equal(buildMetadata, version.BuildMetadata);
        Assert.Equal(input, version.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" 1.0.0")]
    [InlineData("1.0.0 ")]
    [InlineData("1.0.0\n")]
    [InlineData("1.0.0\r\n")]
    [InlineData("1.0")]
    [InlineData("1.0.0.0")]
    [InlineData("01.0.0")]
    [InlineData("1.02.0")]
    [InlineData("1.0.03")]
    [InlineData("1.0.0-01")]
    [InlineData("1.0.0-")]
    [InlineData("1.0.0+")]
    [InlineData("1.0.0-alpha..1")]
    [InlineData("1.0.0+build..1")]
    [InlineData("v1.0.0")]
    [InlineData("1.0.0-alpha_1")]
    public void SemVer_TryParse_InvalidStrings_ReturnsFalse(string? input)
    {
        bool parsed = SemVer.TryParse(input, out _);

        Assert.False(parsed);
    }

    [Fact]
    public void SemVer_CompareTo_FollowsSemVerPrecedenceAndIgnoresBuildMetadata()
    {
        string[] ordered =
        {
            "1.0.0-alpha",
            "1.0.0-alpha.1",
            "1.0.0-alpha.beta",
            "1.0.0-beta",
            "1.0.0-beta.2",
            "1.0.0-beta.11",
            "1.0.0-rc.1",
            "1.0.0"
        };

        for (int i = 0; i < ordered.Length - 1; i++)
        {
            Assert.True(SemVer.TryParse(ordered[i], out SemVer left));
            Assert.True(SemVer.TryParse(ordered[i + 1], out SemVer right));
            Assert.True(left.CompareTo(right) < 0, $"Expected {ordered[i]} < {ordered[i + 1]}");
            Assert.True(right.CompareTo(left) > 0, $"Expected {ordered[i + 1]} > {ordered[i]}");
        }

        Assert.True(SemVer.TryParse("1.0.0+build.1", out SemVer buildA));
        Assert.True(SemVer.TryParse("1.0.0+build.2", out SemVer buildB));
        Assert.Equal(0, buildA.CompareTo(buildB));

        Assert.True(SemVer.TryParse("1.0.0-999999999999999999998", out SemVer hugeA));
        Assert.True(SemVer.TryParse("1.0.0-999999999999999999999", out SemVer hugeB));
        Assert.True(hugeA.CompareTo(hugeB) < 0);
    }

    [Fact]
    public void SemVer_TryParse_FourPartVersion_AllowedOnlyWhenOptedInAndComparesEqualToThreePart()
    {
        Assert.False(SemVer.TryParse("1.0.0.0", out _));
        Assert.True(SemVer.TryParse("1.2.3.0", out var v, allowFourPartVersion: true));
        Assert.True(SemVer.TryParse("1.2.3", out var threePart));
        Assert.True(SemVer.TryParse("1.2.3.1", out var higherRevision, allowFourPartVersion: true));

        Assert.Equal(1, v.Major);
        Assert.Equal(2, v.Minor);
        Assert.Equal(3, v.Patch);
        Assert.Equal(0, v.Revision);
        Assert.Equal(0, v.CompareTo(threePart));
        Assert.True(higherRevision > v);

        Assert.False(Core.Common.SemVer.TryParse("1.0.0.0", out _));
        Assert.True(Core.Common.SemVer.TryParse("1.2.3.0", out var coreFourPart, allowFourPartVersion: true));
        Assert.True(Core.Common.SemVer.TryParse("1.2.3", out var coreThreePart));
        Assert.Equal(0, coreFourPart.CompareTo(coreThreePart));
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("v1.0.0")]
    [InlineData("1.0.0-01")]
    public void Verify_ManifestWithMalformedSemVer_RejectsWithManifestInvalid(string badVersion)
    {
        string packagePath = CreateSignedPackage("bad_semver.zip", badVersion, new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "BIN"
        });

        var result = UpdateSignatureVerifier.Verify(packagePath, logAction: null, testPublicKeyPemOverride: _publicKeyPem);

        Assert.False(result.IsValid);
        Assert.Equal(UpdateSignatureStatus.ManifestInvalid, result.Status);
    }

    [Fact]
    public void ProgramRun_AntiDowngrade_AllowsUpgradeAndRepair_AndBlocksDowngradeBeforeStoppingService()
    {
        string pkg100 = CreateSignedPackage("v100.zip", "1.0.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V100"
        });
        string pkg110 = CreateSignedPackage("v110.zip", "1.1.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V110"
        });
        string pkg105 = CreateSignedPackage("v105.zip", "1.0.5", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V105"
        });
        string pkg110Pre = CreateSignedPackage("v110pre.zip", "1.1.0-rc.1", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V110-RC1"
        });

        // 1. Instalación inicial 1.0.0
        int exit1 = RunUpdate(pkg100);
        Assert.Equal(0, exit1);
        Assert.Equal("V100", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));

        // 2. Upgrade 1.0.0 -> 1.1.0
        int exit2 = RunUpdate(pkg110);
        Assert.Equal(0, exit2);
        Assert.Equal("V110", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));

        // 3. Repair reinstall 1.1.0 -> 1.1.0 (permitido y registra Repair reinstall)
        var repairOutput = new StringWriter();
        TextWriter originalOut = Console.Out;
        int exitRepair;
        try
        {
            Console.SetOut(repairOutput);
            exitRepair = RunUpdate(pkg110);
        }
        finally
        {
            Console.SetOut(originalOut);
        }
        Assert.Equal(0, exitRepair);
        Assert.Contains("Repair reinstall", repairOutput.ToString());

        // 4. Downgrade 1.1.0 -> 1.0.5 bloqueado ANTES de detener servicio o modificar archivos
        var serviceControlCalls = new List<string>();
        int exitDowngrade = RunUpdate(pkg105, controlService: (action, _, _) =>
        {
            serviceControlCalls.Add(action);
            return true;
        });
        Assert.Equal(1, exitDowngrade);
        Assert.Empty(serviceControlCalls);
        Assert.Equal("V110", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));

        // 5. Downgrade 1.1.0 -> 1.1.0-rc.1 también bloqueado
        int exitPreDowngrade = RunUpdate(pkg110Pre, controlService: (action, _, _) =>
        {
            serviceControlCalls.Add(action);
            return true;
        });
        Assert.Equal(1, exitPreDowngrade);
        Assert.Empty(serviceControlCalls);
        Assert.Equal("V110", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));
    }

    [Fact]
    public void ProgramRun_CorruptStateJson_FailsClosedBeforeServiceControlOrExtraction()
    {
        File.WriteAllText(UpdaterStateStore.GetStateFilePath(_dataRoot), "{ invalid json");
        string pkg = CreateSignedPackage("v200.zip", "2.0.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V200"
        });

        var actions = new List<string>();
        int exitCode = RunUpdate(pkg, controlService: (action, _, _) =>
        {
            actions.Add(action);
            return true;
        });

        Assert.Equal(1, exitCode);
        Assert.Empty(actions);
        Assert.False(File.Exists(Path.Combine(_targetDir, "Backend.API.dll")));
    }

    [Fact]
    public void UpdaterStateStore_WithoutStateJson_FallsBackToBackendBinaryFileVersionInfo()
    {
        string sourceBackendDll = typeof(Backend.API.Controllers.HealthController).Assembly.Location;
        Assert.True(File.Exists(sourceBackendDll));

        string targetDll = Path.Combine(_targetDir, "Backend.API.dll");
        File.Copy(sourceBackendDll, targetDll, overwrite: true);

        bool ok = UpdaterStateStore.TryReadInstalledVersion(_dataRoot, _targetDir, out SemVer? detected, out string? error);

        Assert.True(ok, error);
        Assert.NotNull(detected);

        // Si el ensamblado compilado es >= 1.0.0, un paquete 0.9.0 debe bloquearse como downgrade.
        string downgradePkg = CreateSignedPackage("v090.zip", "0.9.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "OLD"
        });
        var actions = new List<string>();
        int exitCode = RunUpdate(downgradePkg, controlService: (action, _, _) =>
        {
            actions.Add(action);
            return true;
        });

        Assert.Equal(1, exitCode);
        Assert.Empty(actions);
    }

    [Theory]
    [InlineData("misspelled-flag")]
    [InlineData("stray-positional")]
    [InlineData("missing-value-end")]
    [InlineData("missing-value-before-flag")]
    [InlineData("whitespace-value")]
    [InlineData("duplicate-targetDir")]
    [InlineData("duplicate-rollback-latest")]
    public void ProgramRun_InvalidCliArguments_FailsClosedBeforeServiceControl(string caseKey)
    {
        string pkg = CreateSignedPackage("v100_cli.zip", "1.0.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V100"
        });

        string[] args = caseKey switch
        {
            "misspelled-flag" => new[] { "--targetdir", _targetDir, "--package", pkg },
            "stray-positional" => new[] { "stray-token", "--targetDir", _targetDir, "--package", pkg },
            "missing-value-end" => new[] { "--package", pkg, "--targetDir" },
            "missing-value-before-flag" => new[] { "--targetDir", "--package", pkg },
            "whitespace-value" => new[] { "--targetDir", "   ", "--package", pkg },
            "duplicate-targetDir" => new[] { "--targetDir", _targetDir, "--targetDir", _targetDir, "--package", pkg },
            "duplicate-rollback-latest" => new[] { "--rollback-latest", "--rollback-latest" },
            _ => throw new ArgumentOutOfRangeException(nameof(caseKey), caseKey, null)
        };

        var actions = new List<string>();
        int exitCode = UpdaterService.Program.Run(
            args,
            testPublicKeyPemOverride: _publicKeyPem,
            controlService: (action, _, _) =>
            {
                actions.Add(action);
                return true;
            },
            waitForStopped: _ => true,
            waitForRunning: _ => true,
            updaterDataRoot: _dataRoot);

        Assert.Equal(1, exitCode);
        Assert.Empty(actions);
    }

    [Fact]
    public void StateJsonOutsideTargetDir_SurvivesPruningAndBlocksSubsequentDowngrade()
    {
        File.WriteAllText(Path.Combine(_targetDir, "Obsolete.Old.dll"), "OLD");

        string pkg120 = CreateSignedPackage("v120.zip", "1.2.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V120"
        });
        Assert.Equal(0, RunUpdate(pkg120));
        Assert.False(File.Exists(Path.Combine(_targetDir, "Obsolete.Old.dll")));
        Assert.False(File.Exists(Path.Combine(_targetDir, "state.json")));
        Assert.True(File.Exists(UpdaterStateStore.GetStateFilePath(_dataRoot)));

        string pkg110 = CreateSignedPackage("v110.zip", "1.1.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V110"
        });
        Assert.Equal(1, RunUpdate(pkg110));
        Assert.Equal("V120", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));
    }

    [Fact]
    public void HealthProbe_RetriesThrough503AndTransientFailures_AndSucceedsOn200()
    {
        int calls = 0;
        var delays = new List<TimeSpan>();

        bool healthy = HealthProbe.WaitForHealthy(
            "http://127.0.0.1:5000/health",
            isServiceRunning: () => true,
            timeout: TimeSpan.FromSeconds(5),
            pollInterval: TimeSpan.FromMilliseconds(250),
            httpGetStatus: (_, _) =>
            {
                calls++;
                return calls switch
                {
                    1 => Task.FromResult<HttpStatusCode?>(HttpStatusCode.ServiceUnavailable),
                    2 => Task.FromResult<HttpStatusCode?>(null),
                    _ => Task.FromResult<HttpStatusCode?>(HttpStatusCode.OK)
                };
            },
            delay: d => delays.Add(d));

        Assert.True(healthy);
        Assert.Equal(3, calls);
        Assert.Equal(2, delays.Count);
    }

    [Fact]
    public async Task HealthProbe_WithRealLoopbackTcpServer_Retries503ThenReturnsTrueOn200()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task serverTask = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                using TcpClient client = await listener.AcceptTcpClientAsync();
                using NetworkStream stream = client.GetStream();
                byte[] buffer = new byte[1024];
                _ = await stream.ReadAsync(buffer);

                string response = i == 0
                    ? "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    : "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
            }
        });

        bool healthy = await Task.Run(() => HealthProbe.WaitForHealthy(
            $"http://127.0.0.1:{port}/health",
            isServiceRunning: () => true,
            timeout: TimeSpan.FromSeconds(5),
            pollInterval: TimeSpan.FromMilliseconds(20)));

        Assert.True(healthy);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void HealthProbe_WhenServiceStopsAfter503_AbortsImmediatelyWithoutWaitingTimeout()
    {
        int runningChecks = 0;
        int probeCalls = 0;

        bool healthy = HealthProbe.WaitForHealthy(
            "http://127.0.0.1:5000/health",
            isServiceRunning: () => ++runningChecks == 1,
            timeout: TimeSpan.FromSeconds(60),
            pollInterval: TimeSpan.FromSeconds(1),
            httpGetStatus: (_, _) =>
            {
                probeCalls++;
                return Task.FromResult<HttpStatusCode?>(HttpStatusCode.ServiceUnavailable);
            },
            delay: _ => { });

        Assert.False(healthy);
        Assert.Equal(2, runningChecks);
        Assert.Equal(1, probeCalls);
    }

    [Fact]
    public void ProgramRun_WhenHealthStays503UntilTimeout_RollsBackAndDoesNotAdvanceState()
    {
        File.WriteAllText(Path.Combine(_targetDir, "Backend.API.dll"), "V100");
        UpdaterStateStore.SaveState(_dataRoot, new UpdaterState
        {
            InstalledVersion = "1.0.0",
            UpdatedAtUtc = DateTimeOffset.UtcNow.AddHours(-1),
            TargetDir = _targetDir
        });

        string pkg110 = CreateSignedPackage("v110.zip", "1.1.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V110-BROKEN",
            ["New.Module.dll"] = "NEW-BROKEN"
        });

        int exitCode = RunUpdate(
            pkg110,
            healthProbe: (_, _) => Task.FromResult<HttpStatusCode?>(HttpStatusCode.ServiceUnavailable),
            healthTimeout: TimeSpan.FromSeconds(3),
            healthPollInterval: TimeSpan.FromSeconds(1),
            stabilityDelay: () => { });

        Assert.Equal(1, exitCode);
        Assert.Equal("V100", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));
        Assert.False(File.Exists(Path.Combine(_targetDir, "New.Module.dll")));

        Assert.True(UpdaterStateStore.TryReadInstalledVersion(_dataRoot, _targetDir, out SemVer? current, out _));
        Assert.Equal("1.0.0", current?.Raw);

        string backupDir = Assert.Single(Directory.GetDirectories(_backupsRoot));
        RollbackJournal journal = RollbackJournal.Load(backupDir);
        Assert.False(journal.CommitVerified);
    }

    [Fact]
    public void ProgramRun_InvalidHealthUrl_FailsClosedBeforeStoppingService()
    {
        string pkg = CreateSignedPackage("v100.zip", "1.0.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V100"
        });

        var actions = new List<string>();
        int exitCode = UpdaterService.Program.Run(
            new[]
            {
                "--serviceName", "PosBackendService",
                "--targetDir", _targetDir,
                "--package", pkg,
                "--healthUrl", "ftp://localhost:5000/health"
            },
            testPublicKeyPemOverride: _publicKeyPem,
            controlService: (action, _, _) =>
            {
                actions.Add(action);
                return true;
            },
            waitForStopped: _ => true,
            waitForRunning: _ => true,
            updaterDataRoot: _dataRoot);

        Assert.Equal(1, exitCode);
        Assert.Empty(actions);
    }

    [Fact]
    public void ProgramRun_RollbackAndRollbackLatest_RestoresFilesCleansCreatedDirsAndRevertsState()
    {
        File.WriteAllText(Path.Combine(_targetDir, "Backend.API.dll"), "V100");
        File.WriteAllText(Path.Combine(_targetDir, "Legacy.dll"), "LEGACY-100");
        UpdaterStateStore.SaveState(_dataRoot, new UpdaterState
        {
            InstalledVersion = "1.0.0",
            UpdatedAtUtc = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            TargetDir = _targetDir
        });

        // 1.0.0 -> 1.1.0 (reemplaza Backend.API.dll, poda Legacy.dll, crea New.dll y newdir/sub/Added.dll)
        string pkg110 = CreateSignedPackage("v110.zip", "1.1.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V110",
            ["New.dll"] = "NEW-110",
            ["newdir/sub/Added.dll"] = "ADDED-110"
        });
        DateTimeOffset t1 = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(0, RunUpdate(pkg110, utcNowProvider: () => t1));

        string backup110 = Assert.Single(Directory.GetDirectories(_backupsRoot));
        RollbackJournal journal110 = RollbackJournal.Load(backup110);
        Assert.Equal("1.0.0", journal110.SourceVersion);
        Assert.Equal("1.1.0", journal110.TargetVersion);
        Assert.True(journal110.CommitVerified);
        Assert.Contains("Backend.API.dll", journal110.ReplacedFiles);
        Assert.Contains("Legacy.dll", journal110.PrunedFiles);
        Assert.Contains("New.dll", journal110.CreatedFiles);
        Assert.Contains("newdir/sub/Added.dll", journal110.CreatedFiles);
        Assert.Contains("newdir", journal110.CreatedDirectories);
        Assert.Contains("newdir/sub", journal110.CreatedDirectories);

        // 1.1.0 -> 1.2.0 (segundo respaldo posterior)
        string pkg120 = CreateSignedPackage("v120.zip", "1.2.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V120",
            ["New.dll"] = "NEW-120",
            ["Extra120.dll"] = "EXTRA-120"
        });
        DateTimeOffset t2 = new(2026, 12, 2, 6, 0, 0, TimeSpan.Zero);
        Assert.Equal(0, RunUpdate(pkg120, utcNowProvider: () => t2));
        Assert.Equal("V120", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));

        // --rollback-latest debe restaurar de 1.2.0 -> 1.1.0
        var rollbackLatestActions = new List<string>();
        int exitLatest = UpdaterService.Program.Run(
            new[]
            {
                "--serviceName", "PosBackendService",
                "--rollback-latest"
            },
            controlService: (action, _, _) =>
            {
                rollbackLatestActions.Add(action);
                return true;
            },
            waitForStopped: _ => true,
            waitForRunning: _ => true,
            healthProbe: (_, _) => Task.FromResult<HttpStatusCode?>(HttpStatusCode.OK),
            updaterDataRoot: _dataRoot);

        Assert.Equal(0, exitLatest);
        Assert.Equal(new[] { "stop", "start" }, rollbackLatestActions);
        Assert.Equal("V110", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));
        Assert.Equal("NEW-110", File.ReadAllText(Path.Combine(_targetDir, "New.dll")));
        Assert.Equal("ADDED-110", File.ReadAllText(Path.Combine(_targetDir, "newdir", "sub", "Added.dll")));
        Assert.False(File.Exists(Path.Combine(_targetDir, "Extra120.dll")));
        Assert.True(UpdaterStateStore.TryReadInstalledVersion(_dataRoot, _targetDir, out SemVer? afterLatest, out _));
        Assert.Equal("1.1.0", afterLatest?.Raw);

        // --rollback <backup110> (sin --targetDir, resuelve TargetDir desde el journal) -> 1.0.0
        int exitExplicit = UpdaterService.Program.Run(
            new[]
            {
                "--serviceName", "PosBackendService",
                "--rollback", backup110
            },
            controlService: (_, _, _) => true,
            waitForStopped: _ => true,
            waitForRunning: _ => true,
            healthProbe: (_, _) => Task.FromResult<HttpStatusCode?>(HttpStatusCode.OK),
            updaterDataRoot: _dataRoot);

        Assert.Equal(0, exitExplicit);
        Assert.Equal("V100", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));
        Assert.Equal("LEGACY-100", File.ReadAllText(Path.Combine(_targetDir, "Legacy.dll")));
        Assert.False(File.Exists(Path.Combine(_targetDir, "New.dll")));
        Assert.False(File.Exists(Path.Combine(_targetDir, "newdir", "sub", "Added.dll")));
        Assert.False(Directory.Exists(Path.Combine(_targetDir, "newdir")));
        Assert.True(UpdaterStateStore.TryReadInstalledVersion(_dataRoot, _targetDir, out SemVer? afterExplicit, out _));
        Assert.Equal("1.0.0", afterExplicit?.Raw);
    }

    [Fact]
    public void ProgramRun_RollbackInitialInstallWithNullSourceVersion_ClearsStateJson()
    {
        string pkg100 = CreateSignedPackage("v100.zip", "1.0.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V100"
        });
        Assert.Equal(0, RunUpdate(pkg100));
        Assert.True(File.Exists(UpdaterStateStore.GetStateFilePath(_dataRoot)));

        int exitCode = UpdaterService.Program.Run(
            new[]
            {
                "--serviceName", "PosBackendService",
                "--rollback-latest"
            },
            controlService: (_, _, _) => true,
            waitForStopped: _ => true,
            waitForRunning: _ => true,
            healthProbe: (_, _) => Task.FromResult<HttpStatusCode?>(HttpStatusCode.OK),
            updaterDataRoot: _dataRoot);

        Assert.Equal(0, exitCode);
        Assert.False(File.Exists(UpdaterStateStore.GetStateFilePath(_dataRoot)));
        Assert.False(File.Exists(Path.Combine(_targetDir, "Backend.API.dll")));
    }

    [Fact]
    public void Extract_WhenPostCommitJournalSaveFails_RollsBackReplacedAndCreatedFiles()
    {
        File.WriteAllText(Path.Combine(_targetDir, "Backend.API.dll"), "V100");
        File.WriteAllText(Path.Combine(_targetDir, "Legacy.dll"), "LEGACY-100");

        string pkg110 = CreateSignedPackage("v110_journal_fail.zip", "1.1.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V110",
            ["New.dll"] = "NEW-110",
            ["newdir/sub/Added.dll"] = "ADDED-110"
        });

        var ex = Assert.Throws<IOException>(() => UpdatePackageExtractor.ExtractWithHooks(
            pkg110,
            _targetDir,
            _backupsRoot,
            saveJournal: (_, _) => throw new IOException("Simulated disk full while saving rollback journal.")));

        Assert.Contains("Simulated disk full", ex.Message);
        Assert.Equal("V100", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));
        Assert.Equal("LEGACY-100", File.ReadAllText(Path.Combine(_targetDir, "Legacy.dll")));
        Assert.False(File.Exists(Path.Combine(_targetDir, "New.dll")));
        Assert.False(File.Exists(Path.Combine(_targetDir, "newdir", "sub", "Added.dll")));
        Assert.False(Directory.Exists(Path.Combine(_targetDir, "newdir")));
        Assert.Empty(Directory.GetDirectories(_backupsRoot));
    }

    [Fact]
    public void Extract_WhenPostCommitPruneFails_RollsBackReplacedPrunedAndCreatedFiles()
    {
        File.WriteAllText(Path.Combine(_targetDir, "Backend.API.dll"), "V100");
        File.WriteAllText(Path.Combine(_targetDir, "Legacy.dll"), "LEGACY-100");
        File.WriteAllText(Path.Combine(_targetDir, "Kept.dll"), "KEPT-100");

        string pkg110 = CreateSignedPackage("v110_prune_fail.zip", "1.1.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V110",
            ["New.dll"] = "NEW-110"
        });

        bool journalExistedBeforePrune = false;
        bool journalListedReplacedFileBeforePrune = false;
        bool obsoleteWasMovedBeforeThrow = false;

        var ex = Assert.Throws<IOException>(() => UpdatePackageExtractor.ExtractWithHooks(
            pkg110,
            _targetDir,
            _backupsRoot,
            pruneObsoleteFiles: (_, _, _, transaction) =>
            {
                string journalPath = Path.Combine(transaction.BackupDirectory, RollbackJournal.JournalFileName);
                journalExistedBeforePrune = File.Exists(journalPath);
                if (journalExistedBeforePrune)
                {
                    RollbackJournal journal = RollbackJournal.Load(transaction.BackupDirectory);
                    journalListedReplacedFileBeforePrune = journal.ReplacedFiles.Contains("Backend.API.dll")
                        && !journal.PrunedFiles.Contains("Legacy.dll");
                }

                string legacyPath = Path.Combine(_targetDir, "Legacy.dll");
                string backupPath = Path.Combine(transaction.BackupDirectory, "Legacy.dll");
                File.Move(legacyPath, backupPath);
                transaction.RegisterPrunedFile(legacyPath, backupPath, "Legacy.dll");
                obsoleteWasMovedBeforeThrow = !File.Exists(legacyPath) && File.Exists(backupPath);

                throw new IOException("Simulated prune failure after moving an obsolete file.");
            }));

        Assert.True(journalExistedBeforePrune);
        Assert.True(journalListedReplacedFileBeforePrune);
        Assert.True(obsoleteWasMovedBeforeThrow);
        Assert.Contains("Simulated prune failure", ex.Message);
        Assert.Equal("V100", File.ReadAllText(Path.Combine(_targetDir, "Backend.API.dll")));
        Assert.Equal("LEGACY-100", File.ReadAllText(Path.Combine(_targetDir, "Legacy.dll")));
        Assert.Equal("KEPT-100", File.ReadAllText(Path.Combine(_targetDir, "Kept.dll")));
        Assert.False(File.Exists(Path.Combine(_targetDir, "New.dll")));
        Assert.Empty(Directory.GetDirectories(_backupsRoot));
    }

    [Fact]
    public void Extract_PersistsJournalBeforePruneAndRefreshesPrunedPaths()
    {
        File.WriteAllText(Path.Combine(_targetDir, "Backend.API.dll"), "V100");
        File.WriteAllText(Path.Combine(_targetDir, "Legacy.dll"), "LEGACY-100");

        string pkg110 = CreateSignedPackage("v110_journal_refresh.zip", "1.1.0", new Dictionary<string, string>
        {
            ["Backend.API.dll"] = "V110"
        });

        int journalSaves = 0;
        var transaction = UpdatePackageExtractor.ExtractWithHooks(
            pkg110,
            _targetDir,
            _backupsRoot,
            saveJournal: (backupDir, journal) =>
            {
                journalSaves++;
                RollbackJournal.SaveAtomic(backupDir, journal);
            });

        Assert.Equal(2, journalSaves);
        RollbackJournal persisted = RollbackJournal.Load(transaction.BackupDirectory);
        Assert.Contains("Backend.API.dll", persisted.ReplacedFiles);
        Assert.Contains("Legacy.dll", persisted.PrunedFiles);
    }

    [Fact]
    public void RollbackJournal_RestoreFromBackupDirectory_RejectsPathTraversalBeforeMutatingTarget()
    {
        string backupDir = Path.Combine(_backupsRoot, "malicious_backup");
        Directory.CreateDirectory(backupDir);
        string sentinelFile = Path.Combine(_targetDir, "Backend.API.dll");
        File.WriteAllText(sentinelFile, "SAFE");

        RollbackJournal.SaveAtomic(backupDir, new RollbackJournal
        {
            SchemaVersion = RollbackJournal.CurrentSchemaVersion,
            TargetVersion = "1.1.0",
            CreatedAtUtc = DateTimeOffset.UtcNow,
            TargetDir = _targetDir,
            CreatedFiles = new List<string> { "../outside.txt" }
        });

        string outsideFile = Path.Combine(_tempRoot, "outside.txt");
        File.WriteAllText(outsideFile, "MUST-REMAIN");

        Assert.Throws<SecurityException>(() => RollbackJournal.RestoreFromBackupDirectory(backupDir));
        Assert.True(File.Exists(outsideFile));
    }

    [Fact]
    public void RollbackJournal_SweepExpiredBackups_Respects24hRetentionUnverifiedAndLatestVerified()
    {
        DateTimeOffset now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        string expiredOld = CreateJournalBackupDir("20261208_100", now.AddHours(-30), commitVerified: true);
        string boundaryFresh = CreateJournalBackupDir("20261209_110", now.AddHours(-24), commitVerified: true);
        string recentFresh = CreateJournalBackupDir("20261210_120", now.AddHours(-2), commitVerified: true);
        string unverifiedOld = CreateJournalBackupDir("20261207_090_failed", now.AddHours(-72), commitVerified: false);

        RollbackJournal.SweepExpiredBackups(
            _backupsRoot,
            TimeSpan.FromHours(24),
            now,
            preserveBackupDir: recentFresh);

        Assert.False(Directory.Exists(expiredOld));
        Assert.True(Directory.Exists(boundaryFresh));
        Assert.True(Directory.Exists(recentFresh));
        Assert.True(Directory.Exists(unverifiedOld));

        // Incluso cuando todos los respaldos verificados exceden 24h, el más reciente verificado se conserva.
        DateTimeOffset muchLater = now.AddDays(5);
        RollbackJournal.SweepExpiredBackups(
            _backupsRoot,
            TimeSpan.FromHours(24),
            muchLater);

        Assert.False(Directory.Exists(boundaryFresh));
        Assert.True(Directory.Exists(recentFresh));
        Assert.True(Directory.Exists(unverifiedOld));
    }

    [Fact]
    public void ProgramRun_EndToEndBackupSweep_DeletesExpiredBackupsAfter24hAndRetainsFreshAndLatest()
    {
        DateTimeOffset t0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset t1 = t0.AddHours(10);
        DateTimeOffset t2 = t0.AddHours(30); // > 24h después de t0, <= 24h después de t1

        string pkg100 = CreateSignedPackage("v100.zip", "1.0.0", new Dictionary<string, string> { ["Backend.API.dll"] = "V100" });
        string pkg110 = CreateSignedPackage("v110.zip", "1.1.0", new Dictionary<string, string> { ["Backend.API.dll"] = "V110" });
        string pkg120 = CreateSignedPackage("v120.zip", "1.2.0", new Dictionary<string, string> { ["Backend.API.dll"] = "V120" });

        Assert.Equal(0, RunUpdate(pkg100, utcNowProvider: () => t0));
        string backup100 = Assert.Single(Directory.GetDirectories(_backupsRoot));

        Assert.Equal(0, RunUpdate(pkg110, utcNowProvider: () => t1));
        string backup110 = Directory.GetDirectories(_backupsRoot).Single(d => !string.Equals(d, backup100, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(0, RunUpdate(pkg120, utcNowProvider: () => t2));
        string[] remaining = Directory.GetDirectories(_backupsRoot);

        Assert.DoesNotContain(backup100, remaining);
        Assert.Contains(backup110, remaining);
        Assert.Equal(2, remaining.Length);
    }

    [Fact]
    public void RollbackJournal_Load_InvalidOrMissingJournal_ThrowsInvalidOperationException()
    {
        string missingDir = Path.Combine(_backupsRoot, "does_not_exist");
        Assert.Throws<InvalidOperationException>(() => RollbackJournal.Load(missingDir));

        string emptyBackup = Path.Combine(_backupsRoot, "empty_dir");
        Directory.CreateDirectory(emptyBackup);
        Assert.Throws<InvalidOperationException>(() => RollbackJournal.Load(emptyBackup));

        string corruptBackup = Path.Combine(_backupsRoot, "corrupt_json");
        Directory.CreateDirectory(corruptBackup);
        File.WriteAllText(Path.Combine(corruptBackup, RollbackJournal.JournalFileName), "{ bad json");
        Assert.Throws<InvalidOperationException>(() => RollbackJournal.Load(corruptBackup));

        string badSchemaBackup = Path.Combine(_backupsRoot, "bad_schema");
        RollbackJournal.SaveAtomic(badSchemaBackup, new RollbackJournal
        {
            SchemaVersion = 99,
            TargetVersion = "1.0.0",
            TargetDir = _targetDir
        });
        Assert.Throws<InvalidOperationException>(() => RollbackJournal.Load(badSchemaBackup));

        string missingTargetBackup = Path.Combine(_backupsRoot, "missing_target");
        RollbackJournal.SaveAtomic(missingTargetBackup, new RollbackJournal
        {
            SchemaVersion = RollbackJournal.CurrentSchemaVersion,
            TargetVersion = "1.0.0",
            TargetDir = string.Empty
        });
        Assert.Throws<InvalidOperationException>(() => RollbackJournal.Load(missingTargetBackup));
    }

    [Fact]
    public void DrainOutputAfterExit_WhenStreamsNeverComplete_KillsProcessTreeAndReturnsTimeoutResult()
    {
        var neverCompleting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        int killCalls = 0;

        var result = UpdaterService.Program.DrainOutputAfterExit(
            neverCompleting,
            neverCompleting,
            () => 0,
            () => killCalls++,
            "dummy.exe",
            "--arg",
            TimeSpan.FromMilliseconds(50));

        Assert.Equal((-1, string.Empty), result);
        Assert.Equal(1, killCalls);
    }

    [Fact]
    public void DrainOutputAfterExit_WhenStreamsComplete_ReturnsExitCodeAndStdoutWithoutKilling()
    {
        int killCalls = 0;

        var result = UpdaterService.Program.DrainOutputAfterExit(
            Task.FromResult("ok"),
            Task.FromResult(string.Empty),
            () => 7,
            () => killCalls++,
            "dummy.exe",
            "--arg",
            TimeSpan.FromSeconds(2));

        Assert.Equal((7, "ok"), result);
        Assert.Equal(0, killCalls);
    }

    private string CreateJournalBackupDir(string folderName, DateTimeOffset timestampUtc, bool commitVerified)
    {
        string dir = Path.Combine(_backupsRoot, folderName);
        Directory.CreateDirectory(dir);
        RollbackJournal.SaveAtomic(dir, new RollbackJournal
        {
            SchemaVersion = RollbackJournal.CurrentSchemaVersion,
            SourceVersion = "1.0.0",
            TargetVersion = "1.1.0",
            CreatedAtUtc = timestampUtc,
            VerifiedAtUtc = commitVerified ? timestampUtc : null,
            CommitVerified = commitVerified,
            TargetDir = _targetDir
        });
        return dir;
    }

    private string CreateSignedPackage(string fileName, string version, Dictionary<string, string> entries)
    {
        string packagePath = Path.Combine(_tempRoot, fileName);
        using (var zipStream = new FileStream(packagePath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            foreach (var (entryName, content) in entries)
            {
                using var writer = new StreamWriter(archive.CreateEntry(entryName).Open());
                writer.Write(content);
            }
        }

        UpdaterSignatureTestFactory.WriteSignedManifest(packagePath, _releaseKey, version: version);
        return packagePath;
    }

    private int RunUpdate(
        string packagePath,
        Func<string, string, string?, bool>? controlService = null,
        Func<string, CancellationToken, Task<HttpStatusCode?>>? healthProbe = null,
        TimeSpan? healthTimeout = null,
        TimeSpan? healthPollInterval = null,
        Action? stabilityDelay = null,
        Func<DateTimeOffset>? utcNowProvider = null)
        => UpdaterService.Program.Run(
            new[]
            {
                "--serviceName", "PosBackendService",
                "--targetDir", _targetDir,
                "--package", packagePath
            },
            testPublicKeyPemOverride: _publicKeyPem,
            controlService: controlService ?? ((_, _, _) => true),
            waitForStopped: _ => true,
            waitForRunning: _ => true,
            stabilityDelay: stabilityDelay,
            healthProbe: healthProbe ?? ((_, _) => Task.FromResult<HttpStatusCode?>(HttpStatusCode.OK)),
            updaterDataRoot: _dataRoot,
            healthTimeout: healthTimeout,
            healthPollInterval: healthPollInterval,
            backupRetention: TimeSpan.FromHours(24),
            utcNowProvider: utcNowProvider);
}
