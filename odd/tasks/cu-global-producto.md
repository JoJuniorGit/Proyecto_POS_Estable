# C/U global asociado al producto (independiente del proveedor/factura)

Objective: guardar el C/U (cajas/unidades por paquete) en el producto para que se reutilice sin importar desde qué factura/proveedor se seleccione para actualizar, y persistirlo al crear un producto.
Branch: V0.20-mobile-remoto (base f2009a73)
Delivery strategy: ask-on-risk
Test runner: C:\Users\Amadeo\.dotnet\dotnet.exe test (Release, p:NuGetAudit=false)

## Specs

S1. `Product.UnitsPerPackage` nullable numeric(18,4) (migración `AddProductUnitsPerPackage`), expuesto en `ProductDto`, `CreateProductDto`, `UpdateProductDto`, mapeos `ProductMappingExtensions`/`ProductClientMapping` y preservado por `ProductDialogViewModel` al editar. Null = sin C/U global (fallback a factor recordado por proveedor o 1).
S2. Matching preview (`PreviewMatchesAsync`) devuelve `ConversionFactor = product.UnitsPerPackage` si tiene valor >0; si null cae al factor recordado de `SupplierProductFactors` (compatibilidad). No requiere proveedor seleccionado cuando el producto ya tiene C/U global.
S3. Staging: prioridad C/U explícito de la línea > `product.UnitsPerPackage` > factor recordado proveedor+producto > factor extraído >1 > 1. Confirm: `product.UnitsPerPackage = line.ConversionFactor` para productos existentes (actualiza el C/U global al confirmar cualquier factura); `CreateProductFromLineAsync` crea el producto con `UnitsPerPackage = line.ConversionFactor` y conserva el registro proveedor+producto.
S4. Tests: PreviewMatches devuelve C/U global 9 con supplierId null; Stage usa C/U global 9 sobre recordado 12; Confirm actualiza Product.UnitsPerPackage (2/12/1); CreateProductFromLine guarda UnitsPerPackage 12. Build Release 0/0; migración aplicada en hub; Desktop single-file desplegado; ANEXO CXLIII; commits locales.

## Tasks

- T1 | S1 | inline | DONE: `Product.UnitsPerPackage` nullable numeric(18,4); ProductDto/CreateProductDto/UpdateProductDto; mapeos `ProductMappingExtensions` y `ProductClientMapping`; `ProductDialogViewModel` preserva `UnitsPerPackage`; DbContext `HasPrecision(18,4)`; migración `20261223230000_AddProductUnitsPerPackage` + snapshot actualizado | commit: 8.250
- T2 | S2,S3 | inline | DONE: `PreviewMatchesAsync` usa `product.UnitsPerPackage` >0 con fallback a SupplierProductFactors; `ResolveLineConversionFactor` prioridad explícito > global producto > recordado proveedor > factor línea >1 >1; `Apply.cs` guarda `product.UnitsPerPackage = line.ConversionFactor` al confirmar; `CreateProductFromLineAsync` setea `UnitsPerPackage` del nuevo producto además de SupplierProductFactor | commit: 8.250
- T3 | S4 | inline | DONE: tests nuevos/actualizados (PreviewMatches C/U global9 con supplier null; Stage usa9 sobre recordado12; Apply guarda2/12/1 en Product.UnitsPerPackage; CreateProductFromLine guarda12); build 0/0; full 4955 OK/67 PG baseline; hub desplegado no single-file con migración (health 200); Desktop single-file prev12; ANEXO CXLIII; commits | commit: 8.250

## Log

L1. Pedido del mantenedor (verbatim): "hay alguna forma de hacer que el c/u quede asociado a un producto sin importar desde que factura se seleccione para actualizarlo?"
L2. Solución: agregar `Product.UnitsPerPackage` nullable (global por producto). El flujo de facturas lo lee en match-preview sin depender del proveedor y lo escribe al confirmar o al crear producto; si está null mantiene el fallback legacy por proveedor+producto.
L3. Verificación: build Release 0/0; full 4955 OK / 67 PG baseline (5022; +2 tests vs 8.249). Hub desplegado no single-file con migración AddProductUnitsPerPackage (Inventory 3627CE02..., Core 159024E5..., Backend 8F159B07..., PosBackendService Running, /health 200 Connected, configs protegidas intactas). Desktop single-file desplegado con backup prev12 y hash 1EB484EF48EB06F4D49CC21CBCE60F491DFDD567FA0E55C3CC08A8E91ED0BD4E.
L4. Límites: el C/U global es nullable; al confirmar una factura se estampa el factor final de la línea en el producto (incluye 1 si se resetea). ProductDialog no muestra aún un campo editable de C/U (se administra desde las facturas); los mapeos/sync offline no se ampliaron para este campo.
L5. Commits locales (sin push): 9c7f7dee (feat(8.250) código+migración+tests+feature doc) y commit de docs con ANEXO CXLIII en docs/reporte.txt referenciando 9c7f7dee.
