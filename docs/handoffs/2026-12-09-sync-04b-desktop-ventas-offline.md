# Handoff 04-B — Desktop: ventas offline y outbox

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-09
**Sesiones:** 2
**Estado:** completado (2026-12-09); evidencia en `odd/tasks/sync-desktop-sales-offline.md` y ANEXOS CXIII/CXIV
**Alcance:** `Desktop.Client` + `Desktop.Client.Core`: venta local, outbox real y estado pendiente.
**Lee primero:** plan maestro (D4–D8), handoffs 01, 03 y 04 (04-A).

---

## 1. Objetivo

Que la PC secundaria venda sin hub, persista la venta y sus movimientos en SQLite, y los envíe al hub una sola vez al recuperar internet, sin duplicar ni perder el día de negocio.

## 2. Estado de partida (04-A)

- Store SQLite con productos, categorías, versiones de precio, settings, tasa, alias y outbox (`Desktop.Client.Core/Sync`).
- Snapshot + deltas por cursor; chip de estado en `MainWindow`.
- El POS no inicia venta si no hay snapshot local.
- Falta el carrito/checkout local y el push real.

## 3. Trabajo

### 3.1 Venta local

- Agregar tablas locales de venta/ítems/pagos/movimientos (mismas reglas del payload de handoff 03).
- Reutilizar el motor de precios, redondeo, tasa y pagos duales del dominio; no duplicar reglas. Si el cálculo vive en el backend, extraer un calculador compartido o replicarlo con tests de paridad contra los casos existentes.
- Al confirmar: transacción local atómica (venta + movimientos + outbox), estado `pendiente`; responder al cajero sin esperar al hub.
- `OccurredAt` local y `BusinessDay` provisional con el último cierre conocido; el hub corrige al aplicar.
- Facturación off: sin impresión ni número visible; el número interno lo asigna el hub.

### 3.2 Push y estados

- `SyncApiClient.PushAsync` con `ClientChangeId`/`SyncId`; reintentos con backoff; idempotencia.
- Historial local muestra `pendiente` vs `confirmada`; no duplicar en reintentos.
- Rechazo por conflicto/stock: cuarentena local visible, reintentar o ajustar; nunca borrar la venta.
- Purga del outbox confirmado (la de 04-A) aplica también a ventas.

### 3.3 Caja y cierre

- Decisión por defecto: una venta pendiente **no** entra en el cierre del hub hasta sincronizar; la UI advierte si hay pendientes al cerrar. No bloquear el cierre en v1; documentar.
- El cierre y el día de negocio siguen siendo autoridad del hub (handoff 0).

## 4. Tests

- `OfflineSale_PersistsAfterRestart_AndSyncsOnce`.
- `OfflineSale_Replay_NoDuplicate`.
- `OfflineSale_NegativeStock_AllowedWhenSettingOn`.
- `OfflineSale_QuarantineOnReject_VisibleAndRetryable`.
- `OfflineSale_BusinessDayProvisional_CorrectedByHub`.
- `OfflineSale_NoPrint_NoInvoiceDisplay`.
- `OnlineMode_Checkout_Unchanged` (regresión).
- ViewModel no bloqueante.

## 5. Acceptance criteria

- [ ] Venta offline completa (carrito, pagos duales/mixto, vuelto) y persistente.
- [ ] Push real al hub, una sola vez, con reintentos y sin duplicados.
- [ ] Historial local pendiente/confirmado correcto.
- [ ] Cuarentena visible y reintentable.
- [ ] Build 0/0, suite, tests nuevos; ANEXO y commit.

## 6. Fuera de alcance

- Edición de catálogo/facturas offline (04-C).
- Impresión de comprobantes.
- Cierre de caja offline.

## 7. Checklist

- [ ] Probar con hub apagado/encendido y corte de red (pendiente no bloqueante; los tests simulan transporte).
- [x] Verificar que el outbox no crece sin límite.
- [x] ANEXO + commit en `V0.20-mobile-remoto`.

## 8. Cierre (2026-12-09)

- Implementado y commiteado: `8dde6764` (store/outbox), `95d9c03a` (UI), `9c38be23` (tests), `c97aa8cb` (docs/ANEXO CXIII).
- Revisión: venta local atómica, push idempotente, cuarentena manual, día de negocio corregido, fallback solo por transporte, crédito/custodia/adelantos/precio manual bloqueados.
- Fix de costo canónico: `663a0477` (ANEXO CXIV); el payload no envía el costo local y el hub resuelve `product.CostPriceUSD`.
- Evidencia: build 0/0, `DesktopOfflineSalesTests` 9/9, suite 4858/4858 con PostgreSQL 16.4.
- Pendiente no bloqueante: smoke manual WPF con hub apagado/encendido; gate de cobertura no aplica (no se tocaron Core/Sales/Inventory).
