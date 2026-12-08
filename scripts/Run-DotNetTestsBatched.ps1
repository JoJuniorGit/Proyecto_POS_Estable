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
    - All: runs all discovered tests (optionally narrowed by -Filter).

.EXAMPLE
    pwsh scripts/Run-DotNetTestsBatched.ps1
    powershell -ExecutionPolicy Bypass -File scripts/Run-DotNetTestsBatched.ps1 -Lane NoDocker -MaxBatchSize 1000
    pwsh scripts/Run-DotNetTestsBatched.ps1 -Lane Postgres -NoBuild -FailFast
#>
[CmdletBinding()]
param(
    [string]$Project = "CommandCenter.Tests/CommandCenter.Tests.csproj",
    [string]$Configuration = "Release",
    [ValidateRange(1, 1000)][int]$MaxBatchSize = 1000,
    [ValidateSet("NoDocker", "Postgres", "All")][string]$Lane = "NoDocker",
    [switch]$NoBuild,
    [switch]$FailFast,
    [ValidateRange(1, [int]::MaxValue)][int]$ResumeFromBatch = 1,
    [string]$Filter = "",
    # BulkPriceUpdateTests isolated to avoid parallel test interference on static InventoryService._productCacheKeys.
    [string[]]$IsolatedClasses = @(
        "CommandCenter.Tests.WpfDialogServiceTests",
        "CommandCenter.Tests.Unit.BulkPriceUpdateTests"
    )
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$MaxFilterLength = 6000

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

    $prevErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $rawOutput = & dotnet @argsList 2>&1
        $exitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $prevErrorAction
    }

    $lines = New-Object 'System.Collections.Generic.List[string]'
    foreach ($entry in $rawOutput) {
        if ($entry -is [System.Management.Automation.ErrorRecord]) {
            $lines.Add($entry.ToString())
        }
        else {
            $lines.Add([string]$entry)
        }
    }

    if ($exitCode -ne 0) {
        foreach ($line in $lines) {
            Write-Host $line
        }
        throw "dotnet test --list-tests failed with exit code $exitCode."
    }

    return $lines.ToArray()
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
        [hashtable]$MixedMethodsByClass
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
        [hashtable]$MixedMethodsByClass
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
        -MixedMethodsByClass $MixedMethodsByClass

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
$resolvedProject = Resolve-ProjectPath -InputPath $Project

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

foreach ($classFqn in $sortedClassNames) {
    $classEntry = $classMap[$classFqn]
    $isIsolated = $isolatedSet.Contains($classFqn)

    $useClassClause = $classEntry.TestCount -le $MaxBatchSize
    if ($useClassClause -and $Lane -eq 'Postgres') {
        $useClassClause = ($classFqn -like '*Postgres*') -or $pgPureSet.Contains($classFqn)
    }

    $classUnits = New-Object 'System.Collections.Generic.List[object]'
    if ($useClassClause) {
        $singleClassUnit = [PSCustomObject]@{
            ClassName     = $classFqn
            Clause        = "FullyQualifiedName~$classFqn."
            TestCount     = $classEntry.TestCount
            IsClassClause = $true
        }
        $singleFilter = Build-BatchFilter `
            -Units @($singleClassUnit) `
            -SelectedLane $Lane `
            -ExtraFilter $Filter `
            -MixedMethodsByClass $mixedMethodsByClass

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
            }
            $singleMethodFilter = Build-BatchFilter `
                -Units @($methodUnit) `
                -SelectedLane $Lane `
                -ExtraFilter $Filter `
                -MixedMethodsByClass $mixedMethodsByClass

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
                -MixedMethodsByClass $mixedMethodsByClass))
            $openUnits.Clear()
            $openTestCount = 0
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
                    -MixedMethodsByClass $mixedMethodsByClass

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
                        -MixedMethodsByClass $mixedMethodsByClass))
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
                -MixedMethodsByClass $mixedMethodsByClass))
        }
        continue
    }

    foreach ($unit in $classUnits) {
        if ($openUnits.Count -gt 0) {
            $candidateList = @($openUnits.ToArray()) + @($unit)
            $candidateFilter = Build-BatchFilter `
                -Units $candidateList `
                -SelectedLane $Lane `
                -ExtraFilter $Filter `
                -MixedMethodsByClass $mixedMethodsByClass

            if (($openTestCount + $unit.TestCount -le $MaxBatchSize) -and ($candidateFilter.Length -le $MaxFilterLength)) {
                $openUnits.Add($unit)
                $openTestCount += $unit.TestCount
            }
            else {
                $batches.Add((New-BatchRecord `
                    -Index ($batches.Count + 1) `
                    -Units $openUnits.ToArray() `
                    -IsIsolated $false `
                    -SelectedLane $Lane `
                    -ExtraFilter $Filter `
                    -MixedMethodsByClass $mixedMethodsByClass))
                $openUnits.Clear()
                $openUnits.Add($unit)
                $openTestCount = $unit.TestCount
            }
        }
        else {
            $openUnits.Add($unit)
            $openTestCount = $unit.TestCount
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
        -MixedMethodsByClass $mixedMethodsByClass))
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

Write-Host ""
$passedBatches = 0
$executedBatches = 0
$failedBatches = New-Object 'System.Collections.Generic.List[object]'
$invariantCulture = [System.Globalization.CultureInfo]::InvariantCulture

for ($idx = $ResumeFromBatch - 1; $idx -lt $totalBatches; $idx++) {
    $batch = $batches[$idx]
    $executedBatches++
    $isoLabel = if ($batch.IsIsolated) { " [ISOLATED]" } else { "" }

    Write-Host "=== [Lote $($batch.Index)/$totalBatches] $($batch.ClassCount) clases, $($batch.TestCount) pruebas, filterLen=$($batch.Filter.Length)$isoLabel ==="
    $batchWatch = [System.Diagnostics.Stopwatch]::StartNew()

    & dotnet test $resolvedProject -c $Configuration --no-build --verbosity minimal -m:1 --filter $batch.Filter
    $batchExit = $LASTEXITCODE

    $batchWatch.Stop()
    $durationText = $batchWatch.Elapsed.TotalSeconds.ToString('F2', $invariantCulture)

    if ($batchExit -eq 0) {
        $passedBatches++
        Write-Host "[Lote $($batch.Index)/$totalBatches] PASS (${durationText}s)"
    }
    else {
        Write-Host "[Lote $($batch.Index)/$totalBatches] FAIL (exit=$batchExit, ${durationText}s)"
        $failedBatches.Add([PSCustomObject]@{
            Index     = $batch.Index
            ExitCode  = $batchExit
            Duration  = $durationText
            TestCount = $batch.TestCount
            Classes   = $batch.Classes
        })

        if ($FailFast) {
            Write-Host "[fail-fast] Stopping after failed batch $($batch.Index). Resume with: -ResumeFromBatch $($batch.Index)"
            break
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

if ($failedBatches.Count -gt 0) {
    Write-Host "  Failed batch details:"
    foreach ($fb in $failedBatches) {
        Write-Host "    - [Lote $($fb.Index)/$totalBatches] exit=$($fb.ExitCode), pruebas=$($fb.TestCount), tiempo=$($fb.Duration)s"
        Write-Host "      Clases: $($fb.Classes -join ', ')"
    }
    Write-Host "  Resume command hint: -ResumeFromBatch $($failedBatches[0].Index)"
    Write-Host "================================================================="
    exit 1
}

Write-Host "================================================================="
exit 0
