# 06-E — Escaneo de facturas y listas de precio en la app móvil

**Rama:** V0.20-mobile-remoto · **Base:** 180359e6 · **Entrega:** commits locales, sin push/PR/merge · **Runner:** dotnet test + npm test

**Objetivo:** que la app móvil suba facturas de proveedor (cámara/galería/PDF) y listas de precio Excel/CSV; el hub parsea, compara por SKU/código de barras y aplica el mayor precio como nueva `ProductPriceVersion`, con el precio activo como piso. Confirmación Admin/Manager, auditoría e idempotencia; la cola local sobrevive sin internet y nunca aplica sin hub.

## Specs

- **S1 (T0).** `docs/ejemplos/README.md` documenta los 3 Excel y 11 JPEG reales: hojas, fila de encabezado, columnas, valores esperados por línea y decisión de sanitización. Los archivos reales quedan **fuera de git** (`.gitignore`) hasta autorización del mantenedor; los tests usan fixtures sintéticos deterministas generados en código, nunca los datos reales.
- **S2 (parser hub, D2=A).** `POST /api/price-lists/preview` (multipart, Admin/Manager) acepta `.xlsx`/`.csv` ≤10 MB y rechaza `.xls` con mensaje claro. Detecta la hoja y la fila de encabezado (los layouts reales están en filas 10, 3 y 6), mapea código/nombre/código de barras/precio por keywords, elige la columna de precio de venta (prefiere USD/$; si es Bs.S normaliza a USD con la tasa efectiva del hub) y devuelve filas normalizadas con SKU/código, nombre, precio original, moneda, precio USD, producto enlazado, precio actual, máximo seleccionado, margen y motivo de omisión. Filas inválidas o sin match se marcan, no rompen el archivo.
- **S3 (comparación y aplicación).** El candidato incluye el precio activo actual y todas las filas del lote; se aplica el **máximo**, con el actual como piso: nunca se baja un precio. Si el actual ya es el máximo no se crea versión (no-op auditado). Cada precio aplicado crea una `ProductPriceVersion` nueva (`Source=PriceList`, `BatchSyncId`) y mueve el puntero activo; nunca `UPDATE` in-place de la versión anterior. `product.PriceRetailUSD` y la proyección legado `PriceUSD` quedan alineados; el mayorista no cambia. El journal `SyncChange` y el log registran usuario, lote, archivo y precios.
- **S4 (RBAC y zero-trust).** Solo Admin/Manager suben, previsualizan o aplican; Cajero recibe 403. El hub valida extensión, tamaño y precios (>0, ≤1.000.000); no confía en el móvil. `BatchId` idempotente: reintentar el mismo lote devuelve el resultado ya aplicado sin crear versiones nuevas.
- **S5 (captura y cola móvil).** Facturas: cámara (`expo-camera`) y selector de imagen/PDF; listas: selector `.xlsx`/`.csv`. Validación de extensión/tamaño en el móvil (mismos límites del hub; listas 10 MB). El archivo se copia al almacenamiento de la app y se encola en SQLite (`document_uploads`) con estado `pending/preview/error/applied`; si no hay red queda pendiente y se reintenta con el botón o al sincronizar. OCR/preview/aplicación requieren hub; la app no parsea Excel ni aplica precios localmente.
- **S6 (facturas móvil).** La app sube la factura a `POST /api/supplier-invoices/ocr-extract`, muestra líneas con confianza y producto enlazado por código de barras/SKU; permite enlazar una línea a un producto de la búsqueda local o crear el producto desde la línea, luego stage (`POST /api/supplier-invoices`) y confirm (`/{id}/confirm`) solo con líneas resueltas aprobadas. El costo/precio se aplica en el hub.
- **S7 (listas móvil).** La app sube el archivo a `preview`, muestra por SKU el precio actual, candidatos, seleccionado (máximo) y margen; el operador confirma y `apply` devuelve aplicados/omitidos. La UI muestra el historial de cargas con estado, reintento y descarte.
- **S8 (tests).** Backend: detección de encabezado en los 3 layouts (fixtures sintéticos), CSV, moneda Bs.S con tasa, duplicados por SKU (máximo), filas inválidas, comparación (actual mayor/igual/menor), aplicación (versión nueva, puntero, historial, no-op), replay idempotente, RBAC y validaciones. Móvil: cola offline, estados, payloads de preview/apply/OCR. E2E de hardware queda pendiente y se documenta.
- **S9 (cierre).** `dotnet build CommandCenter.slnx -c Release` 0/0, suite backend, `npm test` y `npm run typecheck` móvil; ANEXO en `docs/reporte.txt` y commits `feat(8.231+)` en `V0.20-mobile-remoto`. Sin push/PR/merge.
- **S10 (límites).** No se commitean datos reales de proveedores. `.xls` viejo, OCR manuscrito perfecto y E2E en teléfono real quedan fuera de esta sesión; se documentan como riesgos.

## Tasks

- **T0** (S1) — README de ejemplos, `.gitignore`, fixtures sintéticos. Route: inline. Status: done.
- **T1** (S2) — Parser hub + endpoint preview + tests. Route: inline. Status: pending.
- **T2** (S3,S4) — Apply con máximo/piso, versiones, idempotencia, RBAC + tests. Route: inline. Status: pending.
- **T3** (S5) — Dependencias móvil, tabla/cola `document_uploads`, API multipart, pantalla base. Route: inline. Status: pending.
- **T4** (S6) — OCR, preview de líneas, enlace/creación y stage/confirm móvil. Route: inline. Status: pending.
- **T5** (S7) — Preview comparativo y apply de listas en móvil. Route: inline. Status: pending.
- **T6** (S8,S9) — Tests, typecheck, build, ANEXO, commits. Route: inline. Status: pending.

## Log

- **L1 (2026-12-12):** Pedido del mantenedor (handoff 06-E, verbatim en `docs/handoffs/2026-12-12-sync-06e-mobile-escaneo-precios.md`). Alcance: Mobile.Client + endpoint/file-parse del hub si hace falta; no cambia desktop ni backend de ventas.
- **L2:** Inspección de `docs/ejemplos` (solo lectura, sin copiar datos al repo): DROMEGA hoja `Listado`, encabezado fila 10, `COD BARRAS/CODIGO/DESCRIPCION/PRECIO UNIT/PRECIOUSD` (USD 20.96 en fila 12); MD LLANOS hoja `Lista de Precios`, encabezado fila 3, `Codigo/Nombre/Precio` (3.00); TRUJILLO hoja `Hoja1`, encabezado fila 6, `CODIGO/PRODUCTO/PRECIO VENTA $/.../CODIGO DE BARRAS` (24.6446). El parser debe detectar encabezado y columna de precio, no asumir layout.
- **L3 (decisiones):** D2 = A (parser en hub, reutiliza ClosedXML ya presente). D3 = `.xls` rechazado; múltiples hojas se escanean y gana el mejor encabezado. D5 = Bs.S se convierte a USD con la tasa efectiva al previsualizar; el USD normalizado es el snapshot que se aplica. Precio de venta elegido: primera columna clara de precio de venta, prefiriendo USD/$ sobre Bs.S y sin columnas de descuento. El actual es piso (D1 resuelto).
- **L4:** Los ejemplos reales no se versionan; se agrega `docs/ejemplos/` al `.gitignore` y los fixtures de test se construyen con ClosedXML/CSV en memoria.
