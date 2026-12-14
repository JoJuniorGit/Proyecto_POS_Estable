# Lote 15C — Firma criptográfica de actualizaciones y pinning TLS sin TOFU silencioso

Objective: close the 15C audit findings without touching pending 15A/15B work.
Branch: V0.15. Delivery: no automatic commits (explicit instruction). Runner: xUnit + node:test.
Gate: Release build 0/0, affected + full non-Docker .NET suite, Web gate if Web changes.

## Specs

S1. `UpdaterService` must verify an asymmetric signature before stopping the service or extracting: a detached manifest `<package>.zip.sig.json` with `{ version, fileName, sha256, issuedAtUtc, signatureBase64 }`, signed with `System.Security.Cryptography.ECDsa` P-256 (`nistP256` + SHA256), zero new NuGet/npm packages. The canonical signed payload is deterministic (newline-joined `v1`, version, fileName, SHA-256, issuedAtUtc in UTF-8), identical in the C# verifier and the PowerShell signer. Only the public key PEM (SPKI) is embedded in `UpdaterService`; the private key never enters the repo.
S2. Fail-closed: before extraction or service stop, verify (a) the real package SHA-256 equals the manifest value using `CryptographicOperations.FixedTimeEquals`, and (b) the ECDsa signature over the canonical payload with the embedded public key. Missing signature, corrupt signature, hash mismatch, or a placeholder/unconfigured public key must abort with a non-zero exit code and an explicit log. A `.sha256` sidecar without a signature is never enough; `--hash` remains an optional additional operator check only.
S3. `scripts/Sign-UpdatePackage.ps1` with two modes, using `.NET` `ECDsa` directly (no OpenSSL): `-GenerateKeyPair` generates a P-256 pair outside the repo (`private.pem` with custody warning for GitHub Secrets/offline, `public.pem` to embed), and `-PackagePath <zip> -PrivateKeyPath <pem> -Version <v>` writes `<zip>.sig.json`.
S4. `.gitignore` prevents committing `*.private.pem` and any `updater-signing-key*.pem`.
S5. `scripts/actualizar_servicio_y_sistema.bat` stops copying `publish\BackendAPI` directly; it invokes `UpdaterService.exe` with the package `.zip` + `.sig.json`, validates the exit code, and keeps the `UpdatePackageExtractor` protections (Zip Slip, symlinks, preserved config/certs, rollback). `docs/INSTALLATION-advanced.md` documents the ECDsa P-256 scheme, private-key custody/rotation, and the real UpdaterService flow.
S6. The backend exposes the active TLS certificate SHA-256 thumbprint as 64 uppercase hex characters without separators (`null` only when the server runs without TLS in development). It appears in the pairing info payload and in the QR payload (`certThumbprint`/`thumbprint`), and the pairing screens (WPF and Web) show it formatted in groups of two (`AB:CD:...`) so an operator can compare it on manual installations without QR.
S7. `CertificatePinning` Case A: when a QR/pairing payload carries `certThumbprint`, the presented certificate is compared with `CryptographicOperations.FixedTimeEquals` (normalized uppercase). The pin is persisted in DPAPI only on an exact match; a mismatch rejects immediately with a clear security error and persists nothing.
S8. Case B: first manual contact without a prior pin must NOT be silent TOFU. It invokes an explicit confirmation callback (`Func<CertificatePromptInfo, bool>`; the WPF adapter may wrap a `Task<bool>` UI dialog) showing host/port, formatted SHA-256, issuer and expiration, asking the operator to match it with the Caja Principal. Persist only on explicit approval; cancellation or no configured handler rejects and persists nothing.
S9. Case C: an existing DPAPI pin plus a different certificate is rejected strictly, reporting the expected vs received thumbprint and requiring an explicit admin reset/re-pair. The `errors == SslPolicyErrors.None` shortcut must not bypass an existing pin.
S10. Tests: updater signature (valid, 1-byte zip tamper, invalid/foreign signing key, missing `.sig.json`); pinning (expected match persists; expected mismatch rejects and does not persist; manual without confirmation rejects and does not persist; manual with explicit approval accepts and persists; existing pin + different cert rejects); pairing exposes a normalized `certThumbprint` when a TLS certificate is configured.
S11. Gate: `dotnet build CommandCenter.slnx -c Release -m:1` 0 warnings / 0 errors; affected .NET tests + full non-Docker suite green (known repo exclusions documented honestly); if `Web.Frontend` changed, `npm test`, `run lint` (0/0) and `run build`.
S12. Final report: files created/modified, brief key-generation instructions outside the repo, exact test counts, and ANEXO CXIII recorded in `docs/reporte.txt` with observed evidence. No commit.

## Tasks

