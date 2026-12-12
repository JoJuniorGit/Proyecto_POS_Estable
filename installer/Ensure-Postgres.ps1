# =====================================================================
# Ensure-Postgres.ps1 — PostgreSQL 16 local del hub (handoff 07-C)
# =====================================================================
# Ejecutado por setup.iss en PrepareToInstall, antes de copiar los archivos de la
# aplicación. Deja PostgreSQL operativo y devuelve la contraseña efectiva del
# superusuario en -PasswordOutFile (contraseña desnuda, sin prefijo), para que
# setup.iss escriba secrets.json.
#
# Contrato:
#   - Idempotente: si ya hay PostgreSQL 16 local, servicio o base, los reutiliza.
#   - Descarga verificada por setup.iss (SHA-256); este script revalida el archivo
#     antes de ejecutarlo.
#   - Instala en {InstallDir}\PostgreSQL con datadir {InstallDir}\PostgreSQL\data.
#   - Crea la base indicada si falta y verifica SELECT 1.
#   - Nunca imprime la contraseña en el log.
#
# Uso normal (lo invoca setup.iss):
#   powershell -File Ensure-Postgres.ps1 -InstallDir "C:\...\Sistema POS" `
#     -SuperPassword <hex> -PasswordOutFile <tmp> -InstallerPath <tmp>\postgresql.exe `
#     -ExpectedSha256 <hash>
#
# Uso de diagnóstico:
#   powershell -File Ensure-Postgres.ps1 -ValidateInstallerOnly `
#     -InstallerPath <exe> -ExpectedSha256 <hash>
# =====================================================================

[CmdletBinding()]
param(
    [string]$InstallDir = "",
    [string]$ServiceName = "postgresql-x64-16",
    [int]$Port = 5432,
    [string]$Database = "CommandCenterDb",
    [string]$SuperPassword = "",
    [string]$PasswordOutFile = "",
    [string]$InstallerPath = "",
    [string]$ExpectedSha256 = "",
    [string]$StateFile = "",
    [string]$LogFile = "",
    # Permite apuntar a una instalación portable en pruebas; si se omite, se
    # descubre el psql por {InstallDir}, registro de EDB o PATH.
    [string]$PgBinDir = "",
    # Pruebas: no instalar si no hay servidor local.
    [switch]$NoInstall,
    # Pruebas: usar un servidor ya iniciado sin tocar el servicio de Windows
    # (por ejemplo, un clúster portable en un puerto alternativo).
    [switch]$SkipServiceControl,
    # Diagnóstico: solo verifica el archivo descargado y el SHA-256.
    [switch]$ValidateInstallerOnly
)

$ErrorActionPreference = "Stop"

function Write-Log([string]$Message, [string]$Level = "INFO") {
    $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss.fff"
    $line = "[$timestamp] [$Level] $Message"
    Write-Host $line
    if (-not [string]::IsNullOrWhiteSpace($LogFile)) {
        try {
            $logDir = Split-Path -Parent $LogFile
            if ($logDir -and -not (Test-Path -LiteralPath $logDir)) {
                New-Item -ItemType Directory -Force -Path $logDir | Out-Null
            }
            Add-Content -LiteralPath $LogFile -Value $line -Encoding utf8
        } catch {
            # El log no es crítico para completar la instalación.
        }
    }
}

function Assert-InstallerHash {
    if ([string]::IsNullOrWhiteSpace($InstallerPath)) {
        throw "No se indicó el instalador de PostgreSQL (-InstallerPath)."
    }
    if (-not (Test-Path -LiteralPath $InstallerPath)) {
        throw "No se encontró el instalador de PostgreSQL: $InstallerPath"
    }
    if ([string]::IsNullOrWhiteSpace($ExpectedSha256)) {
        throw "Falta -ExpectedSha256: el instalador no se ejecuta sin verificación SHA-256."
    }
    $actual = (Get-FileHash -LiteralPath $InstallerPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $expected = $ExpectedSha256.Trim().ToLowerInvariant()
    if ($actual -ne $expected) {
        throw "SHA-256 del instalador de PostgreSQL no coincide. Esperado: $expected; obtenido: $actual. Descarga corrupta o URL alterada; reintente."
    }
    Write-Log "SHA-256 del instalador PostgreSQL verificado: $actual"
}

function Write-ProtectedText([string]$Path, [string]$Text) {
    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw "Ruta de archivo protegido vacía."
    }
    $dir = Split-Path -Parent $Path
    if ($dir -and -not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Force -Path $dir | Out-Null
    }

    $security = New-Object System.Security.AccessControl.FileSecurity
    $security.SetAccessRuleProtection($true, $false)
    $systemSid = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
    $adminSid = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
    $security.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($systemSid, "FullControl", "None", "None", "Allow")))
    $security.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($adminSid, "FullControl", "None", "None", "Allow")))

    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $bytes = $utf8.GetBytes($Text)
    $stream = New-Object System.IO.FileStream($Path, [System.IO.FileMode]::Create, [System.Security.AccessControl.FileSystemRights]::Write, [System.IO.FileShare]::None, 4096, [System.IO.FileOptions]::None, $security)
    try {
        $stream.Write($bytes, 0, $bytes.Length)
        $stream.Flush()
    } finally {
        $stream.Close()
    }
}

