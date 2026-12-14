# Ola 2 — Remediación de auditoría (#5, #6, #9, #10, #14)
Branch: V0.15 (Ola 1 sin commitear en el árbol). Sin paquetes nuevos, sin cambios en Web.Frontend, sin commit automático. Gate secuencial: build Release 0/0 + suite batched 0 regresiones.

## Specs
- S1 (#6): OCR con espera acotada al gate; saturado → 503 en español "Servicio OCR ocupado, intente nuevamente". Sin copia redundante del buffer al pasar el archivo.
- S2 (#10): `Math.Clamp(page, 1, 100_000)` junto a pageSize en StockKardexService, InventoryService.VariantQueries y DatabaseBackupService; `?page=2147483647` seguro sin 500.
- S3 (#14): caché BCV guarda `(rate, lookupDate)` con la MISMA fuente de fecha que el lookup; cambio de fecha = miss.
- S4 (#5): NO bulk SQL. Loop por cliente, lock (3,customerId), timezone de tienda y gracia por cliente intactos. Solo se angosta la query de candidatos: obligación abierta vencida (cota conservadora) O SuspendedByMora.
- S5 (#9): un único `ThrowMappedAsync` junto a `ApiErrorParser`; migran las 6 copias (Backup, CashDrawer, CustomerCredit, SalesReturn, SalesService, SalesService.Claims) preservando tipos de excepción exactos que esperan los ViewModels.

## Tasks
- T1 (#6,#10,#14) — Agente 2A, delegada paralela, superficies disjuntas. Estado: hecho (focalizados verdes: OCR 24/24, Busy 3/3, Paginación 4/4, BCV 8/8).
- T2 (#5,#9) — Agente 2B, delegada paralela, superficies disjuntas. Estado: hecho con cierre inline del padre: la sesión 2B se abortó dos veces en el runtime (sin escrituras en la reanudación); su código quedó ~90% y el padre migró el remanente `ThrowCreditErrorAsync` (6 sitios) a `ThrowMappedAsync` con factory consciente del cuerpo en ApiErrorParser. Evidencia padre: ThrowMapped 11/11, ClientHttpContract 96/96, CreditMoraSweepCandidate 4/4.
- T3 — Compuerta secuencial padre: hecho. Build Release 0/0 (80 s); NoDocker Release 5879 pruebas: lotes 1–3 PASS en corrida inicial, lote 4 falló 1 test preexistente (`CreditMoraTests...LeavesClosedObligationsAndDustUntouched`, expectativa de contador desactualizada por #5) — corregida por el padre y reanudado: lotes 4–10 PASS, 0 fallos. Verifier #5/#14: lanzado en paralelo con Ola 3.

## Log
- L1: Objetivo del usuario (2026-12-12): ejecutar Ola 2 con 2 subagentes en paralelo sin solape, sin paquetes, sin cambios Web, sin commit; compuerta build+test 0 errores.
- L2 (padre): `OcrExtractionRequestDto` vive en Core/DTOs/SupplierInvoiceDtos.cs — se agrega a la superficie de 2A (adjudicación: mismo repo, necesario para cero-copia; construcciones existentes con byte[] siguen compilando si pasa a ReadOnlyMemory<byte>).
- L3 (verifier independiente #5/#14): PASS sin bloqueantes. Probes durables agregados por el padre como tests: SuspendedByMora con solo futura (aisla brazo CreditStatus), vencida ayer 20:00 local (borde tz), y caché raw-decimal legacy en ExchangeRate. Focalizados verdes: CreditMoraSweepCandidateTests 6/6, ExchangeRateReferenceBoundaryTests 9/9. Scratch del verifier eliminado por el padre.
