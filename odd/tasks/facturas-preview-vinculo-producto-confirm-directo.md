# Facturas de proveedor (Desktop): vínculo de producto en la vista previa y confirmación directa

Objective: quitar el paso "Preparar factura para revisión" del flujo OCR; en la vista previa de líneas leer el producto del catálogo con el que se vincula cada línea (para actualizar precios/existencias), permitir cambiarlo, mostrar/ocultar el vínculo según la casilla "Crear producto" y que "Confirmar y Procesar Factura" aplique los cambios directamente.
Branch: V0.20-mobile-remoto (base bb77cf07)
Delivery strategy: ask-on-risk
Test runner: C:\Users\Amadeo\.dotnet\dotnet.exe test (Release, -p:NuGetAudit=false)

## Specs

S1. Vista previa OCR: al leer el documento, cada línea muestra el producto del catálogo con el que se vincula (nombre/SKU/costo anterior/stock) y permite cambiarlo con el botón Cambiar. Por defecto se sugiere el match del hub (barcode/código proveedor/fuzzy); sin match queda como "Crear producto".
S2. Casilla "Crear producto" por línea en la vista previa: cuando está marcada, oculta el vínculo a producto existente (la línea crea un producto nuevo con nombre/código de la línea); cuando está desmarcada, muestra el producto vinculado y permite cambiarlo. Validación al confirmar: línea no-crear requiere producto vinculado; línea crear requiere nombre y barcode opcional válido (8-14 dígitos).
S3. Se quita el botón "Preparar factura para revisión" de la vista previa OCR. "Confirmar y Procesar Factura" funciona directo desde la vista previa: valida, resuelve/crea proveedor, crea el borrador staged con los vínculos explícitos, crea los productos nuevos marcados y confirma las líneas aprobadas en una sola acción, aplicando costos/márgenes/stock. El flujo tabular existente y el staging previo siguen disponibles.
S4. Backend: `StageLineDto` admite `LinkedProductId` (vínculo explícito) y `CreateNewProduct` (fuerza línea nueva sin auto-match). Nuevo endpoint `POST /api/supplier-invoices/match-preview` devuelve coincidencias por índice sin persistir (reusa matching de staging). MatchMethod `Manual` para vínculo explícito.
S5. Tests-first: backend preview/StageLineDto explícito; Desktop matcher (endpoint), aplicación de matches a líneas, Cambiar, checkbox Crear producto oculta/muestra vínculo, Confirm directo (staging+crear productos+confirm) y validaciones; suite focal y build Release 0/0; desplegar hub (no single-file) y Desktop local; ANEXO CXXXIV y commit local sin push.

## Tasks

- T1 | S4 | inline | DONE: Core DTOs `StageLineDto.LinkedProductId/CreateNewProduct` + `SupplierInvoiceMatchPreviewRequestDto`/`SupplierInvoiceLineMatchPreviewDto`; `MatchMethod.Manual`; `SupplierInvoiceService.ResolveLineMatchesAsync` reutilizado por `StageAsync` y `PreviewMatchesAsync`; endpoint `POST /api/supplier-invoices/match-preview`; 4 tests backend | commit: 8.241
- T2 | S1, S2, S3 | inline | DONE: Desktop `ISupplierInvoicePreviewMatcher` + client HTTP + LocalFirst; `SupplierInvoiceLineViewModel` con LinkedProduct*/CreateProduct/ApplyPreviewMatch/ApplyLinkedProduct y resumen; `ChangeLinkedProductCommand`; `ConfirmOcrPreviewAsync` (staging interno + CreateProductFromLine para nuevas + Confirm directo); XAML sin botón Preparar OCR, checkbox Crear producto y panel de vínculo/Cambiar; 6 tests desktop | commit: 8.241
- T3 | S5 | inline | DONE: build Release 0/0; focal SupplierInvoice|CreateInvoiceProduct 393 OK / 4 fallos PG baseline; full 4931 OK / 67 PG baseline; hub desplegado no single-file + Desktop single-file (prev5); ANEXO CXXXIV; commit local | commit: 8.241

## Log

L1. Pedido del mantenedor (verbatim): "vamos a quitar eso, las lineas que muestra al leer el documento deben permitir ver con que producto se vincula para actualizar precios y existencias (y poder cambiarlo), esto se mostrará o no dependiendo de si se marca la casilla "crear producto". y al confirmar y procesar se produzcan los cambios"
L2. Interpretación: "eso" = paso/botón "Preparar factura para revisión" del OCR; la vista previa debe mostrar el vínculo al producto del catálogo (con opción de cambiarlo), ocultarlo cuando se marca "Crear producto" por línea, y "Confirmar y Procesar Factura" debe hacer staging+creación de nuevos+vínculos+confirm en una sola acción.
L3. Tests: backend 4 nuevos (preview matches por índice sin persistir, match por barcode con supplier null, StageLineDto LinkedProductId explícito con MatchMethod Manual, CreateNewProduct sin auto-match) y Desktop 6 nuevos (aplicación de matches a preview, checkbox oculta/muestra vínculo, Cambiar producto existente y modo crear, confirm directo con staging+creación+confirm y solo aprobadas, bloqueo de línea sin vínculo, cliente HTTP match-preview). Build Release 0/0; focal 393 OK / 4 PG baseline; full 4931 OK / 67 PG baseline.
L4. Hub desplegado no single-file con endpoint nuevo; PosBackendService Running; /health 200. Desktop single-file publicado y copiado a DesktopClient con backup prev5 (hash A0589EAA01D0780F7B8C773096CCEAC369CF0E925C2E794DA032DF47D1762B70); appsettings/logs preservados.
L5. Límites: Cambiar en preview acepta un solo producto por línea (1:N sigue solo en staging previo); el preview matching y el OCR requieren hub en línea; si el hub cae entre preview y confirm el fallback offline de LocalFirst no conserva vínculos explícitos (limitación documentada); si falla el Confirm tras crear productos nuevos, quedan producto/borrador creados (igual que el flujo staged previo). Flujo tabular conserva su botón/etapa de staging.
L6. Commits locales (sin push): 7abab5d0 (feat(8.241) código+tests+feature doc) y commit de docs con ANEXO CXXXIV en docs/reporte.txt referenciando 7abab5d0.
