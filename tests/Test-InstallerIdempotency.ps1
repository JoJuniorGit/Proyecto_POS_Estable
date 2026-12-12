# =====================================================================
# Test-InstallerIdempotency.ps1 - Prueba de regresion e idempotencia del instalador
# =====================================================================
# Verifica:
#   1. Analisis sintactico y de parametros de Configure-PosService.ps1.
#   2. Verificacion estructural de installer\setup.iss.
#   3. Ejecucion idempotente en dos pasadas consecutivas (si se ejecuta elevado):
#      - Cero reglas duplicadas de firewall (exactamente 2 reglas: TCP 5000 y 5001).
#      - Persistencia y preservacion de variables en AppEnvironmentExtra de NSSM.
# =====================================================================

param(
    # Evita la pasada en vivo (servicio/firewall) en equipos de desarrollo.
    [switch]$SkipLive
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
    "function ConfigureServiceWithPowerShell: Integer;",
    "ConfigureServiceWithPowerShell;",
    # Handoff 07: rol Hub/Cliente y configuración del cliente desktop.
    "CreateInputOptionPage",
    "RolePage: TInputOptionWizardPage",
    "function IsClientRole: Boolean;",
    "function IsHubRole: Boolean;",
    "procedure ConfigureClientWithPowerShell;",
    "ConfigureClientWithPowerShell;",
    "Check: IsHubRole",
    "Source: ""Configure-PosClient.ps1""; DestDir: ""{app}\tools""",
    "Source: ""..\scripts\restore-postgres.ps1""; DestDir: ""{app}\tools"""
)

foreach ($snippet in $requiredSnippets) {
    if ($setupContent -notmatch [regex]::Escape($snippet)) {
        throw "El archivo setup.iss no contiene el fragmento requerido: '$snippet'"
    }
}
Write-Host "OK: setup.iss incluye Configure-PosService.ps1, el rol Hub/Cliente y la configuracion del cliente." -ForegroundColor Green


Write-Host "`n=== [TEST 2f] PostgreSQL local por descarga (handoff 07-C) ===" -ForegroundColor Cyan
$pgSnippets = @(
    "LocalPgPage: TInputOptionWizardPage",
    "Instalar PostgreSQL local (descarga, requiere internet)",
    "function IsLocalPostgresSelected: Boolean;",
    "Result := IsHubRole;",
    "postgresql-16.6-1-windows-x64.exe",
    "579aaf53ccf287ffafd901b992bc8b987d3f9f98af2651b2f695dc2d5eb345a6",
    "CreateDownloadPage",
    "DownloadTemporaryFile",
    "DownloadPage.Add(PostgresInstallerUrl, PostgresInstallerFile, PostgresInstallerSha256)",
    "function PrepareToInstall(var NeedsRestart: Boolean): String;",
    "Ensure-Postgres.ps1",
    "postgres-install.state",
    "function HasLocalPostgres: Boolean;",
    "stop postgresql-x64-16",
    "start= demand",
    "GetEffectiveConnectionString",
    "CreateDownloadPage(SetupMessage(msgWizardPreparing)"
)
foreach ($snippet in $pgSnippets) {
    if ($setupContent -notmatch [regex]::Escape($snippet)) {
        throw "setup.iss no contiene el fragmento 07-C: '$snippet'"
    }
}

