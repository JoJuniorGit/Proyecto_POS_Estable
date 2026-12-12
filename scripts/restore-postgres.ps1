# =====================================================================
# restore-postgres.ps1 — Restauración controlada de un volcado del POS
# =====================================================================
# Handoff 07 (4.1): restore reproducible del hub. A diferencia del backup,
# esta operación es DESTRUCTIVA: pg_restore corre con --clean --if-exists,
# por lo que exige -Force de forma explícita.
#
# - Credenciales desde BackendAPI\secrets.json (nunca por línea de comandos).
# - Detiene PosBackendService (si está corriendo) y lo reinicia al final.
# - Crea la base si no existe y restaura en UNA transacción
#   (--single-transaction); si algo falla, la base queda como estaba.
# - Verifica que __EFMigrationsHistory exista y tenga filas.
#
# Uso:
#   powershell -ExecutionPolicy Bypass -File restore-postgres.ps1 `
#     -DumpFile "C:\Backups\CommandCenter\CommandCenterDb_20261209_030000.dump" -Force
#
# Rollback: restaurar el volcado previo con este mismo script (ver
# docs/INSTALLATION-advanced.md §8 y §10).
# =====================================================================

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$DumpFile,
    [string]$ConnectionString = "",
    [string]$SecretsFile = "",
    [string]$Database = "",
    [string]$ServiceName = "PosBackendService",
    [switch]$SkipServiceControl,
    [switch]$Force,
    [string]$PgRestorePath = ""
)

$ErrorActionPreference = "Stop"

function Write-Log([string]$message, [string]$level = "INFO") {
    $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss.fff"
    Write-Host "[$timestamp] [$level] $message"
}

if (-not $Force) {
    throw "Restore destructivo: pg_restore usa --clean --if-exists y reemplaza los objetos de la base. Repita con -Force para confirmar."
}

if (-not (Test-Path -LiteralPath $DumpFile)) {
    throw "No existe el volcado: $DumpFile"
}
$dumpItem = Get-Item -LiteralPath $DumpFile
if ($dumpItem.Length -le 0) {
    throw "El volcado está vacío: $DumpFile"
}

# ---------------------------------------------------------------------
# 1. Resolución de la cadena de conexión (misma regla que backup-postgres.ps1)
# ---------------------------------------------------------------------
if ([string]::IsNullOrWhiteSpace($ConnectionString)) {
    if ([string]::IsNullOrWhiteSpace($SecretsFile)) {
        $SecretsFile = Join-Path (Split-Path -Path $PSScriptRoot -Parent) "BackendAPI\secrets.json"
    }
    if (Test-Path -LiteralPath $SecretsFile) {
        try {
            $secrets = Get-Content -Raw -LiteralPath $SecretsFile | ConvertFrom-Json
            $ConnectionString = $secrets.ConnectionStrings.DefaultConnection
            if ([string]::IsNullOrWhiteSpace($ConnectionString)) {
                $ConnectionString = $secrets."ConnectionStrings__DefaultConnection"
            }
            Write-Log "Cadena de conexión leída de $SecretsFile (sin exponer credenciales)."
        } catch {
            throw "No se pudo leer ${SecretsFile}: $($_.Exception.Message)"
        }
    }
}

if ([string]::IsNullOrWhiteSpace($ConnectionString)) {
    throw "No se pudo resolver la cadena de conexión: use -ConnectionString o garantice la existencia de BackendAPI\secrets.json."
}

function Get-SecretPart([string]$connString, [string]$name) {
    foreach ($part in $connString -split ';') {
        if ($part -match "^$([regex]::Escape($name))\s*=\s*(.*)$") {
            return $Matches[1].Trim()
        }
    }
    return ""
}

$csHost = Get-SecretPart $ConnectionString "Host"
$csPort = Get-SecretPart $ConnectionString "Port"
$csDb   = Get-SecretPart $ConnectionString "Database"
$csUser = Get-SecretPart $ConnectionString "Username"
$csPass = Get-SecretPart $ConnectionString "Password"

if ([string]::IsNullOrWhiteSpace($csHost) -or [string]::IsNullOrWhiteSpace($csDb)) {
    throw "La cadena de conexión no contiene Host o Database."
}
if ([string]::IsNullOrWhiteSpace($csPort)) { $csPort = "5432" }
if (-not [string]::IsNullOrWhiteSpace($Database)) { $csDb = $Database }

