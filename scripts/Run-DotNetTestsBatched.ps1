<#
.SYNOPSIS
    Runs .NET tests in deterministic, memory-bounded batches with lane filtering and class isolation.

.DESCRIPTION
    Discovers tests once via `dotnet test --no-build --list-tests`, partitions classes into
    alphabetically ordered batches obeying both MaxBatchSize and the Windows CreateProcess
    --filter length ceiling (<= 6000 chars), isolates specified classes into dedicated processes,
    and executes batches sequentially with per-batch telemetry and resume support.

    Lane filtering matches docs/reporte.txt (ANEXO CXIII B3 / ANEXO CXIV) and .github/workflows/ci.yml:
    - NoDocker: excludes FullyQualifiedName~Postgres and the 19 PostgresTestLane tests without
      "Postgres" in their FQN (9 pure classes + 5 methods across 4 mixed classes).
    - Postgres: runs only FullyQualifiedName~Postgres plus those 19 PostgresTestLane tests.
    - FastUnit: runs only fast unit tests (excludes Postgres, WpfUi, Slow, and .Integration.).
    - WpfUi: runs only WPF UI tests (Lane=WpfUi|FullyQualifiedName~CommandCenter.Tests.WpfDialogServiceTests.).
    - All: runs all discovered tests (optionally narrowed by -Filter).

    Per-batch process-tree watchdog defaults (used when -BatchTimeoutSeconds is 0):
    - Postgres and All lanes: 900s, because healthy PostgreSQL batches legitimately
      outlive the generic 180s budget.
    - WpfUi lane and isolated batches containing a *Wpf* class: 90s.
    - FastUnit, NoDocker, and any other non-Postgres lane: 180s.
    The per-test --blame-hang-timeout (default 30s) is unchanged, so a genuinely hung
    test still dies at 30s; the longer batch budget only covers healthy long batches.

    Lane All routes PostgreSQL units (classes/methods matching *Postgres, the 9 pure
    PostgresTestLane classes, and the 5 mixed Postgres methods) into dedicated batches
    capped at 200 tests, so a Postgres-heavy class cannot grow one mega-batch that
    swallows the rest of the suite.

.EXAMPLE
    pwsh scripts/Run-DotNetTestsBatched.ps1
    powershell -ExecutionPolicy Bypass -File scripts/Run-DotNetTestsBatched.ps1 -Lane NoDocker -MaxBatchSize 1000
    pwsh scripts/Run-DotNetTestsBatched.ps1 -Lane FastUnit -ReportSlowest 15
    pwsh scripts/Run-DotNetTestsBatched.ps1 -Lane Postgres -NoBuild -FailFast
#>
[CmdletBinding()]
param(
    [string]$Project = "CommandCenter.Tests/CommandCenter.Tests.csproj",
    [string]$Configuration = "Release",
    [ValidateRange(1, 1000)][int]$MaxBatchSize = 1000,
    [ValidateSet("NoDocker", "Postgres", "All", "FastUnit", "WpfUi")][string]$Lane = "NoDocker",
    [switch]$NoBuild,
    [switch]$FailFast,
    [ValidateRange(1, [int]::MaxValue)][int]$ResumeFromBatch = 1,
    [string]$Filter = "",
    [ValidateRange(5, 300)][int]$TestHangSeconds = 30,
    [ValidateRange(0, 3600)][int]$BatchTimeoutSeconds = 0,
    [ValidateRange(0, 100)][int]$ReportSlowest = 0,
    [switch]$CollectCoverage,
    [string]$CoverageSettings = "CommandCenter.Tests/coverage.runsettings",
    [string]$CoverageOutputDir = "",
    [switch]$IncludeNativeOcr,
    # BulkPriceUpdateTests isolated to avoid parallel test interference on static InventoryService._productCacheKeys.
    [string[]]$IsolatedClasses = @(
        "CommandCenter.Tests.WpfDialogServiceTests",
        "CommandCenter.Tests.Unit.BulkPriceUpdateTests"
    )
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$MaxFilterLength = 6000
# Lane All caps PostgreSQL batches so one Postgres-heavy class cannot monopolize a whole process.
$PostgresBatchCap = 200

# 9 pure PostgresTestLane classes without "Postgres" in FQN (ANEXO CXIII B3 / ANEXO CXIV).
$PostgresPureClasses = @(
    'CommandCenter.Tests.Integration.CashAdvanceEnvelopeTests',
    'CommandCenter.Tests.Integration.CashDrawerMethodBalanceMigrationTests',
    'CommandCenter.Tests.Integration.CustodyPartialDeliveryMigrationSmokeTests',
    'CommandCenter.Tests.Integration.HistoryImmutabilityTests',
    'CommandCenter.Tests.Integration.ProfitabilityExportHttpTests',
    'CommandCenter.Tests.Integration.ProfitabilityFoundationMigrationSmokeTests',
    'CommandCenter.Tests.Integration.ProfitabilityHttpRbacTests',
    'CommandCenter.Tests.Integration.StockCountProductScopeMigrationTests',
    'CommandCenter.Tests.Unit.BulkPriceConcurrencyTests'
)

# 5 PostgresTestLane methods without "Postgres" in FQN inside mixed classes that also contain
# non-Postgres SQLite/EF-Model/Unit tests (preserving those 15 non-Postgres tests in NoDocker).
$PostgresMixedMethods = @(
    'CommandCenter.Tests.Integration.SupplierInvoiceApplyIntegrationTests.ConfirmAsync_AfterXminRetryWithSharedProduct_AppliesAllLinesOnFreshInstance',
    'CommandCenter.Tests.Integration.SupplierInvoiceMigrationSmokeTests.Migration_AddsSupplierSchema_WithoutChangingExistingProducts',
    'CommandCenter.Tests.Unit.DatabaseProbeTests.RunAsync_WithInvalidCredentials_ReturnsConfigurationError',
    'CommandCenter.Tests.Unit.DatabaseProbeTests.RunAsync_WithValidConnectionString_ReturnsOk',
    'CommandCenter.Tests.Unit.ProductConcurrencyTokenTests.UpdateProductFromDto_StaleToken_Conflicts'
)

function Exit-WithFailure {
    param(
        [string]$Message,
        [int]$ExitCode = 1
    )

    [Console]::Error.WriteLine("[error] $Message")
    exit $ExitCode
}

function Resolve-ProjectPath {
    param(
        [string]$InputPath,
        [string]$Label = "Test project",
        [switch]$RequireFile
    )

    if ([string]::IsNullOrWhiteSpace($InputPath)) {
        throw "$Label path cannot be empty."
    }

    $pathType = if ($RequireFile) { 'Leaf' } else { 'Any' }
    if (Test-Path -LiteralPath $InputPath -PathType $pathType) {
        return (Resolve-Path -LiteralPath $InputPath).Path
    }

    $repoRoot = Split-Path -Parent $PSScriptRoot
    $candidate = Join-Path $repoRoot $InputPath
    if (Test-Path -LiteralPath $candidate -PathType $pathType) {
        return (Resolve-Path -LiteralPath $candidate).Path
    }

    throw "$Label not found at '$InputPath' or '$candidate'."
}

function Test-IsWindowsPlatform {
    return ([System.Environment]::OSVersion.Platform -eq [System.PlatformID]::Win32NT) -or ($env:OS -eq 'Windows_NT')
}

function Ensure-ProcessStreamCollector {
    if ('CcProcessStreamCollector' -as [type]) {
        return
    }

    $source = @'
using System;
using System.Diagnostics;
using System.Text;
using System.Threading;

public sealed class CcProcessStreamCollector : IDisposable
{
    private readonly object _sync = new object();
    private readonly StringBuilder _stdout = new StringBuilder();
    private readonly StringBuilder _stderr = new StringBuilder();
    private readonly ManualResetEvent _outDone = new ManualResetEvent(false);
    private readonly ManualResetEvent _errDone = new ManualResetEvent(false);
    private readonly bool _echoToConsole;

    public CcProcessStreamCollector(bool echoToConsole)
    {
        _echoToConsole = echoToConsole;
    }

    public void Attach(Process process)
    {
        process.OutputDataReceived += HandleOutput;
        process.ErrorDataReceived += HandleError;
    }

    private void HandleOutput(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null)
        {
            _outDone.Set();
            return;
        }
        lock (_sync)
        {
            _stdout.AppendLine(e.Data);
            if (_echoToConsole)
            {
                Console.Out.WriteLine(e.Data);
            }
        }
    }

    private void HandleError(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null)
        {
            _errDone.Set();
            return;
        }
        lock (_sync)
        {
            _stderr.AppendLine(e.Data);
            if (_echoToConsole)
            {
                Console.Error.WriteLine(e.Data);
            }
        }
    }

    public void WaitForDrain(int timeoutMs)
    {
        _outDone.WaitOne(timeoutMs);
        _errDone.WaitOne(timeoutMs);
    }

    public string GetStdout()
    {
        lock (_sync)
        {
            return _stdout.ToString();
        }
    }

    public string GetStderr()
    {
        lock (_sync)
        {
            return _stderr.ToString();
        }
    }

    public void Dispose()
    {
        _outDone.Dispose();
        _errDone.Dispose();
    }
}
'@
    Add-Type -TypeDefinition $source -Language CSharp
}

