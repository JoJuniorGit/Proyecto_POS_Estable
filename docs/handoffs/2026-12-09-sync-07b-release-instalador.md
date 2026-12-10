# Handoff 07-B — Cierre de release del instalador compilado

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-09
**Sesiones:** 1–2
**Estado:** instalador compilado; release, firma y fixes de instalador pendientes
**Alcance:** `scripts/build-release.ps1`, `installer/setup.iss`, scripts de instalación/restore, `Backend.API/wwwroot`, firma. No toca app móvil ni lógica de negocio salvo fixes acotados.
**Lee primero:** plan maestro, handoffs 07 y 08, ANEXO CXXI.

---

## 0. Estado de partida (verificado)

- **Inno Setup 7.1.1 x64** instalado en `C:\Program Files\Inno Setup 7\ISCC.exe`.
- Corrida final `.\scripts\build-release.ps1 -Fast`: **exit 0**, ISCC **10.36 s**, `vite build` real (64 assets).
- Artefacto: `dist_installer\POS_System_Setup_v1.0.0.exe` — **195.5 MB**, SHA-256 `1164431749C0C16387A8DE16174532FE12D762D84276549E8058323B9C68F872`.
- `scripts/build-release.ps1` corregido (commit `ddf8c974`): instala `npm ci` si falta `node_modules` y falla si `npm run build` falla. Antes, un build fallido dejaba un `wwwroot` viejo y el script seguía.
- **`Backend.API/wwwroot` está regenerado y sin commitear** (58 archivos: assets nuevos, viejos borrados, `index.html`). `opencode.json` es un cambio preexistente ajeno; no incluirlo.
- El instalador está **sin firmar** y es build `-Fast` (zip/1).
- Hallazgos pendientes del 07: silencioso instala Hub, `client_settings` en perfil elevado, `Stop-Service` del restore fuera del `try/finally`.
- `npm ci` de `Web.Frontend` reportó **1 high severity**; no bloquea el build.

## 1. Objetivo

Cerrar 07 con un artefacto firmado y reproducible, corregir los tres hallazgos del instalador y dejar el terreno listo para el gate 08.

## 2. Tareas

### T1. Commit del bundle web

- Revisar el diff de `Backend.API/wwwroot`: assets nuevos/viejos, `index.html`, sin basura.
- Commitear solo `Backend.API/wwwroot` (no `opencode.json`).
- Verificar que `git status` quede limpio salvo `opencode.json`.

### T2. Build release + firma

- Configurar `SIGNTOOL_PATH` y `CODE_SIGNING_PFX` (o el mecanismo de firma del mantenedor); nunca commitear el PFX ni la contraseña.
- Ejecutar `.\scripts\build-release.ps1` **sin `-Fast`** (lzma/ReadyToRun).
- Verificar Authenticode (`Get-AuthenticodeSignature`) y registrar SHA-256 final.
- Si no hay certificado, **no inventar firma**: documentar el artefacto interno sin firmar y la excepción.

### T3. Rol silencioso del instalador

- Hoy `InitializeWizard` deja el rol por defecto **Hub** en silencio; un despliegue masivo a clientes instalaría backend/PostgreSQL/servicio.
- Agregar un parámetro (`/ROLE=client`, `/CLIENT`, etc.) o documentar que los clientes se instalan interactivamente.
- Probar que un instalador silencioso de cliente **no** instala backend ni servicio.

### T4. Perfil del operador para `client_settings.json`

- `ConfigureClient` pasa `-UserConfigDir ExpandConstant('{localappdata}')` del proceso elevado; el workaround es iniciar sesión como operador.
- Fix robusto: ejecutar la configuración como usuario original (`ExecAsOriginalUser`) y resolver su `LOCALAPPDATA`, o escribir en el perfil destino.
- Probar instalación como Admin y como operador en cuentas separadas; el desktop debe encontrar la config.

### T5. Restore: servicio fuera del `try/finally`

- En `scripts/restore-postgres.ps1` el `Stop-Service`/`WaitForStatus` está antes del `try`; un timeout deja el hub abajo.
- Moverlo dentro del bloque protegido o agregar un `catch` que reinicie/warn.
- Probar restore exitoso y fallido; el servicio debe quedar arriba.

### T6. Dependencias web

- Revisar el high severity de `npm audit` en `Web.Frontend`; actualizar si es seguro o documentar la aceptación con alcance.
- No mezclar con cambios funcionales.

### T7. Evidencia

- `Test-InstallerIdempotency.ps1 -SkipLive`: exit 0.
- Build release firmado, hash, Authenticode.
- Actualizar ANEXO CXXI (review/evidence), handoff 07, `pasos completados.txt` y mapa de paridad.
- Commit(s) en `V0.20-mobile-remoto`; no push/PR sin autorización.

## 3. Acceptance criteria

- [ ] `Backend.API/wwwroot` commiteado y alineado con el instalador.
- [ ] Build release (sin `-Fast`) reproducible; hash registrado.
- [ ] Firma Authenticode verificada, o excepción documentada por el mantenedor.
- [ ] Instalación silenciosa de cliente no instala hub.
- [ ] `client_settings.json` en el perfil correcto en cuentas separadas.
- [ ] Restore fallido deja el servicio arriba.
- [ ] `Test-InstallerIdempotency -SkipLive` verde.
- [ ] Sin push/PR/merge; evidencia en ANEXO.

## 4. Después de 07-B: gate 08

Con T1–T5 cerrados, ejecutar el handoff 08/E2E-15..19:

- Compilar ISCC + instalar hub y cliente en **VM limpia**.
- Multiusuario, rol silencioso, UTF-8/upgrade.
- Backup → restore en VM; restore fallido.
- APK firmado (EAS o prebuild+Gradle), instalación/actualización, TLS real, modo avión, 426.
- Matriz E2E-01..14 y hardware real.

## 5. Riesgos

- Sin certificado de firma, el release queda interno/sin firmar; no es un PASS de release.
- El instalador elevado y el perfil del operador son el punto más frágil en equipos compartidos.
- `-Fast` no es el build de release: no usar el artefacto actual como final.
- La compilación se hizo, pero no se instaló en VM limpia; la aceptación de 07 sigue abierta hasta 08.

## 6. Checklist de cierre

- [ ] Leer 07, 07-B y 08; `git status` limpio (salvo `opencode.json`).
- [ ] T1–T7 completados con evidencia.
- [ ] ANEXO CXXI actualizado; commits locales.
- [ ] Reportar al mantenedor el artefacto, hash, firma y pendientes de 08.
