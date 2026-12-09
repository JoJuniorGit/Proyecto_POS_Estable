# 06-D — Cota inferior de occurredAt en ventas offline (opción A)

**Rama:** V0.20-mobile-remoto · **Base:** 6a70186b · **Entrega:** commit local, sin push/PR/merge · **Runner:** dotnet test (SQLite + PostgreSQL real si hay conexión)
**Objetivo:** el hub rechaza una venta offline cuyo `occurredAt` sea anterior al inicio del día de negocio abierto (corte del último `DailyClosure`), con tolerancia chica de skew, antes de validar precio y antes de cuarentena/stock; replay idéntico sigue siendo `duplicate`.

## Specs

- **S1.** Política A: resolver el último `DailyClosure` del hub (mismo criterio que la asignación de día: `Id` descendente) y rechazar una venta con `occurredAt` anterior a `ClosureDate - tolerancia`. Sin cierres (instalación nueva) no hay cota inferior de confianza. El rechazo ocurre después del replay y antes de precio, cuarentena y stock: no persiste venta, items, pagos, movimientos ni journal, y no descuenta stock.
- **S2.** Tolerancia de skew fija y documentada de 5 minutos, alineada con la validación existente de corte de cierre (±5 min). No se agrega setting nuevo: la política es de servidor y el handoff permite constante documentada ("configurable si aplica").
- **S3.** Error de rechazo claro: `occurredAt` recibido, corte del último cierre, día de negocio cerrado, tolerancia y acción ("revise la fecha de la venta"). Sin cambios de payload ni UI.
- **S4.** Replay: una venta ya aplicada devuelve `duplicate` antes de esta validación (también si un cierre posterior la vuelve "retrodatada"); un mismo SyncId con payload distinto sigue rechazado. La cuarentena reversible no revalida 06-D: la fecha ya fue aceptada al primer push.
- **S5.** Tests: `OfflineSale_BackdatedOccurredAt_IsRejected`, `OfflineSale_OccurredAtBeforeFirstClosure_IsAllowed`, `OfflineSale_OccurredAtAtOpenDayBoundary_IsAccepted` (frontera + skew), `OfflineSale_OccurredAtInClosedDay_IsRejectedOrQuarantined`, `OfflineSale_Replay_AfterBackdate_StillDuplicate` y regresión de venta legítima del día abierto. Los tests existentes de día de negocio/corte que aceptaban ventas previas al corte se ajustan a la política nueva.
- **S6.** Build Release 0/0, suite backend (PostgreSQL real si hay conexión; registrar fallos ambientales sin ocultarlos), ANEXO CXX y commit `feat(8.224)` en `V0.20-mobile-remoto`. Sin push/PR/merge.

## Tasks

- **T1** (S1,S2,S3) — Backend: `ValidateOccurredAtLowerBoundAsync` + lectura compartida del último cierre; rechazo en `ApplyAsync` tras el replay. Route: inline. Status: done. Evidence: `SaleSyncHandler.cs:113-117`, `:991-1030`; build 0/0.
- **T2** (S4,S5) — Tests: 6 nuevos + ajuste de los 3 existentes de día de negocio/corte/historial. Route: inline. Status: done. Evidence: RED observado 3/28 con el handler previo; focus `OfflineSalesSyncTests` 29/29.
- **T3** (S6) — Build Release 0/0; suite; ANEXO CXX; handoff/plan; commit `feat(8.224)`. Route: inline (verificación independiente al cierre). Status: done.

## Log

- **L1 (2026-12-09):** Pedido del mantenedor (verbatim):
  "Leé completos docs/handoffs/2026-12-03-sync-00-plan-maestro.md y
  docs/handoffs/2026-12-09-sync-06d-occurredat-cota-inferior.md (06-D).
  Implementá SOLO 06-D: cota inferior de occurredAt contra el último cierre/día
  abierto (opción A recomendada); rechazar ventas retrodatadas a días cerrados
  antes de precio/stock. No toques payload/UI ni 07.
  Seguí AGENTS.md: build 0/0, tests, ANEXO y commit en V0.20-mobile-remoto.
  No push/PR/merge sin autorización. Reportá archivos, tests y riesgos."
- **L2:** El pedido confirma la opción A recomendada por el handoff. La cota es el corte del último cierre (`ClosureDate`), que es el inicio del día de negocio abierto según el modelo del handoff 0 (ventas `Date >= C` → día siguiente). Skew fijo de 5 min (misma tolerancia del corte de cierre).
- **L3:** Efecto en tests existentes: `BusinessDay_AssignedLocally_ReconciledByHub`, `ClosureCutoff_SaleBeforeAfterCutoff_LandsInCorrectDay` y `History_FiltersByBusinessDay_NotByRawDate` usaban ventas previas al corte aceptadas; se ajustan (dentro del skew o posteriores al corte) sin perder su propósito de día de negocio.
- **L4:** RED observado con el handler 06-C: `OfflineSale_BackdatedOccurredAt_IsRejected`, `OfflineSale_OccurredAtInClosedDay_IsRejectedOrQuarantined` y `OfflineSale_OccurredAtAtOpenDayBoundary_IsAccepted` fallan (3/28); el resto verde. GREEN posterior: 29/29.
- **L5:** Verificación independiente (gentle-ai-verify): S1-S5 PASS, sin blockers; S6 pendiente de cierre. Probes propios del verificador: precedencia fecha>precio>stock, aritmética de frontera al tick, replay tras cierre, sin efectos en rechazo, múltiples cierres y propósito de los 3 tests ajustados. Se incorporaron sus dos probes durables: `OfflineSale_BackdatedTamperedPriceAndNoStock_RejectsForDate` y la frontera al segundo (06:54:59) dentro del test de límites.
- **L6:** Suite completa `CommandCenter.Tests` 4815/4882; los 67 fallos son exclusivamente del carril PostgreSQL real sin `TEST_POSTGRES_CONNECTION` (puertos 5432/5433 cerrados), misma línea base de CXVIII/CXIX. Riesgo residual por diseño: una venta offline legítima anterior al último corte (fuera del skew) se rechaza; no hay flujo de ajuste (fuera de alcance del handoff).
