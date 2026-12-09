# Feature: Desktop catálogo y facturas offline (04-C)

Objetivo: alta/edición de producto offline, versiones de precio append-only y facturas de proveedor offline en `Desktop.Client` + `Desktop.Client.Core`, sin tocar móvil ni instalador.
Rama: `V0.20-mobile-remoto`. Entrega: ANEXO en `docs/reporte.txt` + commit. Sin push/PR/merge.
Runner: `dotnet build CommandCenter.slnx -c Release` (0/0) y `dotnet test`.

## Specs

- **S1.** Alta/edición local de producto con `SyncId` UUID y outbox. Al sincronizar, el hub deduplica por SKU normalizado (handoff 02); el cliente recibe `ProductMerge`/alias y actualiza su identidad local sin crear un segundo producto. UI de merge informativa.
- **S2.** Cada cambio de precio crea una `ProductPriceVersion` local nueva; nunca se muta la versión activa. El puntero activo es LWW (`EffectiveAtUtc`, desempate `CreatedAtUtc`) con historial visible.
- **S3.** Facturas de proveedor offline: staging/confirmación con IDs de sync y sin dependencia del hub durante la captura. Las validaciones server-side del confirm se preservan difiriendo la confirmación hasta que el hub esté disponible; al sincronizar se enlazan las líneas al producto global o se crea el producto si no existe.
- **S4.** Operaciones sensibles (usuarios, settings globales, precios masivos, hard delete) siguen exigiendo online.
- **S5.** Tests: `ProductCreateOffline_MergedBySku_OnSync`, `PriceUpdateOffline_CreatesNewVersion_NoInPlaceMutation`, `SupplierInvoiceOffline_ConfirmAndSync_LinksGlobalProduct`, `ProductMerge_UpdatesLocalAlias_NoDuplicate`, `SensitiveOperation_RequiresOnline`, regresión del modo online.
- **S6.** Build Release 0/0, suite al 100% (fallos ambientales de PostgreSQL documentados), ANEXO y commit en `V0.20-mobile-remoto`.
- **S7.** No tocar app móvil ni instalador. No push/PR/merge.

## Tasks

- T1 | S1,S2 | Store SQLite: alta/edición local, versiones append-only, historial, merge/alias y reescritura de referencias pendientes | inline | hecho (`SqliteLocalStore.CatalogWrites.cs`)
- T2 | S1,S2,S4 | `LocalFirstProductService`: fallback de escritura offline y operaciones sensibles online | inline | hecho
- T3 | S1,S2 | `SyncEngine`: push en dos fases (Producto antes que versiones/ventas), merge en resultado y refresco de snapshot ante stale | inline | hecho
- T4 | S3 | Facturas: staging local, confirmación diferida idempotente, replay contra el hub, caché de proveedores | inline | hecho (`SqliteLocalStore.SupplierInvoices.cs`, `LocalFirstSupplierInvoiceService.cs`, `PendingSupplierInvoiceSync.cs`)
- T5 | S1,S2,S3 | UI: aviso de merge, historial de precios y mensaje de factura pendiente de sync | inline | hecho
- T6 | S5,S6 | Tests nuevos, build Release, ANEXO y commit | inline | hecho (6/6 nuevos; ver L4)

## Log

- L1 (2026-12-09, pedido verbatim del mantenedor):
  > Pegá esto en la próxima sesión:
  > Leé completos docs/handoffs/2026-12-03-sync-00-plan-maestro.md y
  > docs/handoffs/2026-12-09-sync-04c-desktop-catalogo-offline.md (04-C).
  > Implementá SOLO 04-C: alta/edición de producto offline, versiones de precio
  > append-only y facturas de proveedor offline. 04-B ya está cerrado; no toques
  > la app móvil ni el instalador.
  > Seguí AGENTS.md: build Release 0/0, tests, ANEXO en docs/reporte.txt y commit
  > en V0.20-mobile-remoto. No push/PR/merge sin autorización.
  > Reportá archivos, tests, evidencia y riesgos.
- L2: Decisión de diseño para facturas offline. El confirm del hub (stock, perfiles
  monetarios, validación de tasa, alias de proveedor) no se replica localmente: se
  captura la factura en SQLite y se difiere el confirm hasta el próximo sync, donde
  se reejecuta stage→link→confirm con idempotencia y las validaciones server-side
  intactas. OCR sigue requiriendo hub; la ruta tabular parsea en el cliente y
  funciona offline. El stock de una factura offline entra recién cuando el hub
  confirma (no hay entidad de sync para movimientos de compra).
- L3: El costo de producto no viaja en el payload `Product` del protocolo de sync
  (solo precios/márgenes). Una edición offline de costo no se replica como costo;
  el precio resultante sí viaja como versión. Se documenta como límite.
- L4 (2026-12-09, evidencia): build Release 0/0 (SDK 10.0.404). 6/6 tests nuevos en
  `DesktopOfflineCatalogTests`; regresión 04-A/04-B 27/27. Suite completa: 4797 passed,
  67 failed, 4864 total; los 67 fallos son exclusivamente el carril PostgreSQL real sin
  `TEST_POSTGRES_CONNECTION` (misma línea base ambiental de cierres previos). ANEXO CXV
  en `docs/reporte.txt`. Sin PostgreSQL local no se pudo correr el carril PG en esta
  sesión; con PG 16.4 el total esperado es 4864/4864.
- L5: Commits `251215d0` (catálogo/facturas), `0669b485` (tests), `55f8e7d3` (docs) y
  corrección posterior del historial de precios (verificación de SKU local).
