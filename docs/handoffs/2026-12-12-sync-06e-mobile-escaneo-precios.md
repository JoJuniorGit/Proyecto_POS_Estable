# Handoff 06-E — Escaneo de facturas y listas de precio en la app móvil

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-12
**Sesiones:** 2–3
**Estado:** listo para implementar; `docs/ejemplos` está vacío (T0)
**Alcance:** Mobile.Client + un endpoint/file-parse del hub si hace falta. No cambia la app desktop ni el backend de ventas.
**Lee primero:** handoffs 06, 04-C, 06-B/06-C, 07-C y `docs/MOBILE-DISTRIBUTION.md`.

---

## 0. Revisión de ejemplos (hallazgo)

- `docs/ejemplos/` existe pero **no tiene archivos**. No hay fixtures de facturas (imagen/PDF) ni listas Excel.
- No hay un endpoint que acepte un `.xlsx` crudo: `ProductsController.bulk-import` recibe JSON de productos; el desktop parsea Excel/CSV en cliente. `bulk-prices/preview|apply` también recibe JSON.
- OCR actual: `POST /api/supplier-invoices/ocr-extract` (multipart) acepta **png/jpg/jpeg/webp/bmp/tif/tiff/pdf**, máximo **20 MB**; no `.xlsx`. Devuelve `OcrExtractionResultDto`.
- Flujo existente: `POST /api/supplier-invoices` (stage), `/{id}/confirm`, `/{id}/lines/{lineId}/create-product|link-product`, plantillas OCR por proveedor. RBAC Admin/Manager.

**T0 obligatoria:** agregar a `docs/ejemplos/` al menos:
- 1 factura de proveedor en imagen/PDF con líneas, SKU/código de barras, costo y precio;
- 1 lista de precios `.xlsx` y 1 `.csv` con columnas documentadas (SKU, descripción, precio, moneda, proveedor, fecha);
- un README con los valores esperados por línea (para tests deterministas).

## 1. Objetivo

Que la app móvil pueda:
1. **Escanear/subes** facturas de proveedor (cámara/galería/PDF) y obtener líneas con productos y precios.
2. **Subir listas de precio Excel/CSV**, comparar precios por producto y **aplicar el más alto** como nueva versión de precio.
3. Hacerlo con confirmación del operador (Admin/Manager), auditado y sin bajar precios por accidente.

## 2. Diseño

### 2.1 Captura/upload (mobile)

- Facturas: `expo-camera` (captura), `expo-document-picker` (PDF/imagen), `expo-image-manipulator` (resize/compress para OCR).
- Listas: `expo-document-picker` con `.xlsx`, `.xls`, `.csv`.
- Validar extensión/tamaño antes de subir (mismos límites del hub: 20 MB OCR; Excel un límite propio, p. ej. 10 MB).
- Guardar el archivo en el store local y encolar `DocumentUpload` en el outbox; si hay internet, subir en el momento; si no, reintentar/sync.
- UI: pantalla “Facturas y precios” con historial de cargas, estado (`pendiente/parseada/confirmada/error`), preview y reintento.

### 2.2 Facturas: OCR + staging

- Online: subir a `POST /api/supplier-invoices/ocr-extract` con `supplierId`, `columnMapping` y plantilla OCR (si existe).
- Mostrar el preview de líneas; resolver producto por barcode/SKU (mismo criterio del desktop: `SupplierInvoiceService.Matching`); permitir crear/enlazar.
- Confirmar: `POST /api/supplier-invoices` + `/{id}/confirm` o el flujo de staging que corresponda; los costos/precios se aplican en el hub con `ProductPriceVersionWriter` (append-only).
- Offline: la factura queda en cola; OCR/staging/confirm exigen online (no inventar parse local).

### 2.3 Listas Excel/CSV: parseo y comparación

Dos opciones; elegir una antes de implementar:

- **A (recomendada): parseo en el hub.** Nuevo `POST /api/price-lists/parse` (multipart) que parsea Excel/CSV, valida columnas y devuelve filas normalizadas (SKU, precio, moneda, proveedor, fecha). El móvil solo sube el archivo; el hub aplica RBAC, auditoría y el mismo parser del desktop. Requiere un parser server-side.
- **B: parseo en el móvil** (SheetJS) y envío de filas JSON a `bulk-prices/preview|apply`. Menos backend nuevo, pero duplica el parser y puede divergir del desktop.

