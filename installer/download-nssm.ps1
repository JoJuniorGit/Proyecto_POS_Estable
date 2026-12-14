# =====================================================================
# Script de obtencion verificada de nssm.exe (Fuente unica + cache offline)
# =====================================================================

[CmdletBinding()]
param(
    [string]$LocalCachePath = ""
)

$ErrorActionPreference = "Stop"

$nssmUrl = "https://nssm.cc/release/nssm-2.24.zip"

# 8.16-I06: pin de integridad. Verifica que el binario obtenido coincida con el nssm.exe
# esperado (anti supply-chain). Si difiere o falla la obtencion, se aborta de forma explicita.
$expectedSha256 = "F689EE9AF94B00E9E3F0BB072B34CAAF207F32DCB4F5782FC9CA351DF9A06C97"
$targetNssm = Join-Path $PSScriptRoot "nssm.exe"

$runId = [guid]::NewGuid().ToString("N")
$downloadedZipFile = $null
$extractDir = Join-Path ([System.IO.Path]::GetTempPath()) "nssm-extract-$runId"

function Resolve-NssmFromExtractDir {
    param([Parameter(Mandatory = $true)][string]$Dir)

    $preferred = Join-Path (Join-Path (Join-Path $Dir "nssm-2.24") "win64") "nssm.exe"
    if (Test-Path -LiteralPath $preferred -PathType Leaf) {
        return $preferred
    }

    $rootExe = Join-Path $Dir "nssm.exe"
    if (Test-Path -LiteralPath $rootExe -PathType Leaf) {
        return $rootExe
    }

    throw "El archivo zip de NSSM no contiene 'nssm-2.24/win64/nssm.exe' ni 'nssm.exe'."
}

try {
    $candidateNssm = $null

    if (-not [string]::IsNullOrWhiteSpace($LocalCachePath)) {
        if (-not (Test-Path -LiteralPath $LocalCachePath)) {
            throw "La ruta de cache local '$LocalCachePath' no existe."
        }

        $cacheItem = Get-Item -LiteralPath $LocalCachePath
        if (-not $cacheItem.PSIsContainer) {
            if ($cacheItem.Extension -ieq ".zip") {
                Write-Host "Extrayendo NSSM desde cache zip local '$($cacheItem.FullName)'..." -ForegroundColor Cyan
                Expand-Archive -LiteralPath $cacheItem.FullName -DestinationPath $extractDir -Force
                $candidateNssm = Resolve-NssmFromExtractDir -Dir $extractDir
            } else {
                Write-Host "Verificando NSSM desde archivo cache local '$($cacheItem.FullName)'..." -ForegroundColor Cyan
                $candidateNssm = $cacheItem.FullName
            }
        } else {
            $cachedExe = Join-Path $cacheItem.FullName "nssm.exe"
            $cachedZip = Join-Path $cacheItem.FullName "nssm-2.24.zip"
            if (Test-Path -LiteralPath $cachedExe -PathType Leaf) {
                Write-Host "Verificando NSSM desde cache local '$cachedExe'..." -ForegroundColor Cyan
                $candidateNssm = $cachedExe
            } elseif (Test-Path -LiteralPath $cachedZip -PathType Leaf) {
                Write-Host "Extrayendo NSSM desde cache zip local '$cachedZip'..." -ForegroundColor Cyan
                Expand-Archive -LiteralPath $cachedZip -DestinationPath $extractDir -Force
                $candidateNssm = Resolve-NssmFromExtractDir -Dir $extractDir
            } else {
                throw "El directorio de cache '$($cacheItem.FullName)' no contiene 'nssm.exe' ni 'nssm-2.24.zip'."
            }
        }
    } else {
        $downloadedZipFile = Join-Path ([System.IO.Path]::GetTempPath()) "nssm-2.24-$runId.zip"
        Write-Host "Descargando NSSM desde $nssmUrl..." -ForegroundColor Cyan
        Invoke-WebRequest -Uri $nssmUrl -OutFile $downloadedZipFile
        Expand-Archive -LiteralPath $downloadedZipFile -DestinationPath $extractDir -Force
        $candidateNssm = Resolve-NssmFromExtractDir -Dir $extractDir
    }

    if (-not $candidateNssm -or -not (Test-Path -LiteralPath $candidateNssm -PathType Leaf)) {
        throw "No se encontro un binario candidato de nssm.exe."
    }

    $actualSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $candidateNssm).Hash.ToUpperInvariant()
    if ($actualSha256 -ne $expectedSha256) {
        throw "Integridad no verificada: SHA-256 esperado '$expectedSha256' pero se obtuvo '$actualSha256'. Se aborta el reemplazo de nssm.exe."
    }

    if ([System.IO.Path]::GetFullPath($candidateNssm) -ine [System.IO.Path]::GetFullPath($targetNssm)) {
        Copy-Item -LiteralPath $candidateNssm -Destination $targetNssm -Force
    }

    Write-Host "nssm.exe verificado y listo en $targetNssm (SHA-256: $actualSha256)" -ForegroundColor Green
}
catch {
    Write-Host "ERROR: No se pudo obtener/verificar nssm.exe: $($_.Exception.Message)" -ForegroundColor Red
    throw
}
finally {
    if ($downloadedZipFile -and (Test-Path -LiteralPath $downloadedZipFile)) {
        Remove-Item -LiteralPath $downloadedZipFile -Force -ErrorAction SilentlyContinue
    }
    if ($extractDir -and (Test-Path -LiteralPath $extractDir)) {
        Remove-Item -LiteralPath $extractDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
