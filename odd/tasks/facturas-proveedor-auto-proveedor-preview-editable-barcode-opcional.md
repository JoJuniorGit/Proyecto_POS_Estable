# Facturas de proveedor: proveedor automático, preview editable/manual y barcode opcional

Objective: en Facturas de Proveedores (Desktop) y Facturas (móvil 06-E), cargar imágenes sin exigir proveedor preseleccionado y detectarlo desde la imagen; permitir una vista previa editable/manual de líneas antes de confirmar (camino A, offline); y que el código de barras no sea obligatorio al crear un producto desde una línea de factura.
Branch: V0.20-mobile-remoto
Delivery strategy: ask-on-risk
Test runner: dotnet test (SDK en C:\Users\Amadeo\.dotnet) + mobile npm test/tsc

## Specs

S1. Pedido del mantenedor (texto literal): "camino A" — se implementa la captura manual asistida por imagen (offline): la foto/archivo se carga y se muestra; el OCR es best-effort; el operador puede agregar/editar líneas (nombre, cantidad, costo, código/barras) antes de confirmar; aplica a Desktop y móvil 06-E.

S2. Pedido del mantenedor (texto literal): "puedes hacer que el codigo de barras no sea obligatorio para registrar el producto desde esta seccion?" — Al crear un producto desde una línea de factura de proveedor, el código de barras es opcional. Si viene informado se mantiene la validación EAN/UPC (8–14 dígitos); si falta, el producto se crea con un SKU de respaldo (código de proveedor normalizado si existe; si no, un código generado único por factura/línea) y sin rechazar el alta. Aplica a backend, Desktop (CreateInvoiceProductDialog) y móvil.

S3. Pedido previo del mantenedor (texto literal): "puedes hacer que deje de pedir seleccionar un proveedor para cargar las imagenes y que lo detecte de la propia imagen?" — Cargar una imagen/PDF en Facturas de Proveedores ya no exige proveedor. El OCR se ejecuta sin proveedor; se usan `DetectedRif`/`DetectedSupplierName` para buscar un proveedor existente (RIF normalizado primero, luego nombre normalizado); si no existe, se crea desde los datos detectados (editables por el operador antes de confirmar) o se ofrece crearlo; recién entonces se hace el staging. El mismo comportamiento en el móvil 06-E.

S4. Pedido previo (texto literal): "no hay alguna forma de que auto detecte los productos (nombre unidades precio) para pasar a una lista editable de vista previa antes de cargarlos?" — El OCR sigue auto-detectando líneas; la vista previa del Desktop es editable (incluye agregar líneas manuales y funciona aunque el OCR devuelva 0 líneas); el móvil permite editar/agregar líneas en la vista previa antes de enviar a revisión, mostrando la imagen cargada. No se integra OCR con IA en línea (se eligió camino A).

S5. Con los ejemplos de docs/ejemplos (facturas manuscritas): se puede cargar la imagen sin proveedor, verla, agregar/editar líneas manualmente, asignar/crear el proveedor detectado y confirmar; el OCR local (Tesseract) sigue siendo best-effort (en las fotos de ejemplo devuelve 0 o texto ilegible).

S6. Verificación: tests-backend/Desktop/móvil; build Release 0/0 con -p:NuGetAudit=false; suite focal; typecheck móvil; ANEXO en docs/reporte.txt; commit local; despliegue backend/Desktop y APK móvil si el entorno lo permite.

## Tasks

- T1 | S2-S4 | delegated (worker) | Backend + Desktop: proveedor automático desde OCR, gate de proveedor fuera, preview editable/manual con agregar líneas y fallback OCR 0 líneas, barcode opcional + SKU de respaldo; tests | pending
- T2 | S1, S3-S4 | delegated (worker) | Mobile 06-E: proveedor automático, preview editable/manual (agregar/editar líneas + imagen), barcode opcional al crear producto; tests/typecheck | pending
- T3 | S5-S6 | inline (parent) | Build/test, ANEXO, commit, despliegue backend/Desktop y rebuild APK con certificado fijado, verificación con ejemplos | pending

## Log

L1. Mantenedor (2026-12-22): "camino A, puedes hacer que el codigo de barras no sea obligatorio para registrar el producto desde esta seccion?"
L2. Contexto previo: "puedes hacer que deje de pedir seleccionar un proveedor para cargar las imagenes y que lo detecte de la propia imagen?, no hay alguna forma de que auto detecte los productos (nombre unidades precio) para pasar a una lista editable de vista previa antes de cargarlos?"
L3. Decisiones: se elige camino A (offline, sin IA en línea); el barcode es opcional solo en el alta desde factura (se preserva la validación si viene); SKU de respaldo = supplierCode si existe, si no generado único; el proveedor detectado se puede editar/crear antes de confirmar.
L4. Corrección (2026-12-22, tras verificación independiente): (1) el SKU de respaldo del barcode vacío desempata colisiones contra todos los productos existentes con sufijo numérico (-2, -3, ...) truncando la base a 50 caracteres (backend + local-first), cubriendo re-resolución de la misma línea, dos líneas con el mismo código de proveedor y SKU preexistente; (2) el OCR ya no crea el proveedor automáticamente: auto-selecciona si coincide con uno existente o deja RIF/NIT y nombre detectados en campos editables en la vista previa Desktop (con imagen visible); el staging resuelve/crea el proveedor desde esos valores editados (nombre de respaldo solo si está vacío; RIF duplicado refresca la búsqueda); (3) límites documentados en el handoff: alta offline devuelve Id 0 y el sync no crea proveedores en el hub, código de proveedor/barcode de solo lectura tras el staging (`ConfirmLineDto` sin campos), y el OCR normal usa supplierId null/ignora la plantilla del proveedor preseleccionado (el diálogo de plantilla sigue disponible).
