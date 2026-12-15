<#
.SYNOPSIS
    Script local de emergencia para restaurar un respaldo binario (.dump) de CommandCenter POS.
.DESCRIPTION
    Ejecutable unicamente en el servidor local como Administrador:
    1. Valida de forma fail-closed el archivo de respaldo y su SHA-256 contra backup-history.jsonl
       (aborta si falta el manifiesto, es ilegible o no hay registro, salvo -AllowUnverifiedBackup; nunca omite mismatch de hash).
    2. Toma un respaldo de seguridad previo de la base actual antes de modificar nada.
    3. Detiene el servicio PosBackendService esperando estado Stopped.
    4. Termina conexiones activas y ejecuta pg_restore (--clean --if-exists --no-owner --no-privileges --exit-on-error).
    5. Reinicia PosBackendService y verifica /health antes de devolver codigo 0.
#>
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$BackupFile,

    [switch]$Force,

    [switch]$AllowUnverifiedBackup,

    [string]$InstallDir = "",

    [string]$ServiceName = "PosBackendService",

    [string]$HealthUrl = "http://localhost:5000/health",

    [string]$PostgresBinPath = ""
)

$ErrorActionPreference = "Stop"

function Resolve-PgTool {
    param(
        [Parameter(Mandatory = $true)][string]$ToolName,
        [string]$ExplicitBinPath,
        [string]$RootInstallDir
    )

    $candidates = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($ExplicitBinPath)) {
        $candidates.Add((Join-Path $ExplicitBinPath $ToolName))
    }
    if (-not [string]::IsNullOrWhiteSpace($RootInstallDir)) {
        $candidates.Add((Join-Path $RootInstallDir "tools\postgres\$ToolName"))
        $candidates.Add((Join-Path $RootInstallDir "BackendAPI\tools\postgres\$ToolName"))
    }
    $pgRoot = "C:\Program Files\PostgreSQL"
    if (Test-Path $pgRoot) {
        $dirs = Get-ChildItem -Path $pgRoot -Directory | Sort-Object {
            $n = 0
            if ([int]::TryParse($_.Name, [ref]$n)) { $n } else { -1 }
        } -Descending
        foreach ($d in $dirs) {
            $candidates.Add((Join-Path $d.FullName "bin\$ToolName"))
        }
    }
    $cmd = Get-Command $ToolName -ErrorAction SilentlyContinue
    if ($cmd) { $candidates.Add($cmd.Source) }

    foreach ($c in $candidates) {
        if (Test-Path $c) { return $c }
    }
    throw "No se encontro la herramienta '$ToolName'. Especifique -PostgresBinPath o instale herramientas cliente de PostgreSQL 18."
}

function Parse-ConnectionString {
    param([Parameter(Mandatory = $true)][string]$ConnString)

    # DbConnectionStringBuilder (en vez de dividir por ';'): las contraseñas con ';'
    # entrecomillados no se truncan y las claves se resuelven sin ambigüedad.
    $csBuilder = New-Object System.Data.Common.DbConnectionStringBuilder
    $csBuilder.GetType().GetProperty("ConnectionString").SetValue($csBuilder, $ConnString)

    $resolveValue = {
        param([string[]]$Keys, [string]$DefaultValue, [bool]$TrimValue = $true)
        foreach ($key in $Keys) {
            if ($csBuilder.ContainsKey($key)) {
                $val = [string]$csBuilder[$key]
                if ($TrimValue) {
                    if (-not [string]::IsNullOrWhiteSpace($val)) {
                        return $val.Trim()
                    }
                }
                else {
                    return $val
                }
            }
        }
        return $DefaultValue
    }

    return [PSCustomObject]@{
        Host     = & $resolveValue @('Host', 'Server') 'localhost' $true
        Port     = & $resolveValue @('Port') '5432' $true
        Database = & $resolveValue @('Database') '' $true
        Username = & $resolveValue @('Username', 'User Id') 'postgres' $true
        Password = & $resolveValue @('Password', 'Pwd') '' $false
    }
}

