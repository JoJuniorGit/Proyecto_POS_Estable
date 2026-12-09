# Handoff 03 — Ventas offline, historial y numeración

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-03
**Sesiones:** 2
**Estado:** listo para implementar (depende de handoffs 0, 01 y 02)
**Alcance:** Backend .NET: venta offline append-only, aplicación idempotente, stock por movimientos, día de negocio, numeración y switch de comprobantes.
**Lee primero:** plan maestro (D4–D8, D12) y handoff `2026-11-30` (secciones 3.1–3.3).

---

## 1. Objetivo

Que una venta registrada sin internet llegue al hub **una sola vez**, quede en el historial con su día de negocio correcto, descuente stock de forma reconciliable y no exija numeración visible ni comprobante impreso.

## 2. Venta como evento append-only

- Cada venta nace con `SyncId` (UUIDv7) y `ClientChangeId` del dispositivo.
- Payload de sync: venta completa con ítems, snapshots de precio/tasa, pagos, descuentos, `OccurredAt` del dispositivo y `BusinessDay` local.
- El hub **no confía** en IDs locales ni en el reloj; valida y aplica por `SyncId`.
- Replay: mismo `SyncId` + mismo payload → devolver resultado almacenado; mismo `SyncId` + payload distinto → `rejected` (mismatch).
- La venta no se edita ni se borra físicamente; anulaciones son eventos nuevos (si el flujo actual lo permite).

## 3. Stock por movimientos (D6)

- El dispositivo descuenta stock local para la UI; lo relevante para sync son los **movimientos** (`StockMovement` con `SyncId`, `SaleSyncId`, `ProductSyncId`, cantidad, tipo).
- El hub aplica movimientos idempotentemente por `SyncId`; el stock se deriva de movimientos, nunca se replica como cantidad absoluta.
- `AllowNegativeStock` se respeta; si está apagado y el resultado sería negativo, el hub marca la venta como `conflict` y la deja en cuarentena para revisión (no se pierde).
- Reporte de reconciliación: ventas aplicadas, movimientos aplicados, productos con stock negativo y diferencias contra el último snapshot.

## 4. Día de negocio (D8)

- Offline: el dispositivo asigna `BusinessDay` con el último cierre/cutoff conocido (modelo del handoff 0).
- Al aplicar en el hub: recalcular con la verdad del servidor; si difiere, corregir y emitir `SaleBusinessDayCorrected` para que el dispositivo actualice su historial local.
- El historial y la búsqueda por fecha usan `BusinessDay` (handoff 0), no `Date`.
- Cierre de caja y corte: el hub sigue siendo la autoridad; no permitir dos cierres del mismo día de negocio.

## 5. Numeración y comprobantes (D7)

- `Invoicing.Enabled = false` (default): no se imprime nada, no se muestra “Factura”.
- El número interno (`InvoiceNumber`) es invisible y puede asignarse en el hub al aplicar la venta; el dispositivo no necesita número provisional impreso.
- Si en el futuro se imprime comprobante, se retoma la numeración provisional + reasignación; **fuera de alcance v1**.
- El historial muestra la venta con su identificador interno de sync (no fiscal), fecha/hora y día de negocio.

## 6. Historial

- Orden por `BusinessDay` + `Date` descendente; documentar el criterio.
- Búsqueda por texto sin cambios; búsqueda por fecha usa `BusinessDay`.
- El historial local del dispositivo incluye ventas propias pendientes de sync con estado `pendiente` y las sincronizadas con estado `confirmada`.
- No mostrar duplicados durante reintentos.

## 7. Tests

- `OfflineSale_PushOnce_AppearsOnceInHistory`.
- `OfflineSale_ReplaySamePayload_NoDuplicate`.
- `OfflineSale_SameSyncIdDifferentPayload_Rejected`.
- `OfflineSale_DeductsStockOnce_WhenRetried`.
- `NegativeStock_AllowedWhenSettingOn`.
- `NegativeStock_QuarantinedWhenSettingOff`.
- `BusinessDay_AssignedLocally_ReconciledByHub`.
- `ClosureCutoff_SaleBeforeAfterCutoff_LandsInCorrectDay` (con handoff 0).
- `ReceiptOff_NoPrint_NoInvoiceDisplay_HistoryOnly`.
- `History_FiltersByBusinessDay_NotByRawDate`.

## 8. Acceptance criteria

- [ ] Venta offline llega al hub una sola vez y aparece una sola vez.
- [ ] Stock se descuenta una sola vez; negativos permitidos según setting.
- [ ] Día de negocio local corregido por el hub; historial consistente.
- [ ] Sin comprobantes impresos ni números visibles con facturación off.
- [ ] Reintentos y cortes de red no corrompen ni duplican.
- [ ] Build 0/0, `dotnet test` sin regresiones nuevas.
- [ ] ANEXO y commit.

## 9. Fuera de alcance

- UI offline (handoffs 04/06).
- Devoluciones/anulaciones avanzadas si no existen hoy; documentar.
- Reportes Z (handoff 07/08).
- Impresión móvil.

## 10. Checklist de cierre

- [ ] Escenario E2E manual: vender offline, reconectar, verificar historial y stock.
- [ ] Verificar idempotencia con doble push y con payload alterado.
- [ ] ANEXO + commit en `V0.20-mobile-remoto`.
- [ ] Reportar decisiones de cuarentena y reconciliación.