- T1 — Frente 1 (S1-S5): ECDsa update verification, signing script, .gitignore, bat + docs. Delegated to Subagent 1. Status: pending.
- T2 — Frente 2 (S6-S9): TLS thumbprint exposure, pinning cases A/B/C, WPF/Web pairing UI. Delegated to Subagent 2. Status: pending.
- T3 — Frente 3 (S10-S12): mandatory test matrix, full gate, ANEXO CXIII. Delegated to Subagent 3. Status: pending.

## Log

L1 (2026-12-08, verbatim user request):

### REGLA INQUEBRANTABLE DE ORQUESTACIÓN (ORQUESTADOR PURO)
Actúas **exclusivamente como Orquestador y Coordinador**.
- **PROHIBIDO ejecutar tareas directamente:** NO edites código, NO corras builds ni tests por tu cuenta.
- **Delegación obligatoria:** Despacha subagentes de código en esfuerzo **`medium`** (usa `Hydrogen` si está registrado; en su defecto el subagente de implementación configurado).
- Ejecuta solo tras cerrar **15A y 15B** en verde. Cero dependencias NuGet/npm nuevas, no reviertas cambios previos del worktree y no hagas commit automático.

---

### OBJETIVO — LOTE 15C (AUTENTICACIÓN DE ACTUALIZACIONES Y PINNING TLS SIN TOFU SILENCIOSO)

#### Frente 1 — Firma Criptográfica de Paquetes en `UpdaterService` (Subagente 1, paralelo con Frente 2)
1. **Verificación de manifiesto firmado con `ECDsa` P-256 nativo (`UpdaterService/Program.cs:37-61` y módulo verificador dedicado en `UpdaterService`):**
   - Implementa verificación asimétrica **fail-closed** usando `System.Security.Cryptography.ECDsa` (`nistP256` + `SHA256`, cero NuGet):
     * El paquete de actualización se acompaña de un archivo de firma/manifiesto (ej. `<paquete>.zip.sig.json` con `{ version, fileName, sha256, issuedAtUtc, signatureBase64 }` firmado sobre un payload canónico determinístico).
     * Embebe **únicamente la clave pública PEM (SPKI)** en `UpdaterService` (nunca la clave privada en el repo).
     * Antes de extraer o detener servicios, `UpdaterService` debe:
       1. Verificar que el `sha256` real del `.zip` coincide exactamente con el del manifiesto (comparación de tiempo constante con `CryptographicOperations.FixedTimeEquals`).
       2. Verificar la firma `ECDsa` del manifiesto contra la clave pública embebida.
       3. Si falta la firma, está corrupta, el hash no coincide o la clave pública es placeholder sin configurar en modo producción, **abortar con código de salida distinto de 0** y log explícito (prohibido aceptar un `.sha256` sin firma como suficiente).
     * Mantén `--hash` solo como comprobación adicional opcional del operador, nunca como sustituto de la firma criptográfica.
2. **Herramienta/script de firma para releases (`scripts/Sign-UpdatePackage.ps1` o subcomando/script local):**
   - Crea un script PowerShell limpio (usando `.NET` `ECDsa` directamente, sin OpenSSL externo) con dos modos:
     * `-GenerateKeyPair`: genera un par `ECDsa` P-256 en una ruta fuera del repositorio (`private.pem` con aviso de custodia en GitHub Secrets/offline + `public.pem` para embeber en `UpdaterService`).
     * `-PackagePath <zip> -PrivateKeyPath <pem> -Version <v>`: calcula el SHA-256 del `.zip` y genera `<paquete>.zip.sig.json` firmado.
   - Asegura en `.gitignore` que ningún `*.private.pem` o `updater-signing-key*.pem` pueda commitearse por accidente.
3. **Eliminar copia insegura en `scripts/actualizar_servicio_y_sistema.bat:33-38` y actualizar documentación (`docs/INSTALLATION-advanced.md:81`):**
   - Reemplaza la copia directa sin verificación desde `publish\BackendAPI` en `actualizar_servicio_y_sistema.bat` para que invoque a `UpdaterService.exe` apuntando al paquete `.zip` + `.sig.json` (validando código de salida y manteniendo las protecciones de `UpdatePackageExtractor` de 14C).
   - Actualiza `docs/INSTALLATION-advanced.md` documentando el esquema de firma `ECDsa` P-256, la rotación/custodia de clave privada y el flujo real de `UpdaterService`.

