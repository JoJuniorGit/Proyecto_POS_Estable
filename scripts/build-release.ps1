# =====================================================================
# Script de Compilación y Publicación Autónoma (.NET Self-Contained)
# Uso: .\build-release.ps1 [-Fast]
#   -Fast: desactiva ReadyToRun y analyzers en publish, y compila el
#          instalador Inno Setup con compresión zip/1 (#ifdef FastBuild).
# =====================================================================

param(
    [switch]$Fast,
    [Alias('SigningKeyPath')]
    [string]$UpdaterSigningKeyPath = $env:UPDATER_SIGNING_PRIVATE_KEY,
    [string]$ReleaseVersion = "",
    [switch]$RequireSignedUpdate,
    [switch]$AllowUnsignedUpdate,
    [switch]$SkipInstaller,
    [string]$NssmLocalCachePath = $env:NSSM_LOCAL_CACHE_PATH
)

$ErrorActionPreference = "Stop"

# =====================================================================
# GUARDA DE EJECUCIÓN ÚNICA (lock exclusivo + verificación defensiva de procesos)
# Debe ejecutarse ANTES de matar procesos o borrar carpetas: dos instancias
# concurrentes se pisaban el publish/ (limpieza + builds cruzados).
# =====================================================================
$lockPath = Join-Path $PSScriptRoot '.build-release.lock'
$lockStream = $null
try {
    $lockStream = [System.IO.File]::Open(
        $lockPath,
        [System.IO.FileMode]::OpenOrCreate,
        [System.IO.FileAccess]::ReadWrite,
        [System.IO.FileShare]::None)
} catch [System.IO.IOException] {
    Write-Host "ABORTANDO: ya hay otra instancia de build-release.ps1 en ejecución (lock: $lockPath)." -ForegroundColor Red
    exit 1
} catch {
    Write-Host "ABORTANDO: no se pudo crear el lockfile ($lockPath): $($_.Exception.Message). Verifique permisos de escritura en scripts/." -ForegroundColor Red
    exit 1
}

# Comprobación defensiva: otros procesos PowerShell ejecutando este script. Se excluye el proceso
# actual y su cadena de ancestros (wrappers de herramientas/CI pueden contener el nombre en la
# línea de comandos del intérprete padre).
$ancestorIds = @()
$cursor = $PID
for ($i = 0; $i -lt 10 -and $cursor) {
    $ancestorIds += $cursor
    $cursor = (Get-CimInstance Win32_Process -Filter "ProcessId=$cursor" -ErrorAction SilentlyContinue).ParentProcessId
}
$otherInstances = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
    Where-Object {
        $_.ProcessId -notin $ancestorIds -and
        ($_.Name -in @('pwsh.exe', 'powershell.exe')) -and
        $_.CommandLine -match 'build-release\.ps1'
    })
if ($otherInstances.Count -gt 0) {
    Write-Host "ABORTANDO: se detectaron $($otherInstances.Count) instancia(s) adicional(es) de build-release.ps1 (PID: $($otherInstances.ProcessId -join ', '))." -ForegroundColor Red
    $lockStream.Dispose()
    Remove-Item $lockPath -ErrorAction SilentlyContinue
    exit 1
}

# Limpieza SÍNCRONA y verificada: enumera, borra archivo por archivo y la carpeta, y RECIÉN
# entonces reporta "Limpiados N archivo(s)". Reintenta 2 veces (500 ms) ante handles bloqueados
# (antivirus/indexer) y aborta si algún archivo sobrevive. Nunca puede reportar N > M: el conteo
# se toma de la lista enumerada antes de borrar.
function Remove-ReleaseFolder {
    param([Parameter(Mandatory = $true)][string]$Path)

    if (-not (Test-Path $Path)) {
        return 0
    }

    $files = @(Get-ChildItem $Path -Recurse -File -Force -ErrorAction Stop)
    $fileCount = $files.Count
    $attempt = 0
    while ($true) {
        try {
            foreach ($file in $files) {
                if ($file.Exists) {
                    Remove-Item -LiteralPath $file.FullName -Force -ErrorAction Stop
                }
            }
            if (Test-Path $Path) {
                Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop
            }
            break
        } catch {
            $attempt++
            if ($attempt -ge 3) {
                Write-Host "ABORTANDO: no se pudo limpiar '$Path' (archivo bloqueado): $($_.Exception.Message)" -ForegroundColor Red
                throw "build-release abortado: limpieza de '$Path' imposible tras 3 intentos (500 ms entre intentos)."
            }
            Start-Sleep -Milliseconds 500
            $files = @(Get-ChildItem $Path -Recurse -File -Force -ErrorAction SilentlyContinue)
        }
    }

    $remaining = @(Get-ChildItem $Path -Recurse -File -Force -ErrorAction SilentlyContinue)
    if ($remaining.Count -ne 0) {
        throw "build-release abortado: limpieza incompleta en '$Path' ($($remaining.Count) archivo(s) sobrevivieron)."
    }

    # Mensaje de éxito SOLO tras verificar el borrado real (síncrono).
    Write-Host "Limpiados $fileCount archivo(s) de '$Path'." -ForegroundColor DarkGray
    return $fileCount
}

