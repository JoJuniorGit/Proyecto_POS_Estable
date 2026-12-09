# Handoff 07 — Instalador hub/desktop, distribución móvil y backup/restore

**Rama:** V0.20-mobile-remoto · **Base:** b58d5273 · **Entrega:** commit local, sin push/PR/merge · **Runner:** dotnet build/test + tests/Test-InstallerIdempotency.ps1 (PowerShell)
**Risk:** item 5 (delivery/installer: setup.iss, distribución móvil y restore de datos)
**Objetivo:** instalador reproducible con rol Hub/Cliente desktop, script de restore probado en lo posible sin PostgreSQL local, documentación de distribución móvil (APK/EAS firmado, credenciales fuera del repo) y de upgrade/rollback.

## Specs

- **S1.** `installer/setup.iss` ofrece selección de rol: Hub (PC principal con Backend API + PostgreSQL + servicio + firewall + TLS + backup) o Cliente desktop (solo WPF + apuntar al hub). El modo silencioso sin selección instala Hub.
- **S2.** Cliente desktop: el instalador pide la dirección del hub y un nombre de dispositivo opcional, y escribe `%LocalAppData%\ProyectoPOS\client_settings.json` (`ServerBaseAddress` normalizado a HTTPS con la misma regla del cliente: http 5000 → https 5001, sin puerto → 5001) preservando `SyncDeviceId` y el resto de settings existentes en upgrades; verifica `/health` sin bloquear la instalación si el hub está offline (modo offline). Flujo de vínculo por código documentado (handoff 05, se hace en la app).
- **S3.** Hub: rol por defecto; conserva validación PostgreSQL (`--check-db`), creación automática de BD/migraciones del backend, servicio NSSM, firewall 5000/5001, TLS del puesto (certificado autofirmado en 5001 o Caddy documentado), tarea diaria de backup y monitoreo. Los archivos/íconos del hub no se instalan en el rol Cliente.
- **S4.** Restore: script `scripts/restore-postgres.ps1` que exige `-Force`, lee credenciales de `secrets.json` (nunca por argv), detiene/reinicia `PosBackendService` alrededor del restore, usa `pg_restore --clean --if-exists --no-owner --single-transaction`, crea la BD si falta y verifica `__EFMigrationsHistory`. Pasos y rollback documentados; prueba en VM limpia queda registrada como pendiente ambiental si no hay PostgreSQL.
- **S5.** Distribución móvil: documento con build firmado (EAS Build con `preview`/`production` o `expo prebuild` + Gradle), keystore y credenciales **fuera del repo**, versionCode/versionName, versión mínima de servidor (`SystemSettings.MinimumClientVersion`, encabezado `X-Client-Version`), instalación/actualización interna y permisos (red, cámara, sin almacenamiento). No se modifica `Mobile.Client/`.
- **S6.** Documentación: `docs/INSTALLATION.md` y `docs/INSTALLATION-advanced.md` actualizados con los tres roles, vínculo, backup/restore, puertos, TLS, troubleshooting y upgrade/rollback; sin duplicar `docs/REVERSE_PROXY.md`.
- **S7.** Tests: `tests/Test-InstallerIdempotency.ps1` valida sintaxis de los scripts nuevos y, sin elevación, el contrato funcional de `Configure-PosClient.ps1` en un directorio temporal (normalización de URL, merge que preserva settings, check de salud opcional) y los guards de `restore-postgres.ps1` (sin `-Force` falla, dump inexistente falla).
- **S8.** `dotnet build CommandCenter.slnx -c Release` 0/0, `dotnet test` con fallos ambientales registrados (sin `TEST_POSTGRES_CONNECTION`), ANEXO CXXI en `docs/reporte.txt`, mapa de paridad actualizado y commit `feat(8.225)` en `V0.20-mobile-remoto`. Sin push/PR/merge.

## Tasks