function Get-RegistryPostgresEntries {
    $entries = @()
    foreach ($root in @('HKLM:\SOFTWARE\PostgreSQL\Installations', 'HKLM:\SOFTWARE\WOW6432Node\PostgreSQL\Installations')) {
        if (-not (Test-Path $root)) { continue }
        foreach ($key in @(Get-ChildItem -Path $root -ErrorAction SilentlyContinue)) {
            try {
                $props = Get-ItemProperty -LiteralPath $key.PSPath -ErrorAction Stop
                $entries += [pscustomobject]@{
                    BaseDirectory = [string]$props.'Base Directory'
                    DataDirectory = [string]$props.'Data Directory'
                    ServiceId     = [string]$props.'Service ID'
                }
            } catch {
                # Clave incompleta: se ignora.
            }
        }
    }
    return $entries
}

function Get-PsqlPath {
    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace($PgBinDir)) {
        $candidates += (Join-Path $PgBinDir 'psql.exe')
    }
    if (-not [string]::IsNullOrWhiteSpace($InstallDir)) {
        $candidates += (Join-Path $InstallDir 'PostgreSQL\bin\psql.exe')
    }
    foreach ($entry in @(Get-RegistryPostgresEntries)) {
        if ($entry.ServiceId -and ($entry.ServiceId -ne $ServiceName)) { continue }
        if (-not [string]::IsNullOrWhiteSpace($entry.BaseDirectory)) {
            $candidates += (Join-Path $entry.BaseDirectory 'bin\psql.exe')
        }
    }
    $cmd = Get-Command psql -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += $cmd.Source }

    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) {
            return $candidate
        }
    }
    return $null
}

function Get-DataDir {
    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace($PgBinDir)) {
        $prefix = Split-Path -Parent $PgBinDir
        if ($prefix) {
            $candidates += (Join-Path $prefix 'data')
            $parent = Split-Path -Parent $prefix
            if ($parent) { $candidates += (Join-Path $parent 'data') }
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($InstallDir)) {
        $candidates += (Join-Path $InstallDir 'PostgreSQL\data')
    }
    foreach ($entry in @(Get-RegistryPostgresEntries)) {
        if ($entry.ServiceId -and ($entry.ServiceId -ne $ServiceName)) { continue }
        if (-not [string]::IsNullOrWhiteSpace($entry.DataDirectory)) {
            $candidates += $entry.DataDirectory
        }
        if (-not [string]::IsNullOrWhiteSpace($entry.BaseDirectory)) {
            $candidates += (Join-Path $entry.BaseDirectory 'data')
        }
    }

    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath (Join-Path $candidate 'PG_VERSION'))) {
            return $candidate
        }
    }
    return $null
}

function Test-TcpPortListening([int]$TcpPort) {
    try {
        $listener = Get-NetTCPConnection -LocalPort $TcpPort -State Listen -ErrorAction SilentlyContinue |
            Select-Object -First 1
        return ($null -ne $listener)
    } catch {
        return $false
    }
}

