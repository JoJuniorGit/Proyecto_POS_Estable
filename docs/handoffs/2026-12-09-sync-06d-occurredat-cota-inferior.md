# Handoff 06-D — Cota inferior de `occurredAt` y ventas de días cerrados

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-09
**Sesiones:** 1
**Estado:** implementado (2026-12-09, opción A; ANEXO CXX); pendiente E2E hardware y carril PostgreSQL real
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
  **Elegida: A (2026-12-09).** Rechazo (no cuarentena), tolerancia fija de 5 min.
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

- [x] Una venta retrodatada a un día cerrado no se aplica ni toca stock.
- [x] Una venta legítima del día abierto se aplica.
- [x] La frontera del corte/cierre y el skew están testeados.
- [x] Replay idempotente intacto.
- [x] Build 0/0, suite (carril PostgreSQL real no disponible en esta sesión; 67 fallos ambientales documentados), ANEXO y commit.

## 5. Fuera de alcance

- Cambios de payload/UI.
- Retrodatación legítima de días cerrados; si el negocio la necesita, abrir un flujo de ajuste
  con autorización explícita.
- Versionar `HasWholesale`/`MinWholesaleQuantity` (limitación 06-B/06-C).

## 6. Checklist

- [x] Elegir A/B y registrarlo en el ANEXO.
- [x] Probar retrodatación, frontera y venta legítima.
- [x] Verificar replay y día de negocio.
- [x] ANEXO + commit en `V0.20-mobile-remoto`; no push/PR sin autorización.

## 7. Revisión (2026-12-09)

- Política A (no B), registro en ANEXO CXX.
- Backend: `SaleSyncHandler.ValidateOccurredAtLowerBoundAsync` (cota `ClosureDate - 5 min`,
  último cierre por `BusinessDay` desc → `ClosureDate` → `Id`; fix de revisión al orden por
  `Id`, que permitía a un cierre retroactivo insertado después reabrir un día más nuevo)
  corre tras el replay y antes de precio, cuarentena y stock.
  `ResolveServerBusinessDayAsync` reutiliza la misma lectura del último cierre. Sin cambios
  de payload ni UI.
- RED observado con el handler 06-C (3/28); focus `OfflineSalesSyncTests` 29/29 (6 nuevos,
  3 reescritos). Build Release 0/0 (SDK 10.0.404).
- Suite completa `CommandCenter.Tests`: 4815/4882; los 67 fallos son exclusivamente el carril
  PostgreSQL real sin `TEST_POSTGRES_CONNECTION` (puertos 5432/5433 cerrados), misma línea
  base de CXVIII/CXIX.
- Suite completa con PostgreSQL 16.4 real: **4883/4883**, 0 fallos, 0 omitidos (3 m); baseline
  sin el fix de orden 4882/4882. Focus `OfflineSalesSyncTests` 30/30 (29 + test de cierre
  retroactivo). Fix `ReadLastClosureAsync`: BusinessDay → ClosureDate → Id.
- Verificación independiente: S1-S5 PASS, sin blockers; S6 se cierra con ANEXO CXX y el commit.
  Probes durables del verificador incorporados (precedencia fecha > precio > stock; frontera
  al segundo 06:54:59).
- **Riesgo residual (por diseño):** una venta offline legítima anterior al último corte fuera
  del skew se rechaza y queda en el outbox; la retrodatación legítima de días cerrados exige
  un flujo de ajuste autorizado (fuera de alcance). Detalle en ANEXO CXX D1-D4.

