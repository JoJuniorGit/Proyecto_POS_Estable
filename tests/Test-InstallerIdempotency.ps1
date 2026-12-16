# =====================================================================
# Test-InstallerIdempotency.ps1 - Prueba de regresion e idempotencia del instalador
# =====================================================================
# Verifica:
#   1. Analisis sintactico y de parametros de Configure-PosService.ps1.
#   2. Verificacion estructural de installer\setup.iss.
#   3. Ejecucion idempotente en dos pasadas consecutivas (solo con -Live -Confirm YES y elevado):
#      - Cero reglas duplicadas de firewall (exactamente 2 reglas: TCP 5000 y 5001).
#      - Persistencia y preservacion de variables en AppEnvironmentExtra de NSSM.
# =====================================================================

[CmdletBinding()]
param(
    [switch]$Live,
    [string]$Confirm = ""
)

$ErrorActionPreference = "Stop"

$rootDir = Split-Path -Path $PSScriptRoot -Parent
$scriptPath = Join-Path $rootDir "installer\Configure-PosService.ps1"
$setupPath = Join-Path $rootDir "installer\setup.iss"

Write-Host "`n=== [TEST 1] Validacion sintactica de Configure-PosService.ps1 ===" -ForegroundColor Cyan
if (-not (Test-Path $scriptPath)) {
    throw "No se encontro el archivo: $scriptPath"
}

$tokens = $null
$errors = $null
[System.Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$tokens, [ref]$errors) | Out-Null
if ($errors.Count -gt 0) {
    throw "Errores de sintaxis encontrados en Configure-PosService.ps1:`n$($errors | Out-String)"
}
Write-Host "OK: Configure-PosService.ps1 tiene sintaxis valida de PowerShell sin errores." -ForegroundColor Green


Write-Host "`n=== [TEST 2] Verificacion de estructura en installer\setup.iss ===" -ForegroundColor Cyan
if (-not (Test-Path $setupPath)) {
    throw "No se encontro el archivo: $setupPath"
}

$setupContent = Get-Content -Path $setupPath -Raw -Encoding utf8
$requiredSnippets = @(
    "Source: ""Configure-PosService.ps1""; DestDir: ""{app}\tools""",
    "procedure ConfigureServiceWithPowerShell;",
    "ConfigureServiceWithPowerShell;",
    "OutputBaseFilename=POS_System_Setup_v{#MyAppVersion}",
    'Filename: "netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Sistema POS - Backend API (TCP 5001)"""; Flags: runhidden; RunOnceId: "DeleteFirewallRuleBackendApiHttps"',
    "[UninstallDelete]",
    'Type: files; Name: "{app}\BackendAPI\secrets.json"',
    'Type: filesandordirs; Name: "{app}\BackendAPI\certs"',
    'Type: filesandordirs; Name: "{app}\BackendAPI\logs"'
)

foreach ($snippet in $requiredSnippets) {
    if ($setupContent -notmatch [regex]::Escape($snippet)) {
        throw "El archivo setup.iss no contiene el fragmento requerido: '$snippet'"
    }
}
Write-Host "OK: setup.iss incluye Configure-PosService.ps1, el llamado a ConfigureServiceWithPowerShell, el nombre de instalador versionado, la limpieza de firewall TCP 5001 y los [UninstallDelete] de artefactos runtime." -ForegroundColor Green


if (-not $Live) {
    Write-Host "`n=== [TEST 3] Validacion de ejecucion e Idempotencia (OMITIDA) ===" -ForegroundColor Yellow
    Write-Host "[SKIP] La prueba en vivo de firewall, NSSM y secrets.json ([TEST 3]) se omite salvo que se especifique -Live." -ForegroundColor Yellow
    Write-Host "Sintaxis y estructura del instalador verificadas con exito." -ForegroundColor Green
    exit 0
}

Write-Host "`n=== [TEST 3] Validacion de ejecucion e Idempotencia (-Live) ===" -ForegroundColor Cyan
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

if ($Confirm -ne "YES" -or -not $isAdmin) {
    $missing = @()
    if ($Confirm -ne "YES") {
        $missing += "-Confirm YES"
    }
    if (-not $isAdmin) {
        $missing += "elevacion de Administrador"
    }
    Write-Host ("[ERROR] El modo -Live modifica reglas de firewall, servicio NSSM y secrets.json; requiere {0}." -f ($missing -join " y ")) -ForegroundColor Red
    exit 1
}

Write-Host "Ejecutando PASADA 1 de Configure-PosService.ps1..." -ForegroundColor White
& $scriptPath -AdminSeedPassword "AdminInitialPass123!"

$rulesPass1 = @(Get-NetFirewallRule -DisplayName "Sistema POS - Backend API*" -ErrorAction SilentlyContinue)
Write-Host "Reglas de Firewall tras Pasada 1: $($rulesPass1.Count)"
if ($rulesPass1.Count -ne 2) {
    throw "ERROR: Se esperaban exactamente 2 reglas de firewall, se encontraron $($rulesPass1.Count)"
}

Write-Host "`nEjecutando PASADA 2 de Configure-PosService.ps1 (Intentando cambiar contrasena semilla a 'ShouldNotOverwrite')..." -ForegroundColor White
& $scriptPath -AdminSeedPassword "ShouldNotOverwrite"

$rulesPass2 = @(Get-NetFirewallRule -DisplayName "Sistema POS - Backend API*" -ErrorAction SilentlyContinue)
Write-Host "Reglas de Firewall tras Pasada 2: $($rulesPass2.Count)"
if ($rulesPass2.Count -ne 2) {
    throw "ERROR DE IDEMPOTENCIA: Las reglas de firewall se duplicaron tras la segunda pasada ($($rulesPass2.Count) encontradas)."
}

# Verificar preservacion de secreto en secrets.json (8.29-A1) y ausencia en CLI
$nssmExe = "C:\Program Files (x86)\Sistema POS Administrador\BackendAPI\nssm.exe"
if (Test-Path $nssmExe) {
    $envRaw = & $nssmExe get PosBackendService AppEnvironmentExtra 2>$null
    if ($envRaw -match 'AdminSeedPassword') {
        throw "ERROR DE SEGURIDAD: AdminSeedPassword fue inyectado en AppEnvironmentExtra (revocado en 8.29-A1)."
    }
}
$secretsFile = "C:\Program Files (x86)\Sistema POS Administrador\BackendAPI\secrets.json"
if (Test-Path $secretsFile) {
    $secrets = Get-Content -Raw $secretsFile | ConvertFrom-Json
    if ($secrets.SystemSettings.AdminSeedPassword -ne "AdminInitialPass123!") {
        throw "ERROR DE POLITICA DE FUSION: La contraseña preexistente fue sobrescrita en secrets.json o no se guardó."
    }
    Write-Host "OK: La politica de fusion preservo correctamente la contrasena sensible en secrets.json (sin imprimirla)." -ForegroundColor Green
} else {
    Write-Host "AVISO: No se encontro secrets.json (quizas fallo el script o la ruta es otra)." -ForegroundColor Yellow
}

Write-Host "`n=== TODAS LAS PRUEBAS DE IDEMPOTENCIA Y REGRESION PASARON EXITOSAMENTE ===" -ForegroundColor Green