function Join-ProcessArguments {
    param([string[]]$ArgumentList)

    $quoted = New-Object 'System.Collections.Generic.List[string]'
    foreach ($arg in $ArgumentList) {
        if ($null -eq $arg -or $arg.Length -eq 0) {
            $quoted.Add('""')
            continue
        }
        if ($arg -notmatch '[\s"&|<>()^%]') {
            $quoted.Add($arg)
            continue
        }
        $escaped = [regex]::Replace($arg, '(\\*)"', '$1$1\"')
        $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
        $quoted.Add('"' + $escaped + '"')
    }

    return [string]::Join(' ', $quoted)
}

function Stop-ProcessTree {
    param([System.Diagnostics.Process]$Process)

    if ($null -eq $Process) {
        return
    }

    try {
        if ($Process.HasExited) {
            return
        }
    }
    catch {
        return
    }

    if (Test-IsWindowsPlatform) {
        $prevErrorAction = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & taskkill /PID $($Process.Id) /T /F 2>&1 | Out-Null
        }
        finally {
            $ErrorActionPreference = $prevErrorAction
        }
    }
    else {
        try {
            $Process.Kill($true)
        }
        catch {
            try { $Process.Kill() } catch { }
        }
    }
}

function Invoke-ProcessTreeWithTimeout {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$ArgumentList,
        [Parameter(Mandatory = $true)][int]$TimeoutSeconds,
        [string]$WorkingDirectory = '',
        [bool]$StreamLive = $true
    )

    Ensure-ProcessStreamCollector

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.Arguments = Join-ProcessArguments -ArgumentList $ArgumentList
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    if (-not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
        $psi.WorkingDirectory = $WorkingDirectory
    }

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    $collector = New-Object CcProcessStreamCollector ($StreamLive)
    $collector.Attach($proc)

    $timedOut = $false
    $exitCode = 1
    $procId = 0

    try {
        if (-not $proc.Start()) {
            throw "Failed to start process '$FilePath'."
        }
        $procId = $proc.Id
        $proc.BeginOutputReadLine()
        $proc.BeginErrorReadLine()

        $timeoutMs = $TimeoutSeconds * 1000
        $exited = $proc.WaitForExit($timeoutMs)
        if (-not $exited) {
            $timedOut = $true
            Stop-ProcessTree -Process $proc
            try { [void]$proc.WaitForExit(3000) } catch { }
            $collector.WaitForDrain(2000)
            $exitCode = 124
        }
        else {
            $collector.WaitForDrain(5000)
            try { [void]$proc.WaitForExit(1000) } catch { }
            $exitCode = $proc.ExitCode
        }

        return [PSCustomObject]@{
            ExitCode  = $exitCode
            TimedOut  = $timedOut
            Stdout    = $collector.GetStdout()
            Stderr    = $collector.GetStderr()
            ProcessId = $procId
        }
    }
    finally {
        if ($null -ne $collector) {
            $collector.Dispose()
        }
        if ($null -ne $proc) {
            $proc.Dispose()
        }
    }
}

function Get-HangingTestsFromSequenceXml {
    param([string]$ResultsDir)

    $found = New-Object 'System.Collections.Generic.List[string]'
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)

    if ([string]::IsNullOrWhiteSpace($ResultsDir) -or -not (Test-Path -LiteralPath $ResultsDir)) {
        return $found.ToArray()
    }

    $seqFiles = @(Get-ChildItem -LiteralPath $ResultsDir -Filter 'Sequence_*.xml' -Recurse -File -ErrorAction SilentlyContinue)
    foreach ($seqFile in $seqFiles) {
        $rawXml = Get-Content -LiteralPath $seqFile.FullName -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
        if ([string]::IsNullOrWhiteSpace($rawXml)) {
            continue
        }

        $addedFromFile = $false
        try {
            $xmlDoc = New-Object System.Xml.XmlDocument
            $xmlDoc.LoadXml($rawXml)
            $testNodes = $xmlDoc.GetElementsByTagName('Test')
            if ($null -ne $testNodes -and $testNodes.Count -gt 0) {
                $incomplete = New-Object 'System.Collections.Generic.List[string]'
                $lastName = ''
                foreach ($node in $testNodes) {
                    $nameAttr = $node.GetAttribute('FullyQualifiedName')
                    if ([string]::IsNullOrWhiteSpace($nameAttr)) {
                        $nameAttr = $node.GetAttribute('Name')
                    }
                    if (-not [string]::IsNullOrWhiteSpace($nameAttr)) {
                        $lastName = $nameAttr.Trim()
                        $completedAttr = $node.GetAttribute('Completed')
                        if ($completedAttr -ieq 'False') {
                            $incomplete.Add($lastName)
                        }
                    }
                }

                if ($incomplete.Count -gt 0) {
                    foreach ($item in $incomplete) {
                        if ($seen.Add($item)) {
                            $found.Add($item)
                        }
                    }
                    $addedFromFile = $true
                }
                elseif (-not [string]::IsNullOrWhiteSpace($lastName)) {
                    if ($seen.Add($lastName)) {
                        $found.Add($lastName)
                    }
                    $addedFromFile = $true
                }
            }
        }
        catch {
            $addedFromFile = $false
        }

        if (-not $addedFromFile) {
            $regexMatches = [regex]::Matches($rawXml, '<Test\b[^>]*?(?:FullyQualifiedName|Name)\s*=\s*"([^"]+)"')
            if ($regexMatches.Count -gt 0) {
                $lastMatch = $regexMatches[$regexMatches.Count - 1].Groups[1].Value.Trim()
                if (-not [string]::IsNullOrWhiteSpace($lastMatch) -and $seen.Add($lastMatch)) {
                    $found.Add($lastMatch)
                }
            }
        }
    }

    return $found.ToArray()
}

