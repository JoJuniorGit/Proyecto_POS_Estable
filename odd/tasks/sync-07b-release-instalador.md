# Handoff 07-B — Release del instalador: bundle web, firma y fixes de instalador

**Rama:** V0.20-mobile-remoto · **Base:** 6171b474 · **Entrega:** commits locales en la rama, sin push/PR/merge · **Runner:** `dotnet build/test` + `tests/Test-InstallerIdempotency.ps1` + `scripts/build-release.ps1` + ISCC
**Risk:** item 5 (delivery/installer: build-release, setup.iss, restore de datos, firma)
**Objetivo:** cerrar 07 con un artefacto de release reproducible, los tres hallazgos del instalador corregidos, el bundle web commiteado y el terreno listo para el gate 08.

## Specs

- **S1.** `Backend.API/wwwroot` se commitea completo (index.html + assets nuevos, borrados los viejos) sin incluir `opencode.json`; `git status` queda limpio salvo ese archivo.
- **S2.** `scripts/build-release.ps1` sin `-Fast` compila el release (lzma2, analyzers activos) y, si existen `SIGNTOOL_PATH` + `CODE_SIGNING_PFX` (+ password), firma el instalador y se verifica con `Get-AuthenticodeSignature`; sin certificado no se inventa firma: se documenta el artefacto interno sin firmar y la excepción. SHA-256 final registrado. Nota: ReadyToRun no está configurado en ningún csproj/props (el comentario del script que lo asocia a "sin -Fast" no es efectivo); es deuda preexistente, no se cambió el perfil en 07-B.
- **S3.** Instalación silenciosa de cliente: parámetro documentado (`/ROLE=client` y `/HUBURL=...`) que evita instalar BackendAPI/PostgreSQL/servicio/firewall del hub; un instalador silencioso de cliente no instala backend ni servicio. El modo silencioso sin parámetro conserva Hub.
- **S4.** `client_settings.json` se escribe en el perfil del operador (usuario que inició el setup) mediante `ExecAsOriginalUser`, no en el perfil elevado; si no hay dirección de hub configurada no se bloquea una instalación silenciosa.
- **S5.** `scripts/restore-postgres.ps1` detiene el servicio dentro del bloque protegido; un fallo/timeout del stop no deja el hub abajo (el `finally` reintenta arrancarlo) y un restore fallido también lo reinicia.
- **S6.** `npm audit` de `Web.Frontend`: revisar el high (`ws` 7.x transitivo de `@microsoft/signalr`); actualizar si es seguro o aceptar/documentar con alcance, sin mezclar cambios funcionales.
- **S7.** Evidencia: `tests/Test-InstallerIdempotency.ps1 -SkipLive` verde (incluye checks nuevos de rol silencioso, perfil original y restore), build Release 0/0, suite con fallos ambientales registrados, ANEXO CXXI actualizado, `pasos completados.txt` y mapa de paridad, commits en `V0.20-mobile-remoto`.
- **S8.** No tocar app móvil/backend salvo fixes acotados; 08 no se abre hasta cerrar 07-B.

## Tasks

- **T1 (S1)** — Commitear `Backend.API/wwwroot` (sin `opencode.json`). Route: inline. Status: done. Evidence: commit `40a8643e` (67 archivos; referencias de index.html verificadas; `git status` limpio salvo opencode.json).
- **T2 (S3,S4)** — setup.iss: `/ROLE=client`+`/HUBURL`, rol silencioso, `ExecAsOriginalUser` sin `-UserConfigDir`, mensajes suprimibles. Route: inline. Status: done. Evidence: `installer/setup.iss`; ISCC compila; prueba silenciosa end-to-end (sin backend/servicio/firewall; config en perfil del operador).
- **T3 (S5)** — restore-postgres.ps1: stop del servicio dentro del try y reinicio condicional en finally. Route: inline. Status: done. Evidence: `scripts/restore-postgres.ps1`; prueba en vivo con servicio NSSM temporal (Running → restore fallido exit 1 → Running).
- **T4 (S7)** — tests del instalador: 2e rol silencioso/ExecAsOriginalUser, 2c-quater LOCALAPPDATA, 2d-bis AST del restore. Route: inline. Status: done. Evidence: `tests/Test-InstallerIdempotency.ps1 -SkipLive` exit 0.
- **T5 (S6)** — npm audit: `ws` 7.5.13 → 7.5.15 (patch dentro de ^7.5.10); audit 0; lint/build OK. Route: inline. Status: done. Evidence: commit `9ad7c468` (solo package-lock).
- **T6 (S2)** — build release sin `-Fast`, verificación Authenticode/hash, prueba silenciosa del instalador cliente. Route: inline. Status: done. Evidence: artifact 156.6 MB SHA-256 `667C712A...`; `NotSigned` (sin certificado, excepción documentada); instalación silenciosa cliente exit 0 y limpieza.
- **T7 (S7,S8)** — ANEXO CXXI-F, handoff 07-B, `pasos completados.txt`, mapa de paridad y commits. Route: inline. Status: done. Evidence: ANEXO CXXI-F; handoff actualizado; mapa con fila 07-B.

