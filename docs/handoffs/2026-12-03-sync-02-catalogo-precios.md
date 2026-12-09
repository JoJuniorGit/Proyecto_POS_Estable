# Handoff 02 — Replicación de catálogo, precios y tasa

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-03
**Sesiones:** 2
**Estado:** listo para implementar (depende del handoff 01)
**Alcance:** Backend .NET: snapshot/deltas de catálogo, versionado append-only de precios, dedupe por SKU, replicación de tasa.
**Lee primero:** plan maestro (D3–D5, D9, D11).

---

## 1. Objetivo

Que cualquier dispositivo reciba el catálogo y las listas de precio **completas** con un snapshot y luego deltas; y que los cambios de precio hechos en cualquier dispositivo se conserven como versiones sin pisarse.

## 2. Snapshot inicial

Incluye, en un único payload paginado o comprimido:

- Productos activos e inactivos (no `IsDeleted`), con `SyncId`, SKU, nombre, categoría(s), variantes, flags (`IsFractional`, `HasWholesale`, `IsGroupHeader`, etc.), stock actual (informativo) y `SyncId` de la versión de precio activa.
- Categorías y jerarquía.
- Listas de precio: retail, wholesale y cualquier lista configurada; precios en **USD** como referencia (seguir `pos-financial-integrity`).
- Setting `Inventory.AllowNegativeStock`, `Invoicing.Enabled` (de handoff 01).
- Tasa BCV vigente con `EffectiveAtUtc` y `Source`.
- Clientes mínimos para venta (si el móvil v1 los necesita; si no, excluir y documentar).

`GET /api/sync/snapshot?deviceId=` devuelve metadata (`snapshotVersion`, counts, checksum) y páginas. El cliente no se considera sincronizado hasta completar todas las páginas.

## 3. Precios versionados (D5)

Entidad nueva `ProductPriceVersion`:

| Campo | Nota |
|---|---|
| `Id` / `SyncId` | Guid |
| `ProductId` | FK int local |
| `VersionNumber` | correlativo por producto |
| `PriceUsd`, `PriceRetailUsd`, `PriceWholesaleUsd` | referencia USD |
| `ProfitMarginRetail`, `ProfitMarginWholesale` | snapshot |
| `RoundingRuleUsd`, `RoundingRuleCashBs` | snapshot |
| `Source` | Manual / SupplierInvoice / BulkImport / PriceList |
| `SourceRefSyncId` | factura o batch que la originó |
| `EffectiveAtUtc`, `CreatedAtUtc`, `CreatedBy` | |
| `BatchSyncId` | agrupa cambios masivos |

- `Product.ActivePriceVersionId` apunta a la versión activa; ese puntero es **LWW** con auditoría.
- **Nunca** `UPDATE` de `PriceUsd/PriceRetailUsd/...` en `Product`; migrar los valores actuales a la versión 1.
- Facturas de proveedor y actualización masiva crean versiones nuevas; no modifican la anterior.
- Las ventas existentes ya guardan snapshots; verificar que ninguna consulta recalcule historial con la tasa o el precio actual.

## 4. Dedupe por SKU (D9)

- Normalizar SKU (trim, mayúsculas, sin espacios internos) antes de comparar.
- En el hub, al aplicar un `Product` nuevo: si existe SKU activo, **no insertar**; responder `merged` con `globalSyncId`, registrar alias y dejar que la línea de factura se enlace con `LinkProductToLine`.
- Si el SKU existe pero está `IsDeleted`, decidir: reactivar o rechazar; documentar y testear.
- Nombre nunca es clave de dedupe; solo ayuda contextual.
- Emitir un cambio de tipo `ProductMerge` para que el dispositivo origen actualice su alias.

## 5. Tasa BCV (D11)

- Replicar la tasa como evento append-only (`ExchangeRateHistory` ya existe): `POST` interno crea fila y emite `SyncChange` con `EffectiveAtUtc`.
- El dispositivo usa la última tasa conocida y **siempre** guarda el snapshot de tasa en la venta.
- No recalcular ventas históricas con la tasa nueva.
- Validar que la tasa no sea `<= 0`; conflicto de dos tasas simultáneas: gana la de mayor `EffectiveAtUtc` (empate: mayor `CreatedAtUtc`), ambas quedan en historial.

## 6. Tests

- `Snapshot_Roundtrip_ReconstructsCatalogAndPricesExactly`.
- `Snapshot_Pagination_NoMissingOrDuplicatedProducts`.
- `PriceChange_CreatesNewVersion_WithoutModifyingPrevious`.
- `SupplierInvoicePriceUpdate_CreatesVersionPinnedToInvoice`.
- `BulkPriceUpdate_CreatesSingleBatch_AllOrNothing`.
- `DuplicateSku_IsMerged_AliasCreated_NoSecondProduct`.
- `DuplicateSku_DeletedProduct_PolicyDocumented`.
- `RateChange_ReplicatesWithEffectiveTimestamp_SaleKeepsSnapshot`.
- `SnapshotChecksum_DetectsCorruption`.

## 7. Acceptance criteria

- [ ] Un dispositivo nuevo obtiene catálogo + listas completas y puede mostrar precios sin internet.
- [ ] Dos cambios de precio al mismo producto producen dos versiones; ninguna se pierde; la activa es determinista.
- [ ] SKU duplicado no crea segundo producto; la factura queda enlazada.
- [ ] La tasa se replica y las ventas conservan su snapshot.
- [ ] Sin `UPDATE` in-place de precios; verificado por test.
- [ ] Build 0/0, `dotnet test` sin regresiones nuevas.
- [ ] ANEXO y commit.

## 8. Fuera de alcance

- Edición offline en clientes (handoffs 04/06).
- UI de conflictos.
- Importación de facturas de proveedor offline (handoff 04).
- Reportes.

## 9. Checklist de cierre

- [ ] Migración de precios existentes a versión 1 probada con datos reales de test.
- [ ] Verificar índices y performance del snapshot (>1k productos).
- [ ] ANEXO + commit en `V0.20-mobile-remoto`.
- [ ] Reportar tamaño del snapshot y tiempo de reconstrucción medido.
