# 2026-12-22 — Importación de listas de proveedor en Importación de productos (Desktop)

## 0. Contexto verificado

- La feature 06-E ya existe en el código: `Backend.API/Controllers/PriceListsController.cs` (`POST /api/price-lists/preview` multipart y `POST /api/price-lists/apply` JSON, Admin/Manager, `[RequireSecurityStampValidation]`), `Inventory.Module/Services/PriceListService.cs`, `Inventory.Module/Services/PriceList/PriceListFileParser.cs`, DTOs en `Core/DTOs/PriceListDtos.cs`, versiones en `Inventory.Module/Services/ProductPriceVersionWriter.cs`.
- El hub **instalado** (`C:\Program Files (x86)\Sistema POS Administrador\BackendAPI\Backend.API.exe`, 12/12 10:59) es anterior a 06-E: `POST /api/price-lists/preview|apply` con `X-Client-Version` devuelve **404**. El backend fuente sí los tiene (commits 36e3b5fe/3568bdfd y tests 22/22). El despliegue del hub nuevo lo hace el padre al final.
- La sección destino es la vista WPF `Desktop.Client/Views/ImportProductsView.xaml` / `Desktop.Client.Core/ViewModels/ImportProductsViewModel.cs` ("Importación y Exportación de Productos"), que hoy importa la plantilla de productos con `IProductImportService` (`Desktop.Client.Core/Services/IProductImportService.cs`, `ProductImportService.cs`, `ProductImportService.Parsing.cs`) y `POST api/products/bulk-import`. Esa importación existente NO se reemplaza.
- SDK .NET: `C:\Program Files\dotnet` no tiene SDK; el SDK está en `C:\Users\Amadeo\.dotnet` (`& 'C:\Users\Amadeo\.dotnet\dotnet.exe' --list-sdks`). Usar ese ejecutable o `DOTNET_ROOT=C:\Users\Amadeo\.dotnet`.
- `Product.SKU` **es** el código de barras (`Core/Entities/Product.cs:24`). `PriceListService.ResolveProduct` ya matchea por `Product.SKU` normalizado, por `SupplierProductCodes` (supplierId) y por barcode contra `Product.SKU` (`ByBarcode` se construye desde `product.SKU`).
- `PriceListService.PreviewAsync` hoy marca `sin match` las filas sin producto y no crea nada. `ApplyAsync` solo acepta `ProductId` existentes; revalida el piso actual, crea `ProductPriceVersion` con `Source=PriceList` y `BatchSyncId`, con lock asesor PostgreSQL y replay idempotente.
- Patrón de creación de producto + versión + journal: `Inventory.Module/Services/InventoryService.Import.cs` (nuevo producto, `SaveChanges`, `ProductPriceVersionWriter.AppendAsync(..., source, batchSyncId, createdBy, journal: false, resolveVersionNumberFromDatabase: false)`, `CatalogSyncJournal.EnqueueProduct(..., priceVersion: version)`), y `ProductPriceVersionWriter.cs`. `CatalogSyncJournal.EnqueueProduct(context, product, SyncOperation.Upsert, userId, categorySyncIds, priceVersion)`.
- Ejemplos: `docs/ejemplos/README.md` (no versionados; `.gitignore`); 3 Excel con encabezados en filas 10 (DROMEGA, `PRECIOUSD`), 3 (LLANOS, `Precio` USD, sin barcode) y 6 (TRUJILLO, `PRECIO VENTA $`, barcode).
- Tests relevantes: `CommandCenter.Tests/Unit/PriceListParserTests.cs`, `PriceListServiceTests.cs`, `PriceListsControllerTests.cs`, `ImportProductsViewModelTests.cs`, `ProductImportExportTests.cs`. `PriceListServiceTests` usa `TestDatabaseFactory.CreateInventoryDbContext()`.

## 1. Diseño backend (extender 06-E, aditivo)

DTOs (`Core/DTOs/PriceListDtos.cs`):
- `PriceListRowDto`: agregar `bool WillCreateProduct = false` (al final, default). Cuando la fila es creable: `WillCreateProduct=true`, `MatchMethod="Create"`, `ProductId=null`, `CurrentPriceUsd=null`, `SelectedPriceUsd=priceUsd`, `SkipReason=null`, `Name` de la lista, `Barcode`/`Code` de la fila.
- `PriceListPreviewDto`: agregar `int WillCreateRows = 0` (al final).
- `PriceListApplyItemDto`: agregar `string? Barcode = null, string? Code = null, string? Name = null, bool CreateIfMissing = false` (al final). `ProductId` sigue `int`; para crear viaja `ProductId=0`.
- `PriceListAppliedRowDto`: agregar `bool Created = false`.
- `PriceListApplyResultDto`: agregar `int CreatedCount = 0`.

