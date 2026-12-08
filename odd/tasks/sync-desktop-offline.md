# Feature: Desktop WPF offline — store local y catálogo (Handoff 04-A)

Branch: `V0.20-mobile-remoto` · Base: `fcb5bc78` · Delivery: `ask-on-risk` · Runner: `dotnet test` (SDK 10.0.404 user-local)

Implementa la sub-sesión **04-A** del handoff `docs/handoffs/2026-12-03-sync-04-desktop-offline.md`: store local SQLite, cliente de sync, snapshot/deltas de catálogo, catálogo y tasa offline-first, sesión offline y UI de estado. Las sub-sesiones 04-B (ventas offline) y 04-C (edición de catálogo/facturas) quedan planificadas y **no** se implementan en esta sesión.

## Specs

- **S1 — Store local SQLite.** `Desktop.Client.Core/Sync` expone `ILocalStore` sobre un archivo SQLite en `%LOCALAPPDATA%\ProyectoPOS\offline\local.db` (ruta override para tests). Esquema: productos, categorías y vínculos, versiones de precio, settings, tasa histórica, alias local→global y outbox append-only. Decimales persistidos como TEXT invariante. Sin EF Core ni migraciones: `CREATE TABLE IF NOT EXISTS` idempotente.
- **S2 — Snapshot completo y verificable.** El snapshot del hub se pagina con `GET /api/sync/snapshot`; el cliente acumula todas las páginas, verifica el `Checksum` canónico compartido (`SyncSnapshotChecksum`) y recién entonces reemplaza el catálogo en una transacción. Si el checksum no coincide, no se modifica el store y se reporta error. El cursor de pull queda en `ServerSequence`.
- **S3 — Deltas por cursor.** `GET /api/sync/pull` se aplica por `EntityType`: `Product` (upsert/delete), `Category`, `ProductPriceVersion` (append + activación LWW por `EffectiveAtUtc`/`CreatedAtUtc`), `SystemSetting` (LWW), `ExchangeRate` (append + tasa vigente), `ProductMerge` (alias). Los cambios propios del dispositivo se ignoran por `ClientChangeId` presente en el outbox.
- **S4 — Catálogo offline-first sin regresiones.** `LocalFirstProductService` y `LocalFirstCategoryService` delegan en los servicios HTTP actuales y solo caen al store ante fallas de transporte (conexión rechazada, timeout, 503 de resiliencia). Los errores de negocio (400/401/403/404/409) se propagan sin tocar el store. `OnlineMode_ExistingFlows_Unchanged` lo cubre.
- **S5 — Tasa offline-first.** `LocalFirstExchangeRateService` devuelve la última tasa del snapshot/deltas cuando el hub no responde. `SaveRateAsync` y `SyncBcvAsync` siguen siendo operaciones sensibles: sin hub lanzan un error explícito y nunca se encolan.
- **S6 — Vínculo por dispositivo.** `ClientAppSettings` incorpora `SyncDeviceId` y `SyncDeviceName`. El cliente de sync usa `deviceId` del archivo; sin ID el estado es `Unlinked` y no se intenta sincronizar. El registro del dispositivo pertenece al handoff 05: esta sesión no crea endpoints ni filas `SyncDevice` en el hub. El estado `Unlinked` se muestra como “Sin vincular con el hub”.
- **S7 — Coordinador de sync.** `SyncCoordinator` corre en background con backoff exponencial + jitter, cancelación al cerrar, un solo ciclo a la vez y eventos de estado (`Unlinked`, `Syncing`, `Synced`, `Offline`, `Error`) con pendientes, última sync y último error. Purga los cambios confirmados del outbox (retención de 7 días) para que no crezca sin límite.
- **S8 — UI de estado no bloqueante.** `SyncStatusViewModel` traduce el estado del coordinador a un chip visible en la ventana principal (online/offline/sincronizando/pendientes/sin vincular), última sync y error en tooltip. Las actualizaciones se marshalean con `IDispatcherInvoker`; el handler de eventos no hace I/O.
- **S9 — Arranque sin hub con sesión cacheada.** Un token DPAPI válido (expiración y claims ya validados localmente) conserva la sesión solo si el hub no responde por red/timeout. Un 401/403 sigue cerrando la sesión. Sin token válido el login sigue requiriendo el hub.
- **S10 — Journal de sync completo (defecto 02 corregido).** Los cambios de `Product` y `ProductPriceVersion` originados en el push de un dispositivo se journalizan con el payload aplicado completo (precios, márgenes, reglas, flags, categorías), no con un resumen canónico. Sin esto, un segundo dispositivo no puede reconstruir precios al pullear. Se agrega test de regresión de roundtrip push→pull.
- **S11 — Tests exigidos.** `LocalStore_PersistsSnapshot_AfterRestart`, `Snapshot_Roundtrip_ReconstructsCatalogAndPrices_WithChecksum`, `Snapshot_ChecksumMismatch_LeavesStoreUntouched`, `SyncPull_AppliesCatalogDeltas_AndAdvancesCursor`, `SyncPull_SkipsOwnChanges`, `SyncCoordinator_Backoff_OnHubUnavailable`, `SyncCoordinator_PurgesAcknowledgedOutbox`, `ViewModel_ConnectionStatus_DoesNotBlockUiThread`, `OnlineMode_ExistingFlows_Unchanged`, `UserService_CheckSessionStatus_PreservesCachedSession_OnTransportFailure_ButNotOn401`, `CatalogPush_Roundtrip_PreservesPricesForOtherDevices`.
- **S12 — Cierre.** Build `0/0`, suite completa sin regresiones nuevas; ANEXO CIX en `docs/reporte.txt`; commits `feat(8.216)` en `V0.20-mobile-remoto`. 04-B/04-C quedan listados como pendientes con sus dependencias.

