# 2026-12-22 — Facturas de proveedor: proveedor automático, preview editable/manual y barcode opcional

## 0. Contexto verificado

- **Desktop Facturas de Proveedores** (`Desktop.Client/Views/SupplierInvoiceView.xaml`, `Desktop.Client.Core/ViewModels/SupplierInvoiceViewModel*.cs`):
  - “Cargar Factura (Archivo o Imagen)” (`LoadInvoiceCommand` → `ProcessFileAsync`, filtro `UnifiedInvoiceFileFilter` incluye png/jpg/jpeg/webp/bmp/tif/tiff/pdf). La rama imagen (`SupplierInvoiceViewModel.cs:438-455`) exige `SelectedSupplier` (“Proveedor requerido”) y llama `ScanOcrFileAsync`; `ScanOcrFileAsync` (`.Ocr.cs:168-215`) también exige `SelectedSupplier` (para id/plantilla). `CanScanInvoice`/`CanConfigureOcrScanner` exigen `SelectedSupplier`.
  - `ProcessOcrExtractionResultAsync` (`.Ocr.cs:218-260`): bloquea si filas sin name/code/barcode (`OcrMissingIdentifierMessage`), bloquea si `lines.Count == 0` (“El OCR no detectó líneas legibles…”), y si hay líneas llama `StagePreparedLinesAsync(lines, columnMapping: null, ocrSourced: true)`. `StagePreparedLinesAsync` (`.cs:542-563`) exige `SelectedSupplier` y manda `StageSupplierInvoiceRequestDto(SupplierId, ...)`.
  - `OcrExtractionResultDto` ya trae `DetectedRif`, `DetectedSupplierName`, `DetectedInvoiceNumber`, `DetectedExchangeRate`; `SupplierInvoiceViewModel` ya tiene `OcrDetectedRif/OcrDetectedSupplierName/OcrDetectedInvoiceNumber/OcrDetectedExchangeRate` y campos de cabecera `SupplierRifOrNit`/`SupplierCommercialName`.
  - `ISupplierInvoiceService` (`Desktop.Client.Core/Services/ISupplierInvoiceService.cs`) ya expone `GetSuppliersAsync()`, `CreateSupplierAsync(CreateSupplierRequestDto)`, `ExtractOcrAsync(filePath, supplierId, columnMapping, [ocrTemplate])`, `StageAsync`, `ConfirmAsync`, `CreateProductFromLineAsync`, `LinkProductToLineAsync`.
  - Las líneas OCR/staged ya son editables en la grilla (`Lines` / `SupplierInvoiceLineViewModel`); no hay comando “Agregar línea” manual.
  - `CreateInvoiceProductDialogViewModel` / `CreateInvoiceProductDialog.xaml` piden barcode para crear producto desde línea.
