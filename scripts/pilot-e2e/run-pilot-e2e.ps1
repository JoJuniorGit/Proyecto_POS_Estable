param(
    [string]$LanIp = $env:PILOT_LAN_IP,
    [switch]$KeepDbs,
    [switch]$SkipBuild,
    [int]$WpfBlock1TimeoutMs = 1200000,
    [int]$WebTimeoutMs = 600000,
    [int]$WpfBlock3TimeoutMs = 600000
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$artifacts = Join-Path $root 'artifacts\pilot-e2e'
$pilotDir = Join-Path $root 'scripts\pilot-e2e'

$envPath = Join-Path $root '.env'
$dbPassword = ''
if (Test-Path $envPath) {
    $line = Get-Content -LiteralPath $envPath | Where-Object { $_ -match '^DB_PASSWORD=' } | Select-Object -First 1
    if ($line) { $dbPassword = ($line -split '=', 2)[1].Trim().Trim('"') }
}
if (-not $dbPassword) { throw "DB_PASSWORD no encontrado en $envPath" }

if (-not $LanIp) {
    $candidates = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction Stop |
        Where-Object { $_.AddressState -eq 'Preferred' -and $_.IPAddress -notmatch '^(127\.|169\.254\.|100\.)' -and $_.InterfaceAlias -notmatch 'Loopback|Tailscale' }
    $preferred = $candidates | Where-Object { $_.IPAddress -match '^192\.168\.' } | Select-Object -First 1
    if (-not $preferred) { $preferred = $candidates | Select-Object -First 1 }
    if (-not $preferred) { throw 'No se pudo detectar la IP LAN; pase -LanIp' }
    $LanIp = $preferred.IPAddress
}

$dbName = 'commandcenter_pilot_e2e'
$restoreDb = 'commandcenter_pilot_restore_check'
$apiBase = "http://${LanIp}:5050"
$webUrl = "http://${LanIp}:5173"
$dbConn = "Host=localhost;Port=5432;Database=$dbName;Username=postgres;Password=$dbPassword"
$adminSeedPassword = 'PilotSeed!2026'

$dirs = @{
    backend = Join-Path $artifacts 'backend'
    wpf     = Join-Path $artifacts 'wpf'
    web     = Join-Path $artifacts 'web'
    pdfs    = Join-Path $artifacts 'pdfs'
    backup  = Join-Path $artifacts 'backup'
    seed    = Join-Path $artifacts 'seed'
    proxy   = Join-Path $artifacts 'proxy'
}

New-Item -ItemType Directory -Force -Path $artifacts | Out-Null
Get-ChildItem -LiteralPath $artifacts -Force | Where-Object { $_.Name -ne 'git-baseline.txt' } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
foreach ($d in $dirs.Values) { New-Item -ItemType Directory -Force -Path $d | Out-Null }

$env:PGPASSWORD = $dbPassword
$psql = 'C:\Program Files\PostgreSQL\18\bin\psql.exe'
if (-not (Test-Path -LiteralPath $psql)) {
    $found = Get-Command psql.exe -ErrorAction SilentlyContinue
    if (-not $found) { throw 'psql.exe no encontrado' }
    $psql = $found.Source
}

$script:runLog = [System.Collections.Generic.List[string]]::new()
function Write-RunLog {
    param([string]$Message)
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $Message
    $script:runLog.Add($line)
    Write-Host $line
}

function Quote-Arg {
    param([string]$Value)
    if ($Value -match '[\s"]') { return '"' + ($Value -replace '"', '\"') + '"' }
    return $Value
}

function Invoke-Capture {
    param(
        [string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory = $root,
        [string]$LogPath,
        [int]$TimeoutMs = 0
    )
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $FilePath
    $psi.WorkingDirectory = $WorkingDirectory
    foreach ($arg in $Arguments) { $psi.ArgumentList.Add($arg) }
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $proc = [System.Diagnostics.Process]::Start($psi)
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()
    if ($TimeoutMs -gt 0) {
        if (-not $proc.WaitForExit($TimeoutMs)) {
            try { $proc.Kill($true) } catch { }
            $script:lastTimedOut = $true
        }
    } else {
        $proc.WaitForExit()
    }
    $stdout = ''
    $stderr = ''
    try { $stdout = $outTask.GetAwaiter().GetResult() } catch { $stdout = '' }
    try { $stderr = $errTask.GetAwaiter().GetResult() } catch { $stderr = '' }
    if ($LogPath) {
        $parent = Split-Path -Parent $LogPath
        if ($parent -and -not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
        $combined = $stdout
        if ($stderr) { $combined += "`n--- STDERR ---`n" + $stderr }
        Set-Content -LiteralPath $LogPath -Value $combined -Encoding UTF8
    }
    $code = -1
    try { if ($proc.HasExited) { $code = $proc.ExitCode } } catch { }
    return [pscustomobject]@{ ExitCode = $code; StdOut = $stdout; StdErr = $stderr }
}

function Wait-HttpOk {
    param([string]$Url, [int]$TimeoutSec = 120, [int]$ExpectedStatus = 200)
    $headers = @{ 'X-Client-Version' = '1.0.0'; 'X-Client-Platform' = 'Desktop' }
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        try {
            $resp = Invoke-WebRequest -Uri $Url -Headers $headers -TimeoutSec 5 -SkipCertificateCheck -ErrorAction Stop
            if ([int]$resp.StatusCode -eq $ExpectedStatus) { return $true }
        } catch { }
        Start-Sleep -Milliseconds 700
    }
    return $false
}

function Stop-ProcessSafe {
    param($Process, [string]$Name)
    if ($null -eq $Process) { return }
    try {
        if (-not $Process.HasExited) {
            Stop-Process -Id $Process.Id -Force -ErrorAction SilentlyContinue
            $script:stopped.Add($Name)
        }
    } catch { }
}

function Stop-PortListeners {
    param([int[]]$Ports)
    foreach ($port in $Ports) {
        try {
            $owners = Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Where-Object { $_.LocalPort -eq $port } | Select-Object -ExpandProperty OwningProcess -Unique
            foreach ($ownerPid in $owners) {
                if ($ownerPid -and $ownerPid -ne $PID) {
                    Stop-Process -Id $ownerPid -Force -ErrorAction SilentlyContinue
                    $script:stopped.Add("port:$port pid:$ownerPid")
                }
            }
        } catch { }
    }
}

$script:stopped = [System.Collections.Generic.List[string]]::new()
$stepResults = [ordered]@{}
$fatalError = $null
$backendProc = $null
$lanProxyProc = $null
$wpfProxyProc = $null
$viteProc = $null
$startedAt = Get-Date

Write-RunLog "root=$root lanIp=$LanIp apiBase=$apiBase webUrl=$webUrl"

try {
    # 0) Cleanup stale processes.
    Get-Process -Name 'Desktop.Client', 'PilotUiAutomation' -ErrorAction SilentlyContinue | ForEach-Object { try { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue } catch { } }
    Stop-PortListeners -Ports @(5000, 5001, 5050, 5051, 5100, 5101, 5173)
    Start-Sleep -Milliseconds 600

    # 1) Build Release artifacts (no source edits).
    if (-not $SkipBuild) {
        Write-RunLog 'Building Backend.API, Desktop.Client and PilotUiAutomation (Release)...'
        $buildRuns = @(
            @{ name = 'backend'; proj = 'Backend.API\Backend.API.csproj'; log = 'build-backend.log' },
            @{ name = 'desktop'; proj = 'Desktop.Client\Desktop.Client.csproj'; log = 'build-desktop.log' },
            @{ name = 'harness'; proj = 'tests\PilotUiAutomation\PilotUiAutomation.csproj'; log = 'build-harness.log' }
        )
        $buildSummary = @{}
        foreach ($b in $buildRuns) {
            $r = Invoke-Capture -FilePath 'dotnet' -Arguments @('build', (Join-Path $root $b.proj), '-c', 'Release', '--nologo', '-v', 'm') -LogPath (Join-Path $artifacts $b.log) -TimeoutMs 300000
            $buildSummary[$b.name] = $r.ExitCode
            if ($r.ExitCode -ne 0) { throw "Build falló para $($b.proj) (ver artifacts/pilot-e2e/$($b.log))" }
        }
        $buildSummary | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $artifacts 'build.json') -Encoding UTF8
        $stepResults['build'] = 'ok'
    }

    # 2) Reset isolated databases.
    Write-RunLog 'Resetting isolated PostgreSQL databases...'
    & $psql -U postgres -h localhost -d postgres -v ON_ERROR_STOP=1 -c "DROP DATABASE IF EXISTS `"$restoreDb`" WITH (FORCE);" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'No se pudo dropear commandcenter_pilot_restore_check' }
    & $psql -U postgres -h localhost -d postgres -v ON_ERROR_STOP=1 -c "DROP DATABASE IF EXISTS `"$dbName`" WITH (FORCE);" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "No se pudo dropear $dbName" }
    & $psql -U postgres -h localhost -d postgres -v ON_ERROR_STOP=1 -c "CREATE DATABASE `"$dbName`";" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "No se pudo crear $dbName" }
    $stepResults['db_reset'] = 'ok'

    # 3) Start Backend.API (Release) with isolated DB + test backup directory.
    Write-RunLog 'Starting Backend.API...'
    $backendExe = Join-Path $root 'Backend.API\bin\Release\net10.0\Backend.API.exe'
    $backendBin = Split-Path -Parent $backendExe
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:PORT = '5000'
    $env:DB_PASSWORD = $dbPassword
    $env:ConnectionStrings__DefaultConnection = $dbConn
    $env:SystemSettings__AdminSeedPassword = $adminSeedPassword
    $env:BcvSettings__AutoSyncIntervalMinutes = '0'
    $env:Backup__Enabled = 'true'
    $env:Backup__Directory = $dirs.backup
    $env:Backup__PostgresBinPath = 'C:\Program Files\PostgreSQL\18\bin'
    $env:Backup__ProcessTimeoutMinutes = '5'
    $backendProc = Start-Process -FilePath $backendExe -WorkingDirectory $backendBin -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $dirs.backend 'backend.log') `
        -RedirectStandardError (Join-Path $dirs.backend 'backend.err.log') -PassThru
    if (-not (Wait-HttpOk -Url 'http://127.0.0.1:5000/health' -TimeoutSec 150)) {
        throw 'Backend.API no respondió /health en 127.0.0.1:5000 (ver artifacts/pilot-e2e/backend/backend*.log)'
    }
    Write-RunLog 'Backend health OK on 127.0.0.1:5000'

    # 4) LAN forwarder 192.168.x.x:5050 -> 127.0.0.1:5000 (real LAN API endpoint).
    Write-RunLog 'Starting LAN TCP forwarder...'
    $lanProxyProc = Start-Process -FilePath 'node.exe' -ArgumentList @('scripts/pilot-e2e/tcp-proxy.mjs', "--host=$LanIp", '--port=5050', '--targetHost=127.0.0.1', '--targetPort=5000', '--controlPort=5051', '--log=artifacts/pilot-e2e/proxy/lan-proxy.log') -WorkingDirectory $root -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $dirs.proxy 'lan-proxy.out.log') -RedirectStandardError (Join-Path $dirs.proxy 'lan-proxy.err.log') -PassThru
    if (-not (Wait-HttpOk -Url "$apiBase/health" -TimeoutSec 30)) {
        throw "LAN API endpoint $apiBase/health no respondió 200 (ver artifacts/pilot-e2e/proxy/lan-proxy*.log)"
    }
    Write-RunLog "LAN API health OK at $apiBase/health"

    # 5) WPF TLS TCP proxy 127.0.0.1:5100 -> 127.0.0.1:5001 with cut/restore control on 5101.
    Write-RunLog 'Starting WPF TLS proxy...'
    $wpfProxyProc = Start-Process -FilePath 'node.exe' -ArgumentList @('scripts/pilot-e2e/tcp-proxy.mjs', '--host=127.0.0.1', '--port=5100', '--targetHost=127.0.0.1', '--targetPort=5001', '--controlPort=5101', '--log=artifacts/pilot-e2e/wpf/proxy.log') -WorkingDirectory $root -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $dirs.proxy 'wpf-proxy.out.log') -RedirectStandardError (Join-Path $dirs.proxy 'wpf-proxy.err.log') -PassThru
    if (-not (Wait-HttpOk -Url 'http://127.0.0.1:5101/status' -TimeoutSec 20)) { throw 'WPF proxy control no respondió' }

    # 6) Deterministic seed through real API + isolated DB.
    Write-RunLog 'Running seed-pilot.mjs...'
    $env:PILOT_DB = $dbName
    $env:PILOT_DB_PASSWORD = $dbPassword
    $seedRun = Invoke-Capture -FilePath 'node' -Arguments @('scripts/pilot-e2e/seed-pilot.mjs', "--api=$apiBase", "--db=$dbName") -LogPath (Join-Path $dirs.seed 'seed-run.log') -TimeoutMs 240000
    if ($seedRun.ExitCode -ne 0) { throw "Seed falló (ver artifacts/pilot-e2e/seed/seed-run.log)" }
    Copy-Item -LiteralPath (Join-Path $dirs.seed 'seed-run.log') -Destination (Join-Path $dirs.seed 'seed-run.log') -Force -ErrorAction SilentlyContinue
    $stepResults['seed'] = 'ok'
    Write-RunLog 'Seed complete'

    # 7) Vite dev server bound to 0.0.0.0:5173 with LAN API target.
    Write-RunLog 'Starting Vite dev server...'
    $env:VITE_API_URL = $apiBase
    $viteProc = Start-Process -FilePath 'cmd.exe' -ArgumentList @('/c', 'npm --prefix Web.Frontend run dev -- --host 0.0.0.0 --port 5173 --strictPort') -WorkingDirectory $root -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $dirs.proxy 'vite.out.log') -RedirectStandardError (Join-Path $dirs.proxy 'vite.err.log') -PassThru
    if (-not (Wait-HttpOk -Url "$webUrl/" -TimeoutSec 90)) {
        throw "Vite no respondió en $webUrl (ver artifacts/pilot-e2e/proxy/vite.*.log)"
    }
    Write-RunLog "Vite reachable at $webUrl"

    $pids = [ordered]@{
        backend = if ($backendProc) { $backendProc.Id } else { $null }
        lanProxy = if ($lanProxyProc) { $lanProxyProc.Id } else { $null }
        wpfProxy = if ($wpfProxyProc) { $wpfProxyProc.Id } else { $null }
        vite = if ($viteProc) { $viteProc.Id } else { $null }
        lanIp = $LanIp
    }
    $pids | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $artifacts 'pids.json') -Encoding UTF8

    # 8) WPF Block 1 scenarios (expected findings: 1.7).
    Write-RunLog 'Running WPF Block 1 scenarios (1.1-1.7)...'
    $env:PILOT_DB_CONNECTION = $dbConn
    $harnessExe = Join-Path $root 'tests\PilotUiAutomation\bin\Release\net10.0-windows\PilotUiAutomation.exe'
    $wpf1 = Invoke-Capture -FilePath $harnessExe -Arguments @("--repo=$root", '--only=1.1,1.2,1.3,1.4,1.5,1.6,1.7') -LogPath (Join-Path $dirs.wpf 'run-block1.log') -TimeoutMs $WpfBlock1TimeoutMs
    $stepResults['wpf_block1_exit'] = $wpf1.ExitCode
    if (Test-Path (Join-Path $dirs.wpf 'wpf-results.json')) {
        Copy-Item (Join-Path $dirs.wpf 'wpf-results.json') (Join-Path $dirs.wpf 'wpf-results-block1.json') -Force
    }
    Write-RunLog "WPF Block 1 exit=$($wpf1.ExitCode)"

    # 9) Web Block 2 Playwright suite via LAN mobile viewport (expected findings: 2.3, 2.4).
    Write-RunLog 'Running Web Block 2 Playwright suite...'
    $env:PILOT_WEB_URL = $webUrl
    $env:PILOT_LAN_IP = $LanIp
    $npx = (Get-Command npx.cmd -ErrorAction SilentlyContinue).Source
    if (-not $npx) { $npx = 'npx.cmd' }
    $webRun = Invoke-Capture -FilePath $npx -Arguments @('playwright', 'test', '--config', 'playwright.pilot.config.js') -WorkingDirectory (Join-Path $root 'Web.Frontend') -LogPath (Join-Path $dirs.web 'run-playwright.log') -TimeoutMs $WebTimeoutMs
    $stepResults['web_exit'] = $webRun.ExitCode
    Write-RunLog "Web Playwright exit=$($webRun.ExitCode)"

    # 10) WPF Block 3 scenarios: 3.1 network cut and 3.2 daily closure.
    Write-RunLog 'Running WPF Block 3 scenarios (3.1, 3.2)...'
    $wpf3 = Invoke-Capture -FilePath $harnessExe -Arguments @("--repo=$root", '--only=3.1,3.2') -LogPath (Join-Path $dirs.wpf 'run-block3.log') -TimeoutMs $WpfBlock3TimeoutMs
    $stepResults['wpf_block3_exit'] = $wpf3.ExitCode
    if (Test-Path (Join-Path $dirs.wpf 'wpf-results.json')) {
        Copy-Item (Join-Path $dirs.wpf 'wpf-results.json') (Join-Path $dirs.wpf 'wpf-results-block3.json') -Force
    }
    Write-RunLog "WPF Block 3 exit=$($wpf3.ExitCode)"

    # 11) Block 4.1 PDF download/audit/render/print attempt.
    Write-RunLog 'Running Block 4.1 PDF audit...'
    $pdfRun = Invoke-Capture -FilePath 'node' -Arguments @('scripts/pilot-e2e/block4-pdfs.mjs') -LogPath (Join-Path $artifacts 'block4-pdfs.log') -TimeoutMs 300000
    $stepResults['block4_pdfs_exit'] = $pdfRun.ExitCode
    Write-RunLog "Block 4.1 exit=$($pdfRun.ExitCode)"

    # 12) Block 4.2 backup + restore into isolated check DB + row counts.
    Write-RunLog 'Running Block 4.2 backup/restore verification...'
    $env:PILOT_BACKUP_DIR = $dirs.backup
    $backupRun = Invoke-Capture -FilePath 'node' -Arguments @('scripts/pilot-e2e/block4-backup-restore.mjs') -LogPath (Join-Path $artifacts 'block4-backup-restore.log') -TimeoutMs 360000
    $stepResults['block4_backup_exit'] = $backupRun.ExitCode
    Write-RunLog "Block 4.2 exit=$($backupRun.ExitCode)"
}
catch {
    $fatalError = $_.Exception.Message
    Write-RunLog "FATAL: $fatalError"
}
finally {
    # Teardown: stop all started processes and drop the two isolated databases.
    Write-RunLog 'Teardown: stopping processes...'
    Get-Process -Name 'Desktop.Client', 'PilotUiAutomation' -ErrorAction SilentlyContinue | ForEach-Object { try { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue } catch { } }
    Stop-ProcessSafe -Process $viteProc -Name 'vite-wrapper'
    Stop-PortListeners -Ports @(5173)
    Stop-ProcessSafe -Process $wpfProxyProc -Name 'wpf-proxy'
    Stop-PortListeners -Ports @(5100, 5101)
    Stop-ProcessSafe -Process $lanProxyProc -Name 'lan-proxy'
    Stop-PortListeners -Ports @(5050, 5051)
    Stop-ProcessSafe -Process $backendProc -Name 'backend'
    Stop-PortListeners -Ports @(5000, 5001)
    Start-Sleep -Milliseconds 900

    $dropped = @()
    $remaining = -1
    if (-not $KeepDbs) {
        try {
            & $psql -U postgres -h localhost -d postgres -v ON_ERROR_STOP=1 -c "DROP DATABASE IF EXISTS `"$restoreDb`" WITH (FORCE);" | Out-Null
            & $psql -U postgres -h localhost -d postgres -v ON_ERROR_STOP=1 -c "DROP DATABASE IF EXISTS `"$dbName`" WITH (FORCE);" | Out-Null
            $dropped = @($dbName, $restoreDb)
            $remainingRaw = & $psql -U postgres -h localhost -d postgres -t -A -c "SELECT count(*) FROM pg_database WHERE datname IN ('$dbName','$restoreDb');"
            $remaining = [int]($remainingRaw | Select-Object -First 1)
        } catch {
            Write-RunLog "Teardown drop failed: $($_.Exception.Message)"
        }
    }
    $teardown = [ordered]@{
        at = (Get-Date).ToString('o')
        stoppedProcesses = $script:stopped
        databasesDropped = $dropped
        keepDbs = [bool]$KeepDbs
        remainingTempDatabases = $remaining
        ok = ($KeepDbs -or ($dropped.Count -eq 2 -and $remaining -eq 0))
    }
    $teardown | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $artifacts 'teardown.json') -Encoding UTF8

    $summary = [ordered]@{
        startedAt = $startedAt.ToString('o')
        finishedAt = (Get-Date).ToString('o')
        lanIp = $LanIp
        apiBase = $apiBase
        webUrl = $webUrl
        fatalError = $fatalError
        steps = $stepResults
        teardown = $teardown
    }
    $summary | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $artifacts 'run-summary.json') -Encoding UTF8
}

# Build report after teardown (report includes DB teardown evidence and git integrity).
try {
    $reportLog = Join-Path $artifacts 'report-build.log'
    $reportRun = Invoke-Capture -FilePath 'node' -Arguments @('scripts/pilot-e2e/build-report.mjs') -LogPath $reportLog -TimeoutMs 120000
    Write-RunLog "Report build exit=$($reportRun.ExitCode)"
} catch {
    Write-RunLog "Report build error: $($_.Exception.Message)"
}

if ($fatalError) {
    Write-Error "Pilot E2E run failed: $fatalError"
    exit 2
}
exit 0