function Get-TrxSlowestResults {
    param([string]$ResultsDir)

    $items = New-Object 'System.Collections.Generic.List[object]'
    if ([string]::IsNullOrWhiteSpace($ResultsDir) -or -not (Test-Path -LiteralPath $ResultsDir)) {
        return $items.ToArray()
    }

    $invariant = [System.Globalization.CultureInfo]::InvariantCulture
    $trxFiles = @(Get-ChildItem -LiteralPath $ResultsDir -Filter '*.trx' -Recurse -File -ErrorAction SilentlyContinue)
    foreach ($trxFile in $trxFiles) {
        try {
            $rawTrx = Get-Content -LiteralPath $trxFile.FullName -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
            if ([string]::IsNullOrWhiteSpace($rawTrx)) {
                continue
            }
            $xmlDoc = New-Object System.Xml.XmlDocument
            $xmlDoc.LoadXml($rawTrx)
            $resultNodes = $xmlDoc.GetElementsByTagName('UnitTestResult')
            foreach ($node in $resultNodes) {
                $testName = $node.GetAttribute('testName')
                if ([string]::IsNullOrWhiteSpace($testName)) {
                    continue
                }
                $durationText = $node.GetAttribute('duration')
                $outcome = $node.GetAttribute('outcome')
                if ([string]::IsNullOrWhiteSpace($outcome)) {
                    $outcome = 'Unknown'
                }

                $parsedSpan = [System.TimeSpan]::Zero
                if (-not [string]::IsNullOrWhiteSpace($durationText)) {
                    [void][System.TimeSpan]::TryParse($durationText, $invariant, [ref]$parsedSpan)
                }

                $items.Add([PSCustomObject]@{
                    TestName    = $testName.Trim()
                    DurationMs  = [math]::Round($parsedSpan.TotalMilliseconds, 2)
                    DurationSec = [math]::Round($parsedSpan.TotalSeconds, 3)
                    DurationRaw = if ([string]::IsNullOrWhiteSpace($durationText)) { '00:00:00' } else { $durationText }
                    Outcome     = $outcome
                })
            }
        }
        catch {
            Write-Host "[warn] Could not parse TRX file '$($trxFile.FullName)': $($_.Exception.Message)"
        }
    }

    return $items.ToArray()
}

function Resolve-BatchTimeoutSeconds {
    param(
        [int]$RequestedTimeoutSeconds,
        [string]$SelectedLane,
        [object]$Batch
    )

    if ($RequestedTimeoutSeconds -gt 0) {
        return $RequestedTimeoutSeconds
    }

    if ($SelectedLane -eq 'WpfUi') {
        return 90
    }

    if ($null -ne $Batch -and $Batch.IsIsolated) {
        foreach ($cls in $Batch.Classes) {
            if ($cls -like '*Wpf*') {
                return 90
            }
        }
    }

    if ($SelectedLane -eq 'Postgres' -or $SelectedLane -eq 'All') {
        return 900
    }

    return 180
}

function Build-DiscoveryFilter {
    param(
        [string]$SelectedLane,
        [string]$ExtraFilter,
        [string[]]$PureClasses,
        [string[]]$MixedMethods
    )

    $laneExpression = ''
    if ($SelectedLane -eq 'NoDocker') {
        $clauses = New-Object 'System.Collections.Generic.List[string]'
        $clauses.Add('FullyQualifiedName!~Postgres')
        foreach ($cls in $PureClasses) {
            $clauses.Add("FullyQualifiedName!~$cls.")
        }
        foreach ($method in $MixedMethods) {
            $clauses.Add("FullyQualifiedName!=$method")
        }
        $laneExpression = [string]::Join('&', $clauses)
    }
    elseif ($SelectedLane -eq 'Postgres') {
        $clauses = New-Object 'System.Collections.Generic.List[string]'
        $clauses.Add('FullyQualifiedName~Postgres')
        foreach ($cls in $PureClasses) {
            $clauses.Add("FullyQualifiedName~$cls.")
        }
        foreach ($method in $MixedMethods) {
            $clauses.Add("FullyQualifiedName=$method")
        }
        $laneExpression = [string]::Join('|', $clauses)
    }
    elseif ($SelectedLane -eq 'WpfUi') {
        $laneExpression = 'Lane=WpfUi|FullyQualifiedName~CommandCenter.Tests.WpfDialogServiceTests.'
    }
    elseif ($SelectedLane -eq 'FastUnit') {
        $clauses = New-Object 'System.Collections.Generic.List[string]'
        $clauses.Add('FullyQualifiedName!~Postgres')
        foreach ($cls in $PureClasses) {
            $clauses.Add("FullyQualifiedName!~$cls.")
        }
        foreach ($method in $MixedMethods) {
            $clauses.Add("FullyQualifiedName!=$method")
        }
        $clauses.Add('Lane!=WpfUi')
        $clauses.Add('FullyQualifiedName!~CommandCenter.Tests.WpfDialogServiceTests.')
        $clauses.Add('Lane!=Slow')
        $clauses.Add('Category!=Slow')
        $clauses.Add('FullyQualifiedName!~.Integration.')
        $laneExpression = [string]::Join('&', $clauses)
    }

    $trimmedExtra = if ($null -eq $ExtraFilter) { '' } else { $ExtraFilter.Trim() }
    if (-not [string]::IsNullOrEmpty($laneExpression) -and -not [string]::IsNullOrEmpty($trimmedExtra)) {
        return "($laneExpression)&($trimmedExtra)"
    }
    if (-not [string]::IsNullOrEmpty($laneExpression)) {
        return $laneExpression
    }
    return $trimmedExtra
}

