; Script Inno Setup para Sistema POS Administrador
#define MyAppName "Sistema POS Administrador"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "Soluciones POS"
#define MyAppExeName "Desktop.Client.exe"

; Handoff 07-C: la descarga nativa de Inno (TDownloadWizardPage/DownloadTemporaryFile)
; requiere Inno Setup 6.5 o superior.
#if VER < EncodeVer(6,5,0)
  #error "Se requiere Inno Setup 6.5 o superior para descargar PostgreSQL durante el setup."
#endif

[Setup]
AppId={{C82F4D59-57C8-4A12-B603-7D1C2A59F890}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
OutputDir=..\dist_installer
OutputBaseFilename=POS_System_Setup_v1.0.0
#ifdef FastBuild
Compression=zip/1
#else
Compression=lzma2/fast
#endif
CompressionThreads=auto
; Inno Setup 7 lo declara obsoleto y ya usa un proceso separado por defecto.
#ifdef InnoSetup6
LZMAUseSeparateProcess=yes
#endif
SolidCompression=no
WizardStyle=modern
PrivilegesRequired=admin
SetupIconFile=app.ico
UninstallDisplayIcon={app}\DesktopClient\{#MyAppExeName}

[Languages]
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Handoff 07: el rol se elige en el wizard. Hub instala el backend y sus
; herramientas; Cliente desktop instala solo WPF + Configure-PosClient.ps1.
; Publicación Autónoma Backend API (.NET Self-Contained)
; 8.27-A01/A04: se excluyen appsettings de entorno y el pfx stale del puesto de build;
; el certificado HTTPS se genera en la MÁQUINA DESTINO (tools\create-https-cert.ps1) para
; que sus SANs correspondan al cliente y nunca viajen credenciales de desarrollo.
Source: "..\publish\BackendAPI\*"; DestDir: "{app}\BackendAPI"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: IsHubRole; Excludes: "appsettings.Production.json,appsettings.Development.json,certs\pos-https.pfx,secrets.json,*.br,*.gz"
; Los assets web .br/.gz ya vienen comprimidos: copiarlos sin recompresión acelera el instalador.
Source: "..\publish\BackendAPI\wwwroot\*.br"; DestDir: "{app}\BackendAPI\wwwroot"; Flags: ignoreversion recursesubdirs createallsubdirs nocompression; Check: IsHubRole
Source: "..\publish\BackendAPI\wwwroot\*.gz"; DestDir: "{app}\BackendAPI\wwwroot"; Flags: ignoreversion recursesubdirs createallsubdirs nocompression; Check: IsHubRole
; Publicación Autónoma Cliente WPF Desktop (.NET Self-Contained)
Source: "..\publish\DesktopClient\*"; DestDir: "{app}\DesktopClient"; Flags: ignoreversion recursesubdirs createallsubdirs
; NSSM ejecutable y Licencia (Opcional: Si está presente se empaqueta, si no se usa el fallback sc.exe)
#if FileExists("nssm.exe")
Source: "nssm.exe"; DestDir: "{app}\BackendAPI"; Flags: ignoreversion; Check: IsHubRole
#endif
#if FileExists("NSSM_LICENSE.txt")
Source: "NSSM_LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion; Check: IsHubRole
#endif
; Script PowerShell de Configuración Idempotente (Firewall, NSSM, Env Vars)
Source: "Configure-PosService.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion; Check: IsHubRole
; Handoff 07-C: instalación/reparación idempotente de PostgreSQL local.
; La copia dontcopy se extrae a {tmp} antes de copiar archivos, para instalar PostgreSQL
; antes de que el backend exista (un fallo de descarga no deja un servicio a medias).
Source: "Ensure-Postgres.ps1"; Flags: dontcopy; Check: IsHubRole
Source: "Ensure-Postgres.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion; Check: IsHubRole
; Handoff 07: configuración del cliente desktop (dirección del hub en client_settings.json)
Source: "Configure-PosClient.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion
; 8.27-A02/A4: scripts de operación desplegados al puesto: certificado HTTPS por sitio y backup PostgreSQL
Source: "..\scripts\create-https-cert.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion; Check: IsHubRole
Source: "..\scripts\backup-postgres.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion; Check: IsHubRole
; Handoff 07: restore controlado del hub (exige -Force; ver INSTALLATION-advanced §8)
Source: "..\scripts\restore-postgres.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion; Check: IsHubRole
; 8.69-A1: reinicio fácil del servicio (Req.9, DQ-009 opción C); detecta nssm.exe relativo a la instalación
Source: "RestartPOS.bat"; DestDir: "{app}"; Flags: ignoreversion; Check: IsHubRole
; 8.107-A1: monitoreo de salud y SLO (headless + dashboard WinForms) y plantilla de config compartida
Source: "..\docs\monitor-health.ps1"; DestDir: "{app}\tools\monitoring"; Flags: ignoreversion; Check: IsHubRole
Source: "..\docs\monitor-health-ui.ps1"; DestDir: "{app}\tools\monitoring"; Flags: ignoreversion; Check: IsHubRole
Source: "..\docs\monitor-config.json.example"; DestDir: "{app}\tools\monitoring"; Flags: ignoreversion; Check: IsHubRole


[Dirs]
Name: "{commonappdata}\Registro de cierres"; Permissions: users-modify; Check: IsHubRole
; 8.107-A1: datos del monitoreo (CSVs, log, estado y resumen SLO) escribibles sin elevacion
Name: "{commonappdata}\CommandCenterPOS\monitoring"; Permissions: users-modify; Check: IsHubRole

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\DesktopClient\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\DesktopClient\{#MyAppExeName}"; Tasks: desktopicon
Name: "{autoprograms}\{#MyAppName}\Reiniciar Sistema POS"; Filename: "{app}\RestartPOS.bat"; IconFilename: "{app}\DesktopClient\{#MyAppExeName}"; Check: IsHubRole
Name: "{autodesktop}\Reiniciar Sistema POS"; Filename: "{app}\RestartPOS.bat"; IconFilename: "{app}\DesktopClient\{#MyAppExeName}"; Tasks: desktopicon; Check: IsHubRole
; 8.107-A1: acceso directo al Monitor de Salud (dashboard WinForms de monitor-health.ps1),
; lanzado con el console PowerShell 5.1 oculto y la config compartida de ProgramData.
Name: "{autoprograms}\{#MyAppName}\Monitor de Salud"; Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\tools\monitoring\monitor-health.ps1"" -Dashboard -Config ""{commonappdata}\CommandCenterPOS\monitoring\monitor-config.json"""; IconFilename: "{app}\DesktopClient\{#MyAppExeName}"; Check: IsHubRole
Name: "{autodesktop}\Monitor de Salud"; Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\tools\monitoring\monitor-health.ps1"" -Dashboard -Config ""{commonappdata}\CommandCenterPOS\monitoring\monitor-config.json"""; IconFilename: "{app}\DesktopClient\{#MyAppExeName}"; Tasks: desktopicon; Check: IsHubRole

[Run]
; El registro/actualización del servicio y la regla de firewall se gestionan en [Code] (ssPostInstall):
; - Guard de reinstalación: si PosBackendService ya existe se actualiza (binPath) en vez de fallar (INSTALLATION.md §5).
; - 8.29-A1: los secretos (cadena de conexión, contraseña semilla, clave JWT y contraseña del
;   certificado) residen ÚNICAMENTE en BackendAPI\secrets.json con ACL restrictiva; NO viajan
;   por argv ni AppEnvironmentExtra del servicio NSSM (INSTALLATION.md §2.5, §3.5).
; - Firewall: solo HTTP 5000 a la subred local (INSTALLATION.md §3.2, §5).
; Iniciar Cliente Desktop al finalizar el Setup
Filename: "{app}\DesktopClient\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Handoff 07: en rol Cliente no existen servicio, firewall ni tareas del hub;
; la limpieza se limita a los equipos que instalaron el backend.
Filename: "schtasks.exe"; Parameters: "/delete /tn ""Sistema POS - Monitor de Salud"" /f"; Flags: runhidden; Check: IsHubInstalled; RunOnceId: "DeleteHealthMonitorTask"
Filename: "schtasks.exe"; Parameters: "/delete /tn ""Sistema POS - Backup PostgreSQL"" /f"; Flags: runhidden; Check: IsHubInstalled; RunOnceId: "DeleteBackupPostgresTask"
Filename: "netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Sistema POS - Backend API (TCP 5000)"""; Flags: runhidden; Check: IsHubInstalled; RunOnceId: "DeleteFirewallRuleBackendApi"
Filename: "netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Sistema POS - Backend API (TCP 5000/5001)"""; Flags: runhidden; Check: IsHubInstalled; RunOnceId: "DeleteFirewallRuleBackendApiLegacy"
; Detención y eliminación silenciosa del servicio de Windows al desinstalar (NSSM)
Filename: "{app}\BackendAPI\nssm.exe"; Parameters: "stop PosBackendService"; Flags: runhidden; Check: HasNssm; RunOnceId: "StopBackendServiceNssm"
Filename: "{app}\BackendAPI\nssm.exe"; Parameters: "remove PosBackendService confirm"; Flags: runhidden; Check: HasNssm; RunOnceId: "RemoveBackendServiceNssm"

; Detención y eliminación silenciosa del servicio de Windows al desinstalar (sc.exe)
Filename: "sc.exe"; Parameters: "stop PosBackendService"; Flags: runhidden; Check: HasScService; RunOnceId: "StopBackendServiceSc"
Filename: "sc.exe"; Parameters: "delete PosBackendService"; Flags: runhidden; Check: HasScService; RunOnceId: "DeleteBackendServiceSc"

; Handoff 07-C: PostgreSQL local del hub. Política de datos: se detiene el servicio y se
; deja en arranque manual; NO se borra pgdata ni se ejecuta el desinstalador de EDB.
; El retiro completo es manual y está documentado en installer\README.md §0.1.
Filename: "sc.exe"; Parameters: "stop postgresql-x64-16"; Flags: runhidden; Check: HasLocalPostgres; RunOnceId: "StopLocalPostgres"
Filename: "sc.exe"; Parameters: "config postgresql-x64-16 start= demand"; Flags: runhidden; Check: HasLocalPostgres; RunOnceId: "SetLocalPostgresManualStart"

[UninstallDelete]
; Handoff 07-C: estado de recuperación del instalador (contraseña local), no datos del hub.
Type: files; Name: "{app}\postgres-install.state"

[Code]
const
  ServiceName = 'PosBackendService';
  FirewallRuleHttp = 'Sistema POS - Backend API (TCP 5000)';
  FirewallRuleLegacy = 'Sistema POS - Backend API (TCP 5000/5001)';
  // Handoff 07-C: PostgreSQL 16 local por descarga (Hub). Versión y hash fijos:
  // si EDB republica el archivo, actualizar ambos y documentarlo en installer\README.md.
  PostgresServiceName = 'postgresql-x64-16';
  PostgresInstallerFile = 'postgresql-16.6-1-windows-x64.exe';
  PostgresInstallerUrl = 'https://get.enterprisedb.com/postgresql/postgresql-16.6-1-windows-x64.exe';
  PostgresInstallerSha256 = '579aaf53ccf287ffafd901b992bc8b987d3f9f98af2651b2f695dc2d5eb345a6';
  PostgresDatabase = 'CommandCenterDb';
  PostgresPort = 5432;
  PostgresStateFile = 'postgres-install.state';

var
  RolePage: TInputOptionWizardPage;
  ClientPage: TInputQueryWizardPage;
  LocalPgPage: TInputOptionWizardPage;
  DbPage: TInputQueryWizardPage;
  AdminPage: TInputQueryWizardPage;
  UpdatePage: TInputQueryWizardPage;
  DownloadPage: TDownloadWizardPage;
  RequestedClientRole: Boolean;
  RequestedHubUrl: String;
  // -1 = no especificado por /LOCALPG; 0 = externo; 1 = PostgreSQL local.
  RequestedLocalPg: Integer;
  LocalPgPassword: String;
  EffectivePgPassword: String;
  PostgresDownloaded: Boolean;

procedure WriteProtectedSecretsFile(AppDir: String; ConnString, JwtKey, CertPass, SeedPass: String); forward;

// Handoff 07-B: el rol también se puede fijar por línea de comandos para
// despliegues desatendidos de cajas: /ROLE=client [/HUBURL=https://host:5001/].
// Sin parámetro, el silencioso conserva el rol Hub (compatibilidad con 07).
function InitializeSetup: Boolean;
begin
  Result := True;
  RequestedClientRole := Lowercase(Trim(ExpandConstant('{param:ROLE|hub}'))) = 'client';
  RequestedHubUrl := Trim(ExpandConstant('{param:HUBURL|}'));
  RequestedLocalPg := -1;
  if Trim(ExpandConstant('{param:LOCALPG|}')) = '0' then
    RequestedLocalPg := 0
  else if Trim(ExpandConstant('{param:LOCALPG|}')) = '1' then
    RequestedLocalPg := 1;
end;

// Handoff 07: rol del equipo. 0 = Hub (PC principal), 1 = Cliente desktop.
function IsClientRole: Boolean;
begin
  if Assigned(RolePage) then
    Result := RolePage.SelectedValueIndex = 1
  else
    Result := RequestedClientRole;
end;

function IsHubRole: Boolean;
begin
  Result := not IsClientRole;
end;

// Handoff 07-C: la casilla de PostgreSQL local es exclusiva del Hub. En silencio,
// sin /LOCALPG, se conserva el default marcado (compatibilidad con 07).
function IsLocalPostgresSelected: Boolean;
begin
  Result := IsHubRole;
  if not Result then
    Exit;
  if RequestedLocalPg = 0 then
    Result := False
  else if RequestedLocalPg = 1 then
    Result := True
  else if Assigned(LocalPgPage) then
    Result := LocalPgPage.Values[0]
  else
    Result := True;
end;

// El backend presente en {app} identifica una instalación de rol Hub.
function IsHubInstalled: Boolean;
begin
  Result := FileExists(ExpandConstant('{app}\BackendAPI\Backend.API.exe'));
end;

function JsonEsc(const S: String): String;
var
  i: Integer;
  c: Char;
begin
  Result := '';
  for i := 1 to Length(S) do
  begin
    c := S[i];
    if c = '\' then Result := Result + '\\'
    else if c = '"' then Result := Result + '\"'
    else Result := Result + c;
  end;
end;

function HasNssm: Boolean;
begin
  Result := FileExists(ExpandConstant('{app}\BackendAPI\nssm.exe'));
end;

// Fallback sc.exe solo aplica a un hub instalado sin nssm.exe; en rol Cliente
// no existe servicio que detener/eliminar.
function HasScService: Boolean;
begin
  Result := IsHubInstalled and (not HasNssm);
end;

function RunCmd(const Filename, Params: String): Integer;
var
  ResultCode: Integer;
begin
  if Exec(Filename, Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Result := ResultCode
  else
    Result := -1;
end;

function ServiceExists: Boolean;
begin
  // sc query devuelve 0 si el servicio existe (aunque esté detenido); 1060 si no existe.
  Result := (RunCmd('sc.exe', 'query ' + ServiceName) = 0);
end;

// Handoff 07-C: PostgreSQL del hub instalado por este setup (prefijo propio).
function HasLocalPostgres: Boolean;
begin
  Result := FileExists(ExpandConstant('{app}\PostgreSQL\bin\psql.exe'));
end;

function PostgresServiceExists: Boolean;
begin
  Result := (RunCmd('sc.exe', 'query ' + PostgresServiceName) = 0);
end;

// Si ya hay PostgreSQL 16 local (servicio o binarios), no se descarga de nuevo;
// Ensure-Postgres.ps1 lo reutiliza/repara y verifica credenciales/base.
function PostgresAlreadyAvailable: Boolean;
begin
  Result := HasLocalPostgres or PostgresServiceExists;
end;

// Sondeo rápido y localizado del puerto: evita descargar ~340 MB si 5432 ya
// está ocupado por otro servidor/instalación no detectada.
function IsTcpPortListening(Port: Integer): Boolean;
var
  Cmd: String;
begin
  Cmd := '-NoProfile -ExecutionPolicy Bypass -Command "try { if (Get-NetTCPConnection -LocalPort ' +
    IntToStr(Port) + ' -State Listen -ErrorAction SilentlyContinue) { exit 1 } else { exit 0 } } catch { exit 0 }"';
  Result := RunCmd('powershell.exe', Cmd) = 1;
end;

// 8.29-A1: genera un secreto criptográfico con CSPRNG (RandomNumberGenerator) vía
// PowerShell, escribiéndolo en un archivo temporal (NUNCA por línea de comandos).
// Devuelve cadena hexadecimal (Bytes*2 chars) o '' si falla.
function GenerateCryptoSecret(Bytes: Integer): String;
var
  OutFile, PS: String;
  Raw: AnsiString;
  ResCode: Integer;
begin
  Result := '';
  OutFile := GetTempDir + '\pos-csp.tmp';
  DeleteFile(OutFile);
  PS := '-NoProfile -ExecutionPolicy Bypass -Command "$b = New-Object byte[] ' + IntToStr(Bytes) +
    '; [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); ' +
    '[System.IO.File]::WriteAllText(''' + OutFile + ''', ' +
    '[System.BitConverter]::ToString($b).Replace('' '','''').Replace(''-'','''').ToLower())"';
  try
    if Exec('powershell.exe', PS, '', SW_HIDE, ewWaitUntilTerminated, ResCode) and (ResCode = 0) and
       LoadStringFromFile(OutFile, Raw) and (Length(Raw) > 0) then
    begin
      Result := String(Raw);
      DeleteFile(OutFile);
      Exit;
    end;
  finally
    if FileExists(OutFile) then
      DeleteFile(OutFile);
  end;
end;

// 8.29-A1 (revisión reviewer): la clave JWT y la password del certificado se generan
// por sitio pero NO se persisten en el registro (HKLM\Software\POS queda limpio). Solo
// viajan en memoria a WriteProtectedSecretsFile -> secrets.json (única fuente veraz con
// ACL). En reinstalaciones se preservan desde secrets.json (Configure-PosService.ps1).
function GetOrGenerateJwtKey: String;
begin
  Result := GenerateCryptoSecret(32);
end;

function GetOrGenerateCertPass: String;
begin
  Result := GenerateCryptoSecret(16);
end;

// Handoff 07-C: descarga PostgreSQL 16 (EDB x64) con el mecanismo nativo de Inno.
// Interactivo: TDownloadWizardPage con progreso/cancelación (se llama en wpReady).
// Silencioso: DownloadTemporaryFile (sin UI); PrepareToInstall siempre reintenta.
function DownloadPostgresIfNeeded: Boolean;
var
  Target: String;
begin
  Result := True;
  if PostgresAlreadyAvailable then
    Exit;

  if IsTcpPortListening(PostgresPort) then
  begin
    SuppressibleMsgBox('El puerto ' + IntToStr(PostgresPort) + ' ya está en uso por otro proceso.' + #13#10 + #13#10 +
      'Cierre ese servicio o desmarque "Instalar PostgreSQL local" y configure un PostgreSQL externo.',
      mbError, MB_OK, IDOK);
    Result := False;
    Exit;
  end;

  Target := ExpandConstant('{tmp}\') + PostgresInstallerFile;
  if PostgresDownloaded and FileExists(Target) and
     (GetSHA256OfFile(Target) = PostgresInstallerSha256) then
    Exit;

  if WizardSilent then
  begin
    try
      DownloadTemporaryFile(PostgresInstallerUrl, PostgresInstallerFile, PostgresInstallerSha256, nil);
      PostgresDownloaded := True;
    except
      Log('Descarga de PostgreSQL falló: ' + GetExceptionMessage);
      Result := False;
    end;
    Exit;
  end;

  DownloadPage.Clear;
  DownloadPage.Add(PostgresInstallerUrl, PostgresInstallerFile, PostgresInstallerSha256);
  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
      PostgresDownloaded := True;
    except
      if DownloadPage.AbortedByUser then
        Log('Descarga de PostgreSQL cancelada por el usuario.')
      else
        SuppressibleMsgBox('No se pudo descargar PostgreSQL 16 (requiere internet).' + #13#10 + #13#10 +
          GetExceptionMessage + #13#10 + #13#10 +
          'Verifique la conexión y vuelva a intentarlo.', mbCriticalError, MB_OK, IDOK);
      Result := False;
    end;
  finally
    DownloadPage.Hide;
  end;
end;

// Handoff 07-C: se ejecuta después de wpReady y antes de copiar archivos. Si falla
// la descarga/instalación de PostgreSQL, el backend aún no existe: no queda un
// servicio "instalado pero sin iniciar" y se puede reintentar.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Ps, Params, PasswordFile: String;
  Raw: AnsiString;
  Code: Integer;
begin
  Result := '';
  NeedsRestart := False;
  if (not IsHubRole) or (not IsLocalPostgresSelected) then
    Exit;

  if not DownloadPostgresIfNeeded then
  begin
    Result := 'No se pudo descargar PostgreSQL 16. Verifique la conexión a internet y vuelva a intentarlo.';
    Exit;
  end;

  ExtractTemporaryFile('Ensure-Postgres.ps1');
  PasswordFile := ExpandConstant('{tmp}\pos-pg-password.tmp');
  DeleteFile(PasswordFile);
  if Trim(LocalPgPassword) = '' then
    LocalPgPassword := GenerateCryptoSecret(24);

  Ps := ExpandConstant('{tmp}\Ensure-Postgres.ps1');
  Params := '-NoProfile -ExecutionPolicy Bypass -File "' + Ps + '"' +
    ' -InstallDir "' + ExpandConstant('{app}') + '"' +
    ' -ServiceName "' + PostgresServiceName + '"' +
    ' -Port ' + IntToStr(PostgresPort) +
    ' -Database "' + PostgresDatabase + '"' +
    ' -SuperPassword "' + LocalPgPassword + '"' +
    ' -PasswordOutFile "' + PasswordFile + '"' +
    ' -StateFile "' + ExpandConstant('{app}\' + PostgresStateFile) + '"' +
    ' -InstallerPath "' + ExpandConstant('{tmp}\') + PostgresInstallerFile + '"' +
    ' -ExpectedSha256 "' + PostgresInstallerSha256 + '"' +
    ' -LogFile "' + ExpandConstant('{app}\BackendAPI\logs\postgres-install.log') + '"';

  Log('Instalando/verificando PostgreSQL 16 local...');
  Code := RunCmd('powershell.exe', Params);
  if Code <> 0 then
  begin
    Result := 'No se pudo instalar o validar PostgreSQL 16 local (código ' + IntToStr(Code) + ').' + #13#10 + #13#10 +
      'Revise el registro:' + #13#10 + ExpandConstant('{app}\BackendAPI\logs\postgres-install.log') + #13#10 + #13#10 +
      'El backend no se configuró. Corrija el problema y vuelva a intentarlo.';
    Exit;
  end;

  if (not FileExists(PasswordFile)) or (not LoadStringFromFile(PasswordFile, Raw)) or
     (Trim(String(Raw)) = '') then
  begin
    Result := 'PostgreSQL se instaló pero no devolvió la contraseña efectiva; no se configuró el backend.';
    Exit;
  end;
  EffectivePgPassword := Trim(String(Raw));
  DeleteFile(PasswordFile);
end;

procedure InitializeWizard;
begin
  // Página 0 (Handoff 07): rol del equipo.
  RolePage := CreateInputOptionPage(wpWelcome,
    'Rol de este equipo', '¿Cómo se usará este equipo?',
    'Hub: PC principal que ejecuta PostgreSQL, el Backend API y el servicio de Windows.' + #13#10 +
    'Cliente desktop: caja o PC secundaria que se conecta al hub (no instala el backend).',
    True, False);
  RolePage.Add('Hub (PC principal)');
  RolePage.Add('Cliente desktop (PC secundaria / caja)');
  RolePage.SelectedValueIndex := 0;
  if RequestedClientRole then
    RolePage.SelectedValueIndex := 1;

  // Página 0b: solo para Cliente desktop. La dirección se normaliza al
  // HTTPS del hub (5001) en Configure-PosClient.ps1, igual que el desktop.
  ClientPage := CreateInputQueryPage(RolePage.ID,
    'Conexión al hub', 'Datos del hub al que se conecta este equipo',
    'Ingrese la dirección del hub (IP o nombre y puerto). El equipo arranca en modo offline si el hub no está disponible.' + #13#10 +
    'El vínculo por código se completa luego dentro de la aplicación (Req. Pairing).');
  ClientPage.Add('Dirección del hub (ej: https://192.168.1.10:5001/):', False);
  ClientPage.Add('Nombre de este dispositivo (opcional):', False);
  ClientPage.Values[0] := RequestedHubUrl;
  ClientPage.Values[1] := ExpandConstant('{%COMPUTERNAME}');

  // Página 0c (solo Hub, handoff 07-C): PostgreSQL local por descarga.
  // CreateInputOptionPage con Exclusive=False y una sola opción = checkbox.
  LocalPgPage := CreateInputOptionPage(ClientPage.ID,
    'PostgreSQL local del hub', 'Base de datos del hub',
    'El hub puede instalar PostgreSQL 16 automáticamente.' + #13#10 +
    'Requiere conexión a internet durante la instalación (aprox. 340 MB).' + #13#10 +
    'Si desmarca esta opción, use la página siguiente para un PostgreSQL externo.',
    False, False);
  LocalPgPage.Add('Instalar PostgreSQL local (descarga, requiere internet)');
  LocalPgPage.Values[0] := True;
  if RequestedLocalPg = 0 then
    LocalPgPage.Values[0] := False;

  // Página 1: Conexión PostgreSQL
  DbPage := CreateInputQueryPage(LocalPgPage.ID,
    'Configuración de Base de Datos PostgreSQL', 'Ingrese los datos de conexión a PostgreSQL',
    'Por favor especifique los parámetros del servidor de base de datos PostgreSQL.');
  DbPage.Add('Servidor Host:', False);
  DbPage.Add('Puerto:', False);
  DbPage.Add('Nombre de Base de Datos:', False);
  DbPage.Add('Usuario Postgres:', False);
  DbPage.Add('Contraseña Postgres:', True);

  DbPage.Values[0] := 'localhost';
  DbPage.Values[1] := '5432';
  DbPage.Values[2] := 'CommandCenterDb';
  DbPage.Values[3] := 'postgres';
  DbPage.Values[4] := '';

  // Página 2: Credenciales Semilla del Administrador
  AdminPage := CreateInputQueryPage(DbPage.ID,
    'Configuración Inicial de Administrador', 'Credenciales del primer usuario Administrador',
    'Defina las credenciales de acceso para la cuenta de administración inicial del sistema.' + #13#10 +
    'El usuario podrá iniciar sesión inmediatamente con estas credenciales.');
  AdminPage.Add('Usuario Administrador (ej: admin, gerente):', False);
  AdminPage.Add('Nombre Completo / Personal:', False);
  AdminPage.Add('Contraseña Administrador:', True);
  AdminPage.Add('Confirmar Contraseña:', True);
  AdminPage.Add('Nombre del Negocio:', False);

  AdminPage.Values[0] := 'admin';
  AdminPage.Values[1] := 'Administrador Principal';
  AdminPage.Values[2] := '';
  AdminPage.Values[3] := '';
  AdminPage.Values[4] := 'Mi Negocio POS';

  // Página 3: Servidor de Actualizaciones Centralizado
  UpdatePage := CreateInputQueryPage(AdminPage.ID,
    'Servidor de Actualizaciones Automáticas', 'Configuración de actualizaciones',
    'Ingrese la URL del servidor de parches y actualizaciones en la red.');
  UpdatePage.Add('URL Servidor de Actualizaciones:', False);
  UpdatePage.Values[0] := 'http://localhost:5000/updates/';

  // Página de descarga nativa de Inno (progreso/cancelación) para PostgreSQL.
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing),
    SetupMessage(msgPreparingDesc), nil);
  DownloadPage.ShowBaseNameInsteadOfUrl := True;
end;

// Validación de la página AdminPage antes de avanzar al siguiente paso.
function PasswordHasLetterAndDigit(const Value: String): Boolean;
var
  i: Integer;
  HasLetter, HasDigit: Boolean;
  c: Char;
begin
  HasLetter := False;
  HasDigit := False;
  for i := 1 to Length(Value) do
  begin
    c := Value[i];
    if ((c >= 'A') and (c <= 'Z')) or ((c >= 'a') and (c <= 'z')) then
      HasLetter := True
    else if (c >= '0') and (c <= '9') then
      HasDigit := True;
  end;
  Result := HasLetter and HasDigit;
end;

// Handoff 07: el wizard muestra solo las páginas del rol elegido.
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if IsClientRole then
  begin
    // Handoff 07-C: el Cliente desktop no ve ni ejecuta el camino PostgreSQL.
    if (PageID = LocalPgPage.ID) or (PageID = DbPage.ID) or
       (PageID = AdminPage.ID) or (PageID = UpdatePage.ID) then
      Result := True;
  end
  else
  begin
    if PageID = ClientPage.ID then
      Result := True
    else if IsLocalPostgresSelected and (PageID = DbPage.ID) then
      // Con PostgreSQL local no se piden host/puerto/base/usuario/password.
      Result := True;
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Username, Password, Confirm: String;
begin
  Result := True;

  // Handoff 07-C: descarga interactiva con progreso antes de instalar. Si falla,
  // el usuario permanece en wpReady y puede reintentar.
  if (CurPageID = wpReady) and IsHubRole and IsLocalPostgresSelected then
  begin
    Result := DownloadPostgresIfNeeded;
    if not Result then
      Exit;
  end;

  // Con PostgreSQL externo se exigen los datos mínimos de conexión. La contraseña
  // puede quedar vacía si el servidor usa trust/peer (comportamiento histórico).
  if (CurPageID = DbPage.ID) and (not IsLocalPostgresSelected) then
  begin
    if (Trim(DbPage.Values[0]) = '') or (Trim(DbPage.Values[1]) = '') or
       (Trim(DbPage.Values[2]) = '') or (Trim(DbPage.Values[3]) = '') then
    begin
      MsgBox('Complete Servidor, Puerto, Base de Datos y Usuario de PostgreSQL' + #13#10 +
        '(o marque "Instalar PostgreSQL local" en la página anterior).', mbError, MB_OK);
      Result := False;
      Exit;
    end;
  end;

  if CurPageID = ClientPage.ID then
  begin
    // En silencio el hub se configura al arrancar la app: no abortar el despliegue
    // masivo si /HUBURL no se especificó.
    if (Trim(ClientPage.Values[0]) = '') and (not WizardSilent) then
    begin
      MsgBox('La dirección del hub es obligatoria (ej: https://192.168.1.10:5001/).', mbError, MB_OK);
      Result := False;
      Exit;
    end;
  end;

  if CurPageID = AdminPage.ID then
  begin
    Username := Trim(AdminPage.Values[0]);
    Password := AdminPage.Values[2];
    Confirm  := AdminPage.Values[3];

    if Username = '' then
    begin
      MsgBox('El campo "Usuario Administrador" es obligatorio. Por favor ingrese un nombre de usuario.',
        mbError, MB_OK);
      Result := False;
      Exit;
    end;

    if Length(Password) < 8 then
    begin
      MsgBox('La contraseña debe tener al menos 8 caracteres.',
        mbError, MB_OK);
      Result := False;
      Exit;
    end;

    if not PasswordHasLetterAndDigit(Password) then
    begin
      MsgBox('La contraseña debe contener al menos 1 letra y 1 número.',
        mbError, MB_OK);
      Result := False;
      Exit;
    end;

    if Password <> Confirm then
    begin
      MsgBox('Las contraseñas no coinciden. Por favor verifique que ambos campos sean idénticos.',
        mbError, MB_OK);
      Result := False;
      Exit;
    end;
  end;
end;

// 8.29-A1: escribe appsettings.Production.json SIN secretos. Los secretos (cadena de
// conexión, contraseña semilla, clave JWT y contraseña del certificado) viven
// ÚNICAMENTE en secrets.json (WriteProtectedSecretsFile), que el backend carga con
// máxima precedencia, tanto en el path NSSM como en el fallback sc.exe.
procedure WriteProductionConfig;
var
  ConfigFile, JsonContent: String;
begin
  ConfigFile := ExpandConstant('{app}\BackendAPI\appsettings.Production.json');
  if FileExists(ConfigFile) then
    Exit; // Conserva configuraciones existentes en reinstalaciones/actualizaciones.

  // Nota: AdminPage.Values[0]=Username, [1]=FullName, [2]=Password, [3]=Confirm, [4]=BusinessName
  JsonContent := '{' + #13#10 +
    '  "SystemSettings": {' + #13#10 +
    '    "MinimumClientVersion": "1.0.0",' + #13#10 +
    '    "ServerVersion": "1.0.0",' + #13#10 +
    '    "UpdateServerUrl": "' + UpdatePage.Values[0] + '",' + #13#10 +
    '    "AdminSeedUsername": "' + Trim(AdminPage.Values[0]) + '",' + #13#10 +
    '    "AdminSeedName": "' + Trim(AdminPage.Values[1]) + '",' + #13#10 +
    '    "BusinessName": "' + AdminPage.Values[4] + '"' + #13#10 +
    '  }' + #13#10 +
    '}';

  SaveStringToFile(ConfigFile, JsonContent, False);
end;

// Regla de firewall idempotente: expone HTTP 5000 y HTTPS 5001 a la subred local.
procedure ConfigureFirewall;
var
  Code: Integer;
begin
  // Retira reglas antiguas si existen
  RunCmd('netsh.exe', 'advfirewall firewall delete rule name="' + FirewallRuleLegacy + '"');
  RunCmd('netsh.exe', 'advfirewall firewall delete rule name="' + FirewallRuleHttp + '"');

  Code := RunCmd('netsh.exe', 'advfirewall firewall add rule name="' + FirewallRuleLegacy +
    '" dir=in action=allow protocol=TCP localport=5000,5001 remoteip=localsubnet profile=any');
  if Code <> 0 then
    MsgBox('No se pudo crear la regla de Firewall de Windows para los puertos 5000 y 5001.' + #13#10 + #13#10 +
      'Créela manualmente en una consola elevada:' + #13#10 +
      'netsh advfirewall firewall add rule name="' + FirewallRuleLegacy +
      '" dir=in action=allow protocol=TCP localport=5000,5001 remoteip=localsubnet profile=any',
      mbError, MB_OK);
end;

// Handoff 07-C: cadena de conexión efectiva. Con PostgreSQL local usa la contraseña
// generada/recuperada por Ensure-Postgres.ps1; con externo, los datos de DbPage.
function GetEffectiveConnectionString: String;
begin
  if IsLocalPostgresSelected then
    Result := 'Host=localhost;Port=' + IntToStr(PostgresPort) + ';Database=' + PostgresDatabase +
      ';Username=postgres;Password=' + EffectivePgPassword
  else
    Result := 'Host=' + DbPage.Values[0] + ';Port=' + DbPage.Values[1] + ';Database=' +
      DbPage.Values[2] + ';Username=' + DbPage.Values[3] + ';Password=' + DbPage.Values[4];
end;

// Registra o actualiza el servicio PosBackendService sin fallar en reinstalaciones.
// 8.29-A1: AppEnvironmentExtra conserva SOLO variables NO sensibles (negocio y usuario
// semilla). Los secretos (cadena de conexión, contraseña semilla, clave JWT y
// contraseña del certificado) se escriben únicamente en secrets.json protegido.
procedure RegisterOrUpdateService(UseNssm: Boolean);
var
  AppExe, AppDir, SeedUserEnv, SeedNameEnv, BusinessEnv, ConnString: String;
  Code: Integer;
begin
  AppExe := ExpandConstant('{app}\BackendAPI\Backend.API.exe');
  AppDir := ExpandConstant('{app}\BackendAPI');
  ConnString := GetEffectiveConnectionString;
  SeedUserEnv := 'SystemSettings__AdminSeedUsername=' + Trim(AdminPage.Values[0]);
  SeedNameEnv := 'SystemSettings__AdminSeedName=' + Trim(AdminPage.Values[1]);
  BusinessEnv := 'SystemSettings__BusinessName=' + Trim(AdminPage.Values[4]);

  // 8.29-A1: los secretos se escriben en secrets.json protegido (el backend los carga con
  // máxima precedencia); AppEnvironmentExtra conserva solo lo no sensible (negocio/usuario).
  WriteProtectedSecretsFile(AppDir, ConnString, GetOrGenerateJwtKey, GetOrGenerateCertPass, AdminPage.Values[2]);

  if UseNssm then
  begin
    if ServiceExists then
    begin
      // Actualización: actualiza binPath, AppDirectory y reaplica env vars, luego reinicia.
      RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' Application "' + AppExe + '"');
      RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' AppDirectory "' + AppDir + '"');
      RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' Start SERVICE_AUTO_START');
      RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' AppEnvironmentExtra "' + SeedUserEnv + '" "' + SeedNameEnv + '" "' + BusinessEnv + '"');
      RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' AppExit Default Restart');
      RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' AppExit 2 Exit');
      RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' AppThrottle 30000');
      RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' AppRestartDelay 0');

      Code := RunCmd(AppExe, '--check-db');
      if Code <> 0 then
      begin
        MsgBox('La validación de la conexión a PostgreSQL falló (código ' + IntToStr(Code) + ').' + #13#10 +
          'El servicio no se iniciará. Corrija los datos de conexión y reintente.', mbError, MB_OK);
        Exit;
      end;

      Code := RunCmd(AppDir + '\nssm.exe', 'restart ' + ServiceName);
    end
    else
    begin
      Code := RunCmd(AppDir + '\nssm.exe', 'install ' + ServiceName + ' "' + AppExe + '"');
      if Code = 0 then
      begin
        RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' AppDirectory "' + AppDir + '"');
        RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' Start SERVICE_AUTO_START');
        RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' AppEnvironmentExtra "' + SeedUserEnv + '" "' + SeedNameEnv + '" "' + BusinessEnv + '"');
        RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' AppExit Default Restart');
        RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' AppExit 2 Exit');
        RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' AppThrottle 30000');
        RunCmd(AppDir + '\nssm.exe', 'set ' + ServiceName + ' AppRestartDelay 0');

        Code := RunCmd(AppExe, '--check-db');
        if Code <> 0 then
        begin
          MsgBox('La validación de la conexión a PostgreSQL falló (código ' + IntToStr(Code) + ').' + #13#10 +
            'El servicio no se iniciará. Corrija los datos de conexión y reintente.', mbError, MB_OK);
          Exit;
        end;

        Code := RunCmd(AppDir + '\nssm.exe', 'start ' + ServiceName);
      end;
    end;
  end
  else
  begin
    // Fallback sin NSSM: sc.exe no puede fijar variables de entorno por servicio, pero
    // los secretos ya residen en secrets.json (escrito antes), así que no se requiere
    // appsettings.Production.json con credenciales.
    if ServiceExists then
    begin
      RunCmd('sc.exe', 'stop ' + ServiceName);
      Code := RunCmd('sc.exe', 'config ' + ServiceName + ' binPath= "' + AppExe + '" start= auto');
      if Code = 0 then
        Code := RunCmd('sc.exe', 'start ' + ServiceName);
    end
    else
    begin
      Code := RunCmd('sc.exe', 'create ' + ServiceName + ' binPath= "' + AppExe + '" start= auto');
      if Code = 0 then
        Code := RunCmd('sc.exe', 'start ' + ServiceName);
    end;
  end;

  if Code <> 0 then
    MsgBox('No se pudo iniciar el servicio ' + ServiceName + '. Revise los registros en ' +
      AppDir + '\logs para más detalles.', mbError, MB_OK);
end;

// 8.29-A1 (ex 8U-M2/M07): escribe los secretos en secrets.json naciendo con la ACL
// restrictiva (SYSTEM/Administradores y la cuenta del servicio cuando ya existe,
// herencia bloqueada): el archivo nunca existe legible por usuarios locales, ni siquiera
// en el camino fallback sin Configure-PosService.ps1. El JSON viaja por un temporal en
// {tmp} (solo Administradores), nunca por argv del setup, y se reemplaza desde un
// staging creado en el directorio destino con la ACL final (sin borrado previo).
function WriteSecretsJsonWithAcl(const TempJson, SecretsPath, ServiceAccount: String): Integer;
var
  HelperPath, HelperScript: String;
begin
  HelperPath := GetTempDir + 'pos-secrets-acl.ps1';
  HelperScript :=
    '$ErrorActionPreference = "Stop"' + #13#10 +
    '$source = $args[0]; $dest = $args[1]; $serviceAccount = $args[2]; $staging = $null' + #13#10 +
    'try {' + #13#10 +
    '  $sec = New-Object System.Security.AccessControl.FileSecurity' + #13#10 +
    '  $sec.SetAccessRuleProtection($true, $false)' + #13#10 +
    '  $sidSystem = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::LocalSystemSid, $null)' + #13#10 +
    '  $sidAdmin = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)' + #13#10 +
    '  $sec.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sidSystem, "FullControl", "None", "None", "Allow")))' + #13#10 +
    '  $sec.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sidAdmin, "FullControl", "None", "None", "Allow")))' + #13#10 +
    '  if ($serviceAccount) {' + #13#10 +
    '    try {' + #13#10 +
    '      $sidService = (New-Object System.Security.Principal.NTAccount($serviceAccount)).Translate([System.Security.Principal.SecurityIdentifier])' + #13#10 +
    '      $sec.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sidService, "Read", "None", "None", "Allow")))' + #13#10 +
    '    } catch { }' + #13#10 +
    '  }' + #13#10 +
    '  $staging = $dest + ".new-" + [System.Guid]::NewGuid().ToString("N")' + #13#10 +
    '  $fs = New-Object System.IO.FileStream($staging, [System.IO.FileMode]::Create, [System.Security.AccessControl.FileSystemRights]::Write, [System.IO.FileShare]::None, 4096, [System.IO.FileOptions]::None, $sec)' + #13#10 +
    '  $enc = New-Object System.Text.UTF8Encoding($false)' + #13#10 +
    '  $writer = New-Object System.IO.StreamWriter($fs, $enc)' + #13#10 +
    '  $writer.Write([System.IO.File]::ReadAllText($source))' + #13#10 +
    '  $writer.Close()' + #13#10 +
    '  Move-Item -LiteralPath $staging -Destination $dest -Force' + #13#10 +
    '  Remove-Item -LiteralPath $source -Force' + #13#10 +
    '  exit 0' + #13#10 +
    '} catch {' + #13#10 +
    '  if ($staging -and (Test-Path -LiteralPath $staging)) { Remove-Item -LiteralPath $staging -Force -ErrorAction SilentlyContinue }' + #13#10 +
    '  Remove-Item -LiteralPath $source -Force -ErrorAction SilentlyContinue' + #13#10 +
    '  exit 1' + #13#10 +
    '}';
  SaveStringToFile(HelperPath, HelperScript, False);
  Result := RunCmd('powershell.exe', '-NoProfile -ExecutionPolicy Bypass -File "' + HelperPath +
    '" "' + TempJson + '" "' + SecretsPath + '" "' + ServiceAccount + '"');
  DeleteFile(HelperPath);
end;

procedure WriteProtectedSecretsFile(AppDir: String; ConnString, JwtKey, CertPass, SeedPass: String);
var
  SecretsPath, JsonLines, TempJson: String;
  JsonLinesArr: TArrayOfString;
begin
  SecretsPath := AppDir + '\secrets.json';
  // Formato ANIDADO compatible con el sistema de configuración .NET:
  // GetConnectionString("DefaultConnection"), config["SystemSettings:AdminSeedPassword"],
  // config["JwtSettings:Key"] y config["Kestrel:Certificates:Default:Password"].
  // Las claves planas con "__" solo funcionan en variables de entorno, no en JSON.
  JsonLines := '{' +
    '"ConnectionStrings": { "DefaultConnection": "' + JsonEsc(ConnString) + '" },' +
    '"SystemSettings": { "AdminSeedPassword": "' + JsonEsc(SeedPass) + '" },' +
    '"JwtSettings": { "Key": "' + JsonEsc(JwtKey) + '" },' +
    '"Kestrel": { "Certificates": { "Default": { "Password": "' + JsonEsc(CertPass) + '" } } }' +
    '}';

  TempJson := GetTempDir + 'pos-secrets.json.tmp';
  DeleteFile(TempJson);
  SetArrayLength(JsonLinesArr, 1);
  JsonLinesArr[0] := JsonLines;
  SaveStringsToUTF8File(TempJson, JsonLinesArr, False);
  if not FileExists(TempJson) then
  begin
    MsgBox('No se pudo preparar el archivo temporal de secretos en: ' + GetTempDir, mbError, MB_OK);
    Exit;
  end;

  if (WriteSecretsJsonWithAcl(TempJson, SecretsPath, 'NT SERVICE\' + ServiceName) <> 0) or (not FileExists(SecretsPath)) then
  begin
    DeleteFile(TempJson);
    MsgBox('No se pudo escribir secrets.json con ACL restrictiva: ' + SecretsPath + #13#10 +
      'El servicio no podrá iniciar sin sus credenciales.', mbError, MB_OK);
  end;
end;

function ConfigureServiceWithPowerShell: Integer;
var
  PsScript, PsParams, ConnString: String;
  Code: Integer;
begin
  Result := 0;
  if IsLocalPostgresSelected and (Trim(EffectivePgPassword) = '') then
  begin
    MsgBox('No hay contraseña efectiva de PostgreSQL local; el backend no se configuró.' + #13#10 +
      'Vuelva a ejecutar el instalador o revise postgres-install.state.', mbError, MB_OK);
    Result := 1;
    Exit;
  end;

  PsScript := ExpandConstant('{app}\tools\Configure-PosService.ps1');
  if not FileExists(PsScript) then
  begin
    // Fallback a lógica interna si no existe el script
    ConfigureFirewall;
    RegisterOrUpdateService(HasNssm);
    Exit;
  end;

  ConnString := GetEffectiveConnectionString;

  // 8.29-A1: los secretos se escriben en secrets.json protegido ANTES de invocar el
  // script; el argv de PowerShell queda limpio de credenciales (sin -ConnectionString,
  // -AdminSeedPassword ni -HttpsCertPassword).
  WriteProtectedSecretsFile(ExpandConstant('{app}\BackendAPI'), ConnString,
    GetOrGenerateJwtKey, GetOrGenerateCertPass, AdminPage.Values[2]);

  PsParams := '-NoProfile -ExecutionPolicy Bypass -File "' + PsScript + '"' +
    ' -InstallDir "' + ExpandConstant('{app}') + '"' +
    ' -AdminSeedUsername "' + Trim(AdminPage.Values[0]) + '"' +
    ' -AdminSeedName "' + Trim(AdminPage.Values[1]) + '"' +
    ' -BusinessName "' + Trim(AdminPage.Values[4]) + '"';

  Code := RunCmd('powershell.exe', PsParams);
  Result := Code;
  if Code = 3 then
    MsgBox('La validación de la conexión a PostgreSQL falló.' + #13#10 + #13#10 +
      'El servicio del backend quedó SIN INICIAR. Corrija los datos de conexión o el estado de PostgreSQL y vuelva a ejecutar el instalador (o edite secrets.json y arranque el servicio).' + #13#10 + #13#10 +
      'Detalle completo en: ' + ExpandConstant('{app}\BackendAPI\logs\installer.log'), mbError, MB_OK)
  else if Code <> 0 then
    MsgBox('Aviso: La configuración del servicio reportó código ' + IntToStr(Code) + '.' + #13#10 +
      'Revise el registro detallado en:' + #13#10 +
      ExpandConstant('{app}\BackendAPI\logs\installer.log'), mbInformation, MB_OK);
end;

// Handoff 07-B: rol Cliente desktop. Guarda la dirección del hub en el
// %LocalAppData%\ProyectoPOS\client_settings.json del USUARIO QUE INICIÓ el setup
// (no el perfil elevado): el instalador corre como admin y el desktop como operador,
// por eso la configuración se ejecuta con ExecAsOriginalUser y deja que el script
// resuelva el LOCALAPPDATA del proceso original.
// La verificación /health no bloquea la instalación si el hub está offline.
procedure ConfigureClientWithPowerShell;
var
  PsScript, PsParams: String;
  Code: Integer;
begin
  if Trim(ClientPage.Values[0]) = '' then
  begin
    Log('Rol Cliente sin dirección de hub: se configurará dentro de la aplicación.');
    Exit;
  end;

  PsScript := ExpandConstant('{app}\tools\Configure-PosClient.ps1');
  if not FileExists(PsScript) then
  begin
    SuppressibleMsgBox('No se encontró tools\Configure-PosClient.ps1; configure la dirección del hub manualmente dentro de la aplicación.',
      mbError, MB_OK, IDOK);
    Exit;
  end;

  PsParams := '-NoProfile -ExecutionPolicy Bypass -File ' + AddQuotes(PsScript) +
    ' -HubUrl ' + AddQuotes(Trim(ClientPage.Values[0])) +
    ' -DeviceName ' + AddQuotes(Trim(ClientPage.Values[1]));

  if not ExecAsOriginalUser('powershell.exe', PsParams, '', SW_HIDE, ewWaitUntilTerminated, Code) then
    SuppressibleMsgBox('No se pudo iniciar la configuración del cliente (error ' + IntToStr(Code) + ').' + #13#10 +
      'Inicie el POS e ingrese la dirección del hub manualmente.', mbError, MB_OK, IDOK)
  else if Code <> 0 then
    SuppressibleMsgBox('No se pudo guardar la configuración del cliente (código ' + IntToStr(Code) + ').' + #13#10 +
      'Inicie el POS e ingrese la dirección del hub manualmente.', mbError, MB_OK, IDOK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    if IsHubRole then
    begin
      // 1) Config de producción inicial (respaldo estático, SIN secretos; 8.29-A1)
      WriteProductionConfig;
      // 2) Configuración idempotente del servicio, firewall, secrets.json y backup
      Code := ConfigureServiceWithPowerShell;
      // Handoff 07-C: postgres-install.state solo se elimina si la configuración
      // terminó OK; si falla (p. ej. --check-db), el reintento puede reutilizar la
      // contraseña local aunque secrets.json ya exista.
      if (Code = 0) and IsLocalPostgresSelected and
         FileExists(ExpandConstant('{app}\BackendAPI\secrets.json')) then
        DeleteFile(ExpandConstant('{app}\' + PostgresStateFile));
    end
    else
      // 3) Rol Cliente desktop: solo dirección del hub + verificación informativa
      ConfigureClientWithPowerShell;
  end;
end;