function Install-Postgres {
    Assert-InstallerHash
    if ($SuperPassword -match '["\s]') {
        throw "La contraseña del superusuario no puede contener comillas ni espacios."
    }

    $prefix = Join-Path $InstallDir 'PostgreSQL'
    $dataDir = Join-Path $prefix 'data'
    $argLine = '--mode unattended --unattendedmodeui minimal' +
        ' --superpassword "' + $SuperPassword + '"' +
        ' --serverport ' + $Port +
        ' --servicename "' + $ServiceName + '"' +
        ' --serviceaccount "NT AUTHORITY\NetworkService"' +
        ' --prefix "' + $prefix + '"' +
        ' --datadir "' + $dataDir + '"'

    Write-Log "Instalando PostgreSQL 16 en '$prefix' (unattended)..."
    $proc = Start-Process -FilePath $InstallerPath -ArgumentList $argLine -Wait -PassThru
    if ($proc.ExitCode -ne 0 -and $proc.ExitCode -ne 3010) {
        $edbLog = Join-Path $env:TEMP 'install-postgresql.log'
        $tail = ""
        if (Test-Path -LiteralPath $edbLog) {
            $tail = (Get-Content -LiteralPath $edbLog -Tail 20 -ErrorAction SilentlyContinue) -join [Environment]::NewLine
        }
        throw "El instalador de PostgreSQL falló con código $($proc.ExitCode). Log: $edbLog`r`n$tail"
    }
    Write-Log "Instalador de PostgreSQL finalizó con código $($proc.ExitCode)."
}

function Wait-PostgresService {
    for ($i = 0; $i -lt 30; $i++) {
        $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if ($svc) {
            if ($svc.Status -ne 'Running') {
                try {
                    Start-Service -Name $ServiceName -ErrorAction Stop
                } catch {
                    Write-Log "Aviso al iniciar el servicio PostgreSQL: $($_.Exception.Message)" "WARN"
                }
            }
            if ((Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status -eq 'Running') {
                return $true
            }
        }
        Start-Sleep -Seconds 2
    }
    return $false
}

function Wait-PostgresReady([string]$PsqlPath) {
    $pgIsReady = Join-Path (Split-Path -Parent $PsqlPath) 'pg_isready.exe'
    if (-not (Test-Path -LiteralPath $pgIsReady)) {
        Start-Sleep -Seconds 5
        return
    }
    for ($i = 0; $i -lt 30; $i++) {
        & $pgIsReady -h 127.0.0.1 -p $Port -t 3 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) { return }
        Start-Sleep -Seconds 2
    }
    throw "PostgreSQL no aceptó conexiones en 127.0.0.1:$Port después de 60 segundos."
}

function Test-PgPassword([string]$Password) {
    if ([string]::IsNullOrWhiteSpace($Password)) { return $false }
    $previous = $env:PGPASSWORD
    try {
        $env:PGPASSWORD = $Password
        $out = & $script:PsqlPath -h 127.0.0.1 -p $Port -U postgres -d postgres -w -tAc "SELECT 1" 2>$null
        return ($LASTEXITCODE -eq 0 -and (($out | Out-String).Trim() -eq '1'))
    } catch {
        return $false
    } finally {
        $env:PGPASSWORD = $previous
    }
}

function Get-ConnectionStringPart([string]$ConnectionString, [string]$Name) {
    foreach ($part in $ConnectionString -split ';') {
        if ($part -match "^$([regex]::Escape($Name))\s*=\s*(.*)$") {
            return $Matches[1].Trim()
        }
    }
    return ""
}

function Get-SecretsPassword {
    if ([string]::IsNullOrWhiteSpace($InstallDir)) { return $null }
    $secretsPath = Join-Path $InstallDir 'BackendAPI\secrets.json'
    if (-not (Test-Path -LiteralPath $secretsPath)) { return $null }
    try {
        $json = Get-Content -Raw -LiteralPath $secretsPath | ConvertFrom-Json
        $conn = $json.ConnectionStrings.DefaultConnection
        if ([string]::IsNullOrWhiteSpace($conn)) { $conn = $json."ConnectionStrings__DefaultConnection" }
        if ([string]::IsNullOrWhiteSpace($conn)) { return $null }

        # Parseo por regex: en Windows PowerShell 5.1 el builder genérico de cadenas
        # de conexión deja las claves arbitrarias (Host/Password) vacías y un upgrade
        # no podría reutilizar la contraseña de secrets.json.
        $hostValue = Get-ConnectionStringPart $conn 'Host'
        if ([string]::IsNullOrWhiteSpace($hostValue)) { $hostValue = Get-ConnectionStringPart $conn 'Server' }
        $portValue = Get-ConnectionStringPart $conn 'Port'
        $userValue = Get-ConnectionStringPart $conn 'Username'
        if ([string]::IsNullOrWhiteSpace($userValue)) { $userValue = Get-ConnectionStringPart $conn 'User ID' }
        $passwordValue = Get-ConnectionStringPart $conn 'Password'

        if ($hostValue -notin @('localhost', '127.0.0.1', '::1')) { return $null }
        if ($portValue -and $portValue -ne [string]$Port) { return $null }
        if ($userValue -and $userValue -ne 'postgres') { return $null }
        return $passwordValue
    } catch {
        Write-Log "Aviso: no se pudo leer secrets.json: $($_.Exception.Message)" "WARN"
        return $null
    }
}