#### Frente 2 — Pinning TLS Verificado por QR y Confirmación Explícita (Subagente 2, paralelo con Frente 1)
4. **Exponer el thumbprint TLS SHA-256 del servidor en Emparejamiento (`Backend.API/Controllers/PairingController.cs` y servicio/DTO de pairing):**
   - Crea un helper limpio que lea el certificado TLS activo del servidor (desde la configuración de Kestrel / `certs/`) y calcule su huella **SHA-256** en hexadecimal mayúsculas sin separadores (64 caracteres; `null` solo si el servidor corre sin TLS en desarrollo).
   - Incluye `certThumbprint` en:
     * El payload del QR/código de emparejamiento generado para nuevas terminales.
     * La respuesta de estado/información de emparejamiento para que el administrador vea la huella formateada (ej. en grupos de 4 o pares `AB:CD:...`) en la pantalla de Emparejamiento (WPF y Web) y pueda compararla visualmente en instalaciones manuales sin QR.
5. **Eliminar TOFU silencioso en WPF (`Desktop.Client.Core/Services/CertificatePinning.cs:104-138` y flujo de conexión/pairing en `Desktop.Client`):**
   - **Caso A — Emparejamiento con QR / `expectedThumbprint` conocido:**
     * Al emparejar mediante QR/token que contiene `certThumbprint`, compara el certificado presentado por el servidor contra `expectedThumbprint` usando `CryptographicOperations.FixedTimeEquals` (normalizado en mayúsculas).
     * Solo persiste el pin en DPAPI si coincide exactamente. Si difiere, **rechaza inmediatamente** la conexión con error de seguridad claro y **no guarda ningún pin**.
   - **Caso B — Conexión manual sin QR (primer contacto, sin pin previo en DPAPI):**
     * **Elimina la aceptación silenciosa (TOFU).** Invoca un callback/servicio de confirmación explícita (`Func<CertificatePromptInfo, Task<bool>>` / diálogo Enterprise en `Desktop.Client`) mostrando: host/puerto, huella SHA-256 legible del certificado recibido, emisor y fecha de expiración, pidiendo al operador verificar que coincide con la huella mostrada en la Caja Principal.
     * Solo si el usuario confirma explícitamente se guarda el pin en DPAPI; si cancela o no hay handler interactivo configurado, la conexión se rechaza sin persistir nada.
   - **Caso C — Pin existente en DPAPI y certificado distinto:**
     * Mantén rechazo estricto inmediato (posible MITM o renovación de certificado), informando qué huella se esperaba vs. cuál se recibió y exigiendo re-emparejamiento/reset explícito por un administrador.

#### Frente 3 — Pruebas y Compuerta Final (Subagente 3, tras cerrar Frentes 1 y 2)
- **Pruebas obligatorias en `CommandCenter.Tests`:**
  1. **Firma de actualizaciones (`Integration/UpdaterSecurityIntegrationTests.cs` o `Unit/UpdaterSignatureTests.cs`):**
     - Paquete `.zip` + `.sig.json` firmado con clave `ECDsa` P-256 válida → verificación exitosa.
     - Modificar 1 byte del `.zip` (misma firma) → rechazado.
     - Reemplazar `.zip` y `.sha256` con firma inválida o firmada por otra clave privada → rechazado.
     - Ausencia de archivo `.sig.json` → rechazado (fail-closed).
  2. **Pinning TLS (`Unit/CertificatePinningTests.cs`):**
     - Primer contacto con `expectedThumbprint` coincidente → acepta y guarda pin en almacenamiento aislado de prueba.
     - Primer contacto con `expectedThumbprint` distinto (simulando AP/servidor impostor) → rechaza y no persiste pin.
     - Primer contacto manual sin `expectedThumbprint` y sin confirmación (o confirmación rechazada) → **rechaza** (cero TOFU silencioso) y no persiste pin.
     - Primer contacto manual con confirmación explícita aprobada → acepta y persiste pin.
     - Segundo contacto con certificado diferente al pin guardado → rechaza estrictamente.
  3. **Pairing (`Unit/PairingControllerClaimTests.cs`):**
     - Verifica que la generación de pairing expone `certThumbprint` normalizado cuando existe certificado TLS configurado.
- **Compuerta de cierre obligatoria:**
  * `dotnet build CommandCenter.slnx -c Release -m:1` (`0 warnings / 0 errors`).
  * Suite `.NET` afectada + completa no-Docker en verde.
  * Si se tocó vista de QR en `Web.Frontend`: `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint` (`0 warnings / 0 errors`) y `npm --prefix Web.Frontend run build`.
  * Reporte final con archivos modificados/creados, instrucciones breves para generar el par de claves de release fuera del repo y conteo exacto de pruebas.

L2 (evidence): 15A/15B closed in green before starting 15C: Release build 0 warnings/0 errors, 15B affected .NET 234/234, Web 1079/1079, lint 0/0. The worktree also holds a concurrent session's pending checkout changes; they are out of scope and must not be touched.
L3 (environment): no `Hydrogen` agent is registered in this runtime; the configured implementation subagent is `gentle-ai-worker`. Parallel frentes must isolate build output with `--artifacts-path` under `%TEMP%`.
