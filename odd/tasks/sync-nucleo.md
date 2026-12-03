# Núcleo de sincronización (hub)

Feature: `sync-nucleo`
Branch: `V0.20-mobile-remoto`
Delivery: `ask-on-risk` (sin push/PR/merge sin autorización)
Runner: `dotnet build CommandCenter.slnx -c Release`; `dotnet test`

## Specs

- **S1** Handoff: `docs/handoffs/2026-12-03-sync-01-nucleo.md`. Entidades nuevas del hub: `SyncDevice` (`Id`, `Name`, `Platform`, `Status` Active/Revoked, `CreatedAtUtc`, `LastSeenAtUtc`, `RevokedAtUtc`, `RevokedByUserId`), `SyncChange` (`Sequence` long identity, `DeviceId`, `ClientChangeId`, `EntityType`, `EntitySyncId`, `Operation` Upsert/Append/Delete, `PayloadJson`, `AppliedAtUtc`, `ResultJson`), `SyncEntityAlias` (`DeviceId`, `EntityType`, `LocalId` int, `GlobalSyncId` Guid; unique `(DeviceId, EntityType, LocalId)`) y `SyncCursor` (`DeviceId`, `LastPulledSequence`, `UpdatedAtUtc`).
- **S2** `ClientChangeId` único por dispositivo: `(DeviceId, ClientChangeId)` deduplica replays y devuelve el `ResultJson` almacenado. `Sequence` es la única fuente de orden global; nunca relojes de dispositivo.
- **S3** `POST /api/sync/push` acepta `deviceId` y lista `{ clientChangeId, entityType, entitySyncId, operation, payload, baseSequence? }`; responde por ítem `applied | duplicate | conflict | rejected`, `sequence`, `result` (y `error` cuando aplica). Un ítem rechazado no aborta el resto del batch.
- **S4** `GET /api/sync/pull?deviceId=&afterSequence=&limit=` devuelve cambios ordenados por `Sequence`, paginados, y actualiza `SyncCursor`. `GET /api/sync/snapshot?deviceId=` devuelve la metadata base + settings replicables (el catálogo lo completa el handoff 02).
- **S5** `POST /api/sync/devices/{id}/revoke` (Admin) revoca el dispositivo. Un dispositivo revocado, ajeno al usuario o inexistente no puede pushear ni pullear (403/404).
- **S6** Política por entidad vía hooks `ISyncEntityHandler`; esta fase implementa `SystemSetting` como LWW con auditoría (`AppliedByUserId`, `AppliedAtUtc`). Se replican `Inventory.AllowNegativeStock` e `Invoicing.Enabled`; `ExchangeRate` queda excluido (flujo append-only del handoff 02). Un cambio aplicado se emite como `SyncChange` nuevo con su secuencia; los cambios propios se devuelven en el pull y el cliente los ignora por `ClientChangeId` (elección documentada).
- **S7** Migración: `SyncId` Guid único en `Product`, `Sale`, `Customer`, `Supplier`, `SupplierInvoice`, `DailyClosure` con backfill de filas existentes; no se tocan los `int` PK ni FKs. Nuevas filas usan `Guid.CreateVersion7()`.
- **S8** Tests: `SyncPush_Replay_ReturnsStoredResult_AndDoesNotDuplicate`, `SyncPush_ConcurrentSameClientChange_OnlyOneApplies`, `SyncPull_OrdersBySequence_AndPaginates`, `SyncDeviceRevoked_RejectsPushAndPull`, `SyncAlias_ResolvesLocalToGlobal`, `SystemSettingChange_ReplicatesWithAudit`, migración con backfill único y no nulo.
- **S9** Build 0/0 y `dotnet test` sin regresiones nuevas; ANEXO en `docs/reporte.txt` y commit en `V0.20-mobile-remoto`. Los fallos ambientales se documentan, no se ocultan. Fuera de alcance: semántica de catálogo/precios/ventas (02/03), clientes WPF/móvil (04/06), pairing (05) e interfaz.

## Tasks

| ID | Specs | Route | Status | Evidence |
|---|---|---|---|---|
| T1 | S1,S2,S3,S4,S6 | inline | implemented | Entidades Core (`SyncDevice/Change/EntityAlias/Cursor`), DTOs compartidos, `SyncIdentity`, `SyncEntityTypes` |
| T2 | S7 | inline | implemented | Modelo EF + migraciones `20261203183000_AddSyncCore` y `20261203183100_AddSyncIds` + snapshots; `ModelSnapshots_MatchCurrentModel` verde |
| T3 | S3,S4,S5,S6 | inline | implemented | `SyncService`, `SyncController`, `SystemSettingSyncHandler`, `SyncAliasService`, emisión en `SystemSettingsService`, DI |
| T4 | S8 | inline | implemented | `SyncCoreTests` 6/6; `SyncCoreMigrationTests` (PostgreSQL real, pendiente de servidor local); `MigrationIndexDriftTests` 3/3 |
| T5 | S9 | inline | implemented | ANEXO CVI + commits; suite completa 4794/4794 con PostgreSQL real |

