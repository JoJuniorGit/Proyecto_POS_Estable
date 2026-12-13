# =====================================================================
# backup-postgres.ps1 — Backup MANUAL / bajo demanda de PostgreSQL
# =====================================================================
# Utilidad CLI para respaldos puntuales (ej. previo a mantenimiento o
# limpieza de datos). NO debe registrarse como tarea programada: los
# respaldos automáticos programados los gestiona únicamente Backend.API
# (DatabaseBackupBackgroundService -> C:\ProgramData\CommandCenterPOS\Backups,
# retención de 90 días, historial BD+JSONL, verificación semanal y estado
# en /api/health/details).
#
# Lee credenciales de BackendAPI\secrets.json (ACL restrictiva) sin
# exponerlas por línea de comandos y guarda los volcados manuales en un
# directorio separado (por defecto C:\Backups\CommandCenter) para no
# interferir con la retención administrada por el servicio.
#
# Uso manual:
#   powershell -ExecutionPolicy Bypass -File backup-postgres.ps1
#   powershell -File backup-postgres.ps1 -BackupDir "D:\Backups" -RetentionDays 21
# =====================================================================

[CmdletBinding()]
param(
    [string]$ConnectionString = "",
    [string]$SecretsFile = "",
    [string]$BackupDir = "C:\Backups\CommandCenter",
    [int]$RetentionDays = 14,
    [string]$PgDumpPath = ""
)

$ErrorActionPreference = "Stop"

function Write-Log([string]$message, [string]$level = "INFO") {
    $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss.fff"
    Write-Host "[$timestamp] [$level] $message"
}

Write-Log "=== Iniciando backup de PostgreSQL ==="