## Log

- **L1 (2026-12-09):** Pedido del mantenedor (verbatim):
  "Leé completos docs/handoffs/2026-12-09-sync-07b-release-instalador.md y el plan maestro.
  Cerrá 07-B: commitear Backend.API/wwwroot, build release (sin -Fast) con firma
  (SIGNTOOL_PATH/CODE_SIGNING_PFX), corregir rol silencioso cliente, client_settings
  en el perfil del operador y Stop-Service del restore; revisar npm audit high.
  No toques app móvil/backend salvo fixes acotados ni abras 08 hasta cerrar 07-B.
  Seguí AGENTS.md: build/tests, ANEXO y commits en V0.20-mobile-remoto."
- **L2 (2026-12-09):** Estado verificado. `git status` solo tenía `Backend.API/wwwroot` regenerado y `opencode.json` ajeno. Inno Setup 7.1.1 presente. Sin `SIGNTOOL_PATH`, `CODE_SIGNING_PFX`, password, certificado de firma (CurrentUser/LocalMachine) ni signtool del Windows SDK: no se puede firmar sin inventar. `npm audit`: 1 high `ws@7.5.13` transitivo de `@microsoft/signalr@10.0.11`; existe 7.5.15 (patch) y el paquete `ws` no viaja en el bundle browser. Sin PostgreSQL local. Shell elevada; sin instalación POS real (solo restos), prueba silenciosa factible con limpieza.
- **L3:** T1: wwwroot commiteado (`40a8643e`) solo con `Backend.API/wwwroot`; 3 referencias de index.html, 0 faltantes; sin basura. Rebuild Vite posterior sin diff (determinista).
- **L4:** T5: `ws` 7.5.13→7.5.15 (fix GHSA-37g9-w4hg-h9qr dentro del rango ^7.5.10); `npm audit` 0; lint 0; build OK. Baseline web 875/877: 2 fallos preexistentes y ajenos (`HistoryPage` comentarios React en la etiqueta; `RegisterClosePage` esperando `closeShift` de 2 args). Commit `9ad7c468`.
- **L5:** T2/T3: setup.iss con `InitializeSetup` que parsea `{param:ROLE|hub}`/`{param:HUBURL|}`, rol preseleccionado y sin aborto en silencio sin hub; `ConfigureClientWithPowerShell` con `ExecAsOriginalUser`, sin `-UserConfigDir`, mensajes `SuppressibleMsgBox`. Restore: stop dentro del try y finally que reinicia solo si no está Running.
- **L6:** T4: tests nuevos 2e (rol silencioso/ExecAsOriginalUser), 2c-quater (config sigue al LOCALAPPDATA del proceso) y 2d-bis (AST: Stop-Service dentro del try, Start-Service en finally). `-SkipLive` exit 0.
- **L7:** T6: release sin `-Fast` exit 0; ISCC 15.062 s; artifact 164.162.332 bytes (156.6 MB) SHA-256 `667C712A56AE910040B12D334FAF74DB32FF4C629D459725DFCB1728205C9997`; `NotSigned` (excepción documentada). Prueba silenciosa `/ROLE=client /HUBURL=...`: exit 0, sin BackendAPI/servicio/firewall, DesktopClient presente, `client_settings.json` en `%LOCALAPPDATA%` del operador, uninstaller exit 0 y limpieza total. Restore fallido en vivo: servicio Running → exit 1 → Running. Sin PostgreSQL real.
- **L8:** T7: `dotnet build` 0/0 (SDK 10.0.404, requiere anteponer `~/.dotnet` al PATH); `dotnet test` 4816/4883 con 67 fallos exclusivos del carril PostgreSQL sin conexión (baseline). ANEXO CXXI-F, handoff, pasos completados y mapa actualizados. Pendientes reales para 08: certificado/firma, VM limpia multiusuario/upgrade, restore con PostgreSQL/RTO, APK y hardware.
- **L9:** Verificación independiente (gentle-ai-verify, baseline `6171b474`): sin blockers candidate-caused. S1/S3/S4/S5/S6/S7/S8 PASS (S4/S6/S7 con evidencia parcial del verificador); S2 PARTIAL por R2R no aplicado (preexistente, documentado). Observaciones corregidas en este cierre: (a) docs de despliegue silencioso ahora incluyen `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`, porque `SuppressibleMsgBox` depende de `/SUPPRESSMSGBOXES` y un fallo podía colgar un despliegue desatendido; (b) se agregó el probe durable 2d-ter (stop fallido → Start-Service en finally) además del 2d-bis; (c) se corrigió la precisión del ANEXO F1/F2 y la nota R2R. El scratch del verificador en %TEMP% se eliminó. Sin re-verificación de blockers (no hubo).
