# Importación de listas de proveedor en la sección Importación de productos

Objective: integrar en la vista WPF "Importación de productos" la carga de listas de precios de proveedor (Excel/CSV) con precio mayor y alta automática de productos faltantes por código de barras, funcionando con los tres Excel de ejemplo.
Branch: V0.20-mobile-remoto
Delivery strategy: ask-on-risk
Test runner: dotnet test (SDK en C:\Users\Amadeo\.dotnet; mobile: npm test)

## Specs

S1. Pedido del mantenedor (texto literal): "vamos con el punto 4 para agregar eso a la seccion llamada importacion de productos, y que funcione con los excel de ejemplo"

S2. Requisito previo del mantenedor (texto literal): "si alguna tiene algun medicamento no registrado en el sistema se registra usando un nombre de entre los que estan en las listas, sabiendo que es el mismo producto por el codigo de barras?"

S3. La vista Desktop "Importación de productos" (ImportProductsView / ImportProductsViewModel) debe ofrecer la importación de listas de precios de proveedor en Excel/CSV usando el parser del hub (06-E), sin reemplazar la importación de plantilla de productos existente. Debe previsualizar y aplicar el precio mayor tomando el precio activo actual como piso (nunca baja; si el actual es mayor o igual no crea versión), con versiones append-only Source=PriceList y RBAC Admin/Manager.

S4. Con la opción de crear faltantes activada (por defecto en la UI de importación de productos), una fila de la lista sin producto existente se registra usando el nombre de la lista y el código de barras como identidad del producto (SKU = barcode). Si la lista no trae código de barras (caso MD LLANOS), se usa el código de la lista como SKU. El mismo producto en otra lista se reconoce por código de barras/SKU (o código de proveedor si aplica); el precio aplicado es el mayor. Filas sin identidad o sin nombre no se crean. El flujo móvil 06-E conserva el comportamiento por defecto sin auto-creación (flag default false).

S5. Debe funcionar con los tres Excel de ejemplo de docs/ejemplos: INVENTARIO DROMEGA (encabezado fila 10, PRECIOUSD), MD LLANOS (fila 3, Precio USD, sin barcode) y TRUJILLO (fila 6, PRECIO VENTA $, barcode), con los valores esperados documentados en docs/ejemplos/README.md. Verificación con tests sintéticos de los 3 layouts y corrida local con los archivos reales (no versionados).

S6. Verificación: build Release 0 errores/0 warnings, tests nuevos y existentes relevantes en verde, typecheck móvil si se tocan tipos, ANEXO en docs/reporte.txt y commit local Conventional Commit en la rama actual (sin push).

## Tasks

- T1 | S3-S4 | delegated (worker) | Backend: preview/apply con auto-creación por barcode/código, DTOs aditivos, versión PriceList, journal y tests (unit + controller) | done (worker): `PriceListService` + DTOs/controller aditivos; 33/33 tests PriceList (service/controller/parser) verdes; mobile default `autoCreateMissing=false`
- T2 | S1, S3-S5 | delegated (worker) | Desktop: métodos de servicio HTTP de listas, VM y panel XAML en Importación de productos, tests de ViewModel | done (worker): `IProductImportService`/`ProductImportService` + panel `ImportProductsView` + VM; 25/25 tests `ImportProducts*` verdes; XAML compila Release 0/0
- T3 | S5 | delegated (worker) | Verificación con los 3 Excel de ejemplo (sintéticos y reales) y typecheck móvil | done (worker): harness temporal en `%TEMP%` con los 3 Excel reales (parser, preview auto-create, apply/match por barcode/código, replay) OK; `npm test` 37/37 y `tsc --noEmit` 0
- T4 | S6 | inline (parent) | Build/test, ANEXO, commit y despliegue del hub/Desktop si el entorno lo permite | pending

## Log

L1. Mantenedor (2026-12-22): "vamos con el punto 4 para agregar eso a la seccion llamada importacion de productos, y que funcione con los excel de ejemplo"

L2. Mantenedor (contexto previo, 2026-12-22): "si alguna tiene algun medicamento no registrado en el sistema se registra usando un nombre de entre los que estan en las listas, sabiendo que es el mismo producto por el codigo de barras?"

L3. Decisiones: el parser/apply existente es 06-E (PriceListsController/PriceListService, hub) y hoy el hub instalado no lo tiene desplegado; la UI destino es la vista WPF Importación de productos; el alta automática será un flag explícito (autoCreateMissing en preview, CreateIfMissing en items de apply) para no cambiar el flujo móvil; identidad preferente barcode y fallback code (MD LLANOS); nombre desde la lista (truncado a 100); producto nuevo con precio de lista, costo 0, stock 0, versión Source=PriceList y journal de catálogo.

L4. Worker T1-T3 (2026-12-22): RED observado por compilación (miembros nuevos ausentes) en tests backend y Desktop; luego GREEN. Backend: DTOs aditivos (WillCreateProduct/WillCreateRows/CreateIfMissing/Created/CreatedCount), preview con flag `autoCreateMissing` default false (móvil intacto; binding multipart verificado con form omitido -> 200/false), apply crea faltantes con SKU=barcode o code truncado a 50, Name truncado a 100, precio de lista, costo/stock/mayorista/márgenes 0, PriceBsS con tasa, versión PriceList v1 (`journal:false`, `resolveVersionNumberFromDatabase:false`) + `CatalogSyncJournal.EnqueueProduct`; match de existentes por barcode/SKU normalizado con piso actual; replay marca Created por v1 PriceList; validación de items create y tope de filas intactos; advisory lock/transacción conservados. Desktop: `PreviewPriceListAsync` multipart (`file`, `autoCreateMissing`, `supplierId` opcional) y `ApplyPriceListAsync` JSON; DIM en `IProductImportService` para no tocar dobles fuera de alcance; panel "Lista de precios de proveedor (Excel/CSV)" en `ImportProductsView` sin reemplazar la plantilla (checkbox default true, preview virtualizado, Aplicar/Limpiar, estados/errores vía IDialogService, re-preview al cambiar checkbox con guard, CatalogUpdatedMessage al aplicar). Móvil: `types.ts` con campos opcionales nuevos; `npm test` 37/37, `tsc --noEmit` 0. Evidencia .NET: `build CommandCenter.slnx -c Release -p:NuGetAudit=false` 0 errores/0 advertencias; focal `PriceList|ImportProducts` 104/104; suite completa 4861/4928 con los 67 fallos exclusivos del carril PostgreSQL sin `TEST_POSTGRES_CONNECTION` (línea base 06-E); el comando literal sin `-p:NuGetAudit=false` falla por NU1903 preexistente (`Microsoft.Bcl.Cryptography` 10.0.2) y Debug además exige `Backend.API/certs/pos-https.pfx` gitignored. Harness temporal `%TEMP%\pricelist-verify-20261222`: los 3 Excel reales parsean (hojas/filas/columnas de precio), preview auto-create marca filas desconocidas por barcode (DROMEGA/TRUJILLO) o code (LLANOS) con valores del README en parser (TRUJILLO 24.6446 raw; el servicio normaliza USD a 2 decimales por regla 06-E: 24.64), apply crea 3 productos (SKU=barcode/code, costo/stock 0, versión PriceList, 3 eventos Product), segunda lista matchea por barcode/código y conserva el mayor, replay no duplica. Sin cambios en `opencode.json` ni archivos no autorizados; no commit.
