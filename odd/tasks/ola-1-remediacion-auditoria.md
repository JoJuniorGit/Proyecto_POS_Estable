# Ola 1 — Remediación de auditoría (#1, #2, #3, #4, #15)
Branch: V0.15. Sin paquetes nuevos, sin commit automático. Gate: build Release 0/0 + tests batched (wrappers) 0 regresiones. #7 retirado (verificado: version-check pre-login en WPF, fail-open).

## Specs
- S1 (#1): Profitability Custom > 366 días rechazado con error claro en español (400).
- S2 (#2): `bool? ReceiptSaved` con JsonIgnore WhenWritingNull en `CloseShiftResult` (no en DTO GET); escritura total fallida → LogError + `ReceiptSaved=false` en respuesta viva, cierre no se revierte; replay idempotente puede omitirlo (null = desconocido). WPF: condicionar mensaje de éxito y advertir si false. Sin cambios Web.
- S3 (#3): clave JWT resuelta una sola vez (singleton/proceso) compartida por JwtBearer, TokenService y AuthorizationTokenService; sin clave en Development → aleatoria criptográfica por arranque, nunca hardcodeada; checks de Production intactos (tests 268/647) y fallback Development intacto (test 666-677).
- S4 (#4): dummy PBKDF2 verify también antes de retornos por cuenta bloqueada/inactiva/sin contraseña en login.
- S5 (#15): HubConnectionTracker con un único lock para add/remove/prune; conexión nueva durante salida de la última no queda huérfana del drenado.

## Tasks
- T1 (#1,#2,#4) — Agente 1A, ruta delegada paralela (trigger: paralelismo, superficies disjuntas). Estado: hecho. Evidencia: ProfitabilityTimeWindowTests 13/13, DailyClosureReceiptsTests 5/5, DailyClosureViewModelTests 12/12, AuthServiceLoginPersistenceTests 5/5 (Run-FocusedTests).
- T2 (#3,#15) — Agente 1B, ruta delegada paralela (trigger: paralelismo, superficies disjuntas). Estado: hecho. Evidencia: JwtSigningKeyResolverTests 5/5, HubConnectionTrackerTests 3/3, regresiones TokenService/AuthorizationTokenTests verdes (Run-FocusedTests).
- T3 — Compuerta secuencial padre: hecho. Build Release 0 errores/0 advertencias (86 s); Run-DotNetTestsBatched Release NoDocker: 5856 descubiertas, 10/10 lotes PASS, 0 fallos (260 s); verifier independiente #3/#15: PASS sin bloqueantes (2 advisories de cobertura). Sin commit (instrucción del usuario); `opencode.json` modificado por el runtime (modelos), no por agentes.

## Log
- L1: Objetivo del usuario (2026-12-12): ejecutar Ola 1 con 2 subagentes en paralelo sin solapamiento, #7 retirado, sin paquetes nuevos ni commit; compuerta secuencial build+test 0 errores.
- L2 (verificaciones previas del orquestador): #7 retirado — WPF consume version-check pre-login y falla abierto; #2 sin superficie Web (Web no hace cierre diario); #3 tests usan claves explícitas o login real, seguro si la clave se resuelve una vez por proceso.
- L3 (2026-12-12, cierre Ola 1): T1 y T2 completados por workers en paralelo con superficies disjuntas verificadas por el padre (`git status`: solo archivos declarados + `opencode.json` del runtime + este doc). 1A se abortó en el primer turno y se reanudó en la misma sesión hasta cerrar S1/S2/S4. Compuerta: build Release 0/0; suite NoDocker Release 5856 pruebas, 0 fallos. Verifier independiente sobre el diff 1B: PASS, sin bloqueantes; advisories menores de cobertura (precedencia de clave configurada y throw por clave corta en Production descansan en inspección, no en test dedicado).
- L4 (decisiones): clave dev aleatoria por proceso vía resolver único compartido (JwtBearer/TokenService/AuthorizationTokenService), checks de Production intactos; `ReceiptSaved` en respuesta viva (replay idempotente lo omite = null/desconocido); WPF avisa con ShowWarning cuando false. Sin commit: cambios quedan en el árbol de trabajo de `V0.15` a la espera de revisión del usuario.
