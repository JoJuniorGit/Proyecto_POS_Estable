<#
.SYNOPSIS
    Synchronizes canonical skills from .opencode/skills to mirror directories (.agent/skills and optionally .gemini/skills),
    or validates integrity against skills-lock.json and byte-for-byte parity in -Check mode.

.DESCRIPTION
    Canonical source of truth: <repoRoot>/.opencode/skills
    Always synced target:     <repoRoot>/.agent/skills
    Optional target:          <repoRoot>/.gemini/skills (when -IncludeGemini is specified)

    Uses pure file copies and stale-file cleanup (no symlinks or directory junctions)
    so Windows Git and Linux/Windows CI runners behave identically.

.EXAMPLE
    pwsh scripts/sync-skills.ps1
    pwsh scripts/sync-skills.ps1 -IncludeGemini
    pwsh scripts/sync-skills.ps1 -Check
    pwsh scripts/sync-skills.ps1 -Check -IncludeGemini
#>
[CmdletBinding()]
param(
    [switch]$IncludeGemini,
    [switch]$Check
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Path $PSScriptRoot -Parent
$canonicalRel = ".opencode/skills"
$sourceRoot = Join-Path (Join-Path $repoRoot ".opencode") "skills"
$lockFilePath = Join-Path $repoRoot "skills-lock.json"

$targets = @(
    @{
        Name = ".agent/skills"
        Path = Join-Path (Join-Path $repoRoot ".agent") "skills"
    }
)

if ($IncludeGemini) {
    $targets += @{
        Name = ".gemini/skills"
        Path = Join-Path (Join-Path $repoRoot ".gemini") "skills"
    }
}

function Get-RelativeSkillFiles {
    param([Parameter(Mandatory = $true)][string]$RootPath)

    if (-not (Test-Path -LiteralPath $RootPath -PathType Container)) {
        return $null
    }

    $resolvedRoot = (Resolve-Path -LiteralPath $RootPath).Path
    $prefix = $resolvedRoot.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $altPrefix = $resolvedRoot.TrimEnd('\', '/') + [System.IO.Path]::AltDirectorySeparatorChar

    $map = @{}
    $files = Get-ChildItem -LiteralPath $resolvedRoot -Recurse -File -Force
    foreach ($file in $files) {
        $full = $file.FullName
        if ($full.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
            $rel = $full.Substring($prefix.Length)
        } elseif ($full.StartsWith($altPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
            $rel = $full.Substring($altPrefix.Length)
        } else {
            throw "Unexpected path '$full' outside root '$resolvedRoot'."
        }
        $normalizedRel = $rel -replace '\\', '/'
        $map[$normalizedRel] = $full
    }

    return $map
}

function Get-SortedKeys {
    param([Parameter(Mandatory = $true)][hashtable]$Map)

    $keys = [string[]]::new($Map.Count)
    $Map.Keys.CopyTo($keys, 0)
    [System.Array]::Sort($keys, [System.StringComparer]::Ordinal)
    return $keys
}

function Get-CanonicalSha256Hex {
    param([Parameter(Mandatory = $true)][string]$FilePath)

    $bytes = [System.IO.File]::ReadAllBytes($FilePath)
    $isText = ([System.Array]::IndexOf($bytes, [byte]0) -lt 0)

    if ($isText -and ([System.Array]::IndexOf($bytes, [byte]13) -ge 0)) {
        $ms = [System.IO.MemoryStream]::new($bytes.Length)
        try {
            for ($i = 0; $i -lt $bytes.Length; $i++) {
                $b = $bytes[$i]
                if ($b -eq 13 -and ($i + 1) -lt $bytes.Length -and $bytes[$i + 1] -eq 10) {
                    continue
                }
                $ms.WriteByte($b)
            }
            $bytes = $ms.ToArray()
        } finally {
            $ms.Dispose()
        }
    }

    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hashBytes = $sha.ComputeHash($bytes)
        return ([System.BitConverter]::ToString($hashBytes) -replace '-', '').ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }
}

function Test-FilesByteEqual {
    param(
        [Parameter(Mandatory = $true)][string]$PathA,
        [Parameter(Mandatory = $true)][string]$PathB
    )

    $infoA = [System.IO.FileInfo]::new($PathA)
    $infoB = [System.IO.FileInfo]::new($PathB)
    if ($infoA.Length -ne $infoB.Length) {
        return $false
    }

    $bytesA = [System.IO.File]::ReadAllBytes($PathA)
    $bytesB = [System.IO.File]::ReadAllBytes($PathB)
    return [System.Linq.Enumerable]::SequenceEqual($bytesA, $bytesB)
}

function Remove-EmptySubdirectories {
    param([Parameter(Mandatory = $true)][string]$RootPath)

    $dirs = Get-ChildItem -LiteralPath $RootPath -Recurse -Directory -Force |
        Sort-Object { $_.FullName.Length } -Descending
    foreach ($dir in $dirs) {
        $entries = @(Get-ChildItem -LiteralPath $dir.FullName -Force)
        if ($entries.Count -eq 0) {
            Remove-Item -LiteralPath $dir.FullName -Force
        }
    }
}

$sourceFiles = Get-RelativeSkillFiles -RootPath $sourceRoot
if ($null -eq $sourceFiles -or $sourceFiles.Count -eq 0) {
    Write-Host "[ERROR] Canonical skills directory missing or empty: $canonicalRel" -ForegroundColor Red
    exit 1
}

$sortedSourceKeys = Get-SortedKeys -Map $sourceFiles
$canonicalCount = $sortedSourceKeys.Count

if ($Check) {
    $driftErrors = [System.Collections.Generic.List[string]]::new()

    if (-not (Test-Path -LiteralPath $lockFilePath -PathType Leaf)) {
        $driftErrors.Add("Missing skills-lock.json at '$lockFilePath'.")
    } else {
        try {
            $lockData = Get-Content -LiteralPath $lockFilePath -Raw -Encoding utf8 | ConvertFrom-Json
        } catch {
            $driftErrors.Add("Failed to parse skills-lock.json: $($_.Exception.Message)")
            $lockData = $null
        }

        if ($null -ne $lockData) {
            if ($lockData.version -ne 1) {
                $driftErrors.Add("skills-lock.json version must be 1 (found '$($lockData.version)').")
            }

            if ($null -eq $lockData.canonicalFiles) {
                $driftErrors.Add("skills-lock.json is missing 'canonicalFiles' map.")
            } else {
                $lockMap = @{}
                foreach ($prop in $lockData.canonicalFiles.PSObject.Properties) {
                    $lockMap[$prop.Name] = [string]$prop.Value
                }

                foreach ($rel in $sortedSourceKeys) {
                    if (-not $lockMap.ContainsKey($rel)) {
                        $driftErrors.Add("Missing in skills-lock.json canonicalFiles: $rel")
                        continue
                    }

                    $expectedHash = $lockMap[$rel]
                    if ($expectedHash -cnotmatch '^[0-9a-f]{64}$') {
                        $driftErrors.Add("Invalid lowercase SHA-256 format in skills-lock.json for '$rel': '$expectedHash'")
                        continue
                    }

                    $actualHash = Get-CanonicalSha256Hex -FilePath $sourceFiles[$rel]
                    if ($actualHash -cne $expectedHash) {
                        $driftErrors.Add("Hash mismatch in $canonicalRel/$rel (lock=$expectedHash, actual=$actualHash)")
                    }
                }

                foreach ($lockedRel in (Get-SortedKeys -Map $lockMap)) {
                    if (-not $sourceFiles.ContainsKey($lockedRel)) {
                        $driftErrors.Add("Extra entry in skills-lock.json canonicalFiles missing from ${canonicalRel}: $lockedRel")
                    }
                }
            }
        }
    }

    foreach ($target in $targets) {
        $targetFiles = Get-RelativeSkillFiles -RootPath $target.Path
        if ($null -eq $targetFiles) {
            $driftErrors.Add("Missing target directory '$($target.Name)' (run pwsh scripts/sync-skills.ps1$(if ($IncludeGemini) { ' -IncludeGemini' })).")
            continue
        }

        foreach ($rel in $sortedSourceKeys) {
            if (-not $targetFiles.ContainsKey($rel)) {
                $driftErrors.Add("Missing file in $($target.Name): $rel")
                continue
            }

            if (-not (Test-FilesByteEqual -PathA $sourceFiles[$rel] -PathB $targetFiles[$rel])) {
                $driftErrors.Add("Byte mismatch between $canonicalRel/$rel and $($target.Name)/$rel")
            }
        }

        foreach ($targetRel in (Get-SortedKeys -Map $targetFiles)) {
            if (-not $sourceFiles.ContainsKey($targetRel)) {
                $driftErrors.Add("Extra stale file in $($target.Name): $targetRel")
            }
        }
    }

    if ($driftErrors.Count -gt 0) {
        Write-Host "Skills check FAILED with $($driftErrors.Count) drift issue(s):" -ForegroundColor Red
        foreach ($err in $driftErrors) {
            Write-Host "  - $err" -ForegroundColor Red
        }
        exit 1
    }

    $targetSummary = ($targets | ForEach-Object { "$($_.Name) ($canonicalCount/$canonicalCount)" }) -join ", "
    Write-Host "Skills check OK: skills-lock.json ($canonicalCount/$canonicalCount) and mirrors [$targetSummary] verified." -ForegroundColor Green
    exit 0
}

foreach ($target in $targets) {
    $targetRoot = $target.Path
    $targetItem = Get-Item -LiteralPath $targetRoot -Force -ErrorAction SilentlyContinue
    if ($null -ne $targetItem -and ($targetItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing to sync into symlink/junction '$($target.Name)'; pure directory copy is required."
    }

    if (-not (Test-Path -LiteralPath $targetRoot -PathType Container)) {
        New-Item -ItemType Directory -Path $targetRoot -Force | Out-Null
    }

    $existingTargetFiles = Get-RelativeSkillFiles -RootPath $targetRoot
    $copiedCount = 0
    $unchangedCount = 0
    $removedCount = 0

    foreach ($rel in $sortedSourceKeys) {
        $srcFile = $sourceFiles[$rel]
        $dstRelOs = $rel -replace '/', [System.IO.Path]::DirectorySeparatorChar
        $dstFile = Join-Path $targetRoot $dstRelOs
        $dstParent = Split-Path -Path $dstFile -Parent
        if (-not (Test-Path -LiteralPath $dstParent -PathType Container)) {
            New-Item -ItemType Directory -Path $dstParent -Force | Out-Null
        }

        if ($existingTargetFiles.ContainsKey($rel)) {
            $dstItem = Get-Item -LiteralPath $dstFile -Force
            $isReparse = ($dstItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0
            if (-not $isReparse -and (Test-FilesByteEqual -PathA $srcFile -PathB $dstFile)) {
                $unchangedCount++
                continue
            }
            if ($isReparse) {
                Remove-Item -LiteralPath $dstFile -Force
            }
        }

        [System.IO.File]::Copy($srcFile, $dstFile, $true)
        $copiedCount++
    }

    foreach ($existingRel in (Get-SortedKeys -Map $existingTargetFiles)) {
        if (-not $sourceFiles.ContainsKey($existingRel)) {
            Remove-Item -LiteralPath $existingTargetFiles[$existingRel] -Force
            $removedCount++
        }
    }

    Remove-EmptySubdirectories -RootPath $targetRoot
    Write-Host "Synced $canonicalCount/$canonicalCount files: $canonicalRel -> $($target.Name) (copied=$copiedCount, unchanged=$unchangedCount, removed=$removedCount)." -ForegroundColor Green
}

exit 0