# El camino PostgreSQL debe estar gateado por rol Hub en página, descarga e instalación.
$shouldSkipStart = $setupContent.IndexOf("function ShouldSkipPage(")
$nextClickStart = $setupContent.IndexOf("function NextButtonClick(")
if ($shouldSkipStart -lt 0 -or $nextClickStart -lt $shouldSkipStart) {
    throw "No se pudo aislar ShouldSkipPage en setup.iss."
}
$shouldSkip = $setupContent.Substring($shouldSkipStart, $nextClickStart - $shouldSkipStart)
if ($shouldSkip -notmatch [regex]::Escape("IsClientRole") -or $shouldSkip -notmatch [regex]::Escape("LocalPgPage.ID")) {
    throw "ShouldSkipPage no oculta LocalPgPage en rol Cliente."
}
if ($shouldSkip -notmatch [regex]::Escape("IsLocalPostgresSelected and (PageID = DbPage.ID)")) {
    throw "ShouldSkipPage no oculta la página de conexión cuando se instala PostgreSQL local."
}
$isLocalPgStart = $setupContent.IndexOf("function IsLocalPostgresSelected: Boolean;")
$isLocalPgEnd = $setupContent.IndexOf("// El backend presente en {app}")
if ($isLocalPgStart -lt 0 -or $isLocalPgEnd -le $isLocalPgStart) {
    throw "No se pudo aislar IsLocalPostgresSelected en setup.iss."
}
$isLocalPg = $setupContent.Substring($isLocalPgStart, $isLocalPgEnd - $isLocalPgStart)
if ($isLocalPg -notmatch [regex]::Escape("Result := IsHubRole;")) {
    throw "IsLocalPostgresSelected no está gateado por IsHubRole."
}
$prepareStart = $setupContent.IndexOf("function PrepareToInstall(")
$initializeWizardStart = $setupContent.IndexOf("procedure InitializeWizard;")
if ($prepareStart -lt 0 -or $initializeWizardStart -le $prepareStart) {
    throw "No se pudo aislar PrepareToInstall en setup.iss."
}
$prepareFn = $setupContent.Substring($prepareStart, $initializeWizardStart - $prepareStart)
if ($prepareFn -notmatch [regex]::Escape("if (not IsHubRole) or (not IsLocalPostgresSelected) then")) {
    throw "PrepareToInstall no está gateado por Hub + PostgreSQL local."
}
$serviceContent = Get-Content -Path (Join-Path $rootDir "installer\Configure-PosService.ps1") -Raw -Encoding utf8
if ($serviceContent -notmatch [regex]::Escape("__EFMigrationsHistory")) {
    throw "Configure-PosService.ps1 no verifica __EFMigrationsHistory."
}
foreach ($tool in @("scripts\backup-postgres.ps1", "scripts\restore-postgres.ps1")) {
    $toolContent = Get-Content -Path (Join-Path $rootDir $tool) -Raw -Encoding utf8
    if ($toolContent -notmatch [regex]::Escape("PostgreSQL\bin")) {
        throw "$tool no busca las herramientas en PostgreSQL\bin."
    }
}
Write-Host "OK: checkbox Hub-only, URL/SHA fijos, descarga nativa y PrepareToInstall gateado." -ForegroundColor Green


