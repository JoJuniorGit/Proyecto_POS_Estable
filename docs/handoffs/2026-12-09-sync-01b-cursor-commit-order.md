# Handoff 01-B — Orden de commit del journal de sync (completado)

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-09
**Sesiones:** 1
**Estado:** completado
**Alcance:** `InventoryDbContext` + test de concurrencia PostgreSQL.
**Lee primero:** plan maestro (D4, D15) y handoff 01.

---

## 1. Problema

`SyncService.PullAsync` clampa `after` al `LastPulledSequence` del cursor y avanza a la secuencia máxima. La secuencia del journal es una identity que se asignaba al insertar; una transacción con `Sequence` baja que commitea tarde podía quedar **fuera del cursor para siempre**. El “re-pull con solape” no era posible por el clamp.

## 2. Solución

- `InventoryDbContext.SaveChanges/Async`: si hay un `SyncChange` en estado `Added` y el provider es Npgsql, se adquiere `pg_advisory_xact_lock(0x53594E434A524E4C)` dentro de la transacción, **antes** de `base.SaveChanges`, y se retiene hasta el commit.
- Si no hay transacción ambiente, se crea una dentro de `Database.CreateExecutionStrategy()` (compatible con `EnableRetryOnFailure(3)`).
- La secuencia se asigna durante el INSERT, dentro del lock; el orden de secuencia coincide con el orden de commit.
- Cubre todos los writers del journal: push, settings, catálogo, precios, tasa y ventas.
- El lock solo serializa inserts del journal; no afecta el resto de las escrituras.

## 3. Tests

- `SyncJournalCommitOrderTests.SaveChanges_BlocksSecondJournalWriter_UntilFirstCommits` (PostgreSQL real, base aislada): el segundo writer queda bloqueado hasta el commit del primero; las secuencias quedan ordenadas.
- Evidencia: build 0/0; test 1/1 PASS; suite completa 4848/4848 (0 fallos). Commit `6b496d48`.

## 4. Límites

- Costo: serialización de escritores del journal (volumen bajo).
- No cambia el contrato de pull ni el snapshot.
- Si un caller abre una transacción manual con un contexto con retry, debe envolverla en `CreateExecutionStrategy` (regla existente de EF; `SaleSyncHandler` ya lo hace).

## 5. Checklist

- [x] Código
- [x] Test de concurrencia
- [x] Build 0/0
- [x] Suite completa
- [x] ANEXO CXII + commit `6b496d48`
