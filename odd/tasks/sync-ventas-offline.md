# Feature: Ventas offline, historial y numeración (Handoff 03)

Branch: `V0.20-mobile-remoto` · Base: `f14f9ff6` · Delivery: `ask-on-risk` · Runner: `dotnet test` (SDK 10.0.404 user-local)

Implementa el handoff `docs/handoffs/2026-12-03-sync-03-ventas-historial.md` sobre el núcleo de sync (01) y el catálogo/precios (02).

## Specs

- **S1 — Venta append-only por SyncId.** El push de `EntityType=Sale` (operación `Append`) exige `entitySyncId` = SyncId de la venta y un payload con ítems, pagos, snapshots de precio/tasa, `occurredAt` y `businessDay`. La venta se inserta completa (Sale + SaleItems + SalePayments) y nunca se edita ni se borra; no se confía en IDs locales (productos y medios de pago se resuelven por identidad/clave del hub).
- **S2 — Replay idempotente.** Mismo SyncId + mismo payload canónico (SHA-256 persistido en `Sale.SyncPayloadHash`) devuelve el resultado almacenado (`duplicate`, secuencia del journal) sin duplicar venta, ítems, pagos ni stock. Mismo SyncId + payload distinto responde `rejected` (mismatch) y no toca nada nuevo.
- **S3 — Validación Zero-Trust del payload.** El hub valida aritmética interna: `subtotal = Σ(qty × unitPrice)`, totales USD/Bs.S coherentes, pagos que cubren el total en ambos dominios (misma tolerancia dual del checkout), cantidades/montos dentro de rango, producto/método de pago existentes y activos, `saleType` Merchandise/Service (CashAdvance rechazado en v1). Los snapshots de precio/tasa se conservan como históricos; el hub no reprecian contra el catálogo actual.
- **S4 — Stock por movimientos.** Cada venta aplicada descuenta stock con `StockMovement` que llevan `SyncId` único y `SaleSyncId`; si el payload trae `movements`, se validan contra las líneas (neto por producto = −cantidad vendida) y se aplican; si no, el hub deriva uno por línea. El stock se aplica una sola vez; `Product.StockQuantity` es la proyección viva y el reporte compara contra la suma de movimientos.
- **S5 — Negativos.** `Inventory.AllowNegativeStock=true` permite stock negativo. Con el setting apagado, un resultado negativo deja la venta completa en cuarentena (`SaleStatus.Quarantined`, `SaleSyncStatus=Conflict`, sin movimientos, sin factura) sin perderla; el reintento del mismo payload la aplica cuando el stock alcanza o el setting se habilita.
- **S6 — Día de negocio.** El hub recalcula el `BusinessDay` con la verdad del servidor (último cierre por Id: venta antes del corte pertenece al día cerrado; después, al siguiente; sin cierres, fecha local de `occurredAt`). Si difiere del declarado, guarda el corregido, lo devuelve en el resultado y emite `SaleBusinessDayCorrected` al journal para que el dispositivo actualice su historial.
- **S7 — Reloj no confiable.** `occurredAt` futuro se acota a la hora del servidor; el resto del payload se valida con rangos y la hora declarada solo se usa para el día de negocio y los snapshots históricos.
- **S8 — Numeración y comprobantes.** `InvoiceNumber` es interno y el hub lo asigna al aplicar (secuencia `factura_number_seq` en PostgreSQL; max+1 en SQLite/tests). Con `Invoicing.Enabled=false` el resultado del push no expone número fiscal y el hub no encola impresión; el historial del hub muestra la venta con su identidad de sync, fecha y día de negocio.
- **S9 — Historial.** El historial y la búsqueda por fecha ya filtran/ordenan por `BusinessDay` + `Date` descendente (handoff 0); se verifica con ventas aplicadas por sync cuyo `Date` local cae en otra fecha calendario. Estados `pendiente`/`confirmada` del historial local quedan en los clientes (handoffs 04/06).
- **S10 — Reconciliación.** `GET /api/sync/reconciliation` (Admin/Manager, read-only) informa ventas aplicadas, movimientos aplicados, ventas en cuarentena, productos con stock negativo y diferencias entre `StockQuantity` y la suma de movimientos de productos con movimientos de sync.
- **S11 — Tests exigidos.** `OfflineSale_PushOnce_AppearsOnceInHistory`, `OfflineSale_ReplaySamePayload_NoDuplicate`, `OfflineSale_SameSyncIdDifferentPayload_Rejected`, `OfflineSale_DeductsStockOnce_WhenRetried`, `NegativeStock_AllowedWhenSettingOn`, `NegativeStock_QuarantinedWhenSettingOff`, `BusinessDay_AssignedLocally_ReconciledByHub`, `ClosureCutoff_SaleBeforeAfterCutoff_LandsInCorrectDay`, `ReceiptOff_NoPrint_NoInvoiceDisplay_HistoryOnly`, `History_FiltersByBusinessDay_NotByRawDate`.
- **S12 — Sin regresiones.** Build 0/0 y suite sin regresiones nuevas; ANEXO CVIII en `docs/reporte.txt`; commits `feat(8.215): ...` en la rama.

