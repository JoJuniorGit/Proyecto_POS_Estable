# =====================================================================
# Configure-PosClient.ps1 — Configura el cliente desktop contra el hub
# =====================================================================
# Handoff 07 (4.2): el instalador en rol "Cliente desktop" escribe la
# dirección del hub en %LocalAppData%\ProyectoPOS\client_settings.json,
# el mismo archivo que lee ClientSettingsStore. La normalización replica
# ServerPortResolver.NormalizeHttpsAddress: HTTP 5000 (o sin puerto) pasa
# al HTTPS 5001 del hub; HTTPS sin puerto también usa 5001.
#
# El merge PRESERVA las claves existentes (SyncDeviceId, SyncDeviceName,
# AutoDiscoverOnFailure, etc.): una actualización no desvincula el equipo.
# La verificación /health es informativa: si el hub no responde, la
# instalación continúa y el desktop arranca en modo offline.
#
# Uso (desde setup.iss o manual):
#   powershell -NoProfile -ExecutionPolicy Bypass -File Configure-PosClient.ps1 ^
#     -HubUrl "https://192.168.1.10:5001/" -DeviceName "CAJA-2" -UserConfigDir "C:\Users\caja\AppData\Local"
# =====================================================================

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$HubUrl,
    [string]$DeviceName = "",
    [string]$UserConfigDir = $env:LOCALAPPDATA,
    [switch]$SkipHealthCheck
)

$ErrorActionPreference = "Stop"

function Write-Log([string]$message, [string]$level = "INFO") {
    $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss.fff"
    Write-Host "[$timestamp] [$level] $message"
}

# Misma regla que Desktop.Client.Core ServerPortResolver.NormalizeHttpsAddress.
function ConvertTo-PosHubAddress([string]$address) {
    $raw = if ([string]::IsNullOrWhiteSpace($address)) { "" } else { $address.Trim() }
    if ($raw.Length -eq 0) {
        throw "La dirección del hub es obligatoria."
    }
    if (-not $raw.Contains("://")) {
        $raw = "https://$raw"
    }
    $uri = $null
    if (-not [Uri]::TryCreate($raw, [UriKind]::Absolute, [ref]$uri) -or
        ($uri.Scheme -ne [Uri]::UriSchemeHttp -and $uri.Scheme -ne [Uri]::UriSchemeHttps)) {
        throw "Dirección del hub inválida: '$address'. Use https://host:puerto/."
    }

    if ($uri.Scheme -eq [Uri]::UriSchemeHttps) {
        $httpsPort = if ($uri.IsDefaultPort) { 5001 } else { $uri.Port }
    } elseif ($uri.IsDefaultPort -or $uri.Port -eq 5000) {
        $httpsPort = 5001
    } else {
        $httpsPort = if ($uri.Port -lt 65535) { $uri.Port + 1 } else { 5001 }
    }

    $builder = New-Object System.UriBuilder($uri)
    $builder.Scheme = [Uri]::UriSchemeHttps
    $builder.Port = $httpsPort
    if ([string]::IsNullOrEmpty($builder.Path)) {
        $builder.Path = "/"
    } elseif (-not $builder.Path.EndsWith("/")) {
        $builder.Path += "/"
    }
    return $builder.Uri.ToString()
}

function Test-PosHubHealth([string]$baseAddress) {
    $healthUrl = if ($baseAddress.EndsWith("/")) { $baseAddress + "health" } else { $baseAddress + "/health" }

    $curl = Get-Command curl.exe -ErrorAction SilentlyContinue
    if ($curl) {
        # -k: el hub puede usar el certificado autofirmado del puesto; la
        # verificación de confianza definitiva la hace el desktop (pin TOFU).
        $status = & $curl.Source -k -s -o NUL --max-time 10 -w "%{http_code}" $healthUrl 2>$null
        return ($status -match '^2\d\d$')
    }

    $previousCallback = [System.Net.ServicePointManager]::ServerCertificateValidationCallback
    try {
        [System.Net.ServicePointManager]::ServerCertificateValidationCallback = { $true }
        $response = Invoke-WebRequest -Uri $healthUrl -UseBasicParsing -TimeoutSec 10 -ErrorAction Stop
        return ($response.StatusCode -ge 200 -and $response.StatusCode -lt 300)
    } catch {
        return $false
    } finally {
        [System.Net.ServicePointManager]::ServerCertificateValidationCallback = $previousCallback
    }
}

$normalizedUrl = ConvertTo-PosHubAddress $HubUrl
$configDir = Join-Path $UserConfigDir "ProyectoPOS"
$settingsPath = Join-Path $configDir "client_settings.json"

if (-not (Test-Path -LiteralPath $configDir)) {
    New-Item -ItemType Directory -Force -Path $configDir | Out-Null
}

# Merge: se conservan las claves existentes para no desvincular un equipo ya
# emparejado ni perder preferencias del operador.
$settings = [ordered]@{}
if (Test-Path -LiteralPath $settingsPath) {
    try {
        # -Encoding UTF8 explícito: Windows PowerShell 5.1 lee BOM-less UTF-8 como
        # ANSI y corrompería nombres no ASCII en la segunda pasada (upgrade).
        $existing = Get-Content -Raw -LiteralPath $settingsPath -Encoding UTF8 | ConvertFrom-Json
        if ($null -ne $existing) {
            foreach ($property in $existing.PSObject.Properties) {
                $settings[$property.Name] = $property.Value
            }
            Write-Log "client_settings.json existente leído; se preservan las claves previas."
        }
    } catch {
        $backup = "$settingsPath.bak-" + (Get-Date -Format "yyyyMMdd_HHmmss")
        Copy-Item -LiteralPath $settingsPath -Destination $backup -Force
        Write-Log "client_settings.json ilegible; respaldado en $backup y regenerado." "WARN"
    }
}

$settings["ServerBaseAddress"] = $normalizedUrl
if (-not [string]::IsNullOrWhiteSpace($DeviceName)) {
    $settings["SyncDeviceName"] = $DeviceName.Trim()
}
$settings["LastUpdatedUtc"] = [DateTime]::UtcNow.ToString("o")

$json = $settings | ConvertTo-Json -Depth 10
$tempPath = Join-Path $configDir ("client_settings.json.tmp-" + [Guid]::NewGuid().ToString("N"))
try {
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($tempPath, $json, $utf8)
    Move-Item -LiteralPath $tempPath -Destination $settingsPath -Force
    Write-Log "Dirección del hub guardada en $settingsPath -> $normalizedUrl" "SUCCESS"
} finally {
    if (Test-Path -LiteralPath $tempPath) {
        Remove-Item -LiteralPath $tempPath -Force -ErrorAction SilentlyContinue
    }
}

if ($SkipHealthCheck) {
    Write-Log "Verificación /health omitida (-SkipHealthCheck)."
    exit 0
}

if (Test-PosHubHealth $normalizedUrl) {
    Write-Log "Hub alcanzable: $normalizedUrl (health OK)." "SUCCESS"
} else {
    Write-Log "Aviso: el hub no respondió en $normalizedUrl. El desktop arrancará en modo offline y reintentará conectarse." "WARN"
}

exit 0
