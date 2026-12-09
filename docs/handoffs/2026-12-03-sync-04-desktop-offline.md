# Handoff 04 — Desktop WPF offline

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-03
**Sesiones:** 2–3 (separar: 04-A store/catálogo; 04-B ventas; 04-C edición de catálogo/facturas)
**Estado:** listo para implementar (depende de handoffs 02 y 03)
**Alcance:** `Desktop.Client` + `Desktop.Client.Core`: store local SQLite, sync client, modo offline y UI de estado.
**Lee primero:** plan maestro (D1–D14), handoffs 01–03.

---

## 1. Objetivo

Que la PC secundaria siga operando sin el hub: ver catálogo y listas completas, vender, y (04-C) crear productos y actualizar precios con facturas/listas. Al volver internet, sincroniza sin duplicar ni pisar cambios.

## 2. Arquitectura cliente

- Nuevo proyecto o capa `Desktop.Client.Core/Sync` con:
  - `ILocalStore` (SQLite, EF Core o Micro-ORM; elegir y documentar).
  - `ISyncClient` (push/pull/snapshot contra la API).
  - `OutboxStore` (append-only, `ClientChangeId`, estado, reintentos).
  - `SyncCoordinator` (background, reintentos con backoff, cancelación al cerrar).
- Los servicios actuales (`ISalesService`, `IInventoryService`, etc.) siguen siendo la fachada; se agrega una implementación local-first detrás de un flag `OfflineMode` para no romper el modo online actual.
- El modo online actual debe seguir funcionando sin regresiones; el modo offline es aditivo.
- `ServerBaseAddress` y el vínculo salen de `client_settings.json` (ya existe `ClientSettingsStore`).

## 3. 04-A — Store local + catálogo

- Schema SQLite: productos, categorías, listas/versiones de precio, settings, tasa, clientes mínimos, alias local→global.
- Primer arranque offline: si no hay snapshot, mostrar “vincular con el hub” y no permitir venta (sin catálogo no hay precios).
- Snapshot + deltas por cursor; reconstrucción verificable (checksum).
- UI: indicador de conexión (online/offline/sincronizando/pendientes), última sincronización y errores.

## 4. 04-B — Ventas offline

- Checkout local usando el mismo motor de precios/redondeo/tasa que hoy (no duplicar reglas; reutilizar servicios de dominio si es posible).
- Al confirmar: guardar venta + movimientos en transacción local, encolar en outbox y responder al cajero.
- Reintentos idempotentes; estado pendiente visible en historial local.
- Si el hub rechaza por conflicto de stock (setting apagado), mostrar cuarentena y acción (revisar/ajustar), nunca borrar la venta.
- Impresión: con facturación off no se imprime; respetar el switch.

## 5. 04-C — Edición de catálogo y facturas offline

- Alta/edición de producto offline: UUID local, encolado; al sincronizar el hub hace dedupe por SKU (handoff 02) y devuelve alias/merge.
- Actualización de precios por factura de proveedor o lista: crear **versión nueva** local y encolarla; nunca mutar la versión activa existente.
- `SupplierInvoice` offline: mantener el flujo actual de staging/confirmación, pero con IDs de sync y sin dependencia del hub. Si el flujo actual requiere validaciones server-side, listarlas y replicarlas localmente; si no es viable en una sesión, dejar 04-C como “solo precios manuales/listas” y separar facturas.
- UI de conflictos: merge de SKU (informativo), versión de precio activa (LWW con historial), producto LWW (mostrar auditoría).
- Regla: operaciones sensibles (usuarios, settings globales, precios masivos) siguen requiriendo online.

## 6. Tests

- `LocalStore_PersistsSnapshot_AfterRestart`.
- `OfflineSale_OutboxSurvivesRestart_AndSyncsOnce`.
- `SyncCoordinator_Backoff_OnHubUnavailable`.
- `ViewModel_ConnectionStatus_DoesNotBlockUiThread`.
- `ProductCreateOffline_MergedBySku_OnSync`.
- `PriceUpdateOffline_CreatesNewVersion_NoInPlaceMutation`.
- `OnlineMode_ExistingFlows_Unchanged` (regresión).
- Tests de ViewModel no bloqueantes (guía WPF).

## 7. Acceptance criteria

- [ ] PC secundaria arranca sin hub, muestra catálogo y precios completos.
- [ ] Vende offline, reinicia y la venta pendiente sigue ahí; al reconectar se aplica una sola vez.
- [ ] Crea producto/precio offline y el merge/versionado del hub no duplica.
- [ ] El modo online actual no cambia su comportamiento (tests existentes verdes).
- [ ] UI con estado de sync claro; sin bloqueos de UI thread.
- [ ] Build 0/0, `dotnet test`, tests WPF; ANEXO y commit por sub-sesión.

## 8. Fuera de alcance

- App móvil (handoff 06).
- Edición de usuarios/settings offline.
- Impresión de comprobantes.
- Sincronización P2P.

## 9. Checklist de cierre

- [ ] Probar con hub apagado/encendido y cortes de red.
- [ ] Verificar que el outbox no crece sin límite (purga de cambios confirmados).
- [ ] ANEXO + commits por sub-sesión en `V0.20-mobile-remoto`.
- [ ] Reportar límites del modo offline y validaciones que quedaron server-side.