function Invoke-DotNetListTests {
    param(
        [string]$ResolvedProject,
        [string]$BuildConfig,
        [string]$DiscoveryFilter
    )

    $argsList = New-Object 'System.Collections.Generic.List[string]'
    $argsList.Add('test')
    $argsList.Add($ResolvedProject)
    $argsList.Add('-c')
    $argsList.Add($BuildConfig)
    $argsList.Add('--no-build')
    $argsList.Add('--list-tests')
    if (-not [string]::IsNullOrWhiteSpace($DiscoveryFilter)) {
        $argsList.Add('--filter')
        $argsList.Add($DiscoveryFilter)
    }

    $result = Invoke-ProcessTreeWithTimeout `
        -FilePath 'dotnet' `
        -ArgumentList $argsList.ToArray() `
        -TimeoutSeconds 120 `
        -StreamLive $false

    $combined = New-Object 'System.Collections.Generic.List[string]'
    if (-not [string]::IsNullOrEmpty($result.Stdout)) {
        foreach ($line in ($result.Stdout -split "\r?\n")) {
            $combined.Add($line)
        }
    }

    if ($result.TimedOut) {
        throw "dotnet test --list-tests timed out after 120s."
    }

    if ($result.ExitCode -ne 0) {
        foreach ($line in $combined) {
            Write-Host $line
        }
        if (-not [string]::IsNullOrEmpty($result.Stderr)) {
            [Console]::Error.WriteLine($result.Stderr)
        }
        throw "dotnet test --list-tests failed with exit code $($result.ExitCode)."
    }

    return $combined.ToArray()
}

function Parse-DiscoveredTests {
    param([string[]]$OutputLines)

    $tests = New-Object 'System.Collections.Generic.List[string]'
    $inSection = $false

    # Locale-tolerant header markers (English and Spanish VSTest, resilient to console encoding).
    $knownMarkerPattern = '^\s*(The following Tests are available:|Las siguientes pruebas est.+disponibles:)\s*$'

    foreach ($line in $OutputLines) {
        if ($line -match $knownMarkerPattern) {
            $inSection = $true
            continue
        }

        if ($inSection) {
            if ([string]::IsNullOrWhiteSpace($line)) {
                continue
            }
            if ($line -match '^\s{4,}(\S.*)$') {
                $tests.Add($Matches[1].Trim())
            }
            else {
                $inSection = $false
            }
        }
    }

    if ($tests.Count -gt 0) {
        return $tests.ToArray()
    }

    # Generic fallback for any other VSTest locale: indented FQN lines after a header ending in ':'.
    $afterColonHeader = $false
    $fqnIndentedPattern = '^\s{4,}([A-Za-z_][A-Za-z0-9_+`]*\.[A-Za-z0-9_.+`]+(\(.*\))?)\s*$'
    foreach ($line in $OutputLines) {
        if ($line -match '^\s*[^:\s][^:]*:\s*$') {
            $afterColonHeader = $true
            continue
        }

        if ($afterColonHeader) {
            if ([string]::IsNullOrWhiteSpace($line)) {
                continue
            }
            if ($line -match $fqnIndentedPattern) {
                $tests.Add($Matches[1].Trim())
            }
            else {
                $afterColonHeader = $false
            }
        }
    }

    return $tests.ToArray()
}

function Build-BatchFilter {
    param(
        [object[]]$Units,
        [string]$SelectedLane,
        [string]$ExtraFilter,
        [hashtable]$MixedMethodsByClass,
        [string[]]$PureClasses = @(),
        [string[]]$MixedMethods = @()
    )

    $clauses = New-Object 'System.Collections.Generic.List[string]'
    $seenClauses = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
    $classLevelClasses = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)

    foreach ($unit in $Units) {
        if ($seenClauses.Add($unit.Clause)) {
            $clauses.Add($unit.Clause)
        }
        if ($unit.IsClassClause) {
            [void]$classLevelClasses.Add($unit.ClassName)
        }
    }

    $orExpr = [string]::Join('|', $clauses)
    $andGuards = New-Object 'System.Collections.Generic.List[string]'

    if ($SelectedLane -eq 'NoDocker') {
        $andGuards.Add('FullyQualifiedName!~Postgres')

        $sortedClasses = New-Object 'System.Collections.Generic.List[string]'
        foreach ($cls in $classLevelClasses) {
            $sortedClasses.Add($cls)
        }
        $sortedClasses.Sort([System.StringComparer]::Ordinal)

        foreach ($cls in $sortedClasses) {
            if ($MixedMethodsByClass.ContainsKey($cls)) {
                foreach ($excludedMethod in $MixedMethodsByClass[$cls]) {
                    $andGuards.Add("FullyQualifiedName!=$excludedMethod")
                }
            }
        }
    }
    elseif ($SelectedLane -eq 'WpfUi') {
        $andGuards.Add('(Lane=WpfUi|FullyQualifiedName~CommandCenter.Tests.WpfDialogServiceTests.)')
    }
    elseif ($SelectedLane -eq 'FastUnit') {
        $andGuards.Add('FullyQualifiedName!~Postgres')
        foreach ($cls in $PureClasses) {
            $andGuards.Add("FullyQualifiedName!~$cls.")
        }
        foreach ($method in $MixedMethods) {
            $andGuards.Add("FullyQualifiedName!=$method")
        }
        $andGuards.Add('Lane!=WpfUi')
        $andGuards.Add('FullyQualifiedName!~CommandCenter.Tests.WpfDialogServiceTests.')
        $andGuards.Add('Lane!=Slow')
        $andGuards.Add('Category!=Slow')
        $andGuards.Add('FullyQualifiedName!~.Integration.')
    }

    $trimmedExtra = if ($null -eq $ExtraFilter) { '' } else { $ExtraFilter.Trim() }
    if (-not [string]::IsNullOrEmpty($trimmedExtra)) {
        $andGuards.Add("($trimmedExtra)")
    }

    if ($andGuards.Count -eq 0) {
        return $orExpr
    }

    $andExpr = [string]::Join('&', $andGuards)
    return "($orExpr)&$andExpr"
}

function New-BatchRecord {
    param(
        [int]$Index,
        [object[]]$Units,
        [bool]$IsIsolated,
        [string]$SelectedLane,
        [string]$ExtraFilter,
        [hashtable]$MixedMethodsByClass,
        [string[]]$PureClasses = @(),
        [string[]]$MixedMethods = @()
    )

    $classes = New-Object 'System.Collections.Generic.List[string]'
    $seenClasses = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
    $testTotal = 0

    foreach ($u in $Units) {
        $testTotal += $u.TestCount
        if ($seenClasses.Add($u.ClassName)) {
            $classes.Add($u.ClassName)
        }
    }

    $filterText = Build-BatchFilter `
        -Units $Units `
        -SelectedLane $SelectedLane `
        -ExtraFilter $ExtraFilter `
        -MixedMethodsByClass $MixedMethodsByClass `
        -PureClasses $PureClasses `
        -MixedMethods $MixedMethods

    return [PSCustomObject]@{
        Index      = $Index
        Classes    = $classes.ToArray()
        ClassCount = $classes.Count
        TestCount  = $testTotal
        Filter     = $filterText
        IsIsolated = $IsIsolated
    }
}