## Assumptions / decisions

- **A1:** 04-B y 04-C no se implementan en esta sesión. El handoff las separa explícitamente y la venta offline requiere el carrito local completo, caja/día de negocio y decisión sobre caja chica; hacerlo a medias rompería integridad financiera.
- **A2:** El acceso a datos del cliente usa `Microsoft.Data.Sqlite` directo con SQL explícito y mapeo a DTOs de `Core`. El catálogo offline se ordena y pagina en memoria (los volúmenes de una base local lo permiten), evitando el orden lexicográfico de decimales como TEXT.
- **A3:** Los `int Id` del catálogo offline son IDs locales de SQLite, disjuntos de los IDs del hub. La caída al store solo ocurre cuando el hub no responde; no se mezclan dentro de una misma operación. El mapeo `local→global` se persiste por `SyncId` para 04-B/04-C.
- **A4:** El registro y la revocación de `SyncDevice` son del handoff 05. Sin `SyncDeviceId`, la app funciona online igual que hoy y muestra “Sin vincular” en el indicador; los tests de sync usan un transporte falso/pre-creado.
- **A5:** Los cambios de settings hechos offline siguen bloqueados (operación sensible, D14); el store solo recibe settings por snapshot/pull.
- **A6:** La purga del outbox solo elimina filas `acknowledged` con antigüedad mayor a 7 días. Las filas `pending`/`conflict`/`rejected` se conservan para revisión.
- **A7:** La tasa offline se usa para mostrar precios y (04-B) para snapshots de venta; ninguna consulta histórica se recalcula con la tasa nueva.
- **A8:** La corrección del journal (S10) se limita a completar payloads existentes; no cambia firmas de API ni políticas de aplicación.

## Tasks

