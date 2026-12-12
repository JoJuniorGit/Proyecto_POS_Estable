# Handoff 07-C — PostgreSQL local por descarga en el instalador Hub

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-12
**Sesiones:** 1–2
**Estado:** implementado; ISCC 0/0 y pruebas locales verdes; VM limpia pendiente
**Alcance:** `installer/setup.iss`, `Configure-PosService.ps1`, tests de instalador, docs. No toca la app móvil ni el backend salvo configuración de arranque.
**Lee primero:** handoffs 07/07-B, `installer/setup.iss`, `installer/README.md`.

---

## 1. Objetivo

Que una instalación **Hub** desde cero pueda instalar y configurar PostgreSQL automáticamente, **descargándolo durante el setup** (requiere internet), sin agrandar el instalador. En rol **Cliente desktop** la opción no aparece y todo sigue igual: sin PostgreSQL, sin backend, sin servicio; la PC secundaria opera offline con su store SQLite/outbox.

## 2. Garantía para PCs secundarias (crítico)

- La casilla **“Instalar PostgreSQL local”** es **solo del rol Hub**.
- `IsClientRole` debe ocultar/saltar la página y el checkbox (`ShouldSkipPage`), y `[Files]`/`[Code]` de PostgreSQL deben estar gateados por `IsHubRole`.
- En Cliente:
  - no se descarga ni instala PostgreSQL;
  - no se instala `BackendAPI`, servicio NSSM ni firewall;
  - se mantiene `DesktopClient` + `Configure-PosClient.ps1`;
  - el cliente conserva su store local SQLite y outbox (04-A/04-B) para vender offline una vez vinculado.
- El Hub sí queda con PostgreSQL local, Backend.API y servicio; es la fuente canónica del sync.

## 3. Diseño de descarga

- Página/checkbox Hub-only: **“Instalar PostgreSQL local (descarga, requiere internet)”**, default **marcado**.
- Si está marcado:
  1. Descargar PostgreSQL 16 (EDB installer x64) a `{tmp}` con PowerShell/`Invoke-WebRequest` o el mecanismo de descarga de Inno; URL fija versionada y SHA-256 verificado.
  2. Ejecutar el instalador en modo unattended con password generada:
     `--mode unattended --unattendedmodeui minimal --superpassword <pw> --serverport 5432 --servicename postgresql-x64-16 --serviceaccount "NT AUTHORITY\NetworkService" --prefix "{app}\PostgreSQL"`.
  3. Crear la base `CommandCenterDb` con `createdb`/`psql` (password por `PGPASSWORD`).
  4. Escribir la conexión local en `secrets.json` vía `Configure-PosService.ps1` y arrancar `PosBackendService`.
- Si no está marcado: comportamiento actual, usar PostgreSQL externo con la página de conexión.
- Si la descarga falla: abortar con mensaje claro, no dejar el backend “instalado pero sin iniciar”; permitir reintentar.

## 4. Trabajo

### T1. `setup.iss`

- Agregar checkbox/página Hub-only; default marcado.
- `ShouldSkipPage`: ocultar en Client y ocultar la página de conexión cuando se instala PG local.
- `NextButtonClick`: si PG local, no exigir host/port/db/user/password.
- `[Code] ssPostInstall`:
  - descarga + SHA-256;
  - instalación silent;
  - creación de DB;
  - `ConfigurePosService` con la conexión local;
  - manejo de error/reintento y log.
- Gate `IsHubRole` en todo el camino PostgreSQL.

### T2. `Configure-PosService.ps1`

- Aceptar la conexión local generada; no pedir credenciales al operador.
- Idempotencia: si PostgreSQL/servicio/DB ya existen, reutilizar o reparar; no duplicar.
- Verificar `select 1` y `__EFMigrationsHistory`/migraciones.

### T3. Desinstalación

- Detener/eliminar el servicio PostgreSQL local y `PosBackendService`.
- Política de datos: conservar `pgdata` o preguntar; documentar. No borrar datos sin confirmación en un hub real.

### T4. Tests / evidencia

- `Test-InstallerIdempotency.ps1 -SkipLive`: estructura, checkbox Hub-only, URL/SHA, gating Client, errores de descarga.
- Compilar ISCC y probar en **VM limpia con internet**: Hub desde cero → PG instalado → servicio arriba → `https://localhost:5001`.
- Cliente desde cero: sin PG/servicio/backend; `client_settings.json` en el perfil del operador; operación offline con el store.
- Reintento con descarga fallida; puerto 5432 ocupado; PostgreSQL ya instalado.
- Actualizar ANEXO, `installer/README`, `INSTALLATION-advanced`, handoff y mapa.

## 5. Acceptance criteria

- [ ] En Hub, la casilla descarga e instala PostgreSQL 16, crea la DB y deja el backend arriba.
- [ ] Sin internet, el setup falla con mensaje claro y sin servicio a medias.
- [ ] En Cliente la casilla no existe; no se instala PG/backend/servicio; el cliente sigue offline-capable.
- [ ] Uninstaller limpia los servicios; datos según política documentada.
- [ ] ISCC compile 0/0 y VM limpia con evidencia.
- [ ] Tests de instalador verdes; ANEXO y commit.

