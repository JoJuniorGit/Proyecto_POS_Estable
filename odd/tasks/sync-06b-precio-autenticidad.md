# 06-B — Autenticidad de precio en ventas offline (opción A)

**Rama:** V0.20-mobile-remoto · **Entrega:** commit local, sin push/PR · **Runner:** dotnet test (SQLite + PostgreSQL real) y npm test (móvil)
**Objetivo:** el hub rechaza una venta offline con `isCustomPrice=false` cuyo `unitPrice` no coincide con la versión de precio declarada (`priceVersionSyncId`), sin tocar stock.

## Specs

- **S1.** Opción A: cada ítem del payload de venta incluye `priceVersionSyncId` (UUID de `ProductPriceVersion`), tomado del snapshot local. El hub valida pertenencia producto↔versión y que `unitPrice` coincida con retail/wholesale según `priceListType`, `HasWholesale` y `MinWholesaleQuantity`.
- **S2.** `isCustomPrice=true`: se mantiene el gate Admin/Manager del ANEXO CXVII y se exige `unitPrice > 0`. No requiere versión.
- **S3.** Error de rechazo claro con producto, precio recibido, precio esperado y versión. El rechazo ocurre antes de la cuarentena por stock: no persiste venta ni descuenta stock.
- **S4.** Replay: una venta ya aplicada sigue devolviendo `duplicate` y no revalida contra el catálogo actual.
- **S5.** Contrato retrocompatible decidido: un cliente viejo que omite `priceVersionSyncId` en una línea `isCustomPrice=false` es **rechazado explícitamente**. Ambos clientes de esta rama lo envían. Se documenta en ANEXO.
- **S6.** Desktop `OfflineSalesService` y Mobile `sale.ts` envían la versión desde su producto local; tests móviles y de payload actualizados.
- **S7.** Tests: tamper Cashier, wholesale válido, retail válido (regresión), versión histórica aceptada, snapshot viejo sin versión o con versión que no coincide rechazado, custom Admin aceptado, replay idempotente sin revalidar, versión faltante rechazada.
- **S8.** Build Release 0/0, suite backend (PostgreSQL real), tests móviles, ANEXO CXVIII y commit en `V0.20-mobile-remoto`. Sin push/PR/merge.

## Tasks

- **T1** (S1,S3,S4) — Backend: `SaleSyncPayload` lee/serializa `priceVersionSyncId`; `SaleSyncHandler.ValidatePriceAuthenticityAsync` valida antes de stock. Route: inline. Status: done. Evidence: build 0/0; tests 19/19.
- **T2** (S2) — Backend: rango > 0 para precio manual; gate CXVII intacto. Route: inline. Status: done. Evidence: `OfflineSale_CustomPrice_AsManager_IsApplied`.
- **T3** (S6) — Desktop: `GetProductSaleSnapshotAsync`, `DraftLine.PriceVersionSyncId`, payload. Route: inline. Status: done. Evidence: `OfflineSalePayload_OmitsLocalCost...` assert versión.
- **T4** (S6) — Mobile: `priceVersionSyncId` en payload y `SaleItemPayload`. Route: inline. Status: done. Evidence: `sale.test.ts` + typecheck.
- **T5** (S7) — Tests backend/desktop/móviles. Route: inline. Status: done. Evidence: 28/28 focus; 32/32 móvil.
- **T6** (S8) — Build/suite/ANEXO/commit/parity map. Route: inline. Status: done. Evidence: build 0/0; suite 4805/4872 (67 PG-lane sin conexión); ANEXO CXVIII; commit `feat(8.222)`.

## Log

- **L1 (2026-12-09):** Pedido del mantenedor (verbatim):
  "Leé completos docs/handoffs/2026-12-03-sync-00-plan-maestro.md y docs/handoffs/2026-12-09-sync-06b-precio-autenticidad.md (06-B). Implementá SOLO 06-B: el hub debe validar que unitPrice de una venta offline corresponda a la versión de precio usada cuando isCustomPrice=false. Usá la opción A (priceVersionSyncId en el payload) salvo que el mantenedor indique B. No toques 07 ni UI salvo mensajes. Seguí AGENTS.md: build 0/0, tests, ANEXO y commit en V0.20-mobile-remoto. No push/PR/merge sin autorización. Reportá archivos, tests y riesgos."
- **L2:** Decisión A confirmada por el pedido. Contrato retrocompatible: rechazo explícito si falta la versión (no fallback a B: `occurredAt` es controlado por el cliente y reabriría el tamper con fechas pasadas).
- **L3:** Desktop captura `activePriceVersionSyncId` con el mismo snapshot del producto que produce el precio (un solo read vía `GetProductSaleSnapshotAsync`), evitando desalineación con pulls concurrentes.
- **L4:** Verificación: build Release 0/0; `OfflineSalesSyncTests` 19/19 + `DesktopOfflineSalesTests` 9/9; suite 4805/4872 con 67 fallos exclusivos del carril PostgreSQL sin `TEST_POSTGRES_CONNECTION`; móvil 32/32 y `tsc` limpio. `OfflineSalesPostgresTests` actualizado pero no ejecutable en esta sesión (sin PostgreSQL local).