Reglas de comparación:
- Agrupar por SKU normalizado (y código de barras si existe).
- Recolectar todas las listas del **mismo lote de carga**.
- **Aplicar el mayor precio** por producto; si el precio activo actual es mayor, conservar el actual (no bajar precios sin confirmación explícita). Documentar esta interpretación.
- Mostrar preview: producto, SKU, precio actual, candidatos por lista, seleccionado (máximo), margen; el operador confirma.
- Aplicar como **nueva `ProductPriceVersion`** (`Source = PriceList`, `BatchSyncId`) y mover el puntero activo; nunca UPDATE in-place. Respetar 06-B (autenticidad) y 06-C (vigencia).
- Un producto desconocido: no crear automáticamente; marcarlo como “sin match” y ofrecer crear/enlazar (igual que facturas).

### 2.4 RBAC y seguridad

- Solo Admin/Manager pueden subir/aplicar facturas o listas; Cashier no.
- Validar MIME/extensión/tamaño en el hub (no confiar en el móvil).
- Auditar: archivo, hash, usuario, proveedor, lote, precios aplicados y versión creada.
- No permitir que el móvil aplique precios sin preview/confirmación; no aceptar precios negativos/cero.

### 2.5 Offline

- El archivo y la cola viven en SQLite; el parseo/OCR/aplicación requieren hub.
- Al volver internet: subir, parsear, mostrar resultado; si el usuario no está, dejar en `parseada` para confirmar.
- La venta offline no depende de esta feature; el catálogo/versiones siguen el sync normal.

## 3. Trabajo / tareas

1. T0: fixtures en `docs/ejemplos` + README de valores esperados.
2. T1: mobile document picker/cámara, validación, cola local, pantalla de carga.
3. T2: OCR/staging consume el endpoint existente; preview y resolución de productos.
4. T3: parser Excel/CSV (hub o mobile) + endpoint/comparación.
5. T4: preview de comparación y “aplicar el mayor” como nueva versión; idempotencia/auditoría.
6. T5: tests backend/mobile con los fixtures; E2E; docs y ANEXO.

## 4. Tests

- OCR de la factura fixture: líneas, SKU/barcode, costo/precio.
- Excel/CSV fixture: columnas, SKU, moneda; filas inválidas marcadas.
- Comparación: misma SKU en dos listas → max; actual mayor → se conserva; actual menor → sube.
- Aplicación: `ProductPriceVersion` nueva, puntero activo, historial; no UPDATE.
- RBAC: Cashier 403; Admin/Manager OK.
- Upload offline: cola persistente; reintento; parseo al reconectar.
- Archivo grande/extensión inválida: rechazo sin tocar catálogo.

## 5. Acceptance criteria

- [ ] El móvil escanea/sube la factura fixture y muestra líneas correctas.
- [ ] El móvil sube Excel/CSV y muestra la comparación por SKU.
- [ ] “Aplicar el mayor” crea versiones nuevas y conserva historial; nunca baja sin confirmación.
- [ ] Solo Admin/Manager; auditoría completa.
- [ ] Offline encola y reintenta; no aplica sin hub.
- [ ] Tests + E2E con los fixtures; ANEXO y commit.

## 6. Riesgos / decisiones abiertas

- **D1:** ¿el máximo incluye el precio actual (no bajar) o solo las listas del lote? Recomendado: máximo incluye el actual.
- **D2:** parser en hub (A) vs móvil (B). Recomendado A por consistencia.
- **D3:** `.xls` viejo/hojas múltiples/columnas variables; definir mapeo.
- **D4:** factura OCR con proveedor no identificado; template/column mapping.
- **D5:** moneda dual: la lista puede venir en USD o Bs.S; normalizar a USD con la tasa y snapshot, sin recalcular historial.
- **D6:** no confundir con la venta offline: el catálogo del cliente se actualiza por sync, no por esta feature.

## 7. Checklist

- [ ] T0 fixtures cargados y revisados.
- [ ] Decidir A/B y D1.
- [ ] Implementar T1–T5; tests con fixtures.
- [ ] ANEXO + commits en `V0.20-mobile-remoto`; no push/PR sin autorización.
