# Handoff 06-D — Cota inferior de `occurredAt` y ventas de días cerrados

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-09
**Sesiones:** 1
**Estado:** listo para implementar; decisión de política pendiente
**Alcance:** Backend .NET. Sin cambios de payload ni UI.
**Lee primero:** plan maestro, handoff 06-C, ANEXO CXIX.

---

## 1. Problema

06-C valida que la versión declarada sea la última efectiva al `occurredAt`. Pero `occurredAt`
lo propone el cliente y el hub solo lo acota **por arriba**:

- `SaleSyncPayload.MinOccurredAt = 2000-01-01` (`SaleSyncPayload.cs:61`).
- Una fecha futura se clampa a `now` (`SaleSyncPayload.cs:135`).
- No hay cota inferior de confianza.

Un cliente manipulado puede retrodatar la venta a una fecha pasada donde una versión vieja
barata era la última efectiva; 06-C la acepta porque es coherente con esa fecha. Además, una
venta con `occurredAt` de un día de negocio ya cerrado puede alterar historial/cierres.

## 2. Política a decidir

- **Opción A (recomendada): último cierre/día abierto del hub.** Resolver el último
  `DailyClosure`/`BusinessDay` y rechazar (o cuarentenar) una venta con `occurredAt` anterior
  al inicio del día de negocio abierto, con una tolerancia chica de skew (p. ej. 5 min). Una
  venta de un día cerrado no se aplica; va a revisión.
- **Opción B: ventana offline configurable** (p. ej. 72 h o “último sync”). Es más simple,
  pero el último sync lo controla el cliente; el cierre del hub es más confiable.
- **No aceptar:** solo cota superior (estado actual de 06-C).

## 3. Trabajo

### 3.1 Backend

- Resolver el último cierre/día abierto con la zona horaria y el modelo del handoff 0.
- Validar `occurredAt` antes de precio, cuarentena y stock; no persistir venta ni descontar.
- Tolerancia de skew documentada y configurable si aplica.
- Replay: sigue siendo `duplicate` antes de esta validación.
- Error claro: fecha recibida, inicio del día abierto/último cierre y acción (revisar/reintentar).

### 3.2 Tests

- `OfflineSale_BackdatedOccurredAt_IsRejected` (fecha anterior al día abierto).
- `OfflineSale_OccurredAtBeforeFirstClosure_IsAllowed` (instalación nueva, sin cierres).
- `OfflineSale_OccurredAtAtOpenDayBoundary_IsAccepted` (frontera + skew).
- `OfflineSale_OccurredAtInClosedDay_IsRejectedOrQuarantined`.
- `OfflineSale_Replay_AfterBackdate_StillDuplicate`.
- Regresión: venta del día abierto y día de negocio correcto.

## 4. Acceptance criteria

- [ ] Una venta retrodatada a un día cerrado no se aplica ni toca stock.
- [ ] Una venta legítima del día abierto se aplica.
- [ ] La frontera del corte/cierre y el skew están testeados.
- [ ] Replay idempotente intacto.
- [ ] Build 0/0, suite con PostgreSQL, ANEXO y commit.

## 5. Fuera de alcance

- Cambios de payload/UI.
- Retrodatación legítima de días cerrados; si el negocio la necesita, abrir un flujo de ajuste
  con autorización explícita.
- Versionar `HasWholesale`/`MinWholesaleQuantity` (limitación 06-B/06-C).

## 6. Checklist

- [ ] Elegir A/B y registrarlo en el ANEXO.
- [ ] Probar retrodatación, frontera y venta legítima.
- [ ] Verificar replay y día de negocio.
- [ ] ANEXO + commit en `V0.20-mobile-remoto`; no push/PR sin autorización.
