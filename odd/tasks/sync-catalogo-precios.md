# Feature: Sync de catálogo, precios versionados y tasa (Handoff 02)

Branch: `V0.20-mobile-remoto` · Base: `370814f4` · Delivery: `ask-on-risk` · Runner: `dotnet test` (portable SDK 10.0.100)

Implementa el handoff `docs/handoffs/2026-12-03-sync-02-catalogo-precios.md` sobre el núcleo de sync del handoff 01.

## Specs

- **S1 — Snapshot completo paginado.** `GET /api/sync/snapshot?deviceId=&page=&pageSize=` devuelve metadata (`snapshotVersion`, `serverSequence`, `page`, `pageSize`, `totalProducts`, `totalCategories`, `hasMore`, `checksum`), settings replicables, tasa vigente y una página de productos. Incluye productos activos e inactivos con `IsDeleted=false`, su versión de precio activa completa, categorías con jerarquía (`ParentCategorySyncId`) y stock informativo. Excluye `IsDeleted` y no pagina categorías (se entregan completas en la página 1). El cliente no está sincronizado hasta que `hasMore=false`.
- **S2 — Checksum verificable.** `checksum` es SHA-256 sobre líneas canónicas ordenadas de productos (`syncId|sku|priceRetailUsd|priceWholesaleUsd|activeVersionSyncId`) y categorías (`cat|syncId|normalizedName|parentSyncId`). Dos catálogos distintos producen checksums distintos; el mismo catálogo produce el mismo checksum. Permite detectar corrupción/mezcla de páginas.
- **S3 — Precios append-only.** Entidad `ProductPriceVersion` inmutable con `SyncId`, `ProductId`, `VersionNumber` correlativo por producto, precios/márgenes/reglas snapshot, `Source` (Legacy/Manual/SupplierInvoice/BulkImport/PriceList), `SourceRefSyncId`, `BatchSyncId`, `EffectiveAtUtc`, `CreatedAtUtc`, `CreatedBy`. `Product.ActivePriceVersionId` apunta a la activa. Toda mutación de precio crea una versión nueva; las filas existentes nunca se actualizan ni borran. `Product.Price*` queda como proyección de compatibilidad de la versión activa (ver L1: se documenta la desviación).
- **S4 — Backfill versión 1.** La migración crea una versión 1 para cada producto existente (incluidos eliminados lógicos) con sus precios/márgenes/reglas actuales y apunta `ActivePriceVersionId`. Productos nuevos arrancan con versión 1.
- **S5 — Flujos que versionan.** Actualización manual individual, edición masiva (un `BatchSyncId` común, all-or-nothing), confirmación de factura de proveedor (`SourceRefSyncId` = `SupplierInvoice.SyncId`), importación masiva (`BulkImport`) y push de sync crean versiones. Dos cambios al mismo producto producen dos versiones; ninguna se pierde.
- **S6 — Puntero determinista.** En sync, la versión activa es la de mayor `EffectiveAtUtc`; empate, mayor `CreatedAtUtc`; empate final, mayor `VersionNumber`. Ambas versiones quedan en historial.
- **S7 — Dedupe por SKU.** SKU normalizado (trim + mayúsculas invariantes + sin espacios internos) antes de comparar. Si el SKU existe activo con otro `SyncId`: no se inserta producto, se responde `merged` con `globalSyncId`, se registra alias local→global y se emite un `SyncChange` de tipo `ProductMerge`. Nombre nunca es clave.
- **S8 — SKU eliminado.** Política documentada: si el SKU existe pero `IsDeleted=true`, el push se **rechaza** con error `duplicate_sku_deleted`; no se reactiva ni se duplica. El dispositivo debe resolver manualmente.
- **S9 — Replicación de tasa.** `ExchangeRateHistory` pasa a append-only con `Id`, `SyncId`, `EffectiveAtUtc`, `CreatedAtUtc`, `Source` y `Date` no único. Una tasa nueva inserta fila y emite `SyncChange` (`EntityType=ExchangeRate`, operación `Append`) en el mismo `SaveChanges`. Tasa `<=0` se rechaza. Vigente = mayor `EffectiveAtUtc` del día (empate `CreatedAtUtc`); si no hay del día, última `Date` anterior. Las ventas conservan su snapshot (`Sale.AppliedRate`, `SaleItem.UnitPriceBsS`); no se recalculan históricas.
- **S10 — Handlers de sync.** `Product` (Upsert/Delete, LWW por `updatedAtUtc`, no toca stock absoluto), `Category` (Upsert por SyncId; `SyncId` nuevo en `Category`), `ProductPriceVersion` (Append). Un `entityType` sin handler sigue rechazándose. La tasa se replica salida; no hay handler de push de tasa.
- **S11 — Tests exigidos.** `Snapshot_Roundtrip_ReconstructsCatalogAndPricesExactly`, `Snapshot_Pagination_NoMissingOrDuplicatedProducts`, `PriceChange_CreatesNewVersion_WithoutModifyingPrevious`, `SupplierInvoicePriceUpdate_CreatesVersionPinnedToInvoice`, `BulkPriceUpdate_CreatesSingleBatch_AllOrNothing`, `DuplicateSku_IsMerged_AliasCreated_NoSecondProduct`, `DuplicateSku_DeletedProduct_PolicyDocumented`, `RateChange_ReplicatesWithEffectiveTimestamp_SaleKeepsSnapshot`, `SnapshotChecksum_DetectsCorruption`.
- **S12 — Sin regresiones.** Build 0/0 y suite sin regresiones nuevas; ANEXO CVII en `docs/reporte.txt`; commits `feat(8.214): ...` en la rama.