`IPriceListService.PreviewAsync`: agregar `bool autoCreateMissing = false` (antes o después de `supplierId`, manteniendo compatibilidad interna; controller y tests actualizados). `PriceListsController.PreviewAsync`: `[FromForm] bool autoCreateMissing = false`. Default false: móvil 06-E sin cambios.

`PriceListService.PreviewAsync`:
- Para `product is null` con `autoCreateMissing`:
  - `identity = !string.IsNullOrWhiteSpace(row.Barcode) ? row.Barcode.Trim() : row.Code?.Trim()`; `name = row.Name?.Trim()`; precio válido (el mismo cálculo `priceUsd` y rango).
  - Si identity no vacía (<= 50 chars; truncar/validar) y name no vacío (<= 100 chars) y precio válido: `WillCreateProduct=true`, `MatchMethod="Create"`, `SelectedPriceUsd=priceUsd`, `WillCreateRows++`, sin `SkipReason`. (El contador `unmatched` puede seguir contando la fila; el preview móvil no usa estos campos.)
  - Si falta identity/name: mantener `SkipReason` existente (`Sin producto para el código o código de barras.` o mensaje claro de nombre).
- El resto del preview (piso actual, duplicados, Bs.S) sin cambios.

`PriceListService.ApplyAsync`:
- `ValidateApplyRequest`: aceptar items con `ProductId > 0` (actual) o `CreateIfMissing && ProductId <= 0` con identity (`Barcode` o `Code` no vacío) y `Name` no vacío y `PriceUsd` en rango; rechazar el resto con `ArgumentException` (mapea a 400).
- Agrupar: existentes por `ProductId` (max); nuevos por identity (barcode preferente, si no code; comparación exacta/trim; conservar max precio y primer nombre no vacío).
- Dentro de la transacción + advisory lock existentes (y después del replay):
  - Cargar productos/lookups (`LoadProductLookupsAsync` existente o consultas equivalentes). Para cada nuevo item: si la identity ya existe (por `ByBarcode`/`BySku` normalizado) aplicar al existente con la regla de piso actual (no crear duplicado); si no existe, crear.
  - Creación (patrón `InventoryService.Import.cs`, sin `async void`):
    - `Product`: `Name` = name truncado a 100; `SKU` = identity truncado a 50; `PriceUSD` = precio; `PriceRetailUSD` = precio; `PriceWholesaleUSD` = 0; `CostPriceUSD` = 0; `Cost` = 0; `ProfitMarginRetail/Wholesale` = 0; `ProfitPercentage` = 0; `PriceBsS` = `exchangeRate > 0 ? PricingCalculator.ToBsSCeiling(precio, exchangeRate) : 0m`; `StockQuantity` = 0; `LowStockThreshold` = 0; `ConversionFactor` = 1; `IsActive` = true; `Best` defaults del resto; `CreatedAt`/`UpdatedAt` = UtcNow (`SyncId` automático de la entidad).
    - `_context.Products.Add(product)`; `SaveChangesAsync` (Id); `ProductPriceVersionWriter.AppendAsync(_context, product, ProductPriceVersionSource.PriceList, batchSyncId: batchSyncId, createdBy: createdBy, journal: false, resolveVersionNumberFromDatabase: false, cancellationToken)`; `CatalogSyncJournal.EnqueueProduct(_context, product, SyncOperation.Upsert, createdBy, categorySyncIds: null, priceVersion: version)`; resultado `PriceListAppliedRowDto(..., PreviousPriceUsd=0, AppliedPriceUsd=precio, VersionSyncId=version.SyncId, VersionNumber=version.VersionNumber, SkipReason=null, Created=true)`.
    - `CreatedCount++`, `AppliedCount` lo cuenta (o ajustar el conteo existente para incluir creados).
  - Producto existente: mantener exactamente la lógica actual (set `PriceRetailUSD`/`PriceUSD`/`PriceBsS`; `AppendAsync` con `journal: true`; no-op si precio <= actual).
