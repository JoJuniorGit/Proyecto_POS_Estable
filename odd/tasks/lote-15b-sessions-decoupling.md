# Lote 15B — Sesiones por dispositivo, desacoplamiento WPF y limpieza

Objective: close the residual findings of batch 15B without touching the pending 15A work.
Branch: V0.15. Delivery: no automatic commits (explicit user instruction). Runner: xUnit + node:test.
Gate: `dotnet build CommandCenter.slnx -c Release -m:1` (0/0), affected .NET tests, `npm --prefix Web.Frontend test`, `lint`, `build`.

## Specs

S1. `POST /api/auth/logout` must close ONLY the caller's session: clear the `pos_jwt` cookie and release the caller's claims. It must NOT rotate `SecurityStamp` and must NOT emit a global `ForceDisconnect` to other terminals of the same user. If a per-token revocation store existed, only the caller's `jti` could be revoked; none exists, so no stamp rotation.
S2. `SecurityStamp` rotation + global `ForceDisconnect` stay intact on password change, user deactivation/deletion, and admin revocation.
S3. `AuthContext.jsx` mount-time residual cookie cleanup must not destroy another terminal's session. After S1 the bootstrap logout is non-destructive; keep the shared-tab restore path working.
S4. `VersionCheckMiddleware` returns `400` with a `ProblemDetails` body when `X-Client-Version` is missing on a non-exempt `/api/` route. Exempt: `/health`, `/api/health` (WPF subnet scan), `/api/system/version-check`, `/api/pairing/claim`, `/hubs/`, `/swagger`, `/openapi`, non-`/api/` paths, `OPTIONS`, static files, and the embedded Web client (`X-Client-Platform: Web` or `Sec-Fetch-Site: same-origin`). No false 400 for the embedded Web client: `api.js` already sends `X-Client-Version` and Desktop sends it via `UserSessionHeaderHandler`.
S5. One C# helper in `Core` for private/LAN addresses including `169.254.0.0/16`, consumed by CORS (`ServiceCollectionExtensions.IsOriginAllowed`) and `PairingController.IsPrivateOrLocalAddress`. Loopback remains accepted.
S6. One JS helper in `Web.Frontend` for the same host policy, consumed by `api.js` (`isAllowedApiHost`), including `169.254.x.x`.
S7. `HealthController` unifies `GetDiskFreeMb`/`GetDiskTotalMb` into one private method returning `(long? FreeMb, long? TotalMb)`; the public `HealthDetailsDto` contract (`double DiskFreeMb/DiskTotalMb`) stays unchanged (null → 0).
S8. `Desktop.Client.Core` and `Desktop.Client` compile with no `<ProjectReference>` to `Sales.Module`; `CreditClientDtos.cs` has no `using Sales.Module.Entities;`; `AuthorizationWaitViewModel` has no `using Sales.Module.DTOs;`. Shared message constants used by the WPF wait dialog move to `Core`.
S9. `VersionCheckService` parses a `426` body for `minimumClientVersion` and `updateServerUrl` and reports `IsCompatible = false`; a contract test pins it.
S10. `architecture-core.md` reflects the real tree/counts: no `Logistics.Module`, correct `architecture-*.md` references, real controller/project/suite counts.
S11. Tests: logout on device A does not invalidate device B's JWT or disconnect its SignalR; password change and deactivation do rotate `SecurityStamp` and disconnect all; `400` without header on a non-exempt route; private-IP helper accepts `169.254.x.x` in both CORS and Pairing; mandatory-update contract.
S12. Gate: `dotnet build CommandCenter.slnx -c Release -m:1` 0 warnings / 0 errors; affected .NET tests green; `npm --prefix Web.Frontend test`, `run lint` (0/0) and `run build` green. Register the observed evidence in a new `ANEXO CXI` in `docs/reporte.txt` (repo contract; no commit).

## Tasks

- T1 — Frente 1 (S1-S7): logout scoped to caller, middleware 400 ProblemDetails, single C#/JS private-network helper, single disk helper. Delegated to Subagent 1. Status: pending.
- T2 — Frente 2 (S8-S10): remove `Sales.Module` from WPF, move shared messages to `Core`, parse 426, fix `architecture-core.md`. Delegated to Subagent 2. Status: pending.
- T3 — Frente 3 (S11-S12): cross-cutting tests + full gate + ANEXO. Delegated to Subagent 3. Status: pending.

## Log

L1 (2026-12-07, verbatim user request):

### REGLA INQUEBRANTABLE DE ORQUESTACIÓN (ORQUESTADOR PURO)
Actúas **exclusivamente como Orquestador y Coordinador**.
- **PROHIBIDO ejecutar tareas directamente:** delega todo en subagentes de código en esfuerzo **`medium`**.
- Ejecuta solo tras cerrar **15A** en verde. No reviertas cambios previos y no hagas commit automático.

