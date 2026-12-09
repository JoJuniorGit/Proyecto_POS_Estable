# Handoff 04-C — Desktop: catálogo y facturas offline

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-09
**Sesiones:** 1–2
**Estado:** completado (2026-12-09); evidencia en ANEXO CXV y `odd/tasks/sync-desktop-catalogo-offline.md`
**Alcance:** `Desktop.Client` + `Desktop.Client.Core`: alta/edición de producto, precios y facturas de proveedor offline.
**Lee primero:** plan maestro (D5, D9), handoffs 02 y 04-B.

---

## 1. Objetivo

Que la PC secundaria cree/edite productos y actualice precios con facturas o listas sin hub, y que al sincronizar el hub aplique dedupe/versionado sin duplicar ni pisar historia.

## 2. Trabajo

### 2.1 Producto offline

- Alta/edición local con `SyncId` UUID y outbox.
- Al sincronizar, el hub deduplica por SKU normalizado (handoff 02); el cliente recibe `ProductMerge`/alias y actualiza su ID local.
- UI de merge: informar que el producto se fusionó, no crear un segundo.

### 2.2 Precios offline

- Cada cambio crea una `ProductPriceVersion` local nueva; nunca mutar la versión activa.
- Puntero a versión activa LWW con historial visible.
- Factura de proveedor/listas: crear versión/batch; si el flujo actual exige validaciones server-side, listarlas y replicarlas o diferir la confirmación (documentar).

### 2.3 Facturas de proveedor offline

- Mantener staging/confirmación actual, con IDs de sync y sin dependencia del hub.
- Al sincronizar, enlazar líneas al producto global (`LinkProductToLine`) o crear producto si no existe.
- Operaciones sensibles (usuarios, settings globales, precios masivos) siguen exigiendo online.

## 3. Tests

- `ProductCreateOffline_MergedBySku_OnSync`.
- `PriceUpdateOffline_CreatesNewVersion_NoInPlaceMutation`.
- `SupplierInvoiceOffline_ConfirmAndSync_LinksGlobalProduct`.
- `ProductMerge_UpdatesLocalAlias_NoDuplicate`.
- `SensitiveOperation_RequiresOnline`.
- Regresión del modo online.

## 4. Acceptance criteria

- [x] Producto creado/editado offline se sincroniza sin duplicado.
- [x] Precio offline crea versión nueva; la anterior se conserva.
- [x] Factura offline se enlaza o crea producto correctamente.
- [x] UI de merge/conflicto clara (aviso en el chip de sync; historial de precios en el diálogo).
- [x] Build 0/0, suite, tests nuevos; ANEXO y commit.

## 5. Fuera de alcance

- App móvil (handoff 06).
- Import/export masivo offline.
- Edición de usuarios/settings offline.

## 6. Checklist

- [ ] Probar merge con el mismo SKU creado en dos dispositivos (cubierto por
  `ProductMerge_UpdatesLocalAlias_NoDuplicate` y `ProductCreateOffline_MergedBySku_OnSync`;
  smoke manual con dos PCs pendiente).
- [x] Verificar que no haya `UPDATE` in-place de precios.
- [x] ANEXO + commit en `V0.20-mobile-remoto`.

## 7. Cierre (2026-12-09)

- Implementado: producto offline con outbox/merge, versiones append-only con historial,
  facturas con staging local y confirm diferido, replay idempotente contra el hub y guardas
  de operaciones sensibles.
- Evidencia: build Release 0/0; `DesktopOfflineCatalogTests` 6/6; regresión 04-A/04-B 27/27;
  suite completa 4797 passed / 67 failed (solo carril PostgreSQL sin conexión), 4864 total.
  ANEXO CXV.
- Límites: el costo no viaja en el protocolo; la factura offline aplica stock/precios recién
  al confirmar en el hub; OCR offline no soportado; re-vincular facturas del hub exige online.
- Commits: `251215d0` (catálogo/facturas), `0669b485` (tests) y el commit de documentación.
