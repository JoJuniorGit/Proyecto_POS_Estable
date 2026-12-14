<#
.SYNOPSIS
    Fast, anti-hang inner-loop runner for focused .NET test filters.

.DESCRIPTION
    Compiles only the target test project (using normal MSBuild parallelism unless -NoBuild is set),
    runs `dotnet test --no-build` with `--blame-hang` inside an external process-tree watchdog
    with hard timeout, inspects `Sequence_*.xml` on timeout, fails explicitly if 0 tests match,
    and always cleans its temporary results directory.

    Compatible with Windows PowerShell 5.1 and PowerShell 7+ (`pwsh`).

.EXAMPLE
    pwsh scripts/Run-FocusedTests.ps1 -Filter "FullyQualifiedName~PricingCalculatorTests"
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Run-FocusedTests.ps1 -Filter "FullyQualifiedName~SaleTests" -NoBuild
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidateNotNullOrEmpty()][string]$Filter,
    [string]$Project = "CommandCenter.Tests/CommandCenter.Tests.csproj",
    [ValidateSet("Debug", "Release")][string]$Configuration = "Debug",
    [switch]$NoBuild,
    [ValidateRange(5, 300)][int]$TestHangSeconds = 20,
    [ValidateRange(10, 1800)][int]$HardTimeoutSeconds = 90,
    [switch]$IncludeNativeOcr
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Test-IsWindowsPlatform {
    return ([System.Environment]::OSVersion.Platform -eq [System.PlatformID]::Win32NT) -or ($env:OS -eq 'Windows_NT')
}