---

### OBJETIVO — LOTE 15B (SESIONES, DESACOPLAMIENTO WPF Y LIMPIEZA)

#### Frente 1 — Logout por Dispositivo + Seguridad de Headers/IPs (Subagente 1)
1. **Logout solo del dispositivo actual (`Backend.API/Controllers/AuthController.cs:104-114`, `SecurityStampValidator.cs:128-147`, `Web.Frontend/src/context/AuthContext.jsx:110-137`):**
   - `POST /api/auth/logout` debe cerrar únicamente la sesión del llamador (limpiar cookie `pos_jwt` y cerrar solo la conexión SignalR de ese cliente / revocar solo su `jti` si existe almacén de revocación por token), **sin rotar `SecurityStamp` ni emitir `ForceDisconnect` global** a otras terminales del mismo usuario.
   - Mantén intacta la rotación de `SecurityStamp` + `ForceDisconnect` global en **cambio de contraseña, desactivación/borrado y revocación por Admin**.
   - En `AuthContext.jsx`, evita disparar un logout destructivo en el servidor al montar la app solo para limpiar una cookie residual (o haz que ese endpoint limpie exclusivamente la cookie HTTP del navegador actual sin afectar otras sesiones).
2. **Header `X-Client-Version` ausente (`Backend.API/Middleware/VersionCheckMiddleware.cs:50-61`):**
   - Devuelve `400 ProblemDetails` cuando falte `X-Client-Version` en rutas `/api/` no exentas, verificando que todas las peticiones del cliente Web embebido (y rutas exentas como `/health`, `/api/system/version-check`, `/api/pairing/claim`, estáticos) sigan funcionando sin falsos 400.
3. **Helper único de IP privada (C# y JS) + Helper de disco (`ServiceCollectionExtensions.cs:408-429`, `PairingController.cs:156-169`, `Web.Frontend/src/services/api.js:18-36`, `HealthController.cs:186-212`):**
   - Crea un único helper C# en `Core` para rangos privados/LAN (incluyendo `169.254/16` de forma coherente) consumido por CORS y `PairingController`, y un único helper JS en `Web.Frontend`.
   - Unifica `GetDiskFreeMb` y `GetDiskTotalMb` en `HealthController.cs` en un solo método privado que devuelva `(long? FreeMb, long? TotalMb)`.

#### Frente 2 — Desacoplar `Sales.Module` de WPF y Limpieza de Versión/Docs (Subagente 2)
4. **Eliminar referencia a `Sales.Module` desde WPF (`Desktop.Client.Core.csproj:12-15`, `Desktop.Client.csproj:5-7`, `CreditClientDtos.cs:5`, `AuthorizationWaitViewModel`):**
   - Mueve el enum/DTO compartido que usa `AuthorizationWaitViewModel` a `Core` (o define el DTO cliente en `Desktop.Client.Core`), elimina `using Sales.Module.Entities;` en `CreditClientDtos.cs` y remueve los `<ProjectReference>` a `Sales.Module` de ambos `.csproj` WPF.
5. **Dead code `426` en `VersionCheckService.cs:39-44`:**
   - Parsea correctamente `minimumClientVersion` y `updateServerUrl` del cuerpo si llega `426` (o elimina la rama muerta si el contrato siempre es `200`, dejándolo alineado con un test de contrato).
6. **Documentación viva (`architecture-core.md:149-165`):**
   - Actualiza la estructura del árbol y conteos reales (elimina `Logistics.Module`, corrige referencia a `architecture-*.md` y conteo real de controladores/proyectos/suites).

#### Frente 3 — Pruebas y Compuerta Final (Subagente 3)
- Agrega/actualiza pruebas:
  1. Logout en dispositivo A no invalida el JWT ni desconecta SignalR del dispositivo B; cambio de contraseña y desactivación sí rotan `SecurityStamp` y desconectan todo.
  2. `VersionCheckMiddleware` rechaza con `400` una llamada `/api/` no exenta sin `X-Client-Version`.
  3. Helper único de IP privada acepta `169.254.x.x` en CORS y Pairing por igual.
  4. `VersionCheckService` contract test para actualización obligatoria.
- Verifica que `Desktop.Client` y `Desktop.Client.Core` compilan sin referencias a `Sales.Module` ni ensamblados de servidor innecesarios.
- **Compuerta:** `dotnet build CommandCenter.slnx -c Release -m:1` (`0 warnings / 0 errors`), pruebas `.NET` afectadas, `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint` (`0 warnings / 0 errors`) y `npm --prefix Web.Frontend run build`.

L2 (evidence): baseline `dotnet build CommandCenter.slnx -c Release -m:1` before 15B → 0 warnings, 0 errors (15A green). Working tree keeps all pending 15A changes untouched; no commits.