- **T1 (S1,S3)** — setup.iss: página de rol, páginas condicionales, [Files]/[Icons]/[Dirs]/[UninstallRun] por rol, post-install por rol. Route: inline. Status: done. Evidence: `installer/setup.iss` (RolePage/ClientPage/ShouldSkipPage/ConfigureClientWithPowerShell; Checks IsHubRole/HasScService).
- **T2 (S2,S7)** — Configure-PosClient.ps1 + conexión desde setup.iss. Route: inline. Status: done. Evidence: `installer/Configure-PosClient.ps1`; test 2c (normalización HTTPS, merge con SyncDeviceId preservado, esquema inválido rechazado).
- **T3 (S4,S7)** — restore-postgres.ps1 + validaciones. Route: inline. Status: done. Evidence: `scripts/restore-postgres.ps1`; test 2d (-Force y dump inexistente fallan antes de PostgreSQL).
- **T4 (S5,S6)** — docs INSTALLATION*, MOBILE-DISTRIBUTION, installer/README + INSTRUCCIONES. Route: inline. Status: done. Evidence: `docs/INSTALLATION.md`, `docs/INSTALLATION-advanced.md` §8/§10/§12, `docs/MOBILE-DISTRIBUTION.md`, `installer/README.md`, `installer/INSTRUCCIONES_DE_INSTALACION.txt`.
- **T5 (S7,S8)** — test extendido, build, suite, ANEXO CXXI, mapa, commit. Route: inline. Status: done. Evidence: `tests/Test-InstallerIdempotency.ps1 -SkipLive` OK; build Release 0/0 (SDK 10.0.404); suite 4816/4883 con 67 fallos exclusivos del carril PostgreSQL sin conexión; ANEXO CXXI y mapa actualizados; commit local `feat(8.225)`.

## Log

- **L1 (2026-12-09):** Pedido del mantenedor (verbatim):
  "Leé completos docs/handoffs/2026-12-03-sync-00-plan-maestro.md y
  docs/handoffs/2026-12-03-sync-07-instalador.md (07).
  Implementá SOLO 07: instalador del hub/desktop, distribución móvil
  (APK/EAS firmado) y backup/restore. No toques la app móvil ni 08.
  Seguí AGENTS.md: build 0/0, tests/smoke, ANEXO y commit en V0.20-mobile-remoto.
  No push/PR/merge sin autorización. Reportá archivos, evidencia y riesgos."
- **L2:** Estado actual reutilizable verificado: `setup.iss` instala hub+desktop juntos sin rol; `Configure-PosService.ps1` cubre servicio/firewall/secrets/certificado/backup/monitoreo; `scripts/backup-postgres.ps1` existe; restore solo estaba documentado como comandos; `Mobile.Client` (Expo SDK 58) ya tiene `app.json` con package/versionCode pero sin `eas.json` ni keystore. No hay PostgreSQL local (puerto 5432 cerrado, sin servicio), así que la prueba real de restore queda para VM documentada.
- **L3:** Restricción del mantenedor: no tocar `Mobile.Client/` ni 08; la distribución móvil se entrega como documentación operativa (EAS/prebuild, credenciales fuera del repo) más los enlaces desde INSTALLATION. La prueba en dispositivo real y VM limpia queda pendiente de hardware/entorno.
- **L4:** Implementación completada. Hallazgo y fix en `Configure-PosService.ps1`: `Join-Path` sin paréntesis dentro de `@(...)` pasaba `Object[]` como `ChildPath` cuando faltaba nssm en destino (el test extendido lo expuso al correr elevado). `-SkipLive` agregado al test para no configurar servicio/firewall en estación de desarrollo. Evidencia: test no-live OK, build 0/0, suite 4816/4883 (67 fallos PG ambientales), ANEXO CXXI, commit local `feat(8.225)`. Pendientes ambientales: compilar setup.iss (ISCC ausente), VM limpia/upgrade, restore con datos reales, APK firmado/dispositivo.
- **L5:** Verificación independiente (gentle-ai-verify) encontró 2 blockers, corregidos en el mismo work unit: (a) `RolePage` declarado `TInputOptionPage` (tipo inexistente) → `TInputOptionWizardPage`; (b) `Get-Content -Raw` en PS 5.1 leía BOM-less UTF-8 como ANSI y corrompía nombres no ASCII en la segunda pasada → `-Encoding UTF8`. Probes del verificador agregados como tests 2c-bis (merge no ASCII en dos pasadas) y 2c-ter (hub offline sale 0 y escribe config). Recheck limitado: BLOCKERS CLEARED, sin regresiones nuevas.