# ---------------------------------------------------------------------
# 2. Localización de pg_restore / psql / createdb
# ---------------------------------------------------------------------
if ([string]::IsNullOrWhiteSpace($PgRestorePath)) {
    $cmd = Get-Command pg_restore -ErrorAction SilentlyContinue
    if ($cmd) {
        $PgRestorePath = $cmd.Source
    } else {
        # Handoff 07-C: PostgreSQL local del hub vive en {app}\PostgreSQL y este
        # script en {app}\tools; el bin local queda en ..\PostgreSQL\bin.
        $localPgBin = Join-Path (Split-Path -Path $PSScriptRoot -Parent) "PostgreSQL\bin"
        $candidates = @(
            (Join-Path $localPgBin "pg_restore.exe"),
            "C:\Program Files\PostgreSQL\18\bin\pg_restore.exe",
            "C:\Program Files\PostgreSQL\17\bin\pg_restore.exe",
            "C:\Program Files\PostgreSQL\16\bin\pg_restore.exe",
            "C:\Program Files\PostgreSQL\15\bin\pg_restore.exe"
        )
        $PgRestorePath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
}
if (-not (Test-Path -LiteralPath $PgRestorePath)) {
    throw "pg_restore.exe no encontrado. Proporcione -PgRestorePath."
}
$pgBin = Split-Path -Path $PgRestorePath -Parent
$psqlPath = Join-Path $pgBin "psql.exe"
$createdbPath = Join-Path $pgBin "createdb.exe"
if (-not (Test-Path -LiteralPath $psqlPath)) {
    throw "psql.exe no encontrado junto a pg_restore.exe ($pgBin)."
}

# ---------------------------------------------------------------------
# 3. Servicio del hub fuera de línea durante el restore
# ---------------------------------------------------------------------
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
$serviceWasRunning = ($null -ne $service) -and ($service.Status -eq "Running")

$previousPgPassword = $env:PGPASSWORD
$restoreFailed = $false
try {
    # El stop va DENTRO del bloque protegido: si Stop-Service o WaitForStatus
    # fallan/timeout, el finally reinicia el servicio en vez de dejar el hub abajo.
    if ($serviceWasRunning -and -not $SkipServiceControl) {
        Write-Log "Deteniendo el servicio '$ServiceName' para evitar conexiones abiertas..."
        Stop-Service -Name $ServiceName -Force
        (Get-Service -Name $ServiceName).WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
    }

    $env:PGPASSWORD = $csPass

    # -----------------------------------------------------------------
    # 4. Crear la base si no existe (pg_restore no crea bases por defecto)
    # -----------------------------------------------------------------
    $dbSqlLiteral = $csDb.Replace("'", "''")
    $existsRaw = & $psqlPath -h $csHost -p $csPort -U $csUser -d postgres -tAc "SELECT 1 FROM pg_database WHERE datname = '$dbSqlLiteral'"
    $dbExists = ($LASTEXITCODE -eq 0) -and ((($existsRaw | Out-String).Trim()) -eq "1")
    if (-not $dbExists) {
        Write-Log "Base '$csDb' no existe; creándola..."
        & $createdbPath -h $csHost -p $csPort -U $csUser $csDb
        if ($LASTEXITCODE -ne 0) {
            throw "createdb falló con código $LASTEXITCODE."
        }
    }

    # -----------------------------------------------------------------
    # 5. Restore atómico (--single-transaction): todo o nada
    # -----------------------------------------------------------------
    Write-Log "Restaurando $DumpFile en '$csDb'..."
    & $PgRestorePath --clean --if-exists --no-owner --single-transaction `
        -h $csHost -p $csPort -U $csUser -d $csDb $DumpFile
    if ($LASTEXITCODE -ne 0) {
        throw "pg_restore falló con código $LASTEXITCODE. La base conserva su estado previo (transacción única)."
    }

    # -----------------------------------------------------------------
    # 6. Verificación mínima: historial de migraciones EF presente
    # -----------------------------------------------------------------
    $migrationCount = & $psqlPath -h $csHost -p $csPort -U $csUser -d $csDb -tAc 'SELECT COUNT(*) FROM "__EFMigrationsHistory";'
    if ($LASTEXITCODE -ne 0) {
        throw "La verificación de __EFMigrationsHistory falló (código $LASTEXITCODE)."
    }
    $countText = ($migrationCount | Out-String).Trim()
    if ($countText -notmatch '^\d+$' -or [int]$countText -lt 1) {
        throw "El restore no dejó un historial de migraciones válido (valor: '$countText')."
    }
    Write-Log "Restore completado. Migraciones aplicadas en el volcado: $countText." "SUCCESS"
} catch {
    $restoreFailed = $true
    throw
} finally {
    $env:PGPASSWORD = $previousPgPassword
    if ($serviceWasRunning -and -not $SkipServiceControl) {
        $current = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if ($null -eq $current) {
            Write-Log "El servicio '$ServiceName' no existe; no se puede reiniciar." "WARN"
        } elseif ($current.Status -eq "Running") {
            Write-Log "El servicio '$ServiceName' sigue en ejecución." "INFO"
        } else {
            Write-Log "Reiniciando el servicio '$ServiceName'..."
            try {
                Start-Service -Name $ServiceName
                (Get-Service -Name $ServiceName).WaitForStatus("Running", [TimeSpan]::FromSeconds(30))
                Write-Log "Servicio '$ServiceName' reiniciado." "SUCCESS"
            } catch {
                Write-Log "El servicio '$ServiceName' no reinició: $($_.Exception.Message). Inícielo manualmente." "WARN"
            }
        }
    }
    if ($restoreFailed) {
        Write-Log "Restore FALLIDO. La base no se modificó si pg_restore usó --single-transaction." "ERROR"
    }
}

exit 0
