# Feature: Desktop — ventas offline y outbox real (Handoff 04-B)

Branch: V0.20-mobile-remoto · Base: a08b5b3a · Delivery: ask-on-risk · Runner: dotnet test (SDK 10.0.404 user-local)

## Specs

S1. Venta offline completa en la PC secundaria: carrito local con precios del snapshot (Retail/Wholesale), pagos duales/mixto y vuelto, calculados con el mismo motor de redondeo/tasa del cliente (`PricingCalculator`, `EffectivePriceVesHelper`). Al confirmar, la venta se persiste en SQLite en una transacción atómica (venta + ítems + pagos + movimientos + outbox) y el cajero recibe respuesta sin esperar al hub.
S2. `OccurredAt` local y `BusinessDay` provisional con el último día de negocio conocido (meta `last_business_day`; sin dato, fecha de Venezuela del `OccurredAt`). El hub corrige al aplicar y el dispositivo actualiza su historial (resultado del push y evento `SaleBusinessDayCorrected` del pull).
S3. Facturación off: sin impresión y sin número visible antes de sincronizar. El número interno (`InvoiceNumber`) lo asigna el hub al aplicar; la venta pendiente se muestra como "Comprobante pendiente".
S4. Push real del outbox en `SyncEngine`: lotes de hasta 500, `ClientChangeId`/`SyncId`, respuestas `applied`/`duplicate` confirman, `conflict` deja la venta en cuarentena local visible con razón y acción de reintento, `rejected` no borra la venta y queda visible para revisión.
S5. Reintentos idempotentes: reintentar el push no crea una segunda venta local ni una segunda venta en el hub (replay por `SyncId`/hash en el hub; el outbox confirmado se purga con la retención de 04-A).
S6. Historial local: ventas propias `pendiente`, `cuarentena` y `confirmada` con su día de negocio; no se duplican durante reintentos. El detalle local se puede abrir offline.
S7. Cuarentena visible y reintentable: comando de reintento que vuelve a encolar el mismo outbox (mismo payload) sin crear otra venta; un `applied` posterior la confirma.
S8. Stock: el dispositivo descuenta stock local de la UI al confirmar y encola un movimiento por producto (razón `Venta sync`, cantidad negativa). El hub aplica movimientos una sola vez; `Inventory.AllowNegativeStock` se respeta en el hub (on = aplica, off = cuarentena).
S9. Modo online intacto: el checkout existente y sus endpoints no cambian de comportamiento; el fallback offline solo se activa ante fallas de transporte y con snapshot local completo. Los métodos de pago se cachean localmente para operar sin hub.
S10. UI no bloqueante: el trabajo de SQLite/HTTP corre en async fuera del hilo de UI; el chip de sync muestra pendientes y el POS informa "venta registrada offline, pendiente de sincronizar" sin número de factura.

## Assumptions

- A1. La asignación de cliente, crédito, apartados y adelantos de efectivo quedan fuera de 04-B (D12/handoff 03); la venta offline usa el cliente por defecto del hub (`customerSyncId` nulo).
- A2. Las listas de precio mayorista se resuelven localmente con `HasWholesale` + `MinWholesaleQuantity` del snapshot (misma regla del backend).
- A3. El último día de negocio conocido se actualiza con cada resultado/corrección del hub; si hubo cierres no vistos, el hub corrige (modelo handoff 0).
- A4. El carrito en curso vive en memoria; solo la venta confirmada se persiste (el handoff pide persistencia de la venta, no del borrador).

## Tasks

T1. Store SQLite: tablas de venta/ítems/pagos/movimientos, caché de métodos de pago, persistencia atómica, historial/detalle local, estado de sync, corrección de día, reintento y meta `last_business_day`. — status: done — S1/S2/S6/S7/S8/S9 — commit 8dde6764
T2. Servicio de venta offline: draft local, add/update/remove/price-list, preview local dual, payload canónico y confirmación atómica + outbox. — status: done — S1/S2/S3/S8 — commit 8dde6764
T3. Integración en `SalesService`: ruteo de IDs locales, fallback de transporte en start/preview/complete e historial híbrido con locales. — status: done — S1/S6/S9 — commit 8dde6764
T4. Sync: push del outbox en `SyncEngine` (applied/duplicate/conflict/rejected), corrección `SaleBusinessDayCorrected` en el pull y estado del coordinador. — status: done — S2/S4/S5/S7 — commit 8dde6764
T5. Caché offline de métodos de pago (`PaymentService` + store). — status: done — S1/S9 — commit 8dde6764
T6. UI: mensaje offline en POS, guardas de recuperación/crédito, estado y reintento en historial. — status: done — S3/S6/S7/S10 — commit 95d9c03a
T7. Tests, build Release 0/0, suite, ANEXO, commit. — status: done — S1-S10 — commit 9c38be23 + docs

T8. Fix costo canónico: el payload offline no envía el costo local y el hub usa `product.CostPriceUSD`. — status: done — S1/S2 — commit 663a0477

## Evidence

- Build Release 0/0 (SDK 10.0.404), full suite 4857/4857 with PostgreSQL 16.4 on port 5433 (2m43s).
- New tests 8/8 (DesktopOfflineSalesTests) + quarantine chip test (DesktopOfflinePresentationTests).
- ANEXO CXIII in docs/reporte.txt.
- Fix costo canónico (ANEXO CXIV): payload sin costo local; DesktopOfflineSalesTests 9/9, suite 4858/4858, commit 663a0477.

## Log

L1. Pedido del usuario (2026-12-09): "Leé completos docs/handoffs/2026-12-03-sync-00-plan-maestro.md y docs/handoffs/2026-12-09-sync-04b-desktop-ventas-offline.md (04-B). Implementá SOLO 04-B: venta offline del Desktop con store SQLite, outbox real, idempotencia, cuarentena y día de negocio provisional. 04-A ya está cerrado; no toques 04-C ni la app móvil. Seguí AGENTS.md: build Release 0/0, tests, ANEXO en docs/reporte.txt y commit en V0.20-mobile-remoto. No push/PR/merge sin autorización. Reportá archivos, tests, evidencia y riesgos."