# --- Main ---

$overallWatch = [System.Diagnostics.Stopwatch]::StartNew()
$repoRoot = Split-Path -Parent $PSScriptRoot
$resolvedProject = Resolve-ProjectPath -InputPath $Project
$resolvedCoverageSettings = $null
$resolvedCoverageDir = $null

if ($CollectCoverage) {
    $resolvedCoverageSettings = Resolve-ProjectPath -InputPath $CoverageSettings -Label "Coverage settings file" -RequireFile
    if ([string]::IsNullOrWhiteSpace($CoverageOutputDir)) {
        $resolvedCoverageDir = [System.IO.Path]::GetFullPath((Join-Path $repoRoot "CommandCenter.Tests/TestResults/batched-coverage"))
    }
    else {
        $resolvedCoverageDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($CoverageOutputDir.Trim())
    }
}

$isolatedSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
if ($null -ne $IsolatedClasses) {
    foreach ($cls in $IsolatedClasses) {
        if (-not [string]::IsNullOrWhiteSpace($cls)) {
            [void]$isolatedSet.Add($cls.Trim().TrimEnd('.'))
        }
    }
}

$pgPureSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
foreach ($cls in $PostgresPureClasses) {
    [void]$pgPureSet.Add($cls)
}

$mixedMethodsByClass = @{}
foreach ($methodFqn in ($PostgresMixedMethods | Sort-Object)) {
    $dotIdx = $methodFqn.LastIndexOf('.')
    if ($dotIdx -le 0) {
        throw "Invalid Postgres mixed method entry '$methodFqn'."
    }
    $cls = $methodFqn.Substring(0, $dotIdx)
    if (-not $mixedMethodsByClass.ContainsKey($cls)) {
        $mixedMethodsByClass[$cls] = New-Object 'System.Collections.Generic.List[string]'
    }
    $mixedMethodsByClass[$cls].Add($methodFqn)
}

if (-not $NoBuild) {
    Write-Host "[build] dotnet build `"$resolvedProject`" -c $Configuration -m:1"
    & dotnet build $resolvedProject -c $Configuration -m:1
    if ($LASTEXITCODE -ne 0) {
        Exit-WithFailure -Message "Build failed with exit code $LASTEXITCODE." -ExitCode $LASTEXITCODE
    }
}

$discoveryFilter = Build-DiscoveryFilter `
    -SelectedLane $Lane `
    -ExtraFilter $Filter `
    -PureClasses $PostgresPureClasses `
    -MixedMethods $PostgresMixedMethods

Write-Host "[discover] Lane=$Lane | Project=$resolvedProject | Configuration=$Configuration"
if (-not [string]::IsNullOrWhiteSpace($discoveryFilter)) {
    Write-Host "[discover] Filter ($($discoveryFilter.Length) chars): $discoveryFilter"
}

$listOutput = @(Invoke-DotNetListTests `
    -ResolvedProject $resolvedProject `
    -BuildConfig $Configuration `
    -DiscoveryFilter $discoveryFilter)

$discoveredTests = @(Parse-DiscoveredTests -OutputLines $listOutput)
if ($discoveredTests.Count -eq 0) {
    Exit-WithFailure -Message "0 tests discovered for Lane='$Lane' and Filter='$Filter'. Aborting." -ExitCode 1
}

# Normalize [Theory] parameters and group counts by FullClassName and FullMethodName.
$classMap = @{}
foreach ($displayName in $discoveredTests) {
    $parenIndex = $displayName.IndexOf('(')
    $methodFqn = if ($parenIndex -ge 0) { $displayName.Substring(0, $parenIndex) } else { $displayName }
    $lastDot = $methodFqn.LastIndexOf('.')
    if ($lastDot -le 0) {
        throw "Cannot parse class name from discovered test '$displayName'."
    }
    $classFqn = $methodFqn.Substring(0, $lastDot)

    if (-not $classMap.ContainsKey($classFqn)) {
        $classMap[$classFqn] = [PSCustomObject]@{
            ClassName = $classFqn
            TestCount = 0
            Methods   = @{}
        }
    }

    $entry = $classMap[$classFqn]
    $entry.TestCount++
    if (-not $entry.Methods.ContainsKey($methodFqn)) {
        $entry.Methods[$methodFqn] = 0
    }
    $entry.Methods[$methodFqn] = [int]$entry.Methods[$methodFqn] + 1
}

$sortedClassNames = New-Object 'System.Collections.Generic.List[string]'
foreach ($k in $classMap.Keys) {
    $sortedClassNames.Add([string]$k)
}
$sortedClassNames.Sort([System.StringComparer]::Ordinal)

# Convert classes into schedulable units (class-level by default; method-level when splitting).
$batches = New-Object 'System.Collections.Generic.List[object]'
$openUnits = New-Object 'System.Collections.Generic.List[object]'
$openTestCount = 0
# Lane All keeps PostgreSQL units in their own accumulator so they never mix with the generic stream.
$openPgUnits = New-Object 'System.Collections.Generic.List[object]'
$openPgTestCount = 0

