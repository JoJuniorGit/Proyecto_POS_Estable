# Ganancias (Detal/Mayor) asociadas globalmente al producto

Objective: que los porcentajes de ganancia editados en una factura queden asociados al producto (igual que el C/U), persistidos al crear/confirmar y reutilizados desde cualquier factura o proveedor.
Branch: V0.20-mobile-remoto (base ba968514)
Delivery strategy: ask-on-risk
Test runner: C:\Users\Amadeo\.dotnet\dotnet.exe test (Release, -p:NuGetAudit=false)

## Specs

S1. Ganancias globales del producto en el flujo de facturas:
- `PreviewMatchesAsync` ya devuelve los márgenes efectivos del producto (`ProfitMarginRetail`/`ProfitMarginWholesale`, con fallback legacy a `ProfitPercentage` y Mayor=Detal si no tiene venta al mayor) y no depende del proveedor; se agenda/verifica con proveedor nulo.
- `StageAsync`/confirm ya usan los márgenes del producto y `ConfirmAsync` los persiste en el producto.
- Al crear producto desde una línea (`CreateProductFromLineAsync`) se persisten también los porcentajes de ganancia ingresados (antes el producto nacía con 0), igual que 8.249 hizo con el C/U; costo, precios y stock siguen aplicándose solo en confirm.
- `CreateInvoiceProductRequestDto` acepta `ProfitMarginRetail` y `ProfitMarginWholesale` opcionales. Backend valida 0..100000 y Mayor ≤ Detal; resuelve request ?? override de la línea ?? 0 (Mayor cae a Detal si falta) y persiste `ProfitMarginRetail`, `ProfitMarginWholesale`, `ProfitPercentage = retail` y `HasWholesale = wholesale != retail`.

S2. Desktop: los tres orígenes de creación de producto desde factura envían las ganancias vigentes de la línea en el request: confirmación directa del preview (`PreviewConfirm`), comando Crear Producto del staging (`Suppliers`) y creación desde el modal de actualización (`Links`). El tooltip de GANANCIA % indica que se asocia al producto y se aplica al confirmar. Cambiar producto en el preview sigue cargando los márgenes del producto elegido.

S3. Verificación: tests backend (crear producto persiste márgenes de línea y de request, rechaza inválidos sin efectos; preview con proveedor nulo devuelve márgenes; staging usa márgenes del producto; confirm persiste márgenes y otro preview los ve), tests Desktop (request de creación en preview directo 40/35 y en CreateProductCommand 20/10); build Release 0/0; suite completa 4964 OK / 67 PG baseline; hub no-single-file y Desktop single-file desplegados; ANEXO CXLIV; commits locales sin push.

## Tasks

- T1 | S1 | inline | DONE: `CreateInvoiceProductRequestDto` + `ProfitMarginRetail`/`ProfitMarginWholesale`; `CreateProductFromLineAsync` valida/calcula márgenes, los guarda en `CreateProductDto` (`HasWholesale`, `ProfitPercentage`) junto al C/U y calcula sugeridos con ellos | commit: 8.251
- T2 | S2 | inline | DONE: `PreviewConfirm` (40/35), `Suppliers.CreateProductCommand` (línea), `Links.UpdateLinkedProduct` (ancla) envían ganancias; tooltips GANANCIA % actualizados | commit: 8.251
- T3 | S3 | inline | DONE: tests Creation (línea 30/30, request 42.5/27.5, inválidos), Matching (preview sin proveedor 33/21, stage 33/21), Apply (confirm 38/24 visible en preview posterior), PreviewProductLink (create request 40/35), ClientTests (create command 20/10); build 0/0; full 4964 OK / 67 PG baseline; hub y Desktop desplegados; ANEXO CXLIV | commit: 8.251

## Log

L1. Pedido del mantenedor (verbatim): "haz lo mismo del c/u con los porcentajes de ganancia"
L2. Implementación: los márgenes ya vivían en Product y el confirm los persistía; se cerró la brecha de creación desde factura (antes el producto nuevo nacía con 0% de ganancia hasta confirmar) pasando las ganancias Detal/Mayor de la línea en `CreateInvoiceProductRequestDto` y persistiéndolas en `CreateProductFromLineAsync`, espejando el comportamiento global del C/U. Se agregó validación zero-trust (0..100000, Mayor ≤ Detal) y tests que prueban lectura sin proveedor, staging, persistencia al confirmar y visibilidad desde otra factura, más creación desde preview/staging.
L3. Verificación: build Release 0/0 (-p:NuGetAudit=false); focal 128 OK; full 4964 OK / 67 fallidos (5031; +9 tests vs 8.250; misma línea base PostgreSQL sin TEST_POSTGRES_CONNECTION). Hub desplegado no single-file: PosBackendService Running, /health 200 Connected, hashes Inventory.Module 291B45B9FA403B71A7CF6E2DFFE612A528F0F244D9620E16CA1311C3830FB98A, Core 19C8D53426AC21D066FAF0BC7D50551B2E822347CAFF5312F533CE9B614F9D52, Backend.API 77A28D1A0CD63CED512D131FC0B551FE27FFA240B12430E07A4F978355D20A1C; configs protegidas intactas. Desktop single-file desplegado con backup Desktop.Client.prev13.exe y hash A17306E4EF9C63C5F76C4ADED30268ADDDC3B2D6FB0A262C516A51E44F31A363.
L4. Límites: los márgenes siguen siendo campos del producto (`ProfitMarginRetail`/`ProfitMarginWholesale`); el default configurable 30% aplica solo a líneas nuevas/sin producto. Crear un producto con Mayor > Detal ahora falla en validación (coherencia comercial); productos existentes ya se validan al editarse en catálogo con la misma regla. ProductDialog no muestra aún C/U editable (pendiente de 8.250).
L5. Commits locales (sin push): db51f990 (feat(8.251) código+tests+feature doc) y commit de docs con ANEXO CXLIV en docs/reporte.txt referenciando db51f990.
