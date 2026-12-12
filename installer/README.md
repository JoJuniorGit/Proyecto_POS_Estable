# Documentación Técnica del Instalador — Sistema POS Administrador

Este documento describe la arquitectura, proceso de compilación, políticas de configuración y resolución de problemas del instalador Inno Setup del Sistema POS Administrador.

---

## 0. Roles (handoff 07)

El asistente pregunta el rol en la primera página:

| Rol | Instala | Post-instalación |
|---|---|---|
| **Hub (PC principal)** | Backend.API + Desktop + NSSM + tools (certificado, backup, restore, monitoreo) | `Configure-PosService.ps1`: valida `--check-db`, registra servicio, firewall 5000/5001, `secrets.json`, certificado HTTPS, backup diario y monitoreo |
| **Cliente desktop** | Solo Desktop WPF + `Configure-PosClient.ps1` | Escribe `%LocalAppData%\ProyectoPOS\client_settings.json` con la dirección HTTPS del hub (preserva `SyncDeviceId`) y prueba `/health` sin bloquear si el hub está offline |

- Instalación silenciosa (`/SILENT`): rol **Hub** por defecto.
  Para cajas desatendidas: `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /ROLE=client /HUBURL=https://host:5001/`
  (`/SUPPRESSMSGBOXES` evita que un fallo de configuración deje una ventana esperando).
  El rol cliente silencioso no copia BackendAPI, PostgreSQL, NSSM ni registra servicio;
  `client_settings.json` se escribe en el perfil del usuario que inició el setup
  (`ExecAsOriginalUser`, no la cuenta elevada). Sin `/HUBURL` la config se completa en la app.
- Cambiar de rol requiere desinstalar/reinstalar; la base y `secrets.json` se conservan.
- Archivos nuevos: `Configure-PosClient.ps1`, `Ensure-Postgres.ps1`, `..\scripts\restore-postgres.ps1`.
- Guía de usuario y roles: `docs\INSTALLATION.md`; restore/upgrade: `docs\INSTALLATION-advanced.md`; móvil: `docs\MOBILE-DISTRIBUTION.md`.

### 0.1 PostgreSQL local por descarga (handoff 07-C)

El rol **Hub** puede instalar PostgreSQL 16 automáticamente. El instalador **no**
empaqueta PostgreSQL: lo descarga durante el setup (requiere internet) y lo verifica.

| Elemento | Valor |
|---|---|
| Casilla (solo Hub) | `Instalar PostgreSQL local (descarga, requiere internet)` — default **marcado** |
| URL fija | `https://get.enterprisedb.com/postgresql/postgresql-16.6-1-windows-x64.exe` |
| SHA-256 | `579aaf53ccf287ffafd901b992bc8b987d3f9f98af2651b2f695dc2d5eb345a6` |
| Tamaño | 339.670.608 bytes (~340 MB) |
| Instalación | `{app}\PostgreSQL` (datadir `{app}\PostgreSQL\data`) |
| Servicio | `postgresql-x64-16`, cuenta `NT AUTHORITY\NetworkService`, puerto 5432 |
| Base | `CommandCenterDb` (creada si falta) |

- **Hub con la casilla marcada:** descarga nativa de Inno con progreso; si se cancela
  o falla, se puede reintentar. Luego ejecuta el instalador EDB en modo unattended,
  crea la base, verifica `SELECT 1` y escribe la conexión local en `secrets.json` con
  ACL. Recién después instala el backend y arranca `PosBackendService`.
- **Si el puerto 5432 está ocupado** por otro proceso, el setup aborta **antes** de
  descargar con un mensaje claro. Cierre ese servicio o desmarque la casilla.
- **Sin internet:** el setup no continúa; muestra el error de descarga y no deja un
  backend instalado sin base de datos. Vuelva a ejecutarlo cuando haya conexión.
- **Hub con la casilla desmarcada:** comportamiento histórico; use la página de
  conexión para un PostgreSQL externo (host, puerto, base, usuario y contraseña).
- **Cliente desktop:** la casilla no se muestra; no se descarga ni instala PostgreSQL,
  backend, NSSM ni firewall. Sigue operando offline con su store SQLite/outbox.