foreach ($classFqn in $sortedClassNames) {
    $classEntry = $classMap[$classFqn]
    $isIsolated = $isolatedSet.Contains($classFqn)
    # Conservative PostgreSQL classification: mixed classes are treated as Postgres so their
    # Postgres methods never leak into the generic All-lane accumulator.
    $isPostgresClass = ($classFqn -like '*Postgres*') -or $pgPureSet.Contains($classFqn) -or $mixedMethodsByClass.ContainsKey($classFqn)

    $useClassClause = $classEntry.TestCount -le $MaxBatchSize
    if ($useClassClause -and $Lane -eq 'Postgres') {
        $useClassClause = ($classFqn -like '*Postgres*') -or $pgPureSet.Contains($classFqn)
    }
    if ($useClassClause -and $Lane -eq 'All' -and $isPostgresClass -and $classEntry.TestCount -gt $PostgresBatchCap) {
        $useClassClause = $false
    }

    $classUnits = New-Object 'System.Collections.Generic.List[object]'
    if ($useClassClause) {
        $singleClassUnit = [PSCustomObject]@{
            ClassName     = $classFqn
            Clause        = "FullyQualifiedName~$classFqn."
            TestCount     = $classEntry.TestCount
            IsClassClause = $true
            IsPostgres    = $isPostgresClass
        }
        $singleFilter = Build-BatchFilter `
            -Units @($singleClassUnit) `
            -SelectedLane $Lane `
            -ExtraFilter $Filter `
            -MixedMethodsByClass $mixedMethodsByClass `
            -PureClasses $PostgresPureClasses `
            -MixedMethods $PostgresMixedMethods

        if ($singleFilter.Length -le $MaxFilterLength) {
            $classUnits.Add($singleClassUnit)
        }
        else {
            $useClassClause = $false
        }
    }

    if (-not $useClassClause) {
        $sortedMethods = New-Object 'System.Collections.Generic.List[string]'
        foreach ($m in $classEntry.Methods.Keys) {
            $sortedMethods.Add([string]$m)
        }
        $sortedMethods.Sort([System.StringComparer]::Ordinal)

        foreach ($m in $sortedMethods) {
            $mCount = [int]$classEntry.Methods[$m]
            if ($mCount -gt $MaxBatchSize) {
                throw "Indivisible method '$m' has $mCount discovered test cases, exceeding MaxBatchSize=$MaxBatchSize."
            }

            $methodUnit = [PSCustomObject]@{
                ClassName     = $classFqn
                Clause        = "FullyQualifiedName=$m"
                TestCount     = $mCount
                IsClassClause = $false
                IsPostgres    = $isPostgresClass -or ($PostgresMixedMethods -contains $m)
            }
            $singleMethodFilter = Build-BatchFilter `
                -Units @($methodUnit) `
                -SelectedLane $Lane `
                -ExtraFilter $Filter `
                -MixedMethodsByClass $mixedMethodsByClass `
                -PureClasses $PostgresPureClasses `
                -MixedMethods $PostgresMixedMethods

            if ($singleMethodFilter.Length -gt $MaxFilterLength) {
                throw "Single method filter for '$m' exceeds $MaxFilterLength chars ($($singleMethodFilter.Length))."
            }

            $classUnits.Add($methodUnit)
        }
    }

    if ($isIsolated) {
        if ($openUnits.Count -gt 0) {
            $batches.Add((New-BatchRecord `
                -Index ($batches.Count + 1) `
                -Units $openUnits.ToArray() `
                -IsIsolated $false `
                -SelectedLane $Lane `
                -ExtraFilter $Filter `
                -MixedMethodsByClass $mixedMethodsByClass `
                -PureClasses $PostgresPureClasses `
                -MixedMethods $PostgresMixedMethods))
            $openUnits.Clear()
            $openTestCount = 0
        }
        if ($openPgUnits.Count -gt 0) {
            $batches.Add((New-BatchRecord `
                -Index ($batches.Count + 1) `
                -Units $openPgUnits.ToArray() `
                -IsIsolated $false `
                -SelectedLane $Lane `
                -ExtraFilter $Filter `
                -MixedMethodsByClass $mixedMethodsByClass `
                -PureClasses $PostgresPureClasses `
                -MixedMethods $PostgresMixedMethods))
            $openPgUnits.Clear()
            $openPgTestCount = 0
        }

        $isoUnits = New-Object 'System.Collections.Generic.List[object]'
        $isoCount = 0
        foreach ($unit in $classUnits) {
            if ($isoUnits.Count -gt 0) {
                $candidateList = @($isoUnits.ToArray()) + @($unit)
                $candidateFilter = Build-BatchFilter `
                    -Units $candidateList `
                    -SelectedLane $Lane `
                    -ExtraFilter $Filter `
                    -MixedMethodsByClass $mixedMethodsByClass `
                    -PureClasses $PostgresPureClasses `
                    -MixedMethods $PostgresMixedMethods

                if (($isoCount + $unit.TestCount -le $MaxBatchSize) -and ($candidateFilter.Length -le $MaxFilterLength)) {
                    $isoUnits.Add($unit)
                    $isoCount += $unit.TestCount
                }
                else {
                    $batches.Add((New-BatchRecord `
                        -Index ($batches.Count + 1) `
                        -Units $isoUnits.ToArray() `
                        -IsIsolated $true `
                        -SelectedLane $Lane `
                        -ExtraFilter $Filter `
                        -MixedMethodsByClass $mixedMethodsByClass `
                        -PureClasses $PostgresPureClasses `
                        -MixedMethods $PostgresMixedMethods))
                    $isoUnits.Clear()
                    $isoUnits.Add($unit)
                    $isoCount = $unit.TestCount
                }
            }
            else {
                $isoUnits.Add($unit)
                $isoCount = $unit.TestCount
            }
        }

        if ($isoUnits.Count -gt 0) {
            $batches.Add((New-BatchRecord `
                -Index ($batches.Count + 1) `
                -Units $isoUnits.ToArray() `
                -IsIsolated $true `
                -SelectedLane $Lane `
                -ExtraFilter $Filter `
                -MixedMethodsByClass $mixedMethodsByClass `
                -PureClasses $PostgresPureClasses `
                -MixedMethods $PostgresMixedMethods))
        }
        continue
    }

    foreach ($unit in $classUnits) {
        # Lane All sends PostgreSQL units to the dedicated capped accumulator; every other lane
        # keeps the original single-stream behavior.
        $unitIsPostgres = ($Lane -eq 'All') -and $unit.IsPostgres
        if ($unitIsPostgres) {
            $activeUnits = $openPgUnits
            $activeCount = $openPgTestCount
            $activeCap = [Math]::Min($PostgresBatchCap, $MaxBatchSize)
        }
        else {
            $activeUnits = $openUnits
            $activeCount = $openTestCount
            $activeCap = $MaxBatchSize
        }

        if ($activeUnits.Count -gt 0) {
            $candidateList = @($activeUnits.ToArray()) + @($unit)
            $candidateFilter = Build-BatchFilter `
                -Units $candidateList `
                -SelectedLane $Lane `
                -ExtraFilter $Filter `
                -MixedMethodsByClass $mixedMethodsByClass `
                -PureClasses $PostgresPureClasses `
                -MixedMethods $PostgresMixedMethods

            if (($activeCount + $unit.TestCount -le $activeCap) -and ($candidateFilter.Length -le $MaxFilterLength)) {
                $activeUnits.Add($unit)
                $activeCount += $unit.TestCount
            }
            else {
                $batches.Add((New-BatchRecord `
                    -Index ($batches.Count + 1) `
                    -Units $activeUnits.ToArray() `
                    -IsIsolated $false `
                    -SelectedLane $Lane `
                    -ExtraFilter $Filter `
                    -MixedMethodsByClass $mixedMethodsByClass `
                    -PureClasses $PostgresPureClasses `
                    -MixedMethods $PostgresMixedMethods))
                $activeUnits.Clear()
                $activeUnits.Add($unit)
                $activeCount = $unit.TestCount
            }
        }
        else {
            $activeUnits.Add($unit)
            $activeCount = $unit.TestCount
        }

        if ($unitIsPostgres) {
            $openPgTestCount = $activeCount
        }
        else {
            $openTestCount = $activeCount
        }
    }
}

