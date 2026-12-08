@echo off
setlocal enabledelayedexpansion
cd /d "%~dp0.."

:: Verificar privilegios de Administrador
net session >nul 2>&1
if %ERRORLEVEL% NEQ 0 (
    echo Solicitando permisos de Administrador...
    powershell -Command "Start-Process cmd -ArgumentList '/c \"\"%~f0\"\"' -Verb RunAs"
    exit /b
)

:: Paquete firmado: primer argumento o publish\backend-update.zip. La firma debe estar
:: en "<paquete>.sig.json" (generada con scripts\Sign-UpdatePackage.ps1).
set "POS_UPDATE_PACKAGE=%~1"
if "%POS_UPDATE_PACKAGE%"=="" set "POS_UPDATE_PACKAGE=publish\backend-update.zip"
set "POS_UPDATER_EXE="
if exist "%~dp0..\UpdaterService\UpdaterService.exe" set "POS_UPDATER_EXE=%~dp0..\UpdaterService\UpdaterService.exe"
if not defined POS_UPDATER_EXE set "POS_UPDATER_EXE=publish\UpdaterService\UpdaterService.exe"
set "POS_UPDATER_SERVICE=PosBackendService"

echo =======================================================
echo   ACTUALIZACION DE SERVICIO POS Y BINARIOS DEL BACKEND
echo =======================================================
echo.

:: UpdaterService verifica la firma ECDsa P-256, detiene el servicio de forma graceful,
:: extrae con respaldo y rollback (UpdatePackageExtractor) y lo reinicia. Nunca se copia
:: publish\BackendAPI directamente: el updater aborta si falta el manifiesto firmado.
:: Nota: -Command debe quedar en UNA sola linea; el caret multilinea pasa literal a PowerShell.
powershell -ExecutionPolicy Bypass -Command "$ErrorActionPreference = 'Stop'; $package = [System.IO.Path]::GetFullPath($env:POS_UPDATE_PACKAGE); $updater = [System.IO.Path]::GetFullPath($env:POS_UPDATER_EXE); $serviceName = $env:POS_UPDATER_SERVICE; Write-Host '[1/3] Validando paquete firmado y UpdaterService...'; if (-not (Test-Path -LiteralPath $package -PathType Leaf)) { throw \"No existe el paquete de actualizacion '$package'. Genere el .zip del publish y paselo como primer argumento (o publiquelo en publish\backend-update.zip).\" }; if (-not (Test-Path -LiteralPath \"$package.sig.json\" -PathType Leaf)) { throw \"Falta la firma '$package.sig.json'. Firme el paquete con scripts\Sign-UpdatePackage.ps1 antes de actualizar; no se permite copiar binarios sin firma.\" }; if (-not (Test-Path -LiteralPath $updater -PathType Leaf)) { throw \"No existe UpdaterService.exe en '$updater'. Publique UpdaterService con: dotnet publish UpdaterService\UpdaterService.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish\UpdaterService. No se permite la copia directa sin verificacion.\" }; $nssmDir = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\PosBackendService\Parameters' -ErrorAction SilentlyContinue).AppDirectory; if ($nssmDir -and (Test-Path $nssmDir)) { $target = $nssmDir } elseif (Test-Path \"${env:ProgramFiles}\Sistema POS Administrador\BackendAPI\") { $target = \"${env:ProgramFiles}\Sistema POS Administrador\BackendAPI\" } elseif (Test-Path \"${env:ProgramFiles(x86)}\Sistema POS Administrador\BackendAPI\") { $target = \"${env:ProgramFiles(x86)}\Sistema POS Administrador\BackendAPI\" } else { throw 'Directorio de instalacion del servicio no encontrado.' }; Write-Host \"Paquete: $package\"; Write-Host \"Destino: $target\"; Write-Host '[2/3] Verificando firma ECDsa y aplicando actualizacion (stop, extraccion con rollback, start)...'; & $updater --package $package --serviceName $serviceName --targetDir $target; if ($LASTEXITCODE -ne 0) { throw \"UpdaterService aborto la actualizacion (codigo $LASTEXITCODE). El servicio y los binarios no deben considerarse actualizados; revise el log mostrado arriba.\" }; Write-Host '[3/3] Verificando servicio...'; $svc = Get-Service -Name $serviceName -ErrorAction SilentlyContinue; if ($svc) { $svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(15)) }; Write-Host 'ACTUALIZACION COMPLETADA CON EXITO.' -ForegroundColor Green"
if %ERRORLEVEL% NEQ 0 (
    echo ERROR: Fallo la actualizacion. Revise el mensaje anterior.
    pause
    exit /b 1
)

pause
