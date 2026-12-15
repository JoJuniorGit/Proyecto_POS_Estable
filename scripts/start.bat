@echo off
setlocal EnableExtensions
set "PORT=5000"
for %%I in ("%~dp0..") do set "ROOT=%%~fI"
set "BACKEND_EXE=%ROOT%\Backend.API\bin\Debug\net10.0\Backend.API.exe"
set "DESKTOP_EXE=%ROOT%\Desktop.Client\bin\Debug\net10.0-windows\Desktop.Client.exe"
set "FORCE_BUILD=0"
if /I "%~1"=="--rebuild" set "FORCE_BUILD=1"
if /I "%~1"=="-r" set "FORCE_BUILD=1"

echo ==========================================
echo   Cleaning up previous instances...
echo ==========================================

taskkill /F /IM Desktop.Client.exe /IM Backend.API.exe /T >nul 2>&1
for /f "tokens=5" %%T in ('netstat -ano -p TCP ^| findstr /R /C:":%PORT% .*LISTENING" /C:":5001 .*LISTENING" /C:":5173 .*LISTENING"') do (
    if not "%%T"=="0" taskkill /F /PID %%T /T >nul 2>&1
)

:: Un servicio de Windows (PosBackendService) puede retener el puerto con otra cuenta: el
:: taskkill de arriba falla en silencio y el backend de desarrollo moriria con
:: "address already in use". Se aborta ANTES de lanzar una segunda instancia.
set "PORT_OWNER="
for /f "tokens=5" %%T in ('netstat -ano -p TCP ^| findstr /R /C:":%PORT% .*LISTENING"') do (
    if not "%%T"=="0" set "PORT_OWNER=%%T"
)
if defined PORT_OWNER (
    echo [ERROR] El puerto %PORT% sigue ocupado por el PID %PORT_OWNER%.
    echo         Probablemente el servicio 'PosBackendService' lo tiene abierto con otra cuenta
    echo         y este script no puede terminarlo sin privilegios.
    echo         Ejecute scripts\deshabilitar_servicio_windows.bat como Administrador
    echo         o detenga el servicio antes de continuar.
    :: pause: con doble clic la ventana se cierra al instante y el error quedaria invisible
    pause
    exit /b 1
)

echo.
echo ==========================================
echo   Starting POS System (Fast Mode)
echo ==========================================

if not exist "%ROOT%\Backend.API\certs\pos-https.pfx" (
    echo HTTPS certificate not found. Generating...
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0create-https-cert.ps1"
    if errorlevel 1 echo [WARN] Certificate generation failed. Continuing without HTTPS.
)

echo [1/3] Launching Web Frontend (parallel)...
start "Web Frontend" /D "%ROOT%\Web.Frontend" cmd /k "npm run dev"

set "BUILD_MASK=3"
if "%FORCE_BUILD%"=="1" goto :after_freshness
powershell -NoProfile -Command "$root = '%ROOT%'; $bExe = '%BACKEND_EXE%'; $dExe = '%DESKTOP_EXE%'; function Is-Stale($exe, $dirs) { if (-not (Test-Path -LiteralPath $exe)) { return $true }; $t = (Get-Item -LiteralPath $exe).LastWriteTimeUtc; foreach ($rf in @('Directory.Packages.props','Directory.Build.props')) { $p = Join-Path $root $rf; if ((Test-Path -LiteralPath $p) -and (Get-Item -LiteralPath $p).LastWriteTimeUtc -gt $t) { return $true } }; foreach ($d in $dirs) { $dp = Join-Path $root $d; if (-not (Test-Path -LiteralPath $dp)) { continue }; $stack = [System.Collections.Generic.Stack[string]]::new(); $stack.Push($dp); while ($stack.Count -gt 0) { $cur = $stack.Pop(); foreach ($sd in [System.IO.Directory]::EnumerateDirectories($cur)) { $n = [System.IO.Path]::GetFileName($sd); if ($n -ne 'bin' -and $n -ne 'obj' -and $n -ne 'logs' -and $n -ne 'wwwroot' -and $n -ne 'certs') { $stack.Push($sd) } }; foreach ($f in [System.IO.Directory]::EnumerateFiles($cur)) { if ([System.IO.File]::GetLastWriteTimeUtc($f) -gt $t) { return $true } } } }; return $false }; $m = 0; if (Is-Stale $bExe @('Core','Inventory.Module','Sales.Module','Backend.API')) { $m = $m -bor 1 }; if (Is-Stale $dExe @('Core','Sales.Module','Desktop.Client.Core','Desktop.Client')) { $m = $m -bor 2 }; exit $m"
set "BUILD_MASK=%ERRORLEVEL%"
:after_freshness

set /a "NEED_BACKEND=BUILD_MASK & 1"
set /a "NEED_DESKTOP=BUILD_MASK & 2"

if not "%NEED_BACKEND%"=="0" (
    echo [2/3] Building Backend API...
    dotnet build "%ROOT%\Backend.API\Backend.API.csproj" --no-restore -v q --nologo -m
    if errorlevel 1 (
        dotnet build "%ROOT%\Backend.API\Backend.API.csproj" -v q --nologo -m
        if errorlevel 1 (
            echo [ERROR] Backend API build failed.
            pause
            exit /b 1
        )
    )
)

echo [2/3] Launching Backend API...
start "Backend API" /D "%ROOT%\Backend.API" cmd /k "set ASPNETCORE_ENVIRONMENT=Development&& bin\Debug\net10.0\Backend.API.exe"

if not "%NEED_DESKTOP%"=="0" (
    echo [3/3] Building Desktop Client ^(parallel with API boot^)...
    dotnet build "%ROOT%\Desktop.Client\Desktop.Client.csproj" --no-restore -v q --nologo -m
    if errorlevel 1 (
        dotnet build "%ROOT%\Desktop.Client\Desktop.Client.csproj" -v q --nologo -m
        if errorlevel 1 (
            echo [ERROR] Desktop Client build failed.
            pause
            exit /b 1
        )
    )
)

echo Waiting for API on localhost:%PORT%...
powershell -NoProfile -Command "$deadline = [DateTime]::UtcNow.AddSeconds(60); while ([DateTime]::UtcNow -lt $deadline) { foreach ($h in @('127.0.0.1','::1')) { try { $c = New-Object System.Net.Sockets.TcpClient; $ar = $c.BeginConnect($h, %PORT%, $null, $null); if ($ar.AsyncWaitHandle.WaitOne(100) -and $c.Connected) { $c.Close(); exit 0 }; $c.Close() } catch {} }; Start-Sleep -Milliseconds 100 }; exit 1"
if errorlevel 1 (
    echo [WARN] Backend API did not open port %PORT% within 60s. Launching Desktop Client anyway...
) else (
    echo API is ready.
)

echo [3/3] Launching Desktop Client...
start "Desktop Client" /D "%ROOT%\Desktop.Client\bin\Debug\net10.0-windows" "%DESKTOP_EXE%"

echo.
echo ==========================================
echo   System Started Successfully.
echo   - Backend API (HTTP):  http://localhost:%PORT%
echo   - Backend API (HTTPS): https://localhost:5001  (red local: https://^<ip-del-equipo^>:5001)
echo   - Web Frontend:        http://localhost:5173
echo   - Desktop Client:      Running
echo ==========================================
endlocal