Write-Host "`n=== [TEST 2f-bis] Ensure-Postgres: validación SHA-256 del instalador ===" -ForegroundColor Cyan
$ensureScript = Join-Path $rootDir "installer\Ensure-Postgres.ps1"
$hashRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("pos-pg-hash-" + [Guid]::NewGuid().ToString("N"))
try {
    New-Item -ItemType Directory -Force -Path $hashRoot | Out-Null
    $fixture = Join-Path $hashRoot "fixture.bin"
    [System.IO.File]::WriteAllText($fixture, "pos-pg-fixture", (New-Object System.Text.UTF8Encoding($false)))
    $fixtureHash = (Get-FileHash -LiteralPath $fixture -Algorithm SHA256).Hash.ToLowerInvariant()

    & $ensureScript -ValidateInstallerOnly -InstallerPath $fixture -ExpectedSha256 $fixtureHash 6>$null
    if ($LASTEXITCODE -ne 0) { throw "Ensure-Postgres.ps1 rechazó el hash correcto (exit $LASTEXITCODE)." }

    $threw = $false
    try {
        & $ensureScript -ValidateInstallerOnly -InstallerPath $fixture -ExpectedSha256 ("0" * 64) 6>$null
    } catch {
        $threw = $true
    }
    if (-not $threw) { throw "Ensure-Postgres.ps1 aceptó un SHA-256 incorrecto." }
    Write-Host "OK: hash correcto aceptado; hash incorrecto rechazado." -ForegroundColor Green
} finally {
    if (Test-Path -LiteralPath $hashRoot) {
        Remove-Item -LiteralPath $hashRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}


Write-Host "`n=== [TEST 2f-ter] Ensure-Postgres: PasswordOutFile y reuso de secrets.json ===" -ForegroundColor Cyan
$ensureContent = Get-Content -Raw -Encoding utf8 -LiteralPath $ensureScript

# B1: setup.iss lee -PasswordOutFile crudo; debe ser la contraseña desnuda.
$passwordOutWrite = ($ensureContent -split "`n" |
    Where-Object { $_ -match 'Write-ProtectedText -Path \$PasswordOutFile -Text' } |
    Select-Object -First 1)
if (-not $passwordOutWrite) {
    throw "Ensure-Postgres.ps1 no escribe -PasswordOutFile."
}
if ($passwordOutWrite -match '"Password=') {
    throw "B1: -PasswordOutFile incluye 'Password='; setup.iss lo inserta crudo en la cadena de conexión."
}

# B2: el parseo de secrets.json no puede depender de DbConnectionStringBuilder
# (en PowerShell 5.1 deja Host/Password vacíos).
if ($ensureContent -match [regex]::Escape("DbConnectionStringBuilder")) {
    throw "B2: Ensure-Postgres.ps1 sigue usando DbConnectionStringBuilder para secrets.json."
}
if ($ensureContent -notmatch [regex]::Escape("Get-ConnectionStringPart")) {
    throw "B2: Ensure-Postgres.ps1 no usa el parser Get-ConnectionStringPart."
}

$ensureTokens = $null
$ensureParseErrors = $null
$ensureAst = [System.Management.Automation.Language.Parser]::ParseFile($ensureScript, [ref]$ensureTokens, [ref]$ensureParseErrors)
if ($ensureParseErrors.Count -gt 0) {
    throw "Errores de sintaxis en Ensure-Postgres.ps1:`n$($ensureParseErrors | Out-String)"
}
$helperAst = $ensureAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-ConnectionStringPart'
}, $true) | Select-Object -First 1
if (-not $helperAst) {
    throw "No se encontró Get-ConnectionStringPart en Ensure-Postgres.ps1."
}
. ([ScriptBlock]::Create($helperAst.Extent.Text))
$parsedPassword = Get-ConnectionStringPart "Host=localhost;Port=5432;Database=CommandCenterDb;Username=postgres;Password=secretpw" "Password"
if ($parsedPassword -ne "secretpw") {
    throw "B2: Get-ConnectionStringPart devolvió '$parsedPassword' en vez de 'secretpw'."
}

# B3: el estado de recuperación se elimina solo si ConfigureServiceWithPowerShell terminó OK.
if ($setupContent -notmatch [regex]::Escape("Code := ConfigureServiceWithPowerShell;")) {
    throw "B3: CurStepChanged no captura el resultado de ConfigureServiceWithPowerShell."
}
if ($setupContent -notmatch [regex]::Escape("(Code = 0) and IsLocalPostgresSelected")) {
    throw "B3: postgres-install.state se elimina aunque falle la configuración del servicio."
}
Write-Host "OK: contraseña desnuda, parser de secrets.json y borrado del estado solo en éxito." -ForegroundColor Green


Write-Host "`n=== [TEST 2e] Rol silencioso y perfil del operador en setup.iss ===" -ForegroundColor Cyan
$setupRoleSnippets = @(
    # 07-B: rol por linea de comandos para despliegues desatendidos de cajas.
    "{param:ROLE|hub}",
    "{param:HUBURL|}",
    "RequestedClientRole",
    "RequestedHubUrl",
    "RolePage.SelectedValueIndex := 1",
    "ClientPage.Values[0] := RequestedHubUrl",
    # Un silencioso sin hub no debe abortar (el desktop configura luego).
    "not WizardSilent",
    # La config del cliente corre como el usuario que inicio el setup.
    "ExecAsOriginalUser('powershell.exe'",
    "SuppressibleMsgBox"
)
foreach ($snippet in $setupRoleSnippets) {
    if ($setupContent -notmatch [regex]::Escape($snippet)) {
        throw "setup.iss no aplica el fix 07-B; falta: '$snippet'"
    }
}
if ($setupContent -match [regex]::Escape("-UserConfigDir")) {
    throw "setup.iss sigue fijando el perfil elevado con -UserConfigDir."
}
$clientProcStart = $setupContent.IndexOf("procedure ConfigureClientWithPowerShell;")
$curStepStart = $setupContent.IndexOf("procedure CurStepChanged(")
if ($clientProcStart -lt 0 -or $curStepStart -lt $clientProcStart) {
    throw "No se pudo aislar ConfigureClientWithPowerShell en setup.iss."
}
$clientProc = $setupContent.Substring($clientProcStart, $curStepStart - $clientProcStart)
if ($clientProc -match [regex]::Escape("RunCmd(")) {
    throw "La configuracion del cliente sigue ejecutandose elevada (RunCmd); debe usar ExecAsOriginalUser."
}
if ($clientProc -notmatch [regex]::Escape("ExecAsOriginalUser")) {
    throw "ConfigureClientWithPowerShell no usa ExecAsOriginalUser."
}
Write-Host "OK: /ROLE=client, /HUBURL y ExecAsOriginalUser presentes; perfil elevado eliminado." -ForegroundColor Green


