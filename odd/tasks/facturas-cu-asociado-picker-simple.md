# Facturas Desktop: C/U (factor) asociado al producto y botón Cambiar simplificado

Objective: asociar el factor C/U al producto seleccionado para actualizar (cargar el factor recordado del producto al sugerirlo/elegirlo y guardarlo al crear producto), renombrar FACTOR a C/U y simplificar el botón Cambiar para que solo seleccione el producto del catálogo a actualizar.
Branch: V0.20-mobile-remoto (base 8c6aaf65)
Delivery strategy: ask-on-risk
Test runner: C:\Users\Amadeo\.dotnet\dotnet.exe test (Release, -p:NuGetAudit=false)

## Specs

S1. Renombrar la columna `FACTOR` a `C/U` en la grilla de facturas y tooltip: C/U = cajas/unidades por paquete, asociado al producto seleccionado/nuevo.
S2. Factor asociado al producto seleccionado:
- `SupplierInvoiceLineMatchPreviewDto.ConversionFactor` opcional; `PreviewMatchesAsync` devuelve el factor recordado en `SupplierProductFactors` para proveedor+producto.
- `SupplierInvoiceLineViewModel.ApplyPreviewMatch` aplica ese C/U al producto sugerido; `ApplyLinkedProduct` recibe el C/U del producto seleccionado (1 si no tiene).
- Botón Cambiar abre `ProductPickerDialogViewModel` (selector simple de producto existente), obtiene el producto y su C/U recordado mediante `PreviewMatchesAsync` con `LinkedProductId`, y aplica el vínculo sin abrir el modal híbrido de creación/márgenes/redondeo.
- Al crear producto desde una línea, el C/U ingresado se persiste en `SupplierProductFactors` para el nuevo producto (`CreateProductFromLineAsync`).
S3. `StageLineDto.ExplicitConversionFactor` (opcional): el C/U editado por el usuario en la línea (`HasExplicitConversionFactor`) prevalece sobre el factor recordado en `StageAsync` (permite también volver a 1); sin edición se conserva el comportamiento previo (recordado o factor extraído >1). El parser de Excel marca explícito cuando viene columna C/U/Divisor.
S4. Tests backend/Dekstop: preview devuelve factor recordado; Stage explícito sobre recordado; CreateProductFromLine persiste factor del nuevo producto; picker simple carga producto+factor y no usa modal híbrido; cambio a producto sin factor deja C/U=1; ToStageLine envía C/U explícito; parsing C/U desde xlsx; build Release 0/0; hub y Desktop desplegados; ANEXO CXLII; commits locales.

## Tasks

- T1 | S2,S3 | inline | DONE: `SupplierInvoiceLineMatchPreviewDto.ConversionFactor` opcional; `PreviewMatchesAsync` devuelve factor de `SupplierProductFactors` (proveedor+producto); `StageLineDto.ExplicitConversionFactor`; `ResolveLineConversionFactor` prioriza C/U explícito sobre recordado (y permite volver a 1); `CreateProductFromLineAsync` persiste `SupplierProductFactor` del producto nuevo si C/U >1 | commit: 8.249
- T2 | S1,S2 | inline | DONE: `SupplierInvoiceLineViewModel.HasExplicitConversionFactor` (set en edición de texto), `ApplyPreviewMatch` carga factor del match, `ApplyLinkedProduct` recibe factor (1 si no hay); `ChangeLinkedProductAsync` usa `ProductPickerDialogViewModel` simple (inyecta `IProductService`/`ICategoryService`), obtiene producto y factor recordado vía `PreviewMatchesAsync` con `LinkedProductId`, sin modal híbrido ni modo crear; XAML encabezado `C/U` y tooltips; parser Excel detecta `C/U`/divisor/factor y marca `ExplicitConversionFactor` | commit: 8.249
- T3 | S4 | inline | DONE: tests backend (preview factor 12, Stage explícito 6 sobre recordado 12, CreateProduct persiste factor 12) y Desktop (picker simple aplica producto+factor12, producto sin factor deja1, ToStageLine envía C/U explícito 6, ApplyPreviewMatch carga factor6, parser C/U); build 0/0; XAML válido; full 4953 OK / 67 PG baseline; hub y Desktop desplegados; Excel encabezado Divisor→C/U; ANEXO CXLII; commits | commit: 8.249

## Log

L1. Pedido del mantenedor (verbatim): "haz que el 'factor' quede asociado al producto seleccionado para actualizar (que se asocie el valor que se ponga en caso de crear) y cambia el nombre a 'C/U', y simplifica el boton de cambiar para solo cambiar la selección de producto a actualizar"
L2. Implementación: el botón Cambiar abre el selector simple de productos existente (`ProductPickerDialogViewModel`), sin modal híbrido de creación/márgenes/redondeo; al elegir producto carga su C/U recordado por proveedor+producto y aplica producto/márgenes/C/U a la línea. Si el usuario escribe C/U (texto) se marca explícito y prevalece en staging/confirm; al crear producto desde la línea el C/U >1 se guarda en SupplierProductFactors. Los Excel de corrección renombraron la columna Divisor a C/U y el parser la autodetecta.
L3. Verificación: build Release 0/0; XAML válido; tests nuevos/actualizados (backend preview factor 12, Stage explícito 6 vs recordado 12, CreateProductFromLine persiste factor 12; Desktop picker simple, producto sin factor deja C/U=1, ToStageLine explícito, ApplyPreviewMatch factor 6, parser C/U) — full 4953 OK / 67 PG baseline (5020; +3 tests vs 8.248). Hub desplegado no single-file (hashes Inventory 5F4C8E1F..., Core 6BF9234D..., Backend 63EC121F..., health 200); Desktop single-file desplegado con backup prev11 y hash 1CE0640F84CA10E547AAEDB57A068C26B4FBB2E87ADE5BAC5DB3100998C4B938.
L4. Límites: el factor recordado es por proveedor+producto (tabla SupplierProductFactors existente); si no hay proveedor seleccionado en preview, el factor recordado no se puede consultar y queda 1 hasta elegir/confirmar; el picker simple exige exactamente un producto; el botón Actualizar de filas staged conserva el modal híbrido previo.
L5. Commits locales (sin push): 0485e05a (feat(8.249) código+tests+feature doc) y commit de docs con ANEXO CXLII en docs/reporte.txt referenciando 0485e05a.