## 6. Riesgos

- El setup depende de internet; versionar URL/SHA y documentar el requisito.
- PostgreSQL local: puerto 5432 ocupado, service account/ACL, actualizaciones de seguridad y backups.
- Si el Hub se reinstala, no duplicar el servicio ni la DB; idempotencia.
- No confundir la casilla con el Cliente: el offline de las PCs secundarias no usa PostgreSQL.

## 7. Checklist

- [x] `git status` limpio salvo artefactos ignorados (`publish/`, `dist_installer/`) y `opencode.json`.
- [x] T1–T4 implementados con evidencia local.
- [x] ISCC 7.1.1 compila 0/0.
- [ ] VM limpia con internet (Hub y Cliente) — **pendiente**: no hay hipervisor/VM en la estación.
- [x] Tests de instalador verdes; ANEXO CXXIII y commits en `V0.20-mobile-remoto`; sin push/PR.

---

## 8. Resultado de la implementación (2026-12-12)

- **T1 — `setup.iss`:** página `LocalPgPage` Hub-only con el texto
  “Instalar PostgreSQL local (descarga, requiere internet)”, default marcado y
  `/LOCALPG=0|1` para silenciosos. `ShouldSkipPage` oculta la página y la conexión
  externa cuando corresponde; `PrepareToInstall` descarga con
  `TDownloadWizardPage`/`DownloadTemporaryFile`, verifica SHA-256 e instala antes de
  copiar el backend. Todo el camino está gateado por `IsHubRole`.
- **T2 — `Ensure-Postgres.ps1` + `Configure-PosService.ps1`:** instalación unattended,
  `CommandCenterDb`, `select 1`, reutilización de contraseña desde
  `secrets.json`/`postgres-install.state`, detección de puerto 5432 ocupado y
  verificación de `__EFMigrationsHistory` con el `psql` local. `backup-postgres.ps1`
  y `restore-postgres.ps1` buscan las herramientas en `{app}\PostgreSQL\bin`.
- **T3 — desinstalación:** stop de `PosBackendService` y PostgreSQL local, servicio
  PostgreSQL en `demand`, `pgdata` intacto y `postgres-install.state` eliminado.
- **T4 — evidencia:**
  - URL fija `postgresql-16.6-1-windows-x64.exe`, 339.670.608 bytes, SHA-256
    `579aaf53...45a6` verificado con `Ensure-Postgres.ps1 -ValidateInstallerOnly`.
  - Instalación EDB real de prueba (prefijo temporal, servicio
    `postgresql-x64-16-pos-test`, puerto 55432, cuenta
    `NT AUTHORITY\NetworkService`): exit 0, servicio Running, psql 16.6,
    `createdb CommandCenterDb` y `SELECT 1` OK; desinstalada y prefijo eliminado.
  - `Ensure-Postgres.ps1` con PG 16.6 real: crea DB, reutiliza la contraseña desde
    `postgres-install.state` con `-SuperPassword` incorrecta, rechaza contraseña
    inválida sin estado y detecta puerto ocupado.
  - `backup-postgres.ps1` con layout `{app}\PostgreSQL\bin`: dump correcto.
  - `tests/Test-InstallerIdempotency.ps1 -SkipLive`: exit 0 (incluye 07-C).
  - ISCC 7.1.1: “Successful compile (15.609 sec)”, 0 errores;
    `dist_installer\POS_System_Setup_v1.0.0.exe`, 182.988.274 bytes, SHA-256
    `42CB67F3A5713CF43A0415F34C2265B79A340BAAED16F97F703F996874A77490`
    (artefacto local sin firmar, no es el release final).
  - `dotnet build CommandCenter.slnx -c Release -p:NuGetAudit=false`: 0 errores /
    0 advertencias. El build sin `-p:NuGetAudit=false` queda bloqueado por el
    advisory **NU1903** (`Microsoft.Bcl.Cryptography` 10.0.2), preexistente y ajeno
    a este cambio; no se cambió la política global de auditoría.
- **Verificación independiente:** sobre `4dcac753` encontró B1 (`-PasswordOutFile` con
  prefijo `Password=`), B2 (`DbConnectionStringBuilder` no parsea claves en PowerShell
  5.1) y B3 (estado borrado aunque falle la configuración). Corregidos en `c2ae759f`;
  el recheck limitado los dio por RESUELTOS sin blockers nuevos. `gentle-ai review
  assess` devuelve `unassessable` porque OpenCode no es un runtime elegible para
  revisión inmutable (solo claude-code/codex); no se inventa PASS ni se desactiva RDD.
- **Límites:** no se ejecutó el instalador completo Hub/Cliente en VM limpia ni un
  hub real con backend; la firma Authenticode del release sigue pendiente. Los datos
  de un hub real no se borran automáticamente. `/LOCALPG=0` en silencioso usa la
  conexión por defecto `localhost:5432/CommandCenterDb/postgres` (sin contraseña);
  para un PostgreSQL externo con otros datos, el flujo es interactivo (no se aceptan
  credenciales por argv).