- Replay (`BuildReplayResultAsync`): las filas de versiones ya aplicadas; agregar `Created` (p.ej. `version.VersionNumber == 1` o el dato disponible) y `CreatedCount` coherentes; no romper los tests existentes de replay.
- Journal/auditoría/seguridad existentes (PriceList.Apply) se conservan.
- La UI móvil (`Mobile.Client/src/sync/documents.ts` `buildPriceListApplyItems`) no se cambia; los campos nuevos son opcionales. En `Mobile.Client/src/api/types.ts` agregar los campos opcionales (`willCreateProduct?: boolean`, `willCreateRows?: number`, `barcode?: string|null`, `code?: string|null`, `name?: string|null`, `createIfMissing?: boolean`, `created?: boolean`, `createdCount?: number`) para que TypeScript compile; `npm test` y `tsc --noEmit` deben seguir verdes.

Tests backend:
- `PriceListServiceTests` (agregar): preview con `autoCreateMissing=true` de fila desconocida con barcode+name => `WillCreateProduct`, `SelectedPriceUsd`, `WillCreateRows`; apply con `CreateIfMissing` crea `Product` (SKU=barcode, Name, precio, costo 0, stock 0), versión `Source=PriceList` v1 activa, `Created=true`, `CreatedCount=1`, journal `SyncChange`; segunda lista/segunda pasada con el mismo barcode matchea el producto creado y sube al mayor / no-op si es menor o igual; fila sin barcode (layout LLANOS) crea con SKU=code; fila sin nombre no se crea; `autoCreateMissing=false` mantiene el comportamiento actual (unmatched); replay; RBAC.
- `PriceListsControllerTests`: flag form `autoCreateMissing` y JSON con `createIfMissing`; 403 cajero; 400 inválidos.
- `PriceListParserTests`: sin cambios funcionales; los 3 layouts ya están.

## 2. Diseño Desktop (vista Importación de productos)

`IProductImportService` + `ProductImportService`:
- `Task<PriceListPreviewDto> PreviewPriceListAsync(string filePath, bool createMissingProducts, int? supplierId = null);`
- `Task<PriceListApplyResultDto> ApplyPriceListAsync(PriceListApplyRequestDto request);`
- Preview: `MultipartFormDataContent` con `file` (stream, filename), `autoCreateMissing` ("true"/"false") y `supplierId` opcional, `POST api/price-lists/preview`, `EnsureSuccessStatusCode`, `ReadFromJsonAsync<PriceListPreviewDto>`.
- Apply: `PostAsJsonAsync("api/price-lists/apply", request)`, `EnsureSuccessStatusCode`, `ReadFromJsonAsync<PriceListApplyResultDto>`.
- El `HttpClient` inyectado ya tiene base address/sesión (registro tipado existente); no cambiar la DI.

`ImportProductsViewModel` (CommunityToolkit MVVM, sin `MessageBox.Show`, usar `_dialogService`/`_filePicker`; sin lógica en code-behind):
- Nuevas propiedades: `CreateMissingProducts = true`; `PriceListPreview`; `PriceListRows` (`ObservableCollection<PriceListRowDto>`); `PriceListFileName`; `PriceListStatus`; `PriceListError`; `PriceListResult`; `HasPriceListPreview`; `CanApplyPriceList`; resumen legible (con producto / se crearán / sin match / para aplicar).
- Nuevos comandos:
  - `SelectPriceListFileCommand`: `_filePicker.PickFilePath("Seleccionar Lista de Precios de Proveedor", "Excel/CSV (*.xlsx;*.csv)|*.xlsx;*.csv|Excel (*.xlsx)|*.xlsx|CSV (*.csv)|*.csv")`; rechazar `.xls` con mensaje; `ProcessPriceListFileAsync(filePath)`.
  - `ProcessPriceListFileAsync`: `IsBusy=true`, `IsProgressIndeterminate=true`; `_importService.PreviewPriceListAsync(filePath, CreateMissingProducts)`; guardar preview/rows/file; `PriceListStatus` con counts; catch → `PriceListError` + `ShowError`; finally reset busy.
  - `ApplyPriceListCommand` (`CanExecute = CanApplyPriceList`): construir items: filas `WillCreateProduct` ⇒ `{ ProductId=0, PriceUsd=SelectedPriceUsd, Barcode, Code, Name, CreateIfMissing=true }`; filas con `ProductId > 0` y `SelectedPriceUsd > CurrentPriceUsd` ⇒ `{ ProductId, PriceUsd=SelectedPriceUsd }`; si no hay items → aviso "Nada que aplicar"; `BatchId=Guid.NewGuid()`; `FileName`, `FileHash`, `AppliedRate`, `SourceCurrency`; `ApplyPriceListAsync`; `PriceListResult`; `PriceListStatus` (`AppliedCount`/`CreatedCount`/`SkippedCount`); `WeakReferenceMessenger.Default.Send(new CatalogUpdatedMessage())`; `ShowInfo`; catch → `ShowError`; finally reset busy y notificar `CanApplyPriceList`.
  - `ClearPriceListCommand`: limpiar preview/rows/estado.