$originalPgPassword = $env:PGPASSWORD
try {
    if ([string]::IsNullOrWhiteSpace($InstallDir)) {
        $InstallDir = Split-Path -Parent $PSScriptRoot
    }

    $resolvedBackup = (Resolve-Path -Path $BackupFile).Path
    if (-not (Test-Path $resolvedBackup -PathType Leaf)) {
        throw "El archivo de respaldo no existe: $BackupFile"
    }

    Write-Host "[1/6] Validando integridad SHA-256 de '$resolvedBackup'..." -ForegroundColor Cyan
    $actualHash = (Get-FileHash -Path $resolvedBackup -Algorithm SHA256).Hash.ToLowerInvariant()
    $backupDir = Split-Path -Parent $resolvedBackup
    $backupName = Split-Path -Leaf $resolvedBackup
    $journalPath = Join-Path $backupDir "backup-history.jsonl"

    $matchedLine = $null
    $verificationFailureReason = $null

    if (-not (Test-Path -LiteralPath $journalPath -PathType Leaf)) {
        $verificationFailureReason = "No se encontro el manifiesto de integridad '$journalPath'."
    } else {
        try {
            $journalLines = [System.IO.File]::ReadAllLines($journalPath, [System.Text.Encoding]::UTF8)
            foreach ($line in $journalLines) {
                if ([string]::IsNullOrWhiteSpace($line)) {
                    continue
                }
                try {
                    $entry = $line | ConvertFrom-Json -ErrorAction Stop
                } catch {
                    continue
                }
                if ($entry -and ($entry.PSObject.Properties['fileName']) -and ($entry.PSObject.Properties['sha256Hash']) -and
                    $entry.fileName -eq $backupName -and -not [string]::IsNullOrWhiteSpace([string]$entry.sha256Hash)) {
                    $matchedLine = $entry
                }
            }
            if (-not $matchedLine) {
                $verificationFailureReason = "No existe entrada con sha256Hash para '$backupName' en '$journalPath'."
            }
        } catch {
            $verificationFailureReason = "No se pudo leer el manifiesto de integridad '$journalPath': $($_.Exception.Message)"
        }
    }

    if ($matchedLine) {
        $expectedHash = ([string]$matchedLine.sha256Hash).Trim().ToLowerInvariant()
        if ($expectedHash -ne $actualHash) {
            throw "Fallo de integridad SHA-256: el archivo fue alterado o esta corrupto (esperado=$expectedHash, actual=$actualHash)."
        }
        Write-Host "      SHA-256 verificado contra backup-history.jsonl: OK" -ForegroundColor Green
    } elseif ($AllowUnverifiedBackup) {
        Write-Host "ADVERTENCIA (-AllowUnverifiedBackup): $verificationFailureReason Continuando restauracion sin verificacion contra manifiesto (SHA-256 actual=$actualHash)." -ForegroundColor Yellow
    } else {
        throw "Verificacion de respaldo abortada (fail-closed): $verificationFailureReason Use -AllowUnverifiedBackup solo para restauraciones de emergencia sin manifiesto."
    }

    if (-not $Force) {
        Write-Host ""
        Write-Host "ADVERTENCIA: Esta operacion sobrescribira la base de datos productiva de CommandCenter POS." -ForegroundColor Yellow
        Write-Host "Archivo: $resolvedBackup"
        $confirm = Read-Host "Escriba RESTAURAR para continuar"
        if ($confirm -ne "RESTAURAR") {
            Write-Host "Operacion cancelada por el operador." -ForegroundColor Yellow
            exit 2
        }
    }

    $secretsPath = Join-Path $InstallDir "BackendAPI\secrets.json"
    if (-not (Test-Path $secretsPath)) {
        throw "No se encontro $secretsPath para leer ConnectionStrings:DefaultConnection."
    }
    $secretsJson = Get-Content -Path $secretsPath -Raw | ConvertFrom-Json
    $connString = $secretsJson.ConnectionStrings.DefaultConnection
    if ([string]::IsNullOrWhiteSpace($connString)) {
        throw "ConnectionStrings:DefaultConnection no esta definida en $secretsPath."
    }

    $pg = Parse-ConnectionString -ConnString $connString
    if ([string]::IsNullOrWhiteSpace($pg.Database)) {
        throw "La cadena de conexion no contiene Database."
    }

    $pgDump = Resolve-PgTool -ToolName "pg_dump.exe" -ExplicitBinPath $PostgresBinPath -RootInstallDir $InstallDir
    $pgRestore = Resolve-PgTool -ToolName "pg_restore.exe" -ExplicitBinPath $PostgresBinPath -RootInstallDir $InstallDir
    $psql = $null
    try { $psql = Resolve-PgTool -ToolName "psql.exe" -ExplicitBinPath $PostgresBinPath -RootInstallDir $InstallDir } catch { $psql = $null }

    $env:PGPASSWORD = $pg.Password

    # 2. Respaldo de seguridad previo antes de tocar la BD actual
    $stamp = (Get-Date).ToUniversalTime().ToString("yyyyMMdd_HHmmss")
    $safetyFile = Join-Path $backupDir "pre_restore_safety_${stamp}_utc.dump"
    Write-Host "[2/6] Creando respaldo de seguridad previo en '$safetyFile'..." -ForegroundColor Cyan
    & $pgDump "-Fc" "--no-owner" "--no-privileges" "-f" $safetyFile "-h" $pg.Host "-p" $pg.Port "-U" $pg.Username $pg.Database
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $safetyFile) -or (Get-Item $safetyFile).Length -le 0) {
        throw "Fallo al crear el respaldo de seguridad previo (exit=$LASTEXITCODE). Se aborta antes de tocar la base de datos."
    }
    Write-Host "      Respaldo de seguridad previo OK." -ForegroundColor Green

    # 3. Detener PosBackendService y esperar estado Stopped
    Write-Host "[3/6] Deteniendo servicio '$ServiceName'..." -ForegroundColor Cyan
    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($svc -and $svc.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
        Stop-Service -Name $ServiceName -Force
        $svc.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(60))
    }
    Write-Host "      Servicio detenido." -ForegroundColor Green

    # 4. Terminar conexiones activas y ejecutar pg_restore
    Write-Host "[4/6] Terminando conexiones activas y restaurando con pg_restore..." -ForegroundColor Cyan
    if ($psql) {
        $terminateSql = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$($pg.Database.Replace("'", "''"))' AND pid <> pg_backend_pid();"
        & $psql "-h" $pg.Host "-p" $pg.Port "-U" $pg.Username "-d" "postgres" "-v" "ON_ERROR_STOP=1" "-c" $terminateSql | Out-Null
    }

    & $pgRestore "--clean" "--if-exists" "--no-owner" "--no-privileges" "--exit-on-error" "-h" $pg.Host "-p" $pg.Port "-U" $pg.Username "-d" $pg.Database $resolvedBackup
    if ($LASTEXITCODE -ne 0) {
        throw "pg_restore fallo con codigo $LASTEXITCODE. El respaldo de seguridad previo permanece en '$safetyFile'."
    }
    Write-Host "      Restauracion completada exitosamente." -ForegroundColor Green

    # 5. Reiniciar PosBackendService
    Write-Host "[5/6] Iniciando servicio '$ServiceName'..." -ForegroundColor Cyan
    if ($svc) {
        Start-Service -Name $ServiceName
        $svc.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Running, [TimeSpan]::FromSeconds(60))
    }

    # 6. Verificar /health
    Write-Host "[6/6] Verificando salud en $HealthUrl..." -ForegroundColor Cyan
    $healthy = $false
    for ($i = 0; $i -lt 30; $i++) {
        try {
            $resp = Invoke-RestMethod -Uri $HealthUrl -TimeoutSec 4 -ErrorAction Stop
            if ($resp.status -eq "Healthy" -and $resp.database -eq "Connected") {
                $healthy = $true
                break
            }
        } catch {
            Start-Sleep -Seconds 2
        }
    }

    if (-not $healthy) {
        throw "El servicio reinicio pero $HealthUrl no reporto status=Healthy dentro de 60 segundos."
    }

    Write-Host "RESTAURACION EXITOSA: servicio saludable y base de datos verificada." -ForegroundColor Green
    exit 0
}
catch {
    Write-Error "ERROR EN RESTAURACION: $($_.Exception.Message)"
    exit 1
}
finally {
    $env:PGPASSWORD = $originalPgPassword
}