function Invoke-AuthenticodeSign {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string]$Description = "artefacto"
    )

    if (-not ($env:SIGNTOOL_PATH -and (Test-Path $env:SIGNTOOL_PATH) -and $env:CODE_SIGNING_PFX -and (Test-Path $env:CODE_SIGNING_PFX))) {
        return $false
    }

    Write-Host "Firmando ${Description}: $(Split-Path -Leaf $FilePath)..." -ForegroundColor Cyan
    $certPassSecure = ConvertTo-SecureString -String $env:CODE_SIGNING_PASSWORD -AsPlainText -Force
    $cert = Import-PfxCertificate -FilePath $env:CODE_SIGNING_PFX -Password $certPassSecure -CertStoreLocation Cert:\CurrentUser\My
    try {
        & $env:SIGNTOOL_PATH sign /fd SHA256 /tr http://timestamp.digicert.com /td sha256 /sha1 $cert.Thumbprint $FilePath
        if ($LASTEXITCODE -ne 0) {
            throw "signtool fallo al firmar '$FilePath' (exit $LASTEXITCODE)."
        }
        Write-Host "${Description} firmado correctamente." -ForegroundColor Green
        return $true
    } finally {
        Get-ChildItem Cert:\CurrentUser\My | Where-Object Thumbprint -eq $cert.Thumbprint | Remove-Item -ErrorAction SilentlyContinue
    }
}