## Assumptions / decisions

- **A1:** Los descuentos siguen expresados en el `unitPrice` snapshot de cada línea (modelo actual); no existe entidad de descuento separada. El parser valida la aritmética de esa representación.
- **A2:** Los movimientos viajan dentro del evento de venta (v1). La idempotencia de negocio es por SyncId de venta; los `SyncId` de movimiento se deduplican y quedan en el Kardex.
- **A3:** Cuarentena reversible: el reintento del mismo payload re-evalúa stock/setting. No hay UI de resolución en este handoff; el reporte de reconciliación la expone.
- **A4:** "No permitir dos cierres del mismo día de negocio" se mantiene con la política vigente del handoff 0 (dedupe por sesión de caja; varios turnos por día). Se documenta como desviación consciente de la letra del handoff 03 para no romper SRE-10.
- **A5:** El historial local con estados `pendiente`/`confirmada` y la ausencia de duplicados en reintentos son responsabilidad de los clientes offline (04/06); el hub garantiza la aplicación única y el resultado estable.
- **A6:** CashAdvance offline queda fuera de v1 (D12); el handler lo rechaza con error explícito.
- **A7:** El hub acepta productos luego desactivados/eliminados lógicamente: la venta ocurrió y su snapshot es histórico; solo exige que el producto exista y no sea servicio de adelanto.

## Tasks

| ID | Specs | Route | Status | Evidence |
|---|---|---|---|---|
| T1 | S1,S2,S7 | inline | done | `Sale.SyncStatus/SyncPayloadHash/SyncConflictReason`, `SaleSyncPayload` canónico, `SaleSyncHandler`, `SyncEntityApplyStatus.Duplicate` |
| T2 | S4,S5 | inline | done | `StockMovement.SyncId/SaleSyncId`, migración con backfill, `StockDeductionRequest.SyncId/SaleSyncId/MovementDateUtc`, prechequeo y cuarentena |
| T3 | S6 | inline | done | `ResolveServerBusinessDayAsync` + `SaleBusinessDayCorrected` en el journal |
| T4 | S8,S9 | inline | done | Numeración interna en el handler, resultado sin factura con `Invoicing.Enabled=false`, verificación de historial por BusinessDay |
| T5 | S10 | inline | done | `SyncReconciliationService`, `GET /api/sync/reconciliation`, `SyncReconciliationDto` |
| T6 | S11,S12 | inline | done | Build 0/0; `OfflineSalesSyncTests` 11/11 (incluye merge por SKU); `OfflineSalesMigrationTests` 1/1 y `OfflineSalesPostgresTests` 1/1 en PostgreSQL; suite completa 4820/4820 |

## Log

- **L1 (2026-12-08):** Handoff 03 recibido verbatim (`docs/handoffs/2026-12-03-sync-03-ventas-historial.md`). Dependencias 0/01/02 ya implementadas (ANEXOS CV–CVII).
- **L2:** El SDK .NET 10 no estaba instalado en la máquina (solo runtime 8); se instaló el SDK 10.0.404 user-local en `C:\Users\Amadeo\.dotnet` para poder compilar y testear.
- **L3:** El handler de venta cruza `SalesDbContext` (Sale/Items/Payments) e `InventoryDbContext` (stock/journal). Se usa una transacción de SalesDbContext con `EnrollInTransactionAsync` del `InventoryService`, mismo patrón del checkout; el journal del cambio lo escribe `SyncService` después (idempotencia por SyncId cubre la ventana).
- **L4:** Decisión de cuarentena: `SaleStatus.Quarantined` es un valor nuevo al final del enum; queda fuera de historial/cierres/reportes contables y visible en reconciliación. El reintento mantiene el mismo SyncId y hash; si el conflicto persiste, se devuelve el resultado estable.
- **L5:** `SaleBusinessDayCorrected` se agrega al journal después del commit de la venta para no dejar correcciones huérfanas si falla el commit; el resultado del push también lleva el día corregido.
- **L6:** Migraciones `20261208200828_AddOfflineSaleApplication` y `20261208200835_AddOfflineStockMovements`; esta última backfillea `StockMovements.SyncId` con `gen_random_uuid()` antes del índice único (misma estrategia del handoff 01).
- **L7:** "Diferencias contra el último snapshot" se implementa como diferencia entre `Product.StockQuantity` y la suma del ledger de movimientos (activo + archivo) de los productos con movimientos de sync: el hub no persiste snapshots por dispositivo. Es la señal accionable de ajustes absolutos o desbalances.
- **L8 (evidencia):** `dotnet build CommandCenter.slnx -c Release` 0/0. `dotnet test` con PostgreSQL 16.4 real en `TEST_POSTGRES_CONNECTION` (puerto 5433): 4820 superadas, 0 fallos. `OfflineSalesSyncTests` 11/11, `OfflineSalesMigrationTests` 1/1, `OfflineSalesPostgresTests` 1/1. Commit de implementación `7e740d36`; este commit de docs cierra el ANEXO CVIII.
