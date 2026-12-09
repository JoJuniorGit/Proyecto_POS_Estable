# Handoff 06-B — Autenticidad de precio en ventas offline

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-09
**Sesiones:** 1–2
**Estado:** implementado (2026-12-09, opción A; ANEXO CXVIII); pendiente E2E hardware, revisión nativa y vigencia de versión (06-C)
**Alcance:** Backend .NET + payloads de Desktop y Mobile. No toca UI salvo mensajes.
**Lee primero:** plan maestro, handoff 06, ANEXO CXVII.

---

## 1. Problema

`SaleSyncPayload` valida la aritmética (`subtotal = cantidad × unitPrice`) pero **no** que
`unitPrice` corresponda al catálogo o a una versión de precio. `SaleSyncHandler` persiste
`item.UnitPrice` tal como llega (`SaleSyncHandler.cs:495`). Un cliente manipulado puede enviar
un precio bajo con `isCustomPrice=false` y saltarse el gate de precio manual; la restricción
Admin/Gerente del ANEXO CXVII solo cubre la bandera.

Esto afecta a Desktop y Mobile: ambos construyen el payload desde su snapshot local; el hub
confía en el valor.

## 2. Decisión de contrato

Elegir una antes de implementar:

- **Opción A (recomendada): `priceVersionSyncId`.** Cada ítem (o la venta) incluye la versión
  de precio usada, tomada del snapshot local. El hub valida que la versión pertenezca al
  producto y que `unitPrice` coincida con retail/wholesale según `priceListType`, cantidad y
  reglas del producto. Si no coincide → rechazo con error claro. Es exacta, no depende de
  relojes ni de la versión vigente y permite vender con snapshot legítimamente viejo.
- **Opción B: versión vigente al `OccurredAt`.** El hub resuelve la última `ProductPriceVersion`
  con `EffectiveAtUtc <= occurredAt` y valida contra retail/wholesale. No requiere cambiar el
  payload, pero una venta hecha con un snapshot viejo (precio cambiado antes de la venta) se
  rechaza/cuarentena; el operador revisa.

No aceptar: seguir confiando en `unitPrice` sin validación.

## 3. Trabajo

### 3.1 Backend (común)

- Validar por ítem con `isCustomPrice=false` contra el precio esperado (retail/wholesale).
- `isCustomPrice=true`: mantener el gate Admin/Manager del ANEXO CXVII; validar rango > 0.
- Replay: una venta ya aplicada sigue devolviendo duplicate; no revalidar contra el catálogo
  actual.
- Error de rechazo claro: producto, precio recibido, precio esperado y versión.
- No romper la cuarentena por stock; orden de validaciones documentado.

### 3.2 Opción A

- Agregar `priceVersionSyncId` al payload de venta por ítem (Desktop `OfflineSalesService`,
  Mobile `sale.ts`) desde el producto local.
- Validar pertenencia producto↔versión y precio; actualizar OpenAPI/types móviles.
- Migración/contrato retrocompatible: si el cliente viejo no envía la versión, decidir
  rechazo explícito o fallback a B; documentar.

### 3.3 Opción B

- No cambia el payload; el hub consulta `ProductPriceVersions`.
- Documentar la política de cuarentena por snapshot viejo y el flujo de revisión.

## 4. Tests

- `OfflineSale_TamperedUnitPrice_IsRejected` (Cashier, `isCustomPrice=false`).
- `OfflineSale_WholesalePrice_MatchesRule`.
- `OfflineSale_ValidRetailPrice_IsApplied` (regresión).
- `OfflineSale_HistoricalPriceVersion_IsAccepted` (A).
- `OfflineSale_StaleSnapshotPrice_IsRejectedOrQuarantined` (según A/B).
- `OfflineSale_CustomPrice_Admin_StillAccepted` (ANEXO CXVII).
- Replay idempotente no revalida contra el catálogo actual.

## 5. Acceptance criteria

- [ ] Un payload con precio manipulado se rechaza/cuarentena y no descuenta stock.
- [ ] Una venta legítima con la versión correcta se aplica.
- [ ] Wholesale/retail respetan `HasWholesale` y `MinWholesaleQuantity`.
- [ ] Replay sigue siendo idempotente.
- [ ] OpenAPI/types actualizados (A) o política B documentada.
- [ ] Build 0/0, suite con PostgreSQL, ANEXO y commit.

## 6. Fuera de alcance

- Validar descuentos/cortesías distintos del precio de línea (abrir si aplica).
- Facturas de proveedor offline.
- UI nueva de revisión de cuarentena por precio.

## 7. Checklist

- [x] Decidir A o B y registrarlo en el ANEXO.
- [x] Probar tamper con rol Cashier y venta legítima Admin.
- [x] Verificar que el replay no se rompe.
- [x] ANEXO + commit en `V0.20-mobile-remoto`; no push/PR sin autorización.

## 8. Revisión (2026-12-09)

- Build 0/0; Mobile 32/32; typecheck 0; focused 28/28.
- Suite completa con PostgreSQL 16.4 real: **4872/4872**, 0 fallos (3 m 2 s). La primera corrida tuvo 1 flake en `CartRecoveryRateHydrationTests` (unidad, ajeno a 06-B); aislado 6/6 y rerun verde.
- **Riesgo abierto:** la validación acepta cualquier versión histórica o futura del producto; un Cajero puede reutilizar una versión vieja barata. Handoff 06-C para acotar vigencia (`EffectiveAtUtc`, última efectiva o activa).
- Revisión nativa unavailable (runtime no elegible); verificación del padre. E2E hardware/APK pendiente.
