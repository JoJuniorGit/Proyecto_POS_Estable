; Script Inno Setup para Sistema POS Administrador
#define MyAppName "Sistema POS Administrador"
#ifndef MyAppVersion
#define MyAppVersion "1.0.0"
#endif
#define MyAppPublisher "Soluciones POS"
#define MyAppExeName "Desktop.Client.exe"

[Setup]
AppId={{C82F4D59-57C8-4A12-B603-7D1C2A59F890}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
OutputDir=..\dist_installer
OutputBaseFilename=POS_System_Setup_v{#MyAppVersion}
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
; Publicación Autónoma Backend API (.NET Self-Contained)
; 8.27-A01/A04: se excluyen appsettings de entorno y el pfx stale del puesto de build;
; el certificado HTTPS se genera en la MÁQUINA DESTINO (tools\create-https-cert.ps1) para
; que sus SANs correspondan al cliente y nunca viajen credenciales de desarrollo.
Source: "..\publish\BackendAPI\*"; DestDir: "{app}\BackendAPI"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "appsettings.Production.json,appsettings.Development.json,certs\pos-https.pfx,secrets.json,*.br,*.gz"
; Los assets web .br/.gz ya vienen comprimidos: copiarlos sin recompresión acelera el instalador.
Source: "..\publish\BackendAPI\wwwroot\*.br"; DestDir: "{app}\BackendAPI\wwwroot"; Flags: ignoreversion recursesubdirs createallsubdirs nocompression
Source: "..\publish\BackendAPI\wwwroot\*.gz"; DestDir: "{app}\BackendAPI\wwwroot"; Flags: ignoreversion recursesubdirs createallsubdirs nocompression
; Publicación Autónoma Cliente WPF Desktop (.NET Self-Contained)
Source: "..\publish\DesktopClient\*"; DestDir: "{app}\DesktopClient"; Flags: ignoreversion recursesubdirs createallsubdirs
; Publicación Autónoma UpdaterService (.NET Self-Contained) para actualizaciones firmadas desde la instalación
Source: "..\publish\UpdaterService\*"; DestDir: "{app}\UpdaterService"; Flags: ignoreversion recursesubdirs createallsubdirs
; NSSM ejecutable y Licencia (Opcional: Si está presente se empaqueta, si no se usa el fallback sc.exe)
#if FileExists("nssm.exe")
Source: "nssm.exe"; DestDir: "{app}\BackendAPI"; Flags: ignoreversion
#endif
#if FileExists("NSSM_LICENSE.txt")
Source: "NSSM_LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
#endif
; Script PowerShell de Configuración Idempotente (Firewall, NSSM, Env Vars)
Source: "Configure-PosService.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion
; 8.27-A02/A4: scripts de operación desplegados al puesto: certificado HTTPS por sitio y backup PostgreSQL
Source: "..\scripts\create-https-cert.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion
Source: "..\scripts\backup-postgres.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion
Source: "..\scripts\Restore-CommandCenterBackup.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion
Source: "..\scripts\actualizar_servicio_y_sistema.bat"; DestDir: "{app}\tools"; Flags: ignoreversion
#if DirExists("..\publish\tools\postgres")
Source: "..\publish\tools\postgres\*"; DestDir: "{app}\tools\postgres"; Flags: ignoreversion
#endif
; 8.69-A1: reinicio fácil del servicio (Req.9, DQ-009 opción C); detecta nssm.exe relativo a la instalación
Source: "RestartPOS.bat"; DestDir: "{app}"; Flags: ignoreversion
; 8.107-A1: monitoreo de salud y SLO (headless + dashboard WinForms) y plantilla de config compartida
Source: "..\docs\monitor-health.ps1"; DestDir: "{app}\tools\monitoring"; Flags: ignoreversion
Source: "..\docs\monitor-health-ui.ps1"; DestDir: "{app}\tools\monitoring"; Flags: ignoreversion
Source: "..\docs\monitor-config.json.example"; DestDir: "{app}\tools\monitoring"; Flags: ignoreversion


[Dirs]
Name: "{commonappdata}\Registro de cierres"; Permissions: users-modify
; 8.107-A1: datos del monitoreo (CSVs, log, estado y resumen SLO); ACL restrictiva (solo SYSTEM y Administrators escriben)
Name: "{commonappdata}\CommandCenterPOS\monitoring"; Permissions: admins-full system-full
; Carpeta oficial de respaldos automatizados: ACL restrictiva (solo SYSTEM y Administrators; el servicio NT SERVICE\PosBackendService recibe permisos en Configure-PosService.ps1)
Name: "{commonappdata}\CommandCenterPOS\Backups"; Permissions: admins-full system-full

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\DesktopClient\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\DesktopClient\{#MyAppExeName}"; Tasks: desktopicon
Name: "{autoprograms}\{#MyAppName}\Reiniciar Sistema POS"; Filename: "{app}\RestartPOS.bat"; IconFilename: "{app}\DesktopClient\{#MyAppExeName}"
Name: "{autodesktop}\Reiniciar Sistema POS"; Filename: "{app}\RestartPOS.bat"; IconFilename: "{app}\DesktopClient\{#MyAppExeName}"; Tasks: desktopicon
; 8.107-A1: acceso directo al Monitor de Salud (dashboard WinForms de monitor-health.ps1),
; lanzado con el console PowerShell 5.1 oculto y la config compartida de ProgramData.
Name: "{autoprograms}\{#MyAppName}\Monitor de Salud"; Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\tools\monitoring\monitor-health.ps1"" -Dashboard -Config ""{commonappdata}\CommandCenterPOS\monitoring\monitor-config.json"""; IconFilename: "{app}\DesktopClient\{#MyAppExeName}"
Name: "{autodesktop}\Monitor de Salud"; Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\tools\monitoring\monitor-health.ps1"" -Dashboard -Config ""{commonappdata}\CommandCenterPOS\monitoring\monitor-config.json"""; IconFilename: "{app}\DesktopClient\{#MyAppExeName}"; Tasks: desktopicon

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
; Limpieza de firewall y tareas programadas
Filename: "schtasks.exe"; Parameters: "/delete /tn ""Sistema POS - Monitor de Salud"" /f"; Flags: runhidden; RunOnceId: "DeleteHealthMonitorTask"
Filename: "schtasks.exe"; Parameters: "/delete /tn ""Sistema POS - Backup PostgreSQL"" /f"; Flags: runhidden; RunOnceId: "DeleteBackupPostgresTask"
Filename: "netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Sistema POS - Backend API (TCP 5000)"""; Flags: runhidden; RunOnceId: "DeleteFirewallRuleBackendApi"
Filename: "netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Sistema POS - Backend API (TCP 5001)"""; Flags: runhidden; RunOnceId: "DeleteFirewallRuleBackendApiHttps"
Filename: "netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Sistema POS - Backend API (TCP 5000/5001)"""; Flags: runhidden; RunOnceId: "DeleteFirewallRuleBackendApiLegacy"
; Detención y eliminación silenciosa del servicio de Windows al desinstalar (NSSM)
Filename: "{app}\BackendAPI\nssm.exe"; Parameters: "stop PosBackendService"; Flags: runhidden; Check: HasNssm; RunOnceId: "StopBackendServiceNssm"
Filename: "{app}\BackendAPI\nssm.exe"; Parameters: "remove PosBackendService confirm"; Flags: runhidden; Check: HasNssm; RunOnceId: "RemoveBackendServiceNssm"

; Detención y eliminación silenciosa del servicio de Windows al desinstalar (sc.exe)
Filename: "sc.exe"; Parameters: "stop PosBackendService"; Flags: runhidden; Check: NotHasNssm; RunOnceId: "StopBackendServiceSc"
Filename: "sc.exe"; Parameters: "delete PosBackendService"; Flags: runhidden; Check: NotHasNssm; RunOnceId: "DeleteBackendServiceSc"

[UninstallDelete]
; Wave 2 #12: limpieza de artefactos runtime propios del backend (secretos, certificado del puesto y logs).
; No toca la base de datos PostgreSQL ni los respaldos en %ProgramData%\CommandCenterPOS\Backups.
Type: files; Name: "{app}\BackendAPI\secrets.json"
Type: filesandordirs; Name: "{app}\BackendAPI\certs"
Type: filesandordirs; Name: "{app}\BackendAPI\logs"

[Code]
const
  ServiceName = 'PosBackendService';
  FirewallRuleHttp = 'Sistema POS - Backend API (TCP 5000)';
  FirewallRuleLegacy = 'Sistema POS - Backend API (TCP 5000/5001)';

var
  DbPage: TInputQueryWizardPage;
  AdminPage: TInputQueryWizardPage;
  UpdatePage: TInputQueryWizardPage;

procedure WriteProtectedSecretsFile(AppDir: String; ConnString, JwtKey, CertPass, SeedPass: String); forward;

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

function NotHasNssm: Boolean;
begin
  Result := not HasNssm;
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

procedure InitializeWizard;
begin
  // Página 1: Conexión PostgreSQL
  DbPage := CreateInputQueryPage(wpWelcome,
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

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Username, Password, Confirm: String;
begin
  Result := True;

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
  // Todos los valores del wizard pasan por JsonEsc(...): comillas/backslashes del operador
  // no pueden romper el JSON ni inyectar claves adicionales.
  JsonContent := '{' + #13#10 +
    '  "SystemSettings": {' + #13#10 +
    '    "MinimumClientVersion": "1.0.0",' + #13#10 +
    '    "ServerVersion": "{#MyAppVersion}",' + #13#10 +
    '    "UpdateServerUrl": "' + JsonEsc(UpdatePage.Values[0]) + '",' + #13#10 +
    '    "AdminSeedUsername": "' + JsonEsc(Trim(AdminPage.Values[0])) + '",' + #13#10 +
    '    "AdminSeedName": "' + JsonEsc(Trim(AdminPage.Values[1])) + '",' + #13#10 +
    '    "BusinessName": "' + JsonEsc(AdminPage.Values[4]) + '"' + #13#10 +
    '  },' + #13#10 +
    '  "Startup": { "DeferDatabaseInitialization": true }' + #13#10 +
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
  ConnString := 'Host=' + DbPage.Values[0] + ';Port=' + DbPage.Values[1] + ';Database=' +
    DbPage.Values[2] + ';Username=' + DbPage.Values[3] + ';Password=' + DbPage.Values[4];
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
  // En reinstalaciones/actualizaciones se preserva el secrets.json existente: nunca se
  // sobrescribe ni se rotan JwtSettings:Key / Kestrel:Certificates:Default:Password
  // (Configure-PosService.ps1 conserva los secretos previos y la confianza TLS).
  if FileExists(SecretsPath) then Exit;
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

procedure ConfigureServiceWithPowerShell;
var
  PsScript, PsParams, ConnString: String;
  Code: Integer;
begin
  PsScript := ExpandConstant('{app}\tools\Configure-PosService.ps1');
  if not FileExists(PsScript) then
  begin
    // Fallback a lógica interna si no existe el script
    ConfigureFirewall;
    RegisterOrUpdateService(HasNssm);
    Exit;
  end;

  ConnString := 'Host=' + DbPage.Values[0] + ';Port=' + DbPage.Values[1] + ';Database=' +
    DbPage.Values[2] + ';Username=' + DbPage.Values[3] + ';Password=' + DbPage.Values[4];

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
  if Code = 3 then
    MsgBox('La validación de la conexión a PostgreSQL falló.' + #13#10 + #13#10 +
      'El servicio del backend quedó SIN INICIAR. Corrija los datos de conexión o el estado de PostgreSQL y vuelva a ejecutar el instalador (o edite secrets.json y arranque el servicio).' + #13#10 + #13#10 +
      'Detalle completo en: ' + ExpandConstant('{app}\BackendAPI\logs\installer.log'), mbError, MB_OK)
  else if Code <> 0 then
    MsgBox('Aviso: La configuración del servicio reportó código ' + IntToStr(Code) + '.' + #13#10 +
      'Revise el registro detallado en:' + #13#10 +
      ExpandConstant('{app}\BackendAPI\logs\installer.log'), mbInformation, MB_OK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    // 1) Config de producción inicial (respaldo estático, SIN secretos; 8.29-A1)
    WriteProductionConfig;
    // 2) Configuración idempotente del servicio, firewall, secrets.json y backup
    ConfigureServiceWithPowerShell;
  end;
end;