## Assumptions / decisions

- **A1 (L1):** `Product.Price*` sigue escribiéndose como proyección de la versión activa para no reescribir todo el camino de lectura (POS, Sales, Desktop, Web) dentro de este handoff. La historia canónica e inmutable es `ProductPriceVersion`. Eliminar esas columnas requiere el handoff de lectura que no está en alcance.
- **A2:** Clientes mínimos excluidos del snapshot v1 (solo existe el consumidor final por dispositivo). Se documenta en el doc del handoff y en el feature.
- **A3:** Stock no se replica como cantidad absoluta en `Product`; solo viaja informativo y los movimientos llegan en el handoff 03.
- **A4:** `PriceList` se refiere a los canales retail/wholesale ya modelados; no existe una entidad separada de listas configuradas.
- **A5:** `ExchangeRateHistory` agrega `Source` con valores `Legacy` (backfill), `Bcv` (job) y `Manual` (endpoint).

## Tasks

| ID | Specs | Route | Status | Evidence |
|---|---|---|---|---|
| T1 | S3,S4 | inline | done | `ProductPriceVersion`, `Product.ActivePriceVersionId`, `Category.SyncId`, migración `20261203190000_AddCatalogSyncRevisions` con backfill, `ProductPriceVersionWriter` |
| T2 | S5,S6,S11 | inline | done | Hooks manual/bulk/supplier/import/variante; tests `PriceChange_*`, `SupplierInvoice*`, `BulkPrice*`, `ProductPriceVersionPush_*` |
| T3 | S1,S2,S11 | inline | done | `SyncSnapshotDto` paginado, `SyncSnapshotChecksum`, tests roundtrip/paginación/checksum/perf |
| T4 | S7,S8,S10,S11 | inline | done | `SkuNormalizer`, handlers Product/Category/ProductPriceVersion, `ProductMerge` + alias, tests dedupe/deleted |
| T5 | S9,S11 | inline | done | `ExchangeRateHistory` append-only, `ExchangeRateQueries`, journal, tests tasa/snapshot |
| T6 | S12 | inline | done | Build 0/0; `dotnet test` 4807/4807 con PostgreSQL 16.4; ANEXO CVII |

## Log

- **L1 (2026-12-03):** Handoff 02 recibido verbatim. Decisión de diseño: versiones append-only como fuente de verdad y columnas `Product.Price*` como proyección de compatibilidad; se reporta como desviación consciente de la letra "nunca UPDATE en Product" porque migrar todos los lectores (Sales/Desktop/Web) excede este handoff y rompería las fases 04/06. El invariante testeado es la inmutabilidad de `ProductPriceVersion` y la creación de una versión por cambio.
- **L2:** SKU eliminado: se elige rechazo (`duplicate_sku_deleted`) sobre reactivación para no resucitar catálogo dado de baja desde un dispositivo.
- **L3:** Tasa: `ExchangeRateHistory` deja de ser una fila por día; la migración conserva la fila por fecha existente y le asigna `EffectiveAtUtc`/`CreatedAtUtc` desde `UpdatedAt`.
- **L4:** Deltas locales: además de las respuestas al push, el hub journaliza sus propios cambios. El writer de versiones emite `ProductPriceVersion` (precio, lote, identidad global) y `CatalogSyncJournal` emite `Product` (maestro) y `Category`. Product creation lleva `prices` con `versionSyncId`; las actualizaciones de maestro no llevan precios para no duplicar versiones en los dispositivos.
- **L5:** El correlativo de versión se resuelve con `MAX(VersionNumber)` + `PriceVersionCounter` + versiones pendientes del contexto. Así un contexto stale choca por xmin del producto (el test de concurrencia esperado) y no por el índice único de la versión. En flujos con el producto cargado fresco dentro de la transacción (factura proveedor, import, vinculación de variantes, alta) se omite la consulta para no romper el batching.
- **L6 (evidencia):** `dotnet build CommandCenter.slnx -c Release` 0/0. `dotnet test` con PostgreSQL 16.4 real en `TEST_POSTGRES_CONNECTION` (puerto 5433): 4807 superadas, 0 fallos. Migración real desde `AddSyncCore`: `CatalogSyncMigrationTests` 1/1. Snapshot de 1.100 productos: 11 páginas, 1.218.133 bytes serializados, 858 ms en SQLite in-memory.
- **L7 (commits):** `4cad5fc6` versiones/tasa; `568dcd9f` snapshot/dedupe/handlers; el commit de docs cierra el ANEXO CVII.
