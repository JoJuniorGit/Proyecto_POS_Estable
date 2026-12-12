# Handoff 07-C — PostgreSQL local por descarga en el instalador Hub

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-12
**Sesiones:** 1–2
**Estado:** listo para implementar; instalación actual desinstalada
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

- [ ] `git status` limpio salvo `opencode.json`.
- [ ] T1–T4 con evidencia.
- [ ] ISCC + VM limpia (Hub y Cliente).
- [ ] ANEXO y commits en `V0.20-mobile-remoto`; no push/PR sin autorización.