- **Silencioso:** el Hub instala PostgreSQL local por defecto. `/LOCALPG=0` desactiva
  la instalación local y usa la conexión por defecto
  `localhost:5432/CommandCenterDb/postgres` (sin contraseña). Para un PostgreSQL
  externo con otros datos, use el instalador **interactivo**: el setup escribe
  `secrets.json` y no hay parámetros silenciosos de conexión para no exponer
  credenciales por argv.
- **Reintentos/idempotencia:** si PostgreSQL ya existe, `Ensure-Postgres.ps1` lo
  reutiliza, verifica la contraseña contra `secrets.json` o `postgres-install.state`
  y no duplica servicio ni base.

**Desinstalación y datos:** el uninstaller detiene `PosBackendService` y PostgreSQL
local, y deja el servicio PostgreSQL en arranque **manual**. **No borra** `pgdata`.
Para retirar PostgreSQL por completo (operación destructiva), use el desinstalador de
EDB y luego elimine `{app}\PostgreSQL`:

```powershell
# Solo si ya no necesita los datos del hub:
& "{app}\PostgreSQL\uninstall-postgresql.exe" --mode unattended
Remove-Item -LiteralPath "{app}\PostgreSQL" -Recurse -Force
```

Haga un backup (`tools\backup-postgres.ps1`) **antes** de cualquier borrado manual.

### Prueba de regresión del instalador

```powershell
powershell -ExecutionPolicy Bypass -File tests\Test-InstallerIdempotency.ps1 -SkipLive
```

Valida sintaxis, estructura de `setup.iss` (rol silencioso `/ROLE=client`,
configuración del cliente como usuario original y PostgreSQL local por descarga 07-C:
checkbox Hub-only, URL/SHA fijos, descarga nativa y `PrepareToInstall`), el contrato de
`Configure-PosClient.ps1` (normalización/merge), el verificador SHA-256 de
`Ensure-Postgres.ps1`, la sintaxis de `backup-postgres.ps1` y los guards de
`restore-postgres.ps1` (incluido el stop del servicio dentro del `try` con reinicio en
`finally`). Sin `-SkipLive`, en una consola elevada, ejecuta además la pasada real de
servicio/firewall.

---

## 1. Compilación del Instalador