try {
    $rootDir = Split-Path -Path $PSScriptRoot -Parent
    Set-Location $rootDir

    # Matar procesos que bloquean DLLs en bin/ y obj/
    $processes = @("Desktop.Client", "Backend.API", "VBCSCompiler")
    foreach ($proc in $processes) {
        Stop-Process -Name $proc -Force -ErrorAction SilentlyContinue
    }
    Start-Sleep -Milliseconds 300

    Write-Host "[1/8] Limpiando carpetas de salida preexistentes..." -ForegroundColor Cyan
    # El lock de ejecución única debe estar tomado antes de borrar cualquier artefacto.
    if (-not $lockStream) {
        throw "build-release abortado: el lock de ejecución única no está tomado; no se limpia nada."
    }
    Remove-ReleaseFolder -Path (Join-Path $rootDir "publish") | Out-Null
    Remove-ReleaseFolder -Path (Join-Path $rootDir "publish_backend") | Out-Null
    Remove-ReleaseFolder -Path (Join-Path $rootDir "dist_installer") | Out-Null

    New-Item -ItemType Directory -Path "$rootDir\publish\BackendAPI" | Out-Null
    New-Item -ItemType Directory -Path "$rootDir\publish\DesktopClient" | Out-Null
    New-Item -ItemType Directory -Path "$rootDir\publish\UpdaterService" | Out-Null

    # Wave 4 (#11/#14): resolver y validar la versión efectiva SemVer antes del build web y el primer publish
    # para inyectarla en Vite (COMMANDCENTER_RELEASE_VERSION), estamparla en los tres binarios .NET y en el
    # instalador Inno Setup, y reutilizar exactamente la misma versión al firmar el paquete de actualización.
    $effectiveVersion = $ReleaseVersion.Trim()
    if ([string]::IsNullOrWhiteSpace($effectiveVersion)) {
        $issMatch = Select-String -Path (Join-Path $rootDir "installer\setup.iss") -Pattern '#define\s+MyAppVersion\s+"([^"]+)"' | Select-Object -First 1
        $effectiveVersion = if ($issMatch) { $issMatch.Matches[0].Groups[1].Value.Trim() } else { "1.0.0" }
    }
    if (-not ($effectiveVersion -match '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*))*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$')) {
        throw "build-release abortado: versión de release inválida '$effectiveVersion'. Se esperaba formato SemVer 2.0.0 (ej. 1.2.3 o 1.2.3-rc.1)."
    }
    $assemblyVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3]).0"
    $versionMsbuildArgs = @(
        "-p:Version=$effectiveVersion",
        "-p:AssemblyVersion=$assemblyVersion",
        "-p:FileVersion=$assemblyVersion",
        "-p:InformationalVersion=$effectiveVersion"
    )
    Write-Host "Versión efectiva de release: $effectiveVersion (Assembly/FileVersion: $assemblyVersion)" -ForegroundColor Cyan

    Write-Host "[2/8] Compilando React Web.Frontend en Backend.API/wwwroot..." -ForegroundColor Cyan
    $hadReleaseVersionEnv = Test-Path Env:COMMANDCENTER_RELEASE_VERSION
    $prevReleaseVersion = $env:COMMANDCENTER_RELEASE_VERSION
    Set-Location "$rootDir\Web.Frontend"
    try {
        $env:COMMANDCENTER_RELEASE_VERSION = $effectiveVersion
        if (Test-Path "package.json") {
            npm run build
            if ($LASTEXITCODE -ne 0) {
                throw "build-release abortado: npm run build falló en Web.Frontend (exit $LASTEXITCODE)."
            }
        }
    } finally {
        Set-Location $rootDir
        if ($hadReleaseVersionEnv) {
            $env:COMMANDCENTER_RELEASE_VERSION = $prevReleaseVersion
        } else {
            Remove-Item Env:COMMANDCENTER_RELEASE_VERSION -ErrorAction SilentlyContinue
        }
    }

    # 8.80-F3/F4: verificacion del bundle web en wwwroot (index.html + assets con
    # hash). Vite emite a Backend.API/wwwroot (outDir) con emptyOutDir; si el build
    # fallase o se omitiera, el artefacto publicaria un Backend sin UI -> abort.
    $webIndex = Join-Path $rootDir "Backend.API\wwwroot\index.html"
    $webAssets = Join-Path $rootDir "Backend.API\wwwroot\assets"
    if (-not (Test-Path $webIndex) -or -not (Test-Path $webAssets)) {
        Write-Host "ABORTANDO: bundle web ausente en Backend.API/wwwroot (falta npm run build)." -ForegroundColor Red
        throw "build-release abortado: el bundle web no se regenero en wwwroot."
    }
    $assetFiles = Get-ChildItem $webAssets -File -ErrorAction SilentlyContinue
    if (-not $assetFiles) {
        Write-Host "ABORTANDO: Backend.API/wwwroot/assets vacio: el bundle web no tiene JS/CSS." -ForegroundColor Red
        throw "build-release abortado: assets del bundle web vacios."
    }
    Write-Host "Bundle web OK: index.html + $($assetFiles.Count) assets en wwwroot." -ForegroundColor Green

    $publishOptimizationArgs = @()
    if ($Fast) {
        $publishOptimizationArgs += '-p:PublishReadyToRun=false'
        $publishOptimizationArgs += '-p:RunAnalyzers=false'
        Write-Host "Modo Fast activo: publish sin ReadyToRun ni analyzers." -ForegroundColor Yellow
    }

    # Un solo restore RID para los tres publish; evita que cada publish vuelva a restaurar.
    Write-Host "[3/8] Restaurando dependencias para win-x64 (una sola vez)..." -ForegroundColor Cyan
    dotnet restore "$rootDir\CommandCenter.slnx" -r win-x64
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet restore falló para win-x64 (exit $LASTEXITCODE)."
    }

    Write-Host "[4/8] Publicando Backend.API (.NET win-x64 Self-Contained)..." -ForegroundColor Cyan
    dotnet publish "$rootDir\Backend.API\Backend.API.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true --no-restore @publishOptimizationArgs @versionMsbuildArgs -o "$rootDir\publish\BackendAPI"
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish falló para Backend.API (exit $LASTEXITCODE)."
    }
    $backendExe = Join-Path $rootDir "publish\BackendAPI\Backend.API.exe"
    if (-not (Test-Path $backendExe)) {
        throw "No se generó $backendExe tras dotnet publish."
    }

    Write-Host "[5/8] Publicando Desktop.Client (.NET win-x64 Self-Contained)..." -ForegroundColor Cyan
    # Wave 3 #10: production installer build excludes the --e2e mock (DISABLE_E2E_MOCK).
    dotnet publish "$rootDir\Desktop.Client\Desktop.Client.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DisableE2EMock=true --no-restore @publishOptimizationArgs @versionMsbuildArgs -o "$rootDir\publish\DesktopClient"
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish falló para Desktop.Client (exit $LASTEXITCODE)."
    }
    $desktopExe = Join-Path $rootDir "publish\DesktopClient\Desktop.Client.exe"
    if (-not (Test-Path $desktopExe)) {
        throw "No se generó $desktopExe tras dotnet publish."
    }

    Write-Host "[6/8] Publicando UpdaterService (.NET win-x64 Self-Contained)..." -ForegroundColor Cyan
    dotnet publish "$rootDir\UpdaterService\UpdaterService.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true --no-restore @publishOptimizationArgs @versionMsbuildArgs -o "$rootDir\publish\UpdaterService"
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish falló para UpdaterService (exit $LASTEXITCODE)."
    }
    $updaterExe = Join-Path $rootDir "publish\UpdaterService\UpdaterService.exe"
    if (-not (Test-Path $updaterExe)) {
        throw "No se generó $updaterExe tras dotnet publish."
    }

    Get-ChildItem "$rootDir\publish" -Recurse -File -Filter "*.pdb" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    Get-ChildItem "$rootDir\publish" -Recurse -File -Filter "secrets.json" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

    if (-not (Invoke-AuthenticodeSign -FilePath $updaterExe -Description "UpdaterService")) {
        Write-Host "Firma Authenticode de UpdaterService.exe omitida: configure SIGNTOOL_PATH y CODE_SIGNING_PFX (opcional)." -ForegroundColor Yellow
    }

    # Empaquetado de herramientas cliente PostgreSQL 18 (pg_dump, pg_restore y DLLs mínimas).
    # Sobreescribible vía variable de entorno PG18_BIN_PATH; falla explícitamente si faltan binarios.
    $pg18BinSource = if (-not [string]::IsNullOrWhiteSpace($env:PG18_BIN_PATH)) {
        $env:PG18_BIN_PATH.Trim()
    } else {
        "C:\Program Files\PostgreSQL\18\bin"
    }
    $pgRequiredFiles = @(
        "pg_dump.exe",
        "pg_restore.exe",
        "libpq.dll",
        "libcrypto-3-x64.dll",
        "libssl-3-x64.dll",
        "libintl-9.dll",
        "libiconv-2.dll",
        "libwinpthread-1.dll",
        "zlib1.dll"
    )
    $pgOptionalFiles = @("liblz4.dll", "libzstd.dll", "libcurl.dll")

    $missingPgFiles = $pgRequiredFiles | Where-Object { -not (Test-Path (Join-Path $pg18BinSource $_)) }
    if ($missingPgFiles) {
        throw "Faltan binarios cliente PostgreSQL 18 en '$pg18BinSource' (defina PG18_BIN_PATH): $($missingPgFiles -join ', ')"
    }

    $pgTargetDirs = @(
        (Join-Path $rootDir "publish\tools\postgres"),
        (Join-Path $rootDir "publish\BackendAPI\tools\postgres")
    )
    foreach ($targetDir in $pgTargetDirs) {
        New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
        foreach ($file in $pgRequiredFiles) {
            Copy-Item -Path (Join-Path $pg18BinSource $file) -Destination (Join-Path $targetDir $file) -Force
        }
        foreach ($file in $pgOptionalFiles) {
            $optPath = Join-Path $pg18BinSource $file
            if (Test-Path $optPath) {
                Copy-Item -Path $optPath -Destination (Join-Path $targetDir $file) -Force
            }
        }
    }
    Write-Host "Herramientas cliente PostgreSQL 18 empaquetadas desde '$pg18BinSource'." -ForegroundColor Green

    # # 8.27-A04: verificación de que los artefactos publicados NO contienen literales de
    # credenciales conocidos (certificado HTTPS dev o claves JWT dev históricas). Si un
    # publish stale o un cambio deja escapar estos valores, el build se ABORTA antes de
    # empaquetar el instalador que recibiría un cliente.
    Write-Host "[7/8] Escaneando publish/ por secretos conocidos..." -ForegroundColor Cyan
    $forbiddenHashes = @(
        'f0448221686732c1af048ca24972b0332333f22f29b2660dc68af31e85248533',
        'a6e0b29ebaaa560491c752c99c1117b8647e353e736ea0b8af48c361706f958d',
        '227b24c5e56ccd0bf44f8f857de2fd622693e709489553afd58ab7fdf609a9ad',
        'c88f9985bd43e904bafb083b93a417dab7b3798ca1e483090f7d9c1107aaca53'
    )
    $forbiddenHashSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
    foreach ($h in $forbiddenHashes) { $null = $forbiddenHashSet.Add($h) }
    $forbiddenPatterns = @('"Password"\s*:\s*"[^"]+"', '"Key"\s*:\s*"[^"]+"')
    $leakLines = @()
    $scanFiles = Get-ChildItem "$rootDir\publish" -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in '.json', '.config', '.xml', '.txt', '.iss', '.ps1' }
    if ($scanFiles) {
        $sha256 = [System.Security.Cryptography.SHA256]::Create()
        $safeCandidates = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
        $extractors = @(
            ([regex]'"([^"\r\n]+)"'),
            ([regex]"'([^'\r\n]+)'"),
            ([regex]'>([^<>\r\n]+)<'),
            ([regex]'[^\s"''=;,:<>]+')
        )
        try {
            foreach ($file in $scanFiles) {
                $lineNumber = 0
                foreach ($line in [System.IO.File]::ReadLines($file.FullName)) {
                    $lineNumber++
                    $candidates = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
                    $trimmedLine = $line.Trim()
                    if ($trimmedLine.Length -ge 16) {
                        $null = $candidates.Add($trimmedLine)
                    }
                    foreach ($rx in $extractors) {
                        foreach ($m in $rx.Matches($line)) {
                            if ($m.Groups.Count -gt 1) {
                                $val = $m.Groups[1].Value.Trim()
                            } else {
                                $val = $m.Value
                            }
                            if ($val.Length -ge 16) {
                                $null = $candidates.Add($val)
                            }
                        }
                    }

                    foreach ($candidate in $candidates) {
                        if ($safeCandidates.Contains($candidate)) {
                            continue
                        }

                        $matchedHash = $null
                        $exactHash = [System.BitConverter]::ToString($sha256.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($candidate))).Replace('-', '').ToLowerInvariant()
                        if ($forbiddenHashSet.Contains($exactHash)) {
                            $matchedHash = $exactHash
                        } else {
                            $lowerCandidate = $candidate.ToLowerInvariant()
                            if ($lowerCandidate -cne $candidate) {
                                $lowerHash = [System.BitConverter]::ToString($sha256.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($lowerCandidate))).Replace('-', '').ToLowerInvariant()
                                if ($forbiddenHashSet.Contains($lowerHash)) {
                                    $matchedHash = $lowerHash
                                }
                            }
                        }

                        if ($null -ne $matchedHash) {
                            $leakLines += "{0}:{1} -> matched forbidden secret hash ({2})" -f $file.FullName, $lineNumber, $matchedHash
                        } else {
                            $null = $safeCandidates.Add($candidate)
                        }
                    }
                }
            }
        }
        finally {
            $sha256.Dispose()
        }
    }
    foreach ($pattern in $forbiddenPatterns) {
        $leakLines += Get-ChildItem "$rootDir\publish" -Recurse -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Extension -in '.json', '.config' } |
            Select-String -Pattern $pattern -ErrorAction SilentlyContinue |
            ForEach-Object { "{0}:{1} -> matched secret pattern" -f $_.Path, $_.LineNumber }
    }

    if ($leakLines) {
        Write-Host "ABORTANDO: secreto conocido detectado en artefactos publicados:" -ForegroundColor Red
        $leakLines | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
        throw "build-release abortado: los artefactos contienen literales o patrones de credenciales conocidos."
    }
    Write-Host "Scrub de secretos OK: publish/ sin literales ni patrones conocidos." -ForegroundColor Green

    # 8.30-A4: el certificado HTTPS de desarrollo (certs\pos-https.pfx) tampoco debe empaquetarse:
    # en el sitio el certificado se genera por estacion (scripts/create-https-cert.ps1) y se provee
    # por Windows Store o pfx local fuera del publish. Si vuelve a colarse en CUALQUIER subcarpeta del
    # publish (BackendAPI, DesktopClient o UpdaterService), el build se ABORTA.
    $leakedPfx = Get-ChildItem "$rootDir\publish" -Recurse -File -Filter "*.pfx" -ErrorAction SilentlyContinue
    if ($leakedPfx) {
        Write-Host "ABORTANDO: se empaquetaron certificados .pfx de desarrollo en el publish Release:" -ForegroundColor Red
        $leakedPfx | ForEach-Object { Write-Host "  $($_.FullName)" -ForegroundColor Red }
        throw "build-release abortado: los certificados de desarrollo no deben viajar en el instalador de cliente."
    }
    Write-Host "Verificacion de pfx OK: publish/ sin certs .pfx de desarrollo." -ForegroundColor Green

    # 8.29-A4/8.80: el archivo de configuracion de desarrollo debe quedar excluido del
    # publish (matriz INSTALLATION 11: appsettings.Development.json -> NO en produccion).
    # Si una publicacion accidentada lo incluye, el build se ABORTA antes del instalador.
    $leakedDevConfig = Get-ChildItem "$rootDir\publish" -Recurse -File -Filter "appsettings.Development.json" -ErrorAction SilentlyContinue
    if ($leakedDevConfig) {
        Write-Host "ABORTANDO: se empaqueto appsettings.Development.json en el publish Release:" -ForegroundColor Red
        $leakedDevConfig | ForEach-Object { Write-Host "  $($_.FullName)" -ForegroundColor Red }
        throw "build-release abortado: appsettings.Development.json no debe viajar en el artefacto de cliente."
    }
    Write-Host "Verificacion de config dev OK: publish/ sin appsettings.Development.json." -ForegroundColor Green

    # Empaquetado de backend-update.zip + sidecar .sha256 y firma ECDsa P-256 si hay clave privada configurada.
    $backendPublishDir = Join-Path $rootDir "publish\BackendAPI"
    $updateZipPath = Join-Path $rootDir "publish\backend-update.zip"
    if (Test-Path $updateZipPath) {
        Remove-Item -LiteralPath $updateZipPath -Force
    }
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $backendRootPrefix = $backendPublishDir.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
    $excludedRootFiles = @('appsettings.Production.json', 'appsettings.Development.json', 'secrets.json')
    $zipArchive = [System.IO.Compression.ZipFile]::Open($updateZipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in (Get-ChildItem -LiteralPath $backendPublishDir -Recurse -File)) {
            $relPath = $file.FullName.Substring($backendRootPrefix.Length).Replace('\', '/')
            if ($relPath -in $excludedRootFiles -or $relPath.StartsWith('certs/', [System.StringComparison]::OrdinalIgnoreCase)) {
                continue
            }
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zipArchive,
                $file.FullName,
                $relPath,
                [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally {
        $zipArchive.Dispose()
    }

    $updateZipSha256 = (Get-FileHash -LiteralPath $updateZipPath -Algorithm SHA256).Hash
    [System.IO.File]::WriteAllText("$updateZipPath.sha256", $updateZipSha256 + [System.Environment]::NewLine, [System.Text.UTF8Encoding]::new($false))
    Write-Host "Paquete de actualizacion generado: $updateZipPath (SHA-256: $updateZipSha256)" -ForegroundColor Green

    if ($RequireSignedUpdate -and $AllowUnsignedUpdate) {
        throw "build-release abortado: -RequireSignedUpdate y -AllowUnsignedUpdate son opciones incompatibles."
    }

    if (-not [string]::IsNullOrWhiteSpace($UpdaterSigningKeyPath)) {
        $resolvedSigningKey = [System.IO.Path]::GetFullPath($UpdaterSigningKeyPath)
        if (-not (Test-Path -LiteralPath $resolvedSigningKey -PathType Leaf)) {
            throw "build-release abortado: la clave privada de firma '$resolvedSigningKey' no existe."
        }
        $pwshCmd = Get-Command pwsh -ErrorAction SilentlyContinue
        if (-not $pwshCmd) {
            throw "build-release abortado: Sign-UpdatePackage.ps1 requiere PowerShell 7 (pwsh.exe) en PATH."
        }
        & $pwshCmd.Source -NoProfile -ExecutionPolicy Bypass -File (Join-Path $rootDir "scripts\Sign-UpdatePackage.ps1") `
            -PackagePath $updateZipPath `
            -PrivateKeyPath $resolvedSigningKey `
            -Version $effectiveVersion
        $manifestPath = "$updateZipPath.sig.json"
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
            throw "build-release abortado: fallo la firma ECDsa P-256 de '$updateZipPath'."
        }

        # #11: verificar el manifiesto contra la clave publica embebida en UpdaterService para impedir
        # distribuir un paquete firmado con una clave privada rotada/incorrecta (mismo payload canonico
        # y misma verificacion ECDsa P-256 + SHA-256 que UpdateSignatureVerifier.cs).
        # System.Text.Json preserva los strings ISO exactos (ConvertFrom-Json convierte issuedAtUtc a DateTime
        # y alteraria el payload canonico); mismo parseo fail-closed que UpdateSignatureVerifier.cs.
        $manifest = @{}
        try {
            $manifestDoc = [System.Text.Json.JsonDocument]::Parse([System.IO.File]::ReadAllText($manifestPath))
        } catch {
            throw "build-release abortado: no se pudo leer o interpretar el manifiesto firmado '$manifestPath': $($_.Exception.Message)"
        }
        try {
            $manifestRoot = $manifestDoc.RootElement
            if ($manifestRoot.ValueKind -ne [System.Text.Json.JsonValueKind]::Object) {
                throw "build-release abortado: el manifiesto firmado '$manifestPath' no es un objeto JSON."
            }
            foreach ($field in @('version', 'fileName', 'sha256', 'issuedAtUtc', 'signatureBase64')) {
                $manifestValue = [System.Text.Json.JsonElement]::new()
                if ($manifestRoot.TryGetProperty($field, [ref]$manifestValue) -and $manifestValue.ValueKind -eq [System.Text.Json.JsonValueKind]::String) {
                    $manifest[$field] = $manifestValue.GetString()
                }
                if ([string]::IsNullOrWhiteSpace([string]$manifest[$field])) {
                    throw "build-release abortado: el manifiesto '$manifestPath' no contiene el campo obligatorio '$field'."
                }
            }
        } finally {
            $manifestDoc.Dispose()
        }
        $packageFileName = [System.IO.Path]::GetFileName($updateZipPath)
        if ($manifest.fileName -cne $packageFileName) {
            throw "build-release abortado: el fileName del manifiesto ('$($manifest.fileName)') no coincide con el paquete ('$packageFileName')."
        }
        if ($manifest.version -cne $effectiveVersion) {
            throw "build-release abortado: la version del manifiesto ('$($manifest.version)') no coincide con la version efectiva ('$effectiveVersion')."
        }
        if ($manifest.sha256 -notmatch '^[0-9A-Fa-f]{64}$' -or $manifest.sha256 -ine $updateZipSha256) {
            throw "build-release abortado: el sha256 del manifiesto ('$($manifest.sha256)') no coincide con el SHA-256 real del paquete ('$updateZipSha256')."
        }
        if ($manifest.version -match '[\r\n]' -or $manifest.fileName -match '[\r\n]' -or $manifest.sha256 -match '[\r\n]' -or $manifest.issuedAtUtc -match '[\r\n]') {
            throw "build-release abortado: el manifiesto '$manifestPath' contiene saltos de linea en un campo canonico."
        }

        $updaterPublicKeyPath = Join-Path $rootDir "UpdaterService\Keys\updater-public.pem"
        if (-not (Test-Path -LiteralPath $updaterPublicKeyPath -PathType Leaf)) {
            throw "build-release abortado: no se encontro la clave publica embebida '$updaterPublicKeyPath' para verificar el manifiesto firmado."
        }
        $updaterPublicKeyPem = [System.IO.File]::ReadAllText($updaterPublicKeyPath)
        if ($updaterPublicKeyPem.IndexOf('PLACEHOLDER_REPLACE_WITH_RELEASE_PUBLIC_KEY', [System.StringComparison]::Ordinal) -ge 0) {
            throw "build-release abortado: '$updaterPublicKeyPath' sigue siendo el placeholder; no se puede verificar el manifiesto firmado '$manifestPath'."
        }
        $canonicalPayload = @('v1', $manifest.version, $manifest.fileName, $manifest.sha256, $manifest.issuedAtUtc) -join "`n"
        $ecdsa = [System.Security.Cryptography.ECDsa]::Create()
        try {
            $ecdsa.ImportFromPem($updaterPublicKeyPem)
            $signatureValid = $ecdsa.VerifyData(
                [System.Text.Encoding]::UTF8.GetBytes($canonicalPayload),
                [System.Convert]::FromBase64String($manifest.signatureBase64),
                [System.Security.Cryptography.HashAlgorithmName]::SHA256)
        } catch {
            throw "build-release abortado: fallo la verificacion ECDsa de '$manifestPath' contra '$updaterPublicKeyPath': $($_.Exception.Message)"
        } finally {
            $ecdsa.Dispose()
        }
        if (-not $signatureValid) {
            throw "build-release abortado: la firma ECDsa P-256 del manifiesto '$manifestPath' no es valida contra '$updaterPublicKeyPath' (clave privada rotada o incorrecta)."
        }
        Write-Host "Firma del manifiesto verificada OK contra UpdaterService/Keys/updater-public.pem." -ForegroundColor Green
    } elseif ($RequireSignedUpdate) {
        throw "build-release abortado: -RequireSignedUpdate exige -UpdaterSigningKeyPath (-SigningKeyPath) o UPDATER_SIGNING_PRIVATE_KEY."
    } elseif ($AllowUnsignedUpdate) {
        Write-Host "ADVERTENCIA (-AllowUnsignedUpdate): backend-update.zip generado SIN manifiesto firmado (.sig.json). Solo apto para desarrollo local: UpdaterService rechazara paquetes sin firma en produccion ('Falta el manifiesto firmado')." -ForegroundColor Yellow
    } else {
        throw "build-release abortado: falta la clave privada de firma (-UpdaterSigningKeyPath / -SigningKeyPath o UPDATER_SIGNING_PRIVATE_KEY). Use -AllowUnsignedUpdate solo para compilaciones locales sin firma."
    }

    # 8.80-F3/F4 (IMP-1): smoke de migracion "desde cero" opcional en el release. Si
    # TEST_POSTGRES_CONNECTION esta definida, se ejecutan los smokes MigratedSchema
    # (incl. el de BD vacia) ANTES de empaquetar; si fallan, se aborta. Valor por defecto
    # se toma de .env cuando exista.
    $testConn = $env:TEST_POSTGRES_CONNECTION
    if (-not $testConn) {
        $envFile = Join-Path $rootDir ".env"
        if (Test-Path $envFile) {
            $envLine = Get-Content $envFile | Where-Object { $_ -match '^TEST_POSTGRES_CONNECTION=' } | Select-Object -First 1
            if ($envLine) {
                $testConn = ($envLine -split '=', 2)[1].Trim('"').Trim()
            }
        }
    }
    if ($testConn) {
        Write-Host "[8/8] Ejecutando smoke de migracion (IMP-1 / MigratedSchema) contra TEST_POSTGRES_CONNECTION..." -ForegroundColor Cyan
        $env:TEST_POSTGRES_CONNECTION = $testConn
        $psCmd = Get-Command pwsh -ErrorAction SilentlyContinue
        if (-not $psCmd) { $psCmd = Get-Command powershell -ErrorAction SilentlyContinue }
        if (-not $psCmd) {
            throw "build-release abortado: no se encontró pwsh ni powershell en PATH para ejecutar Run-FocusedTests.ps1."
        }
        & $psCmd.Source -NoProfile -ExecutionPolicy Bypass -File (Join-Path $rootDir "scripts\Run-FocusedTests.ps1") `
            -Filter "FullyQualifiedName~MigratedSchema" `
            -Configuration Release `
            -NoBuild `
            -TestHangSeconds 30 `
            -HardTimeoutSeconds 180
        if ($LASTEXITCODE -ne 0) {
            throw "build-release abortado: el smoke de migracion (IMP-1/MigratedSchema) fallo en el release."
        }
        Write-Host "Smoke de migracion OK." -ForegroundColor Green
    } else {
        Write-Host "[8/8] Smoke de migracion omitido (TEST_POSTGRES_CONNECTION no definida)." -ForegroundColor Yellow
    }

    # ISCC_PATH sigue siendo la fuente principal; si no está definido, se autodetecta
    # Inno Setup 7/6 para que el pipeline no omita el instalador en un puesto estándar.
    $iscc = $env:ISCC_PATH
    if (-not $iscc -or -not (Test-Path $iscc)) {
        $programFiles = [Environment]::GetFolderPath('ProgramFiles')
        $programFilesX86 = [Environment]::GetFolderPath('ProgramFilesX86')
        $isccCandidates = @()
        if ($programFiles) {
            $isccCandidates += Join-Path $programFiles 'Inno Setup 7\ISCC.exe'
            $isccCandidates += Join-Path $programFiles 'Inno Setup 6\ISCC.exe'
        }
        if ($programFilesX86) {
            $isccCandidates += Join-Path $programFilesX86 'Inno Setup 7\ISCC.exe'
            $isccCandidates += Join-Path $programFilesX86 'Inno Setup 6\ISCC.exe'
        }
        $iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if ($SkipInstaller) {
        Write-Host "Instalador omitido (-SkipInstaller): publish/ listo para compilar con ISCC en forma manual." -ForegroundColor Yellow
    } elseif ($iscc -and (Test-Path $iscc)) {
        $setupIss = Join-Path $rootDir "installer\setup.iss"

        $nssmPath = Join-Path $rootDir "installer\nssm.exe"
        if (-not (Test-Path $nssmPath)) {
            $downloadNssmScript = Join-Path $rootDir "installer\download-nssm.ps1"
            if (-not (Test-Path $downloadNssmScript)) {
                throw "ABORTANDO: No se encontró '$nssmPath' ni '$downloadNssmScript'."
            }
            Write-Host "installer\nssm.exe no presente; obteniendo NSSM verificado..." -ForegroundColor Cyan
            if (-not [string]::IsNullOrWhiteSpace($NssmLocalCachePath)) {
                & $downloadNssmScript -LocalCachePath $NssmLocalCachePath
            } else {
                & $downloadNssmScript
            }
            if (-not (Test-Path $nssmPath)) {
                throw "ABORTANDO: installer\nssm.exe sigue ausente tras ejecutar download-nssm.ps1."
            }
        }

        $nssmHash = (Get-FileHash -Path $nssmPath -Algorithm SHA256).Hash
        $expectedHash = "F689EE9AF94B00E9E3F0BB072B34CAAF207F32DCB4F5782FC9CA351DF9A06C97"
        if ($nssmHash -ne $expectedHash) {
            throw "ABORTANDO: El hash de nssm.exe ($nssmHash) no coincide con el esperado ($expectedHash)."
        }
        Write-Host "Hash de nssm.exe verificado OK." -ForegroundColor Green

        $installerOutput = Join-Path $rootDir "dist_installer"
        New-Item -ItemType Directory -Path $installerOutput -Force | Out-Null
        $isccArgs = @("/O$installerOutput", "/DMyAppVersion=$effectiveVersion")
        # ISCC.exe no publica FileVersion (0.0.0.0); se detecta por su ruta estándar
        # y, si hace falta, por la cabecera de /?.
        $isccMajor = 7
        if ($iscc -match 'Inno Setup\s+(\d+)') {
            $isccMajor = [int]$Matches[1]
        } else {
            $isccHeader = (& $iscc /? 2>&1 | Select-Object -First 1) -join ' '
            if ($isccHeader -match 'Inno Setup\s+(\d+)') {
                $isccMajor = [int]$Matches[1]
            }
        }
        if ($isccMajor -lt 7) {
            # Inno Setup 6 aún acepta LZMAUseSeparateProcess; Inno 7 lo ignora y avisa.
            $isccArgs += '-DInnoSetup6=1'
        }
        if ($Fast) {
            $isccArgs += '-DFastBuild=1'
            Write-Host "Compilando instalador con Inno Setup (ISCC, FastBuild=zip/1)..." -ForegroundColor Cyan
        } else {
            Write-Host "Compilando instalador con Inno Setup (ISCC, lzma2/fast)..." -ForegroundColor Cyan
        }
        $isccArgs += $setupIss
        & $iscc @isccArgs
        if ($LASTEXITCODE -ne 0) {
            throw "iscc.exe fallo al compilar el instalador (codigo $LASTEXITCODE)."
        }
        $builtInstaller = Get-ChildItem $installerOutput -Filter *.exe | Select-Object -First 1
        if ($builtInstaller -and -not (Invoke-AuthenticodeSign -FilePath $builtInstaller.FullName -Description "Instalador")) {
            Write-Host "Firma Authenticode del instalador omitida: configure SIGNTOOL_PATH y CODE_SIGNING_PFX (opcional)." -ForegroundColor Yellow
        }
    } else {
        Write-Host "ISCC no configurado (env ISCC_PATH); se omite la compilacion del instalador." -ForegroundColor Yellow
    }

    Write-Host "=== Publicación Autónoma completada exitosamente ===" -ForegroundColor Green
} finally {
    if ($lockStream) {
        $lockStream.Dispose()
        Remove-Item $lockPath -ErrorAction SilentlyContinue
    }
}