# ---------------------------------------------------------------------
# 1. Resolución de la cadena de conexión (nunca por línea de comandos)
# ---------------------------------------------------------------------
if ([string]::IsNullOrWhiteSpace($ConnectionString)) {
    if ([string]::IsNullOrWhiteSpace($SecretsFile)) {
        # Mismo layout relativo en repositorio y en instalación: {root}\BackendAPI\secrets.json
        $SecretsFile = Join-Path (Split-Path -Path $PSScriptRoot -Parent) "BackendAPI\secrets.json"
    }
    if (Test-Path -LiteralPath $SecretsFile) {
        try {
            $secrets = Get-Content -Raw -LiteralPath $SecretsFile | ConvertFrom-Json
            # 8.29-A1: formato ANIDADO (ConnectionStrings.DefaultConnection) con
            # fallback al formato legacy (claves planas "__").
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

# ---------------------------------------------------------------------
# 2. Parseo seguro de la cadena de conexión
# ---------------------------------------------------------------------
# DbConnectionStringBuilder (en vez de dividir por ';'): las contraseñas con ';'
# entrecomillados no se truncan y las claves se resuelven sin ambigüedad.
# El builder genérico no tiene ctor(string) (solo () y (Boolean)) y PowerShell
# intercepta la asignación de propiedades en tipos IDictionary, por eso la
# ConnectionString se fija por reflexión.
$csBuilder = New-Object System.Data.Common.DbConnectionStringBuilder
$csBuilder.GetType().GetProperty("ConnectionString").SetValue($csBuilder, $ConnectionString)

function Get-SecretPart([System.Data.Common.DbConnectionStringBuilder]$builder, [string]$name) {
    if ($builder.ContainsKey($name)) {
        return [string]$builder[$name]
    }
    return ""
}

$csHost = Get-SecretPart $csBuilder "Host"
$csPort = Get-SecretPart $csBuilder "Port"
$csDb   = Get-SecretPart $csBuilder "Database"
$csUser = Get-SecretPart $csBuilder "Username"
$csPass = Get-SecretPart $csBuilder "Password"

if ([string]::IsNullOrWhiteSpace($csHost) -or [string]::IsNullOrWhiteSpace($csDb)) {
    throw "La cadena de conexión no contiene Host o Database."
}

# ---------------------------------------------------------------------
# 3. Localización de pg_dump (PATH o rutas comunes de instalación)
# ---------------------------------------------------------------------
if ([string]::IsNullOrWhiteSpace($PgDumpPath)) {
    $cmd = Get-Command pg_dump -ErrorAction SilentlyContinue
    if ($cmd) {
        $PgDumpPath = $cmd.Source
    } else {
        $candidates = @(
            "C:\Program Files\PostgreSQL\18\bin\pg_dump.exe",
            "C:\Program Files\PostgreSQL\17\bin\pg_dump.exe",
            "C:\Program Files\PostgreSQL\16\bin\pg_dump.exe",
            "C:\Program Files\PostgreSQL\15\bin\pg_dump.exe"
        )
        $PgDumpPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
}
if (-not (Test-Path -LiteralPath $PgDumpPath)) {
    throw "pg_dump.exe no encontrado. Proporcione -PgDumpPath."
}

# ---------------------------------------------------------------------
# 4. Ejecución del volcado (formato custom + blobs + compresión máxima)
# ---------------------------------------------------------------------
if (-not (Test-Path -LiteralPath $BackupDir)) {
    New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null
    try {
        $acl = Get-Acl -Path $BackupDir
        $acl.SetAccessRuleProtection($true, $false)
        $systemSid = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
        $adminSid = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
        $ruleSystem = New-Object System.Security.AccessControl.FileSystemAccessRule($systemSid, "FullControl", "ContainerInherit,ObjectInherit", "None", "Allow")
        $ruleAdmin = New-Object System.Security.AccessControl.FileSystemAccessRule($adminSid, "FullControl", "ContainerInherit,ObjectInherit", "None", "Allow")
        $acl.ResetAccessRule($ruleSystem)
        $acl.AddAccessRule($ruleAdmin)
        Set-Acl -Path $BackupDir -AclObject $acl
        Write-Log "ACL restrictiva aplicada a $BackupDir (SYSTEM/Administradores)."
    } catch {
        Write-Log "Aviso al aplicar ACL sobre ${BackupDir}: $($_.Exception.Message)" "WARN"
    }
}
$stamp = Get-Date -Format "yyyyMMdd_HHmmss"
$dumpFile = Join-Path $BackupDir "$($csDb)_$stamp.dump"

Write-Log "pg_dump: $PgDumpPath"
Write-Log "Destino: $dumpFile"

$previousPgPassword = $env:PGPASSWORD
try {
    $env:PGPASSWORD = $csPass
    $portArg = "5432"
    if (-not [string]::IsNullOrWhiteSpace($csPort)) { $portArg = $csPort }
    $args = @(
        "-h", $csHost,
        "-p", $portArg,
        "-U", $csUser,
        "-d", $csDb,
        "-F", "c",
        "-b",
        "-Z", "9",
        "-f", $dumpFile
    )
    & $PgDumpPath @args
    if ($LASTEXITCODE -ne 0) {
        throw "pg_dump falló con código $LASTEXITCODE. No se creó el archivo. La base de datos queda intacta."
    }

    $size = (Get-Item -LiteralPath $dumpFile).Length
    Write-Log ("Backup completado: {0:N1} MB -> {1}" -f ($size / 1MB), $dumpFile) "SUCCESS"
} finally {
    $env:PGPASSWORD = $previousPgPassword
}

# ---------------------------------------------------------------------
# 5. Retención: elimina respaldos vencidos conservando solo .dump
# ---------------------------------------------------------------------
$cutoff = (Get-Date).AddDays(-$RetentionDays)
$expired = @(Get-ChildItem -LiteralPath $BackupDir -Filter "*.dump" -ErrorAction SilentlyContinue |
    Where-Object { $_.LastWriteTime -lt $cutoff })
foreach ($file in $expired) {
    Remove-Item -LiteralPath $file.FullName -Force
    Write-Log "Retención: eliminado $($file.Name) (más de $RetentionDays días)." "INFO"
}

Write-Log ("=== Backup finalizado. Total respaldos actuales: {0} ===" -f (@(Get-ChildItem -LiteralPath $BackupDir -Filter "*.dump" -ErrorAction SilentlyContinue).Count)) "SUCCESS"
exit 0