# Handoff 04-C — Desktop: catálogo y facturas offline

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-09
**Sesiones:** 1–2
**Estado:** listo para implementar (depende de 04-B)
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

- [ ] Producto creado/editado offline se sincroniza sin duplicado.
- [ ] Precio offline crea versión nueva; la anterior se conserva.
- [ ] Factura offline se enlaza o crea producto correctamente.
- [ ] UI de merge/conflicto clara.
- [ ] Build 0/0, suite, tests nuevos; ANEXO y commit.

## 5. Fuera de alcance

- App móvil (handoff 06).
- Import/export masivo offline.
- Edición de usuarios/settings offline.

## 6. Checklist

- [ ] Probar merge con el mismo SKU creado en dos dispositivos.
- [ ] Verificar que no haya `UPDATE` in-place de precios.
- [ ] ANEXO + commit en `V0.20-mobile-remoto`.