function Get-StatePassword {
    if ([string]::IsNullOrWhiteSpace($StateFile) -or -not (Test-Path -LiteralPath $StateFile)) { return $null }
    try {
        $line = Get-Content -LiteralPath $StateFile -ErrorAction Stop |
            Where-Object { $_ -match '^Password=' } |
            Select-Object -First 1
        if ($line) { return $line.Substring('Password='.Length).Trim() }
    } catch {
        Write-Log "Aviso: no se pudo leer $StateFile" "WARN"
    }
    return $null
}

# ---------------------------------------------------------------------
# Modo diagnóstico: solo hash del instalador.
# ---------------------------------------------------------------------
if ($ValidateInstallerOnly) {
    $LogFile = ""
    Assert-InstallerHash
    Write-Host "OK: instalador PostgreSQL verificado."
    exit 0
}

if ([string]::IsNullOrWhiteSpace($InstallDir)) { throw "Falta -InstallDir." }
if ([string]::IsNullOrWhiteSpace($PasswordOutFile)) { throw "Falta -PasswordOutFile." }
if ($Database -notmatch '^[A-Za-z_][A-Za-z0-9_]*$') { throw "Nombre de base inválido: $Database" }
if ([string]::IsNullOrWhiteSpace($StateFile)) { $StateFile = Join-Path $InstallDir 'postgres-install.state' }
if ([string]::IsNullOrWhiteSpace($LogFile)) { $LogFile = Join-Path $InstallDir 'BackendAPI\logs\postgres-install.log' }

Write-Log "=== Ensure-Postgres: inicio (servicio=$ServiceName, puerto=$Port, base=$Database) ==="

$script:PsqlPath = Get-PsqlPath
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue

if (-not $script:PsqlPath -and -not $service) {
    if (Test-TcpPortListening $Port) {
        throw "El puerto $Port ya está en uso por otro proceso. Cierre ese servicio o desmarque 'Instalar PostgreSQL local' y configure un PostgreSQL externo."
    }
    if ($NoInstall) {
        throw "No se encontró PostgreSQL local y -NoInstall impide instalarlo."
    }
    if ([string]::IsNullOrWhiteSpace($SuperPassword)) {
        throw "Falta -SuperPassword para instalar PostgreSQL local."
    }
    Install-Postgres
    $script:PsqlPath = Get-PsqlPath
    if (-not $script:PsqlPath) {
        throw "El instalador de PostgreSQL terminó pero no se encontró psql.exe. Revise el log de EDB en $env:TEMP\install-postgresql.log."
    }
}

if (-not $script:PsqlPath) {
    throw "Existe el servicio '$ServiceName' pero no se encontró psql.exe. Repare la instalación de PostgreSQL o desinstálelo y reintente."
}

if (-not $SkipServiceControl) {
    $service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($service) {
        if (($service.Status -ne 'Running') -and (Test-TcpPortListening $Port)) {
            throw "El puerto $Port ya está en uso por otro proceso; el servicio '$ServiceName' no puede iniciar. Libere el puerto o use un PostgreSQL externo."
        }
        if (-not (Wait-PostgresService)) {
            throw "El servicio '$ServiceName' no alcanzó el estado Running. Revise el Visor de eventos y el log de PostgreSQL."
        }
        & sc.exe config $ServiceName start= auto | Out-Null
        Write-Log "Servicio '$ServiceName' activo."
    } else {
        # Instalación parcial o servicio retirado: intentar registrarlo de nuevo con
        # el datadir existente (la política de desinstalación conserva los datos).
        $dataDir = Get-DataDir
        if (-not $dataDir) {
            throw "PostgreSQL existe en '$script:PsqlPath' pero no se encontró su datadir (PG_VERSION). Repare la instalación manualmente."
        }
        $pgCtl = Join-Path (Split-Path -Parent $script:PsqlPath) 'pg_ctl.exe'
        if (-not (Test-Path -LiteralPath $pgCtl)) {
            throw "No se encontró pg_ctl.exe junto a psql.exe para registrar el servicio '$ServiceName'."
        }
        Write-Log "Servicio PostgreSQL ausente; registrando con pg_ctl (datadir=$dataDir)..."
        & $pgCtl register -N $ServiceName -D $dataDir -S auto -U "NT AUTHORITY\NetworkService" -w
        if ($LASTEXITCODE -ne 0) {
            throw "No se pudo registrar el servicio PostgreSQL '$ServiceName' (código $LASTEXITCODE)."
        }
        if (-not (Wait-PostgresService)) {
            throw "El servicio PostgreSQL '$ServiceName' se registró pero no inició."
        }
    }
}