function Resolve-ProjectPath {
    param([string]$InputPath)

    if ([string]::IsNullOrWhiteSpace($InputPath)) {
        throw "Project path cannot be empty."
    }

    if (Test-Path -LiteralPath $InputPath) {
        return (Resolve-Path -LiteralPath $InputPath).Path
    }

    $repoRoot = Split-Path -Parent $PSScriptRoot
    $candidate = Join-Path $repoRoot $InputPath
    if (Test-Path -LiteralPath $candidate) {
        return (Resolve-Path -LiteralPath $candidate).Path
    }

    throw "Test project not found at '$InputPath' or '$candidate'."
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

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    $collector = New-Object CcProcessStreamCollector ($StreamLive)
    $collector.Attach($proc)

    $timedOut = $false
    $exitCode = 1

    try {
        if (-not $proc.Start()) {
            throw "Failed to start process '$FilePath'."
        }
        $proc.BeginOutputReadLine()
        $proc.BeginErrorReadLine()

        $exited = $proc.WaitForExit($TimeoutSeconds * 1000)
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
            ExitCode = $exitCode
            TimedOut = $timedOut
            Stdout   = $collector.GetStdout()
            Stderr   = $collector.GetStderr()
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
                        if ($node.GetAttribute('Completed') -ieq 'False') {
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

function Get-TrxExecutedCount {
    param([string]$ResultsDir)

    $trxFiles = @(Get-ChildItem -LiteralPath $ResultsDir -Filter '*.trx' -Recurse -File -ErrorAction SilentlyContinue)
    if ($trxFiles.Count -eq 0) {
        return $null
    }

    $executedSum = 0
    $sawCounters = $false
    foreach ($trxFile in $trxFiles) {
        try {
            $rawTrx = Get-Content -LiteralPath $trxFile.FullName -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
            if ([string]::IsNullOrWhiteSpace($rawTrx)) {
                continue
            }
            $xmlDoc = New-Object System.Xml.XmlDocument
            $xmlDoc.LoadXml($rawTrx)
            $counterNodes = $xmlDoc.GetElementsByTagName('Counters')
            foreach ($node in $counterNodes) {
                $execAttr = $node.GetAttribute('executed')
                $parsed = 0
                if ([int]::TryParse($execAttr, [ref]$parsed)) {
                    $executedSum += $parsed
                    $sawCounters = $true
                }
            }
        }
        catch {
            # Ignore malformed TRX and fall back to console output inspection.
        }
    }

    if (-not $sawCounters) {
        return $null
    }
    return $executedSum
}

# --- Main ---

$resolvedProject = Resolve-ProjectPath -InputPath $Project
$trimmedFilter = $Filter.Trim()
if ([string]::IsNullOrWhiteSpace($trimmedFilter)) {
    [Console]::Error.WriteLine("[error] -Filter cannot be whitespace.")
    exit 1
}

if (-not $NoBuild) {
    Write-Host "[focused-build] dotnet build `"$resolvedProject`" -c $Configuration"
    & dotnet build $resolvedProject -c $Configuration
    if ($LASTEXITCODE -ne 0) {
        [Console]::Error.WriteLine("[error] Build failed with exit code $LASTEXITCODE.")
        exit $LASTEXITCODE
    }
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("cc-pos-focused-$pid-" + [guid]::NewGuid().ToString('N'))
[void][System.IO.Directory]::CreateDirectory($tempDir)

$watch = [System.Diagnostics.Stopwatch]::StartNew()
$invariant = [System.Globalization.CultureInfo]::InvariantCulture
$prevOcrNative = $env:TEST_OCR_NATIVE
$ocrEnvModified = $false

try {
    if ($IncludeNativeOcr) {
        $env:TEST_OCR_NATIVE = "1"
        $ocrEnvModified = $true
        Write-Host "[ocr] Native OCR smoke tests enabled (TEST_OCR_NATIVE=1)"
    }

    Write-Host "[focused-test] Project=$resolvedProject | Config=$Configuration | Filter=$trimmedFilter | TestHang=${TestHangSeconds}s | HardTimeout=${HardTimeoutSeconds}s"

    $dotnetArgs = @(
        'test',
        $resolvedProject,
        '-c',
        $Configuration,
        '--no-build',
        '--filter',
        $trimmedFilter,
        '--blame-hang',
        '--blame-hang-timeout',
        "${TestHangSeconds}s",
        '--blame-hang-dump-type',
        'none',
        '--results-directory',
        $tempDir,
        '--logger',
        'trx;LogFileName=focused.trx'
    )

    $procResult = Invoke-ProcessTreeWithTimeout `
        -FilePath 'dotnet' `
        -ArgumentList $dotnetArgs `
        -TimeoutSeconds $HardTimeoutSeconds `
        -StreamLive $true

    $watch.Stop()
    $elapsed = $watch.Elapsed.TotalSeconds.ToString('F2', $invariant)

    if ($procResult.TimedOut) {
        $hangingTests = @(Get-HangingTestsFromSequenceXml -ResultsDir $tempDir)
        if ($hangingTests.Count -gt 0) {
            [Console]::Error.WriteLine("[focused] [TIMEOUT ${HardTimeoutSeconds}s] Last executed / hanging test(s): $($hangingTests -join ', ')")
        }
        else {
            [Console]::Error.WriteLine("[focused] [TIMEOUT ${HardTimeoutSeconds}s] Process tree killed after ${elapsed}s; no Sequence_*.xml found.")
        }
        exit 124
    }

    if ($procResult.ExitCode -ne 0) {
        [Console]::Error.WriteLine("[focused] FAIL (exit=$($procResult.ExitCode), ${elapsed}s)")
        exit $procResult.ExitCode
    }

    $executedCount = Get-TrxExecutedCount -ResultsDir $tempDir
    $combinedOutput = ($procResult.Stdout + "`n" + $procResult.Stderr)
    $zeroMatchPattern = 'No test matches the given testcase filter|No test is available in|Ninguna prueba coincide|No hay ninguna prueba disponible|Total tests:\s*0\b|Total de pruebas:\s*0\b'

    if (($null -ne $executedCount -and $executedCount -eq 0) -or ($combinedOutput -match $zeroMatchPattern)) {
        [Console]::Error.WriteLine("[focused] FAIL: 0 tests matched filter '$trimmedFilter' (${elapsed}s).")
        exit 1
    }

    $countNote = if ($null -ne $executedCount) { ", executed=$executedCount" } else { "" }
    Write-Host "[focused] PASS (${elapsed}s$countNote)"
    exit 0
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
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
