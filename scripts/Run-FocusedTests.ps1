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

. (Join-Path -Path $PSScriptRoot -ChildPath 'TestRunner.Common.ps1')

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

$resolvedProject = Resolve-ProjectPath -InputPath $Project -EmptyPathMessage "Project path cannot be empty."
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