Write-Host "`n=== [TEST 2b] Sintaxis de los scripts nuevos (handoff 07) ===" -ForegroundColor Cyan
$newScripts = @(
    (Join-Path $rootDir "installer\Configure-PosClient.ps1"),
    (Join-Path $rootDir "installer\Ensure-Postgres.ps1"),
    (Join-Path $rootDir "scripts\backup-postgres.ps1"),
    (Join-Path $rootDir "scripts\restore-postgres.ps1")
)
foreach ($newScript in $newScripts) {
    if (-not (Test-Path $newScript)) {
        throw "No se encontro el script nuevo: $newScript"
    }
    $tokens = $null
    $parseErrors = $null
    [System.Management.Automation.Language.Parser]::ParseFile($newScript, [ref]$tokens, [ref]$parseErrors) | Out-Null
    if ($parseErrors.Count -gt 0) {
        throw "Errores de sintaxis en $newScript`n$($parseErrors | Out-String)"
    }
}
Write-Host "OK: Configure-PosClient.ps1, Ensure-Postgres.ps1, backup-postgres.ps1 y restore-postgres.ps1 tienen sintaxis valida." -ForegroundColor Green


Write-Host "`n=== [TEST 2c] Contrato funcional de Configure-PosClient.ps1 ===" -ForegroundColor Cyan
$clientScript = Join-Path $rootDir "installer\Configure-PosClient.ps1"
$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("pos-client-test-" + [Guid]::NewGuid().ToString("N"))
$tempConfigDir = Join-Path $tempRoot "ProyectoPOS"
$tempSettings = Join-Path $tempConfigDir "client_settings.json"

try {
    New-Item -ItemType Directory -Force -Path $tempConfigDir | Out-Null
    $seedJson = '{"ServerBaseAddress":"https://old:5001/","SyncDeviceId":"11111111-1111-1111-1111-111111111111","SyncDeviceName":"VIEJO","AutoDiscoverOnFailure":false,"Custom":"keep"}'
    [System.IO.File]::WriteAllText($tempSettings, $seedJson, (New-Object System.Text.UTF8Encoding($false)))

    & $clientScript -HubUrl "http://192.168.1.10:5000" -DeviceName "CAJA-2" -UserConfigDir $tempRoot -SkipHealthCheck 2>$null
    if ($LASTEXITCODE -ne 0) { throw "Configure-PosClient.ps1 salio con codigo $LASTEXITCODE" }

    $settings = Get-Content -Raw -Encoding UTF8 -LiteralPath $tempSettings | ConvertFrom-Json
    if ($settings.ServerBaseAddress -ne "https://192.168.1.10:5001/") {
        throw "Normalizacion HTTP 5000 -> HTTPS 5001 fallo: '$($settings.ServerBaseAddress)'"
    }
    if ($settings.SyncDeviceId -ne "11111111-1111-1111-1111-111111111111") {
        throw "El merge perdio SyncDeviceId (un upgrade desvincularia el equipo)."
    }
    if ($settings.SyncDeviceName -ne "CAJA-2") { throw "SyncDeviceName no se actualizo." }
    if ($settings.AutoDiscoverOnFailure -ne $false) { throw "El merge perdio AutoDiscoverOnFailure." }
    if ($settings.Custom -ne "keep") { throw "El merge perdio claves desconocidas." }
    if ([string]::IsNullOrWhiteSpace($settings.LastUpdatedUtc)) { throw "Falta LastUpdatedUtc." }

    $cases = @(
        @{ In = "192.168.1.10"; Expected = "https://192.168.1.10:5001/" },
        @{ In = "https://pos.local:8443"; Expected = "https://pos.local:8443/" },
        @{ In = "https://pos.local"; Expected = "https://pos.local:5001/" },
        @{ In = "http://pos.local:8080"; Expected = "https://pos.local:8081/" }
    )
    foreach ($case in $cases) {
        & $clientScript -HubUrl $case.In -UserConfigDir $tempRoot -SkipHealthCheck 2>$null
        if ($LASTEXITCODE -ne 0) { throw "Configure-PosClient.ps1 fallo para '$($case.In)'" }
        $normalized = (Get-Content -Raw -Encoding UTF8 -LiteralPath $tempSettings | ConvertFrom-Json).ServerBaseAddress
        if ($normalized -ne $case.Expected) {
            throw "Normalizacion de '$($case.In)' esperaba '$($case.Expected)' y obtuvo '$normalized'"
        }
    }

    $threw = $false
    try { & $clientScript -HubUrl "ftp://host" -UserConfigDir $tempRoot -SkipHealthCheck 2>$null } catch { $threw = $true }
    if (-not $threw) { throw "Una URL con esquema no soportado debio rechazarse." }

    Write-Host "OK: normalizacion HTTPS, merge sin perdida y rechazo de esquema invalido." -ForegroundColor Green
} finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}