| ID | Specs | Route | Status | Evidence |
|---|---|---|---|---|
| T1 | S1,S2 | inline | done | `SqliteLocalStore` con esquema idempotente, snapshot transaccional y checksum; `LocalStore_PersistsSnapshot_AfterRestart`, `Snapshot_Roundtrip_ReconstructsCatalogAndPrices_WithChecksum`, `Snapshot_ChecksumMismatch_LeavesStoreUntouched` |
| T2 | S3 | inline | done | Aplicación de deltas Product/Category/PriceVersion/Setting/ExchangeRate/ProductMerge + cursor y skip de outbox; `SyncPull_AppliesCatalogDeltas_AndAdvancesCursor`, `SyncPull_SkipsOwnChanges` |
| T3 | S6,S7 | inline | done | `SyncApiClient`, `SyncEngine`, `SyncCoordinator` (hosted), backoff con jitter y purga de confirmados; `SyncCoordinator_Backoff_OnHubUnavailable`, `SyncCoordinator_PurgesAcknowledgedOutbox` |
| T4 | S4,S5 | inline | done | `LocalFirstProductService`, `LocalFirstCategoryService`, `LocalFirstExchangeRateService`; `OnlineMode_ExistingFlows_Unchanged` |
| T5 | S8,S9 | inline | done | `SyncStatusViewModel` + chip en `MainWindow`, sesión tolerante a hub caído; `ViewModel_ConnectionStatus_DoesNotBlockUiThread`, `UserService_CheckSessionStatus_...` |
| T6 | S10 | inline | done | Payload completo de `Product`/`ProductPriceVersion` en el journal + identidad del evento de versión; `CatalogPush_Roundtrip_PreservesPricesForOtherDevices` |
| T7 | S11,S12 | inline | done | Build 0/0; suite 4831/4831 con PostgreSQL 16.4; ANEXO CIX; commits `f9f5f0c5`, `51963395`, `f0e5a237` |

## Log

- **L1 (2026-12-08):** Handoff 04 recibido verbatim. Dependencias 02/03 implementadas (ANEXOS CVII–CVIII). Se acota la sesión a 04-A según la separación del propio handoff.
- **L2:** Hallazgo de dependencia: no existe endpoint de registro de `SyncDevice` (pertenece al handoff 05). El cliente queda listo para operar con un `deviceId` configurado y los tests usan un transporte falso; se documenta como límite de la sesión.
- **L3:** Hallazgo de defecto en handoff 02: `ProductPriceVersionSyncHandler` y `ProductSyncHandler` journalizaban un resumen canónico sin precios; un segundo dispositivo no podía reconstruir la versión al pullear. Se corrige el payload journalizado y se agrega test de roundtrip push→pull (`f9f5f0c5`). Además, el evento de versión usaba `product.SyncId` como `EntitySyncId`; ahora usa el `SyncId` de la versión.
- **L4:** Decisión de alcance: 04-B (ventas offline) y 04-C (edición/facturas) quedan para sesiones siguientes. La UI de esta sesión no habilita venta offline; el POS informa el estado offline y el primer arranque sin snapshot exige vínculo.
- **L5:** Store SQLite con `Microsoft.Data.Sqlite` directo (sin EF ni migraciones), WAL + `busy_timeout`, decimales TEXT invariantes y orden/paginación en memoria. El archivo vive en `%LOCALAPPDATA%\ProyectoPOS\offline\local.db`; la ruta es inyectable para tests.
- **L6:** Los IDs `int` del catálogo offline son locales (autoincrement) y disjuntos de los del hub. La caída al store solo ocurre ante fallas de transporte y con snapshot completo; los errores de negocio se propagan. Mezclar IDs online/offline dentro de una misma sesión queda fuera de 04-A y se resolverá en el carrito local de 04-B.
- **L7:** La sesión cacheada se conserva solo ante hub inalcanzable/timeout (incluye 502/503/504/408). Un 401/403 o un 500 siguen cerrando/reportando como antes; el 401 lo maneja además `UserSessionHeaderHandler`.
- **L8 (evidencia):** `dotnet build CommandCenter.slnx -c Release` 0/0. `dotnet test` con PostgreSQL 16.4 en `TEST_POSTGRES_CONNECTION` (puerto 5433): 4831 superadas, 0 fallos, 0 omitidas (2 m 13 s). Nuevos tests: 11 (store/snapshot/pull/coordinador/UI/sesión/journal). Commits: `f9f5f0c5` (journal), `51963395` (store+sync), `f0e5a237` (offline-first+UI).
- **L10 (smoke):** `Desktop.Client.exe --e2e` con el runtime .NET 10 user-local arrancó, mostró MainWindow, inició el Generic Host y creó `%LOCALAPPDATA%\ProyectoPOS\offline\local.db` sin crash ni warnings. El host de sync queda en `Unlinked` (sin `SyncDeviceId`) como se esperaba.
- **L9:** Pendiente para 04-B/04-C: push real del outbox, carrito/checkout local con caja y día de negocio, alta/edición de producto y versiones de precio offline, UI de conflictos, y registro de dispositivo (handoff 05). El `SyncCoordinator` ya purga confirmados y expone el pendiente para esas fases.
