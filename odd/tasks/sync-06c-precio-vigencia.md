# 06-C — Vigencia de la versión de precio en ventas offline (opción A estricta)

**Rama:** V0.20-mobile-remoto · **Entrega:** commit local, sin push/PR/merge · **Runner:** dotnet test (SQLite + PostgreSQL real si hay conexión)
**Objetivo:** el hub rechaza una venta offline cuyo `priceVersionSyncId` sea una versión futura respecto de `occurredAt` o no sea la última `ProductPriceVersion` con `EffectiveAtUtc <= occurredAt`, sin persistir venta ni tocar stock.

## Specs

- **S1.** Política A estricta: rechazar `version.EffectiveAtUtc > occurredAt`. Exigir que la versión declarada sea la última `ProductPriceVersion` del producto con `EffectiveAtUtc <= occurredAt`, orden `EffectiveAtUtc`/`CreatedAtUtc` (desempate determinista por `VersionNumber`).
- **S2.** Error de rechazo claro con producto, versión recibida y versión esperada/vigente (incluye fecha efectiva). El rechazo ocurre antes de la cuarentena por stock: no persiste venta ni descuenta stock.
- **S3.** Replay: una venta ya aplicada sigue devolviendo `duplicate` antes de esta validación y no revalida contra el catálogo actual.
- **S4.** Sin cambios de payload: Desktop y Mobile ya envían `priceVersionSyncId`; el campo se conserva. Sin UI nueva.
- **S5.** Tests: `OfflineSale_OldPriceVersion_IsRejected`, `OfflineSale_FuturePriceVersion_IsRejected`, `OfflineSale_StaleButLatestAtOccurredAt_IsAccepted`, regresión de versión vigente y replay tras cambio de precio.
- **S6.** Build Release 0/0, suite backend (PostgreSQL real si hay conexión; registrar fallos ambientales sin ocultarlos), ANEXO CXIX y commit `feat(8.223)` en `V0.20-mobile-remoto`. Sin push/PR/merge.

## Tasks

- **T1** (S1,S2) — Backend: `ValidatePriceAuthenticityAsync` rechaza versión futura y exige la última efectiva al `occurredAt`; consulta por producto con orden `EffectiveAtUtc`/`CreatedAtUtc`/`VersionNumber`. Route: inline. Status: done. Evidence: `SaleSyncHandler.cs:809-831` y `:856-866`; build 0/0.
- **T2** (S5) — Tests backend: versión vieja rechazada (reemplaza el histórico aceptado de 06-B), futura rechazada, snapshot viejo legítimo aceptado, frontera inclusiva y desempate por `CreatedAtUtc`. Route: inline. Status: done. Evidence: RED 2/3 con el handler 06-B; focus `OfflineSalesSyncTests` 23/23.
- **T3** (S6) — Build Release 0/0; suite completa 4809/4876 (67 fallos exclusivos del carril PostgreSQL sin conexión); ANEXO CXIX; handoff/plan; commit `feat(8.223)` en `V0.20-mobile-remoto`. Route: inline. Status: done. Sin push/PR/merge.

## Log

- **L1 (2026-12-09):** Pedido del mantenedor (verbatim):
  "Leé completos docs/handoffs/2026-12-03-sync-00-plan-maestro.md y docs/handoffs/2026-12-09-sync-06c-precio-vigencia.md (06-C). Implementá SOLO 06-C: acotar la vigencia de priceVersionSyncId en ventas offline (rechazar versión futura y exigir la última EffectiveAtUtc <= occurredAt, opción A estricta, salvo que el mantenedor indique B). No toques 07 ni UI salvo mensajes. Seguí AGENTS.md: build 0/0, tests, ANEXO y commit en V0.20-mobile-remoto. No push/PR/merge sin autorización. Reportá archivos, tests y riesgos."
- **L2:** El pedido confirma opción A estricta (no B). El test 06-B `OfflineSale_HistoricalPriceVersion_IsAccepted` deja de ser válido y se reescribe como rechazo de versión vieja; el caso legítimo pasa a ser "última efectiva al occurredAt" (cambio de precio posterior a la venta).
- **L3:** `OccurredAtUtc` ya viene acotado al reloj del hub (clamp en `SaleSyncPayload.TryRead`), así que una versión futura no puede colarse con un reloj de cliente adelantado.
- **L4:** Verificación independiente: blocker S2 (el error de versión futura no nombraba la versión vigente) → corregido incluyendo SyncId/número/fecha de la última efectiva; recheck acotado PASS. Probes del verificador (tie-break, multi-item, merged, frontera, replay retroactivo) OK.
- **L5:** Residual documentado (ANEXO CXIX D1): `occurredAt` retroactivo propuesto por el cliente permite reutilizar la versión que era última efectiva en esa fecha pasada; 06-C no fija cota inferior. Recomendado para 07/08.