- **Móvil 06-E** (`Mobile.Client/src/ui/screens/DocumentsScreen.tsx`, `api/client.ts`, `sync/documents.ts`):
  - “Tomar foto” (`InvoiceCameraModal` con `expo-camera`) y “Foto o PDF” (`DocumentPicker` image/* + PDF) ya existen; `ocrExtract(file, supplierId?)` se llama sin proveedor.
  - `InvoicePreview` muestra chips de proveedor (selección obligatoria) y líneas OCR de solo lectura; `stageInvoice` exige `supplierId`; `InvoiceStagedPreview` permite Enlazar/Crear producto; `createProductFromLine` manda `barcode` al endpoint `create-product`.
  - `HubApi` tiene `getSuppliers()`; **no** tiene `createSupplier`; el backend sí (`POST /api/suppliers`, `SuppliersController.CreateAsync`). `SupplierSummaryDto` tiene los datos del proveedor (ver DTO en `Core/DTOs/SupplierInvoiceDtos.cs`).
  - `DocumentUpload` guarda el `previewJson` (OCR/stage) y el archivo local (revisar campos exactos en `db/store.ts`/`sync/documents.ts` para mostrar la imagen).
- **Backend** (`Inventory.Module/Services/SupplierInvoiceService.Creation.cs`):
  - `CreateProductFromLineAsync` exige `request.Barcode` con regex `^\d{8,14}$` y crea `CreateProductDto { SKU = barcode, Name, ... }`; el `CreateInvoiceProductRequestDto` (en `Core/DTOs/SupplierInvoiceDtos.cs`) tiene `Barcode`/`Name`.
  - El staging/OCR no exige barcode; `SupplierInvoiceService` acepta líneas con nombre o código (`IsReadableLine`).
  - Ejemplos reales (`docs/ejemplos`, 7 JPEG sueltos manuscritos + 3 en ZIP): el OCR Tesseract `spa+eng` devolvió 0 líneas en 5/7 y 7–12 líneas mayormente ilegibles en 2/7; la primera foto detectó RIF `J-50264127-0` (nombre distorsionado). Por eso camino A: manual/editable + OCR best-effort.
- Tests existentes: `CommandCenter.Tests/Unit/SupplierInvoiceOcrReviewTests.cs`, `SupplierInvoiceCreationTests.cs`, `SupplierInvoiceCreationDialogViewModelTests.cs`, `SupplierInvoiceClientTests.cs`, `SupplierInvoiceUnifiedIngestionTests.cs`, `SupplierInvoiceStagingTests.cs`, `CreateInvoiceProductRoundingTests.cs`, `SupplierInvoiceMatchingTests.cs`, etc.

## 1. Diseño

### A. Proveedor automático (Desktop + móvil)
- Quitar el gate de `SelectedSupplier` para cargar/OCR de imágenes: la rama imagen de `ProcessFileAsync` y `ScanOcrFileAsync` deben funcionar con `SelectedSupplier == null`; el OCR se llama con `supplierId: null` (sin plantilla/columnMapping; el parser genérico). `CanConfigureOcrScanner` (plantilla) sigue requiriendo proveedor.
- Tras el OCR, resolver proveedor (`ResolveSupplierFromOcrAsync`): normalizar RIF (`DetectedRif`) y buscar en `Suppliers` por RIF normalizado; si no, por nombre normalizado (`DetectedSupplierName` vs `CommercialName`); si hay match, `SelectedSupplier = match`. Si no hay match, auto-crear con `CreateSupplierAsync` usando el nombre/RIF detectados (nombre de respaldo si viene vacío, p.ej. “Proveedor detectado”); si el RIF detectado ya existe, no duplicar. Mostrar/editar el proveedor detectado (los campos de cabecera ya existen) antes de confirmar; el staging usa el `SelectedSupplier` resuelto/creado.
- Si el OCR falla/0 líneas, no bloquear la carga: mantener la imagen y permitir las líneas manuales (ver B).
- Móvil: al recibir el OCR, auto-seleccionar el proveedor por `detectedRif` (campos de `SupplierSummaryDto`) y luego por `detectedSupplierName`; si no existe, botón/acción para crear el proveedor con los datos detectados (agregar `createSupplier` en `HubApi` → `POST /api/suppliers` con `CreateSupplierRequestDto`), y quitar el requisito de chip para “Enviar a revisión” cuando ya hay proveedor resuelto. Si no hay proveedor detectable, permitir elegir/crear en la vista previa (sin bloquear la carga del archivo).

### B. Preview editable/manual (camino A, offline)
- **Desktop:** las líneas OCR/staged ya son editables; agregar comando “Agregar línea” (botón en `SupplierInvoiceView.xaml`) que añada una `SupplierInvoiceLineViewModel` en blanco editable (nombre, cantidad, costo, código proveedor, barcode opcionales) y permita stagear/confirmar aunque el OCR haya devuelto 0 líneas o filas incompletas. El mensaje de `OcrMissingIdentifierMessage` no debe impedir completar/agregar a mano: mostrar la advertencia y dejar editar; validar al confirmar/stagear. Cuando `lines.Count == 0`, no solo avisar: dejar la carga activa con la grilla vacía + “Agregar línea”.
- **Móvil:** la vista previa de la factura OCR debe permitir editar cada línea (nombre, cantidad, costo unitario, código proveedor, barcode) y “Agregar línea” manual; el estado editado es el que se envía en `stageInvoice` (mapear a `StageLineDto`/`buildStageLines`). Mostrar la imagen cargada (desde el archivo local del `DocumentUpload`) en la vista previa para copiar los datos de la factura manuscrita. Si el OCR devuelve 0 líneas, seguir mostrando la imagen + “Agregar línea” para cargar manualmente. El staging/confirm sigue requiriendo al menos una línea con nombre/código.

### C. Barcode opcional al crear producto desde la línea
- **Backend** (`SupplierInvoiceService.Creation.cs`): `CreateInvoiceProductRequestDto.Barcode` debe poder venir vacío/null. Si viene informado, mantener la validación EAN/UPC `^\d{8,14}$`; si viene vacío: `SKU` de respaldo = `line.SupplierCode` normalizado/trim (si existe y es válido como SKU <=50) o `INV-{invoiceId}-{lineId}` (único); el `CreateProductDto.SKU` = ese valor; `Name` obligatorio; no rechazar. Actualizar la línea (`Barcode` solo si vino; `ResolvedProductId`/estado) y registrar el alias de proveedor si aplica (mismo comportamiento que el alta actual).
- **Desktop** (`CreateInvoiceProductDialogViewModel`/XAML): barcode opcional; si está vacío permitir crear; si viene, validar 8–14 dígitos.
- **Móvil** (`DocumentsScreen`/`createProductForLine`): barcode opcional en el alta desde línea; si está vacío enviar `barcode: ""`/null y permitir crear; el backend resuelve el SKU de respaldo.

## 2. Tests
- Backend: `SupplierInvoiceCreationTests`/`CreateInvoiceProductRoundingTests` (barcode vacío crea con fallback; barcode válido se conserva; barcode inválido informado se rechaza; supplier code fallback; nombre obligatorio).
- Desktop: `SupplierInvoiceOcrReviewTests`/`SupplierInvoiceUnifiedIngestionTests`/`SupplierInvoiceCreationTests`/`SupplierInvoiceCreationDialogViewModelTests` (cargar imagen sin proveedor; OCR con supplierId null; auto-match por RIF/nombre; auto-create; 0 líneas no bloquea; agregar línea manual; stage/confirmar; barcode opcional en diálogo).
- Mobile: tests de `sync/documents` si se tocan builders; `npm test`/`tsc --noEmit`; los tests de UI si existen.
- No romper la importación tabular existente ni las pruebas actuales.

## 3. Verificación
- `& 'C:\Users\Amadeo\.dotnet\dotnet.exe' build CommandCenter.slnx -c Release -p:NuGetAudit=false` (0/0).
- `& 'C:\Users\Amadeo\.dotnet\dotnet.exe' test CommandCenter.Tests/CommandCenter.Tests.csproj -c Release -p:NuGetAudit=false --filter "FullyQualifiedName~SupplierInvoice|FullyQualifiedName~CreateInvoiceProduct"` y luego el suite completo (los 67 fallos PG sin `TEST_POSTGRES_CONNECTION` son línea base).
- `npm.cmd test` (37/37) y `px.cmd tsc --noEmit` en `Mobile.Client`.
- Prueba manual/harness con `docs/ejemplos` (7 JPEG; el primero RIF `J-50264127-0`; OCR best-effort; cargar sin proveedor; agregar líneas; confirmar). No commitear los archivos reales.

## 4. Límites
- El OCR local sigue siendo best-effort (Tesseract); no se integra IA en línea (decisión: camino A).
- El auto-create del proveedor usa el nombre/RIF detectados (pueden venir distorsionados en manuscritos); el operador debe poder corregir/editar el proveedor antes de confirmar.
- El APK móvil con estos cambios requiere rebuild con certificado fijado (lo hace el padre); el instalador no se regenera.
- **Offline local-first (deuda previa):** `LocalFirstSupplierInvoiceService.CreateSupplierAsync` devuelve un proveedor transitorio con Id 0 cuando el hub no responde y `PendingSupplierInvoiceSync` no crea proveedores en el hub al reejecutar el staging; el alta offline solo funciona si el proveedor ya existe en el hub. El OCR local también requiere conexión con el hub.
- **Código de proveedor / código de barras tras el staging:** `ConfirmLineDto` no tiene campos para esos identificadores; sus ediciones aplican solo en la vista previa previa al staging (después quedan de solo lectura). Las correcciones de nombre/cantidad/costo sí viajan en el confirm.
- **OCR normal sin plantilla:** el flujo de carga de imagen/PDF llama `ExtractOcrAsync` con `supplierId: null` (parser genérico) e ignora la plantilla del proveedor preseleccionado; la plantilla sigue disponible desde el diálogo de configuración del escáner OCR (`ConfigureOcrScanner`, que requiere proveedor). El proveedor detectado se auto-selecciona si coincide con uno existente; si no, queda en los campos editables RIF/NIT y nombre y se resuelve/crea recién al preparar la factura.