- `OnCreateMissingProductsChanged`: si hay archivo/preview, re-ejecutar el preview para reflejar "se creará" (o dejar un botón "Previsualizar de nuevo"; preferible refetch automático con guard para no solapar).
- El flujo existente de plantilla (`SelectFileCommand`, `ProcessDataCommand`, `CommitImportCommand`, `ExportCatalog`, `DownloadTemplate`, `ClearData`, `CanCommit`, pasos) debe quedar intacto.

`ImportProductsView.xaml`:
- Agregar una tarjeta visible en la misma vista (no reemplazar la plantilla): título "Lista de precios de proveedor (Excel/CSV)", descripción breve, botón "Cargar lista de precios" (`SelectPriceListFileCommand`), `CheckBox` "Crear productos faltantes por código de barras" (`CreateMissingProducts`, default true), `TextBlock` estado/error, y preview virtualizado (`PerformantDataGrid` o DataGrid con `VirtualizingStackPanel.IsVirtualizing="True"`/`Recycling`), columnas: Código, Código de barras, Nombre en lista, Producto, Actual USD, Lista USD, Seleccionado USD, Origen (`MatchMethod`/`Se creará`), Motivo (`SkipReason`); limitar height (~180–200) y scroll; botones "Aplicar lista de precios" (`ApplyPriceListCommand`) y "Limpiar" (`ClearPriceListCommand`); resumen del resultado. Mantener el layout existente (agregar RowDefinition/row y desplazar los `Grid.Row` de los hijos directos; el panel debe verse aun sin archivo de plantilla). Usar estilos existentes (`ImportCardStyle`, `SettingsPrimaryButtonStyle`, `SettingsSecondaryButtonStyle`, etc.), `AutomationProperties.AutomationId` razonables, sin code-behind nuevo.
- El drag&drop existente sigue siendo para la plantilla de productos; no romperlo.

Tests Desktop:
- `ImportProductsViewModelTests`: agregar tests con `Mock<IProductImportService>`/`IFilePicker` stub: `ProcessPriceListFileAsync` carga preview y counts; `ApplyPriceListCommand` construye items para existentes y para crear faltantes (barcode/code/name/CreateIfMissing) y llama `ApplyPriceListAsync`; `CreateMissingProducts=false` no incluye creables; `ClearPriceList`; errores muestran `ShowError` y no dejan `IsBusy`. Ajustar el mock/constructor si cambia la interfaz.

## 3. Verificación y ejemplos

- `& 'C:\Users\Amadeo\.dotnet\dotnet.exe' build CommandCenter.slnx -c Release` (0 errores/0 warnings).
- `& 'C:\Users\Amadeo\.dotnet\dotnet.exe' test CommandCenter.Tests/CommandCenter.Tests.csproj --filter "FullyQualifiedName~PriceList|FullyQualifiedName~ImportProducts"` y luego el suite completo (los 67 fallos PG sin `TEST_POSTGRES_CONNECTION` son línea base conocida; documentar).
- `npm test` y `tsc --noEmit` en `Mobile.Client` si se toca `types.ts` (usar `npx.cmd` o `node_modules/.bin`).
- Ejemplos reales: `docs/ejemplos/README.md` y los 3 `.xlsx` (no versionados). Verificar con un harness local/temporal (fuera de git, en `%TEMP%`) o test no versionado que el parser detecta los 3 layouts y que el preview/apply con auto-create produce los valores esperados (DROMEGA fila 12: `011264` / `733739001054` / `20.96`; LLANOS fila 4: `PHS260` / `3.00`; TRUJILLO fila 7: `060103111012` / `24.6446` / barcode `7795380043091`). No commitear los archivos reales.

## 4. Riesgos / límites

- El hub instalado sigue sin 06-E: el padre desplegará el backend nuevo (dotnet publish) y el Desktop compilado después; hasta entonces el panel Desktop recibirá 404 del hub actual.
- La versión de producto creada por la lista queda con `Source=PriceList`; el nombre desde la primera lista que crea el producto (las siguientes matchean por barcode/SKU y no renombran).
- Filas `MD LLANOS` sin barcode usan `SKU=code` (decisión para que el ejemplo funcione); documentarlo.
- No auto-crear por defecto en el móvil (flag `autoCreateMissing=false`); el Desktop usa el checkbox (default true) y muestra el preview antes de aplicar.
- Tests del Desktop no requieren PostgreSQL; los del backend usan el `TestDatabaseFactory` existente.