## Log

- **L1** Solicitud original: handoff `docs/handoffs/2026-12-03-sync-01-nucleo.md` (Handoff 01 — Núcleo de sincronización), sesión única de implementación sobre `V0.20-mobile-remoto`. Dependencia handoff 0 verificada: `Sale.BusinessDay` y `DailyClosure.BusinessDay/UsedCutoff` existen en el modelo y en la migración `20261203120000`.
- **L2** Restricción ambiental: no hay .NET SDK instalado (`dotnet --list-sdks` vacío; solo runtime 8.0.22). No se puede compilar, correr tests ni `dotnet ef`; migraciones y snapshots se escriben a mano siguiendo el precedente del ANEXO CV. No se afirmará un veredicto no ejecutado.
- **L3** Decisión: las tablas de sync viven en `InventoryDbContext` porque 01–02 (settings y catálogo) son de ese contexto y permite aplicar un cambio + emitir su `SyncChange` en un único `SaveChanges` (transacción implícita por ítem). La aplicación de ventas (handoff 03) usará el patrón existente `UseTransaction` entre contextos.
- **L4** Decisión: transacción por ítem (un `SaveChanges` por cambio) en lugar de una transacción por batch: permite devolver `rejected` por ítem sin abortar el resto y recuperar la violación de unicidad de un replay concurrente sin savepoints manuales. Se documenta como desvío consciente.
- **L5** Decisión: backfill SQL con `gen_random_uuid()` (PostgreSQL 13+) para filas existentes; las filas nuevas reciben `Guid.CreateVersion7()` desde la inicialización de la entidad. La unicidad importa; el orden temporal de las filas históricas no.
- **L6** Decisión: el pull incluye los cambios propios del dispositivo; el cliente los ignora por `ClientChangeId` (alternativa permitida por el handoff). Evita filtrar por origen y mantiene el cursor como una única secuencia global monótona.
- **L7** `baseSequence` viaja en el contrato pero esta fase no lo usa: el handler LWW de settings no tiene conflicto destructivo. Los handlers de catálogo/precios (handoff 02) deciden su política.
- **L8** El snapshot lee la secuencia máxima ANTES del contenido y el cliente debe fijar su cursor en `serverSequence`: los cambios posteriores quedan con secuencia mayor y llegan por pull.
- **L9** Riesgo residual documentado: `Sequence` es identity de PostgreSQL; una transacción que asigna una secuencia baja y commitea tarde puede quedar por debajo de un cursor ya avanzado. Los clientes deben re-pull con solape (idempotente por `ClientChangeId`) o snapshot ante un hueco detectado. Se resolverá de forma nativa si el handoff 03 lo exige (p. ej. serializar la inserción con advisory lock).
- **L10** Precondiciones reparadas (handoff 0, sin compilar en su sesión): `DailyClosureServiceUnitTests` tenía un método truncado (el proyecto de tests no compilaba), `DailyClosureController.GetExpectedTotalsAsync` tenía `cutoffUtc` después del `CancellationToken`, el golden JSON de `ClosureDtoBoundaryTests` no incluía `businessDay/usedCutoff` y `GetSalesHistoryAsync_IncludesLateNightSales` no fijaba `BusinessDay`. Commit `7495398e`; sin estas reparaciones no se podía ejecutar la suite.
- **L11** Evidencia final: `dotnet build CommandCenter.slnx -c Release` 0 warnings/0 errores; `dotnet test` con PostgreSQL 16.4 real (instancia portable en `%TEMP%`, puerto 5433) **4794/4794**. `SyncCoreTests` 6/6; `SyncCoreMigrationTests` 1/1 sobre PostgreSQL real (backfill único/no nulo, columnas e índices); `MigrationIndexDriftTests` 3/3 (incluye snapshot vs modelo Npgsql). `dotnet ef migrations list` ubica ambas migraciones al final y `migrations script` genera SQL válido (identity, jsonb, backfill e índices únicos).
- **L12** Defectos preexistentes del handoff 0 detectados al habilitar la suite: `/openapi/v1.json` devolvía 500 porque el default opcional `DateOnly BusinessDay` rompe `JsonSchemaExporter` (se volvió requerido, commit `4b0f72ba`); `SalesServicePostgresHistoryTests` no fijaba `BusinessDay` y `StockCountProductScopeMigrationTests` insertaba un `Product` con EF sobre el esquema previo a `SyncId`. Con esas correcciones la suite completa queda verde.
