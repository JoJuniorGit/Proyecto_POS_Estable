# Ola 3 — Remediación de auditoría (#8, #11, #12, #13)
Branch: V0.15 (Olas 1–2 sin commitear en el árbol; compuertas verdes). Sin paquetes nuevos, sin cambios en Web.Frontend, sin commit automático.

## Specs
- S1 (#8): un único `ToLikePattern` canónico en Core/Helpers (escapa `\`, `%`, `_`); las 4 copias privadas desaparecen sin alterar el comportamiento de búsqueda.
- S2 (#12): tasa manual solo en la tabla de historial: fuera la escritura duplicada a settings y su lectura fallback en SettingsController.
- S3 (#11): SettingsController (~746 líneas) se parte en 3 controladores por responsabilidad (rates/timezone; pricing/commission; monetary/company/day-count) preservando 100% rutas, verbos, atributos de autorización y contratos JSON.
- S4 (#13): NO borrar `.env` ni DotNetEnv. Guard en Program.cs: saltar `Env.Load` si `ConnectionStrings__DefaultConnection` o `TEST_POSTGRES_CONNECTION` ya están definidas en el proceso.

## Tasks
- T1 (#8) — Agente 3A, delegada paralela. Estado: hecho tras aprobación del padre (+3 archivos: Export, CreditService.Paid, SalesService.HoldOrders — la 5ª copia). Evidencia: LikePatternTests 7/7 + suites focalizadas de servicios tocadas verdes.
- T2 (#11,#12,#13) — Agente 3B, delegada paralela. Estado: hecho; su sesión se canceló tras aplicar los cambios (sin reporte GREEN) y el padre verificó: ProgramDotEnvGuardTests 4/4, SettingsExchangeRateSettingsTests 2/2, Phase6ArchitecturalHygieneTests 9/9, paridad de rutas 26=26 (grep HEAD vs nuevos).
- T3 — Compuerta secuencial padre: hecho. Build Release 0/0; suite NoDocker Release 5900 pruebas, 10/10 lotes PASS, 0 fallos (282 s). Sin commit.

## Log
- L1: Objetivo del usuario (2026-12-12): ejecutar Ola 3 con 2 subagentes en paralelo sin solape, sin paquetes, sin Web, sin commit; compuerta build+test 0 errores.
- L2 (padre): Ola 2 cerrada antes de lanzar (5879 pruebas, 0 fallos; 1 expectativa de test preexistente actualizada por #5). Verifier #5/#14 de Ola 2 corre en paralelo read-only.
- L3 (diagnóstico 3B, 2026-12-12): la sesión de 3B se canceló dos veces en el runtime. Sus ediciones quedaron aplicadas (tests escritos 23:37); lo que sobrevivió fue un shell huérfano con la suite batched completa (lanzado 23:49) generando testhosts que bloqueaban el build Release. El padre detuvo solo ese subárbol (sin tocar el `npm run dev` del usuario), verificó focalizados y cerró la compuerta limpia.
- L4 (decisiones): expansiones aprobadas por el padre — 3A: +3 archivos (2 requeridos para compilar + 5ª copia en HoldOrders, verificada idéntica); 3B: +8 archivos de tests (requeridos para compilar tras el split; Phase6 actualizado a la nueva semántica S2). `SettingsController.cs` borrado por el padre (quedaba vacío). Alias `CreateSettingsController` retenido en ControllerFactory para llamadores fuera de superficie.
