# Handoff 07 — Instalador y distribución

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-03
**Sesiones:** 2
**Estado:** listo para implementar (depende de handoffs 05 y 06)
**Alcance:** instalación del hub, cliente desktop, distribución móvil, backup/restore y upgrade.
**Lee primero:** plan maestro, handoffs 05–06, y lo existente en `installer/` y `docs/INSTALLATION*.md`.

---

## 1. Estado actual (reutilizar, no reinventar)

- `installer/setup.iss` (Inno Setup), `installer/Configure-PosService.ps1`, `installer/download-nssm.ps1`, `installer/nssm.exe`, `installer/RestartPOS.bat`, `installer/README.md`, `installer/INSTRUCCIONES_DE_INSTALACION.txt`.
- `UpdaterService/` para actualizaciones.
- `deploy/caddy/Caddyfile.example` y `docs/REVERSE_PROXY.md` para TLS.
- `docs/INSTALLATION.md` y `docs/INSTALLATION-advanced.md`.

## 2. Objetivo

Un instalador reproducible que permita montar: (a) hub con PostgreSQL, servicio, TLS y backup; (b) PC cliente; (c) distribución y actualización de la app móvil. Sin pasos manuales no documentados.

## 3. Roles

- **Hub:** Backend.API + PostgreSQL + servicio Windows + TLS/túnel + tarea de backup. Es la fuente canónica.
- **Cliente desktop:** WPF + store local; se vincula al hub por dirección/código.
- **Móvil:** React Native + Expo; APK firmado; se vincula por código (handoff 05).

## 4. Trabajo

### 4.1 Instalador hub

- Extender `setup.iss` con selección de rol (Hub / Cliente desktop).
- Hub: validar PostgreSQL, crear base, aplicar migraciones, registrar servicio (NSSM), configurar puertos, firewall, TLS (Caddy o túnel), tarea programada de backup.
- Restore documentado y probado (script o pasos exactos).
- Upgrade preservando datos y settings; rollback documentado.

### 4.2 Instalador cliente desktop

- Instalar WPF + dependencias, pedir dirección del hub o código de vínculo, guardar en `client_settings.json`.
- Verificar conexión y snapshot inicial; modo offline si el hub no está disponible.
- `UpdaterService` sigue siendo el mecanismo de actualización; validar versión mínima compatible con el hub.

### 4.3 Distribución móvil (React Native + Expo)

- Build de producción con EAS Build o `expo prebuild` + Gradle; APK/AAB firmado.
- Keystore y credenciales fuera del repo; versionCode/versionName y min server version.
- Distribución interna (APK directo o canal interno de EAS); instrucciones de instalación y actualización.
- Permisos: red, cámara (código de barras), almacenamiento mínimo.

### 4.4 Documentación

- Actualizar `docs/INSTALLATION.md` y `-advanced.md` con los tres roles y el flujo de vínculo.
- Incluir backup/restore, puertos, TLS y troubleshooting.
- No duplicar info: enlazar `REVERSE_PROXY.md`.

## 5. Tests / verificación

- Instalación limpia en VM Windows: hub + cliente + móvil.
- Upgrade desde la versión anterior con datos y settings existentes.
- Backup → restore en VM limpia → datos íntegros.
- Hub sin internet: cliente y móvil siguen operando offline.
- Firma y instalación del APK en dispositivo real.
- Smoke: login, snapshot, venta, sync.

## 6. Acceptance criteria

- [ ] Instalación de hub reproducible sin pasos manuales no documentados.
- [ ] Cliente desktop se vincula y sincroniza; funciona offline.
- [ ] APK firmado instala y actualiza.
- [ ] Backup/restore probado con datos reales.
- [ ] Upgrade preserva datos y compatibilidad.
- [ ] Documentación actualizada; ANEXO y commit.

## 7. Fuera de alcance

- Publicación en tiendas públicas.
- CI/CD de release (si existe, enlazar; si no, documentar como pendiente).
- Multi-hub / alta disponibilidad.

## 8. Checklist de cierre

- [ ] VM limpia usada para la prueba (registrar versión de Windows/PostgreSQL).
- [ ] Evidencia de backup/restore.
- [ ] ANEXO + commit en `V0.20-mobile-remoto`.
- [ ] Reportar limitaciones del instalador y requisitos de red.
