# Handoff 06-C — Vigencia de la versión de precio en ventas offline

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-09
**Sesiones:** 1
**Estado:** implementado (2026-12-09, opción A estricta; ANEXO CXIX); pendiente E2E hardware, revisión nativa y carril PostgreSQL real
**Alcance:** Backend .NET + payloads Desktop/Mobile. No toca UI salvo mensajes.
**Lee primero:** plan maestro, handoff 06-B, ANEXO CXVIII.

---

## 1. Problema

06-B valida que `priceVersionSyncId` exista, pertenezca al producto y que `unitPrice` coincida
con los valores de esa versión. **No acota la vigencia**: acepta cualquier versión histórica
del producto y no rechaza una versión futura. El propio comentario lo dice:
“La versión puede ser histórica” (`SaleSyncHandler.cs:750-810`).

Consecuencia: un cliente manipulado puede reutilizar indefinidamente una versión vieja con
precio bajo, o una versión futura, manteniendo `isCustomPrice=false`. El guard anti-tamper de
06-B queda incompleto.

## 2. Política a decidir

- **Opción A (recomendada, estricta):** la versión debe ser la **última `ProductPriceVersion`
  con `EffectiveAtUtc <= occurredAt`**. Además, rechazar `EffectiveAtUtc > occurredAt`.
  Si el dispositivo tenía un snapshot viejo y el hub cambió el precio antes de la venta, la
  venta se rechaza/cuarentena para revisión; es el precio correcto para el anti-tamper.
- **Opción B (permisiva):** aceptar la versión si es la **activa al momento del sync** o una
  de las últimas N versiones dentro de la ventana del día de negocio abierto. Permite snapshots
  viejos legítimos, pero abre una ventana de reutilización acotada.
- **No aceptar:** cualquier versión histórica/futura sin cota (estado actual de 06-B).

## 3. Trabajo

### 3.1 Backend

- Rechazar `version.EffectiveAtUtc > occurredAt`.
- Opción A: comparar contra la última versión efectiva <= `occurredAt` (misma consulta que la
  activa del producto, orden `EffectiveAtUtc`/`CreatedAtUtc`).
- Opción B: definir la ventana (p. ej. último cierre/día abierto) y validarla.
- Mantener el replay como duplicate antes de esta validación.
- Error claro: producto, versión recibida, versión esperada/vigente.
- No persistir venta ni tocar stock cuando se rechaza.

### 3.2 Clientes

- Desktop/Mobile ya envían `priceVersionSyncId`; no requieren cambios si se elige A.
- Si la política B depende de la versión activa, documentar el flujo de re-sync cuando el
  hub rechaza por snapshot viejo.

## 4. Tests

- `OfflineSale_OldPriceVersion_IsRejected` (versión anterior con precio bajo).
- `OfflineSale_FuturePriceVersion_IsRejected`.
- `OfflineSale_CurrentVersion_IsApplied` (regresión).
- `OfflineSale_StaleButLatestAtOccurredAt_IsAccepted` (A).
- `OfflineSale_Replay_AfterPriceChange_StillDuplicate` (regresión 06-B).
- Desktop/Mobile payload mantiene el campo.

## 5. Acceptance criteria

- [x] Versión futura rechazada.
- [x] Versión vieja reutilizada rechazada/cuarentenada según la política elegida.
- [x] Venta legítima con la versión vigente se aplica.
- [x] Replay idempotente sin revalidar contra el catálogo actual.
- [x] Build 0/0, suite con PostgreSQL, ANEXO y commit.

## 6. Fuera de alcance

- Versionar `HasWholesale`/`MinWholesaleQuantity` (limitación documentada de 06-B).
- Descuentos/cortesías totales.
- UI nueva de revisión de cuarentena.

## 7. Checklist

- [x] Elegir política A/B y registrarla en el ANEXO.
- [x] Probar versión vieja, futura y legítima.
- [x] Verificar replay tras cambio de precio.
- [x] ANEXO + commit en `V0.20-mobile-remoto`; no push/PR sin autorización.

## 8. Revisión (2026-12-09)

- Política A estricta (no B), registrada en ANEXO CXIX.
- Build Release 0/0; `OfflineSalesSyncTests` 23/23 con RED previo observado en versión vieja y futura.
- Suite completa con PostgreSQL 16.4 real: **4876/4876**, 0 fallos, 0 omitidos (2 m 44 s); los 67 tests del carril PG pasan. La corrida sin PG era 4809/4876.
- Verificación independiente: S1/S3/S4/S5 PASS; blocker S2 (el error de versión futura no nombraba la vigente) corregido y recheck acotado PASS.
- **Riesgo residual:** `occurredAt` es propuesto por el cliente y solo se acota por arriba; una venta retroactiva declarada puede reutilizar la versión que era la última efectiva en esa fecha pasada. Recomendación: cota inferior de confianza (ventana offline/último sync) en 07/08. Detalle en ANEXO CXIX D1.
- Work unit **06-D** creado para la cota inferior de `occurredAt` (retrodatación); el 08 depende de 06-D.
