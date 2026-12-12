# Handoff 06-E — Escaneo de facturas y listas de precio en la app móvil

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-12
**Sesiones:** 2–3
**Estado:** implementado (2026-12-12); E2E hardware/APK y OCR manuscrito real pendientes
**Alcance:** Mobile.Client + un endpoint/file-parse del hub si hace falta. No cambia la app desktop ni el backend de ventas.
**Lee primero:** handoffs 06, 04-C, 06-B/06-C, 07-C y `docs/MOBILE-DISTRIBUTION.md`.

---

## 0. Revisión de ejemplos (2026-12-12)

`docs/ejemplos/` ya contiene material real (untracked; datos de proveedores):

- `INVENTARIO DROMEGA 04-12-26.xlsx`: hoja `Listado`, encabezado en la fila 10, ~4286 filas y 15 columnas: `COD BARRAS`, `CODIGO`, `NUEVO`, `DESCRIPCION`, `PRINCIPIOACTIVO`, `LAB`, `DIASCRED`, `DIASPT`, `PRECIO UNIT`, `OFERTA`, `PRECIOBS`, `PRECIOUSD`, `INVENTARIO`, `FEC LOTE`, `PEDIDO`.
- `MD LLANOS MAYOR 25-11-2026.xlsx`: hoja `Lista de Precios`; layout distinto (códigos/descripciones y precios; el parser debe detectar encabezado/columnas).
- `TRUJILLO LISTADO DE PRECIOS LAB SIEGFRIED AL 24-11-2026.xlsx`: hoja `Hoja1`; columnas `CODIGO`, `PRODUCTO`, `PRECIO VENTA $`, `PEDIDO`, `CODIGO DE BARRAS`, `PRINCIPIO ACTIVO`, `LOTE`, `FECHA VENCIMIENTO`, `DROGUERIA`, `PRECIO VENTA $ DESPUES DE DESCUENTO`, `TOTAL EN BS`, `TOTAL EN $`, `DESCUENTO ADICIONAL %`.
- 8 JPEG sueltos + 3 JPEG dentro del ZIP: fotos de facturas de proveedor (la primera es una factura manuscrita de Distribuidora Montaña Dorada, montos en Bs.S, líneas cantidad/descripción/unitario/total).
- Los ejemplos son heterogéneos: el parser Excel no puede asumir un layout fijo; el OCR debe tolerar manuscrito, foto inclinada y montos en Bs.S/USD.

**T0 actualizada:** los archivos ya están, pero faltan un README con valores esperados por línea, fixtures deterministas y decisión de sanitización/commit. No commitear los ejemplos reales sin autorización del mantenedor.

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
- **El candidato incluye el precio activo actual y todas las listas del lote.**
- **Aplicar el máximo**; el precio activo actual es un piso: nunca se baja un precio por una lista.
- Si el precio actual ya es el máximo, no se crea una versión nueva (no-op auditado); si una lista supera el actual, se crea la versión.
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

1. T0: README con valores esperados, fixtures deterministas y sanitización/decisión de commit de los 3 Excel y 11 JPEG existentes.
2. T1: mobile document picker/cámara, validación, cola local, pantalla de carga.
3. T2: OCR/staging consume el endpoint existente; preview y resolución de productos.
4. T3: parser Excel/CSV (hub o mobile) + endpoint/comparación; detectar encabezado/columnas por proveedor.
5. T4: preview de comparación y “aplicar el mayor” con el actual como piso; nueva versión; idempotencia/auditoría.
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
- [ ] “Aplicar el mayor” crea versiones nuevas y conserva historial; **nunca baja** (el actual es piso); si el actual es el máximo, no crea versión.
- [ ] Solo Admin/Manager; auditoría completa.
- [ ] Offline encola y reintenta; no aplica sin hub.
- [ ] Tests + E2E con los fixtures; ANEXO y commit.

## 6. Riesgos / decisiones abiertas

- **D1 resuelto:** el máximo incluye el precio activo actual; es piso y nunca se baja.
- **D2:** parser en hub (A) vs móvil (B). La heterogeneidad de los tres Excel hace recomendable **A**: un parser server-side con detección de encabezado/columnas y mapeo por proveedor.
- **D3:** `.xls` viejo, hojas múltiples y columnas variables; definir mapeo por proveedor y fallback.
- **D4:** factura OCR manuscrita; template/column mapping y revisión humana.
- **D5:** moneda dual: la lista puede venir en USD o Bs.S; normalizar a USD con la tasa y snapshot, sin recalcular historial.
- **D6:** no confundir con la venta offline: el catálogo del cliente se actualiza por sync, no por esta feature.
- **D7:** los ejemplos reales están untracked; decidir sanitización/commit antes de usarlos como fixtures.

## 7. Checklist

- [x] T0 fixtures cargados y revisados.
- [x] Decidir A/B y D1.
- [x] Implementar T1–T5; tests con fixtures.
- [x] ANEXO + commits en `V0.20-mobile-remoto`; no push/PR sin autorización.
- [ ] E2E en teléfono real (hardware/APK) — pendiente, ver sección 8.

## 8. Cierre (2026-12-12)

- Estado: implementado en `V0.20-mobile-remoto`; ANEXO CXXIV.
- Commits: `768ca96c` (T0 ejemplos/fixtures), `36e3b5fe` (parser/apply del hub), `3568bdfd` (movil), commit de cierre documental.
- D2: A (parser en el hub). D3: `.xls` rechazado, hojas multiples por mejor encabezado, tope 20.000 filas. D5: Bs.S a USD con la tasa efectiva al previsualizar. D1: actual es piso.
- Evidencia: build Release 0/0; 22 tests nuevos backend verdes; suite 4838/4905 con los 67 fallos del carril PostgreSQL real sin conexion; movil 37/37, typecheck 0, bundle Android 699 modulos/2.2 MB. Verificacion independiente: S1-S4 PASS; se corrigieron S5 (fallo de red vuelve a pending/reintenta) y S7 (margen visible). RDD nativo no disponible en OpenCode (unassessable).
- Limites: E2E en telefono real/APK pendiente, OCR manuscrito sin validar contra la foto, JSON OpenAPI versionado sin regenerar (tipos moviles manuales), factura sin hash de archivo en la auditoria.