if ($openUnits.Count -gt 0) {
    $batches.Add((New-BatchRecord `
        -Index ($batches.Count + 1) `
        -Units $openUnits.ToArray() `
        -IsIsolated $false `
        -SelectedLane $Lane `
        -ExtraFilter $Filter `
        -MixedMethodsByClass $mixedMethodsByClass `
        -PureClasses $PostgresPureClasses `
        -MixedMethods $PostgresMixedMethods))
}

if ($openPgUnits.Count -gt 0) {
    $batches.Add((New-BatchRecord `
        -Index ($batches.Count + 1) `
        -Units $openPgUnits.ToArray() `
        -IsIsolated $false `
        -SelectedLane $Lane `
        -ExtraFilter $Filter `
        -MixedMethodsByClass $mixedMethodsByClass `
        -PureClasses $PostgresPureClasses `
        -MixedMethods $PostgresMixedMethods))
}

# Programmatic invariant verification before executing any test process.
$plannedTestSum = 0
foreach ($batch in $batches) {
    if ($batch.TestCount -le 0 -or $batch.TestCount -gt $MaxBatchSize) {
        throw "Batch invariant failed at batch $($batch.Index): TestCount=$($batch.TestCount), MaxBatchSize=$MaxBatchSize."
    }
    if ([string]::IsNullOrWhiteSpace($batch.Filter) -or $batch.Filter.Length -gt $MaxFilterLength) {
        throw "Batch invariant failed at batch $($batch.Index): filter length=$($batch.Filter.Length) exceeds $MaxFilterLength."
    }
    if ($batch.IsIsolated -and $batch.ClassCount -ne 1) {
        throw "Isolation invariant failed at batch $($batch.Index): expected 1 class, got $($batch.ClassCount)."
    }
    $plannedTestSum += $batch.TestCount
}

if ($plannedTestSum -ne $discoveredTests.Count) {
    throw "Accounting invariant failed: planned tests ($plannedTestSum) != discovered tests ($($discoveredTests.Count))."
}

$totalBatches = $batches.Count
Write-Host ""
Write-Host "[plan] Discovered $($discoveredTests.Count) tests across $($sortedClassNames.Count) classes -> $totalBatches batches (MaxBatchSize=$MaxBatchSize, MaxFilterLen=$MaxFilterLength)"
foreach ($batch in $batches) {
    $isoTag = if ($batch.IsIsolated) { " [ISOLATED: $($batch.Classes[0])]" } else { "" }
    Write-Host "[Lote $($batch.Index)/$totalBatches] $($batch.ClassCount) clases, $($batch.TestCount) pruebas, filterLen=$($batch.Filter.Length)$isoTag"
}

if ($ResumeFromBatch -gt $totalBatches) {
    Exit-WithFailure -Message "ResumeFromBatch ($ResumeFromBatch) is out of range (valid: 1..$totalBatches)." -ExitCode 1
}

if ($CollectCoverage) {
    if ($ResumeFromBatch -eq 1 -and (Test-Path -LiteralPath $resolvedCoverageDir)) {
        Remove-Item -LiteralPath $resolvedCoverageDir -Recurse -Force
    }
    [void][System.IO.Directory]::CreateDirectory($resolvedCoverageDir)
    Write-Host "[coverage] Collecting Cobertura XML into '$resolvedCoverageDir' (settings: '$resolvedCoverageSettings')"
}

Write-Host ""
$passedBatches = 0
$executedBatches = 0
$collectedCoverageReports = 0
$failedBatches = New-Object 'System.Collections.Generic.List[object]'
$slowestRecords = New-Object 'System.Collections.Generic.List[object]'
$invariantCulture = [System.Globalization.CultureInfo]::InvariantCulture