Wait-PostgresReady $script:PsqlPath

# Contraseña efectiva: la generada por setup, la persistida en el estado del
# instalador o la que ya usa secrets.json (reinstalaciones/upgrades).
$candidates = @(
    $SuperPassword,
    (Get-StatePassword),
    (Get-SecretsPassword)
) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique

$effectivePassword = $null
foreach ($candidate in $candidates) {
    if (Test-PgPassword $candidate) {
        $effectivePassword = $candidate
        break
    }
}

if (-not $effectivePassword) {
    throw "No se pudo autenticar al superusuario 'postgres' en 127.0.0.1:$Port. Si PostgreSQL ya existía, restaure su contraseña en BackendAPI\secrets.json o desinstale PostgreSQL y reintente."
}

# Estado de recuperación para reintentos del setup (se elimina cuando setup.iss
# ya escribió secrets.json). Se escribe antes de crear la base para que un fallo
# posterior en la DB no pierda la contraseña del PostgreSQL recién instalado.
$stateContent = @(
    "Password=$effectivePassword",
    "Host=127.0.0.1",
    "Port=$Port",
    "Database=$Database",
    "Username=postgres"
) -join [Environment]::NewLine
try {
    Write-ProtectedText -Path $StateFile -Text ($stateContent + [Environment]::NewLine)
} catch {
    # El estado solo sirve para reintentos; no impide configurar el backend.
    Write-Log "Aviso: no se pudo escribir $StateFile : $($_.Exception.Message)" "WARN"
}

# Crear la base si falta y verificar SELECT 1 dentro de ella.
$previous = $env:PGPASSWORD
try {
    $env:PGPASSWORD = $effectivePassword
    $exists = (& $script:PsqlPath -h 127.0.0.1 -p $Port -U postgres -d postgres -w -tAc "SELECT 1 FROM pg_database WHERE datname = '$Database'" 2>$null | Out-String).Trim()
    if ($exists -ne '1') {
        Write-Log "La base '$Database' no existe; creándola..."
        # createdb preserva mayúsculas (CREATE DATABASE "CommandCenterDb"); con psql -c
        # Windows/PowerShell puede perder las comillas y plegar el nombre a minúsculas.
        $createdb = Join-Path (Split-Path -Parent $script:PsqlPath) 'createdb.exe'
        if (-not (Test-Path -LiteralPath $createdb)) {
            throw "No se encontró createdb.exe junto a psql.exe; no se puede crear '$Database' preservando mayúsculas."
        }
        $createOutput = & $createdb -h 127.0.0.1 -p $Port -U postgres -w $Database 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "No se pudo crear la base '$Database': $createOutput"
        }
        Write-Log "Base '$Database' creada."
    } else {
        Write-Log "La base '$Database' ya existe."
    }

    $check = (& $script:PsqlPath -h 127.0.0.1 -p $Port -U postgres -d $Database -w -tAc "SELECT 1" 2>$null | Out-String).Trim()
    if ($check -ne '1') {
        throw "La base '$Database' no respondió a SELECT 1."
    }
    Write-Log "SELECT 1 OK en '$Database'."
} finally {
    $env:PGPASSWORD = $previous
}

# Contrato de -PasswordOutFile: contraseña DESNUDA (setup.iss la inserta en la
# cadena de conexión). El prefijo Password= es solo del archivo de estado.
Write-ProtectedText -Path $PasswordOutFile -Text $effectivePassword

Write-Log "PostgreSQL listo: 127.0.0.1:$Port/$Database (superusuario postgres)."
exit 0