### Requisitos Previos
1. **Inno Setup 6.5 o superior:** Descargar e instalar desde [jrsoftware.org](https://jrsoftware.org/isdl.php). El script `setup.iss` usa la descarga nativa de Inno (`TDownloadWizardPage`/`DownloadTemporaryFile`) para PostgreSQL; en versiones anteriores la compilación falla con un mensaje explícito. Es compatible con Inno Setup 6.5+ y 7.
2. **Binarios Autónomos Publicados:** Antes de compilar el instalador, los tres proyectos deben haber sido publicados en la carpeta `publish/`:
   ```powershell
   # Desde la raíz del repositorio
   dotnet publish Backend.API/Backend.API.csproj -c Release -r win-x64 --self-contained -o publish/BackendAPI
   dotnet publish Desktop.Client/Desktop.Client.csproj -c Release -r win-x64 --self-contained -o publish/DesktopClient
   dotnet publish UpdaterService/UpdaterService.csproj -c Release -r win-x64 --self-contained -o publish/UpdaterService
   ```
3. **NSSM:** Debe existir `installer/nssm.exe` (Non-Sucking Service Manager v2.24 o superior). Si no existe, ejecute:
   ```powershell
   powershell -ExecutionPolicy Bypass -File installer/download-nssm.ps1
   ```

### Comando de Compilación
Ejecutar el compilador de Inno Setup desde la raíz del proyecto:
```cmd
"C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\setup.iss    &:: Ajustar ruta si usa Inno Setup 7
```
El instalador generado se ubicará en:
`dist_installer\POS_System_Setup_v1.0.0.exe`

---

## 2. Arquitectura de Despliegue y Auto-Recuperación

El instalador delega la configuración del sistema en el script elevado e idempotente:
`{app}\tools\Configure-PosService.ps1`

### 2.1 Reglas de Firewall (Idempotentes)
- Se eliminan previamente todas las reglas duplicadas o residuales que coincidan con `Sistema POS - Backend API*`.
- Se abren dos reglas entrantes exclusivas para la subred local (`remoteip=localsubnet`, `profile=any`):
  1. **TCP 5000:** Servicio HTTP (API REST, Web POS, SignalR `/hubs/exchange-rate`).
  2. **TCP 5001:** Servicio HTTPS (Requerido por navegadores móviles para el uso de la cámara/escáner de código de barras).

### 2.2 Política de Fusión de Variables de Entorno (NSSM `AppEnvironmentExtra`)
NSSM almacena las variables de entorno como un array `REG_MULTI_SZ` en el registro de Windows (`HKLM\SYSTEM\CurrentControlSet\Services\PosBackendService\Parameters\AppEnvironmentExtra`).

Al actualizar o reinstalar:
1. **Variables Sensibles (`SystemSettings__AdminSeedPassword`):** **NO se sobrescriben** si ya existen en el servicio. Esto garantiza que si el administrador ya cambió su contraseña en producción, una actualización de software no revierta su credencial a la contraseña inicial por defecto.
2. **Variables Criptográficas (`JWT_SETTINGS_KEY`):** **Se conservan** las existentes para evitar la invalidación de tokens y desconexión abrupta de clientes activos, a menos que se invoque explícitamente con `-RotateJwt`.
3. **Variables de Conexión y Negocio:** Se actualizan con los valores introducidos en el instalador (`ConnectionStrings__DefaultConnection`, `SystemSettings__*`), manteniendo cualquier otra clave personalizada agregada previamente por el usuario.
4. **Variables Nuevas:** Se integran automáticamente.

### 2.3 Jerarquía de Precedencia de Configuración
1. **Variables de entorno del servicio (`AppEnvironmentExtra` de NSSM):** Máxima prioridad.
2. **`appsettings.Production.json`:** Respaldo estático en disco. `Configure-PosService.ps1` **no sobreescribe** este archivo para no perder modificaciones manuales.
3. **`appsettings.json`:** Valores predeterminados del ensamblado base.

---

## 3. Certificado Autofirmado para HTTPS (Puerto 5001)

El backend soporta HTTPS automáticamente si detecta el certificado `certs/pos-https.pfx` en el directorio de la aplicación (`{app}\BackendAPI\certs\pos-https.pfx`).

Para generar o renovar este certificado:
```powershell
powershell -ExecutionPolicy Bypass -File scripts/create-https-cert.ps1
```
El certificado se genera con una validez de 10 años e incluye las direcciones IPv4 de la red local en sus Subject Alternative Names (SANs).

---

## 4. Diagnóstico y Registros de Instalación

Si ocurre alguna anomalía durante la instalación, consulte los archivos en:
`C:\Program Files (x86)\Sistema POS Administrador\BackendAPI\logs\`

- **`installer.log`:** Registro de ejecución de `Configure-PosService.ps1` (verificación de NSSM, reglas de firewall, variables fusionadas, reintentos de arranque del servicio).
- **`start.log`:** Registro de inicialización del proceso `Backend.API.exe`.
- **`crash.log`:** Excepciones no controladas globales del backend.
- **`db-errors.log`:** Fallos de conectividad, autenticación o migraciones de PostgreSQL.

---

## 5. Lista de Verificación de Validación

Tras una instalación o actualización, verifique en una consola elevada de PowerShell:
```powershell
# 1. Firewall: exactamente 2 reglas, ambas para la subred local
Get-NetFirewallRule -DisplayName "Sistema POS - Backend API*" | Select-Object DisplayName, Enabled, Action, Direction

# 2. Variables de NSSM persistidas correctamente
& "C:\Program Files (x86)\Sistema POS Administrador\BackendAPI\nssm.exe" get PosBackendService AppEnvironmentExtra

# 3. Estado del servicio
Get-Service PosBackendService

# 4. Salud del backend (debe retornar 200 OK)
Invoke-RestMethod http://localhost:5000/api/settings/timezone
```