$prevOcrNative = $env:TEST_OCR_NATIVE
$ocrEnvModified = $false
try {
    if ($IncludeNativeOcr) {
        $env:TEST_OCR_NATIVE = "1"
        $ocrEnvModified = $true
        Write-Host "[ocr] Native OCR smoke tests enabled (TEST_OCR_NATIVE=1)"
    }

    for ($idx = $ResumeFromBatch - 1; $idx -lt $totalBatches; $idx++) {
        $batch = $batches[$idx]
        $executedBatches++
        $isoLabel = if ($batch.IsIsolated) { " [ISOLATED]" } else { "" }
        $effectiveTimeoutSec = Resolve-BatchTimeoutSeconds `
            -RequestedTimeoutSeconds $BatchTimeoutSeconds `
            -SelectedLane $Lane `
            -Batch $batch

        # Skip coverage on WpfDialogServiceTests to avoid Application.Current hang/contamination across batches.
        $skipCoverageForBatch = $CollectCoverage.IsPresent -and (@($batch.Classes) -contains 'CommandCenter.Tests.WpfDialogServiceTests')
        $collectForBatch = $CollectCoverage.IsPresent -and (-not $skipCoverageForBatch)
        if ($skipCoverageForBatch) {
            Write-Host "[coverage] [Lote $($batch.Index)/$totalBatches] Skipping coverage collection for CommandCenter.Tests.WpfDialogServiceTests."
        }

        Write-Host "=== [Lote $($batch.Index)/$totalBatches] $($batch.ClassCount) clases, $($batch.TestCount) pruebas, filterLen=$($batch.Filter.Length), timeout=${effectiveTimeoutSec}s, blameHang=${TestHangSeconds}s$isoLabel ==="
        $batchWatch = [System.Diagnostics.Stopwatch]::StartNew()

        $batchTempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("cc-pos-batch-$pid-" + [guid]::NewGuid().ToString('N'))
        [void][System.IO.Directory]::CreateDirectory($batchTempDir)

        $batchExit = 1
        $batchTimedOut = $false
        $hangingTests = @()

        try {
            $dotnetArgs = New-Object 'System.Collections.Generic.List[string]'
            $dotnetArgs.Add('test')
            $dotnetArgs.Add($resolvedProject)
            $dotnetArgs.Add('-c')
            $dotnetArgs.Add($Configuration)
            $dotnetArgs.Add('--no-build')
            $dotnetArgs.Add('--verbosity')
            $dotnetArgs.Add('minimal')
            $dotnetArgs.Add('-m:1')
            $dotnetArgs.Add('--filter')
            $dotnetArgs.Add($batch.Filter)
            $dotnetArgs.Add('--blame-hang')
            $dotnetArgs.Add('--blame-hang-timeout')
            $dotnetArgs.Add("${TestHangSeconds}s")
            $dotnetArgs.Add('--blame-hang-dump-type')
            $dotnetArgs.Add('none')
            $dotnetArgs.Add('--results-directory')
            $dotnetArgs.Add($batchTempDir)
            if ($collectForBatch) {
                $dotnetArgs.Add('--collect')
                $dotnetArgs.Add('XPlat Code Coverage')
                $dotnetArgs.Add('--settings')
                $dotnetArgs.Add($resolvedCoverageSettings)
            }
            if ($ReportSlowest -gt 0) {
                $dotnetArgs.Add('--logger')
                $dotnetArgs.Add("trx;LogFileName=batch-$($batch.Index).trx")
            }

            $procResult = Invoke-ProcessTreeWithTimeout `
                -FilePath 'dotnet' `
                -ArgumentList $dotnetArgs.ToArray() `
                -TimeoutSeconds $effectiveTimeoutSec `
                -StreamLive $true

            $batchExit = $procResult.ExitCode
            $batchTimedOut = $procResult.TimedOut

            if ($batchTimedOut) {
                $hangingTests = @(Get-HangingTestsFromSequenceXml -ResultsDir $batchTempDir)
                if ($hangingTests.Count -gt 0) {
                    [Console]::Error.WriteLine("[TIMEOUT ${effectiveTimeoutSec}s] [Lote $($batch.Index)/$totalBatches] Last executed / hanging test(s): $($hangingTests -join ', ')")
                }
                else {
                    [Console]::Error.WriteLine("[TIMEOUT ${effectiveTimeoutSec}s] [Lote $($batch.Index)/$totalBatches] Process tree terminated; no Sequence_*.xml found in '$batchTempDir'.")
                }
            }

            if ($ReportSlowest -gt 0) {
                $trxEntries = @(Get-TrxSlowestResults -ResultsDir $batchTempDir)
                foreach ($entry in $trxEntries) {
                    $slowestRecords.Add($entry)
                }
            }

            if ($collectForBatch) {
                $covFiles = @(Get-ChildItem -LiteralPath $batchTempDir -Filter 'coverage.cobertura.xml' -Recurse -File -ErrorAction SilentlyContinue | Sort-Object -Property FullName)
                if ($covFiles.Count -eq 0) {
                    Write-Host "[warn] [Lote $($batch.Index)/$totalBatches] No coverage.cobertura.xml produced in '$batchTempDir'."
                }
                else {
                    for ($cIdx = 0; $cIdx -lt $covFiles.Count; $cIdx++) {
                        $batchCovSubdir = if ($covFiles.Count -eq 1) { "batch-$($batch.Index)" } else { "batch-$($batch.Index)-$($cIdx + 1)" }
                        $destCovDir = Join-Path $resolvedCoverageDir $batchCovSubdir
                        [void][System.IO.Directory]::CreateDirectory($destCovDir)
                        $destCovFile = Join-Path $destCovDir 'coverage.cobertura.xml'
                        Copy-Item -LiteralPath $covFiles[$cIdx].FullName -Destination $destCovFile -Force
                        $collectedCoverageReports++
                    }
                }
            }
        }
        finally {
            if (Test-Path -LiteralPath $batchTempDir) {
                Remove-Item -LiteralPath $batchTempDir -Recurse -Force -ErrorAction SilentlyContinue
            }
        }

        $batchWatch.Stop()
        $durationText = $batchWatch.Elapsed.TotalSeconds.ToString('F2', $invariantCulture)

        if (-not $batchTimedOut -and $batchExit -eq 0) {
            $passedBatches++
            Write-Host "[Lote $($batch.Index)/$totalBatches] PASS (${durationText}s)"
        }
        else {
            $statusTag = if ($batchTimedOut) { "[TIMEOUT ${effectiveTimeoutSec}s]" } else { "FAIL" }
            Write-Host "[Lote $($batch.Index)/$totalBatches] $statusTag (exit=$batchExit, ${durationText}s)"
            $failedBatches.Add([PSCustomObject]@{
                Index        = $batch.Index
                ExitCode     = $batchExit
                TimedOut     = $batchTimedOut
                TimeoutSec   = $effectiveTimeoutSec
                HangingTests = $hangingTests
                Duration     = $durationText
                TestCount    = $batch.TestCount
                Classes      = $batch.Classes
            })

            if ($FailFast) {
                Write-Host "[fail-fast] Stopping after failed batch $($batch.Index). Resume with: -ResumeFromBatch $($batch.Index)"
                break
            }
        }
    }
}
finally {
    if ($ocrEnvModified) {
        if ($null -ne $prevOcrNative) {
            $env:TEST_OCR_NATIVE = $prevOcrNative
        }
        else {
            Remove-Item Env:TEST_OCR_NATIVE -ErrorAction SilentlyContinue
        }
    }
}

$overallWatch.Stop()
$totalSeconds = $overallWatch.Elapsed.TotalSeconds.ToString('F2', $invariantCulture)

Write-Host ""
Write-Host "================================================================="
Write-Host "BATCHED TEST SUMMARY (Lane=$Lane, Configuration=$Configuration)"
Write-Host "  Total tests discovered : $($discoveredTests.Count)"
Write-Host "  Batches planned        : $totalBatches"
Write-Host "  Batches executed       : $executedBatches (from batch $ResumeFromBatch)"
Write-Host "  Batches passed         : $passedBatches"
Write-Host "  Batches failed         : $($failedBatches.Count)"
Write-Host "  Total elapsed          : ${totalSeconds}s"
if ($CollectCoverage) {
    Write-Host "  Coverage reports       : $collectedCoverageReports ($resolvedCoverageDir)"
}

if ($ReportSlowest -gt 0) {
    Write-Host ""
    Write-Host "  Top $ReportSlowest Slowest Tests:"
    if ($slowestRecords.Count -eq 0) {
        Write-Host "    (No UnitTestResult records found in TRX logs)"
    }
    else {
        $topSlowest = @($slowestRecords | Sort-Object -Property DurationMs -Descending | Select-Object -First $ReportSlowest)
        $rank = 0
        foreach ($slow in $topSlowest) {
            $rank++
            $secText = $slow.DurationSec.ToString('F3', $invariantCulture)
            Write-Host ("    {0,2}. {1,8}s | {2,-11} | {3}" -f $rank, $secText, $slow.Outcome, $slow.TestName)
        }
    }
}

if ($failedBatches.Count -gt 0) {
    Write-Host "  Failed batch details:"
    foreach ($fb in $failedBatches) {
        $timeoutNote = if ($fb.TimedOut) { " [TIMEOUT $($fb.TimeoutSec)s]" } else { "" }
        Write-Host "    - [Lote $($fb.Index)/$totalBatches]$timeoutNote exit=$($fb.ExitCode), pruebas=$($fb.TestCount), tiempo=$($fb.Duration)s"
        if ($fb.HangingTests.Count -gt 0) {
            Write-Host "      Hanging tests: $($fb.HangingTests -join ', ')"
        }
        Write-Host "      Clases: $($fb.Classes -join ', ')"
    }
    Write-Host "  Resume command hint: -ResumeFromBatch $($failedBatches[0].Index)"
    Write-Host "================================================================="
    exit 1
}

Write-Host "================================================================="
exit 0