Write-Host "`n=== [TEST 2c-bis] Merge de settings no ASCII en upgrades ===" -ForegroundColor Cyan
$uRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("pos-unicode-" + [Guid]::NewGuid().ToString("N"))
$uCfg = Join-Path $uRoot "ProyectoPOS"
$uFile = Join-Path $uCfg "client_settings.json"
$nTilde = [string][char]0x00D1
$uAcute = [string][char]0x00DA
$uName = "CAJA $nTilde" + "AND$uAcute"

try {
    New-Item -ItemType Directory -Force -Path $uCfg | Out-Null
    $uSeed = '{"ServerBaseAddress":"https://old:5001/","SyncDeviceId":"11111111-1111-1111-1111-111111111111","SyncDeviceName":"' + $uName + '"}'
    [System.IO.File]::WriteAllText($uFile, $uSeed, (New-Object System.Text.UTF8Encoding($false)))

    & $clientScript -HubUrl "https://192.168.1.10:5001" -UserConfigDir $uRoot -SkipHealthCheck 2>$null
    & $clientScript -HubUrl "https://192.168.1.10:5001" -UserConfigDir $uRoot -SkipHealthCheck 2>$null

    $uAfter = [System.IO.File]::ReadAllText($uFile, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
    if ($uAfter.SyncDeviceName -ne $uName) {
        throw "El merge corrompio el nombre no ASCII: '$($uAfter.SyncDeviceName)'."
    }
    if ($uAfter.SyncDeviceId -ne "11111111-1111-1111-1111-111111111111") {
        throw "El merge perdio SyncDeviceId en un upgrade con datos no ASCII."
    }
    Write-Host "OK: settings no ASCII preservados en dos pasadas." -ForegroundColor Green
} finally {
    if (Test-Path -LiteralPath $uRoot) {
        Remove-Item -LiteralPath $uRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}


Write-Host "`n=== [TEST 2c-ter] Hub offline no bloquea la instalacion ===" -ForegroundColor Cyan
$oRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("pos-offline-" + [Guid]::NewGuid().ToString("N"))
try {
    New-Item -ItemType Directory -Force -Path $oRoot | Out-Null
    & $clientScript -HubUrl "https://127.0.0.1:59999" -UserConfigDir $oRoot 2>$null
    if ($LASTEXITCODE -ne 0) {
        throw "El cliente salio con $LASTEXITCODE con el hub offline (debe ser 0)."
    }
    $oFile = Join-Path $oRoot "ProyectoPOS\client_settings.json"
    if (-not (Test-Path -LiteralPath $oFile)) {
        throw "No se escribio client_settings.json con el hub offline."
    }
    $oSettings = Get-Content -Raw -Encoding UTF8 -LiteralPath $oFile | ConvertFrom-Json
    if ($oSettings.ServerBaseAddress -ne "https://127.0.0.1:59999/") {
        throw "Direccion offline inesperada: '$($oSettings.ServerBaseAddress)'."
    }
    Write-Host "OK: hub offline no bloquea y escribe la configuracion." -ForegroundColor Green
} finally {
    if (Test-Path -LiteralPath $oRoot) {
        Remove-Item -LiteralPath $oRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}


Write-Host "`n=== [TEST 2c-quater] Sin -UserConfigDir usa el LOCALAPPDATA del proceso ===" -ForegroundColor Cyan
$qRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("pos-original-user-" + [Guid]::NewGuid().ToString("N"))
$previousLocalAppData = $env:LOCALAPPDATA
try {
    New-Item -ItemType Directory -Force -Path $qRoot | Out-Null
    # El fix 07-B ejecuta el script como usuario original y sin -UserConfigDir:
    # la config debe caer en el LOCALAPPDATA del proceso que invoca (operador).
    $env:LOCALAPPDATA = $qRoot
    & $clientScript -HubUrl "https://127.0.0.1:59999" -SkipHealthCheck 2>$null
    if ($LASTEXITCODE -ne 0) { throw "Configure-PosClient.ps1 salio con $LASTEXITCODE sin -UserConfigDir." }
    $qFile = Join-Path $qRoot "ProyectoPOS\client_settings.json"
    if (-not (Test-Path -LiteralPath $qFile)) {
        throw "Sin -UserConfigDir la config no se escribio en el LOCALAPPDATA del proceso."
    }
    Write-Host "OK: la config sigue al LOCALAPPDATA del usuario que ejecuta." -ForegroundColor Green
} finally {
    $env:LOCALAPPDATA = $previousLocalAppData
    if (Test-Path -LiteralPath $qRoot) {
        Remove-Item -LiteralPath $qRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}


Write-Host "`n=== [TEST 2d] Guards destructivos de restore-postgres.ps1 ===" -ForegroundColor Cyan
$restoreScript = Join-Path $rootDir "scripts\restore-postgres.ps1"
$missingDump = Join-Path ([System.IO.Path]::GetTempPath()) ("pos-missing-" + [Guid]::NewGuid().ToString("N") + ".dump")

$threw = $false
try { & $restoreScript -DumpFile $missingDump 2>$null } catch { $threw = $true }
if (-not $threw) { throw "restore-postgres.ps1 sin -Force debio rechazar la operacion." }

$threw = $false
try { & $restoreScript -DumpFile $missingDump -Force 2>$null } catch { $threw = $true }
if (-not $threw) { throw "restore-postgres.ps1 con un volcado inexistente debio fallar antes de tocar PostgreSQL." }
Write-Host "OK: restore exige -Force y valida el volcado antes de conectar." -ForegroundColor Green


Write-Host "`n=== [TEST 2d-bis] restore: Stop-Service dentro del try y arranque en finally ===" -ForegroundColor Cyan
$restoreTokens = $null
$restoreParseErrors = $null
$restoreAst = [System.Management.Automation.Language.Parser]::ParseFile($restoreScript, [ref]$restoreTokens, [ref]$restoreParseErrors)
if ($restoreParseErrors.Count -gt 0) {
    throw "Errores de sintaxis en restore-postgres.ps1:`n$($restoreParseErrors | Out-String)"
}

$stopCommands = @($restoreAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Stop-Service'
}, $true))
if ($stopCommands.Count -ne 1) {
    throw "Se esperaba exactamente un Stop-Service en restore-postgres.ps1; encontrados: $($stopCommands.Count)."
}

$node = $stopCommands[0]
$tryStatement = $null
while ($null -ne $node.Parent) {
    $node = $node.Parent
    if ($node -is [System.Management.Automation.Language.TryStatementAst]) {
        $tryStatement = $node
        break
    }
}
if ($null -eq $tryStatement) {
    throw "Stop-Service quedo fuera del bloque try: un timeout del stop dejaria el hub abajo."
}
if ($null -eq $tryStatement.Finally) {
    throw "El try que detiene el servicio no tiene finally de reinicio."
}
$startInFinally = @($tryStatement.Finally.FindAll({
    param($n)
    $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Start-Service'
}, $true))
if ($startInFinally.Count -lt 1) {
    throw "El finally no reinicia el servicio (Start-Service ausente)."
}
$stopInFinally = @($tryStatement.Finally.FindAll({
    param($n)
    $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Stop-Service'
}, $true))
if ($stopInFinally.Count -ne 0) {
    throw "Stop-Service no debe estar en el finally."
}
Write-Host "OK: Stop-Service dentro del try y Start-Service en el finally." -ForegroundColor Green


Write-Host "`n=== [TEST 2d-ter] restore: stop fallido reinicia el servicio ===" -ForegroundColor Cyan
$dynRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("pos-restore-dyn-" + [Guid]::NewGuid().ToString("N"))
try {
    $dynBin = Join-Path $dynRoot "bin"
    New-Item -ItemType Directory -Force -Path $dynBin | Out-Null
    foreach ($exe in @("psql.exe", "createdb.exe", "pg_restore.exe")) {
        Copy-Item "$env:SystemRoot\System32\cmd.exe" (Join-Path $dynBin $exe)
    }
    Set-Content -Path (Join-Path $dynRoot "dump.dump") -Value "x" -NoNewline
    $harnessPath = Join-Path $dynRoot "harness.ps1"
    $harness = @'
param([string]$Target, [string]$Dump, [string]$PgRestore)
$global:state = "Running"
$global:calls = @()
function global:Get-Service {
    [CmdletBinding()] param([string]$Name)
    $global:calls += "Get($global:state)"
    $o = [pscustomobject]@{ Status = $global:state }
    $o | Add-Member -MemberType ScriptMethod -Name WaitForStatus -Value { param($s, $t) } -Force
    $o
}
function global:Stop-Service {
    [CmdletBinding()] param([string]$Name, [switch]$Force)
    $global:calls += "Stop"
    $global:state = "Stopped"
    throw "simulated stop timeout"
}
function global:Start-Service {
    [CmdletBinding()] param([string]$Name)
    $global:calls += "Start"
    $global:state = "Running"
}
try {
    & $Target -DumpFile $Dump -Force -ConnectionString "Host=localhost;Port=5432;Database=testdb;Username=u;Password=p" -ServiceName FakeSvc -PgRestorePath $PgRestore 6>$null
} catch { }
if ($global:state -ne "Running") { throw "El servicio quedo '$($global:state)' tras un stop fallido." }
if ($global:calls -notcontains "Start") { throw "El finally no llamo a Start-Service." }
exit 0
'@
    Set-Content -Encoding UTF8 -Path $harnessPath -Value $harness
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $harnessPath -Target $restoreScript -Dump (Join-Path $dynRoot "dump.dump") -PgRestore (Join-Path $dynBin "pg_restore.exe")
    if ($LASTEXITCODE -ne 0) { throw "El harness del restore fallo (exit $LASTEXITCODE)." }
    Write-Host "OK: un stop fallido deja el servicio arriba (Start-Service en finally)." -ForegroundColor Green
} finally {
    Remove-Item -LiteralPath $dynRoot -Recurse -Force -ErrorAction SilentlyContinue
}


Write-Host "`n=== [TEST 3] Validacion de ejecucion e Idempotencia ===" -ForegroundColor Cyan
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

if ($SkipLive) {
    Write-Host "[AVISO] -SkipLive: se omite la pasada en vivo de servicio/firewall." -ForegroundColor Yellow
    Write-Host "Sintaxis, estructura y contrato funcional verificados con exito." -ForegroundColor Green
    exit 0
}

if (-not $isAdmin) {
    Write-Host "[AVISO] La prueba de ejecucion de firewall y servicio requiere elevacion de Administrador." -ForegroundColor Yellow
    Write-Host "Para ejecutar la prueba completa de idempotencia en vivo, inicie PowerShell como Administrador." -ForegroundColor Yellow
    Write-Host "Sintaxis y estructura del instalador verificadas con exito." -ForegroundColor Green
    exit 0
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
