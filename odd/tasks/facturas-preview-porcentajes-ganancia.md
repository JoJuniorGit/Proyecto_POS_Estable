# Facturas Desktop: columna editable de porcentajes de ganancia en las líneas

Objective: agregar un espacio en la grilla de líneas para escribir los porcentajes de ganancia (Detal y Mayor), tomando ancho de la columna PRODUCTO, y asegurar que esos porcentajes se apliquen al confirmar.
Branch: V0.20-mobile-remoto (base a04ada1d)
Delivery strategy: ask-on-risk
Test runner: C:\Users\Amadeo\.dotnet\dotnet.exe test (Release, -p:NuGetAudit=false)

## Specs

S1. La grilla de facturas (Desktop `SupplierInvoiceView`) agrega una columna "GANANCIA %" con dos campos editables por línea: Detal y Mayor (`MarginRetailText` / `MarginWholesaleText`). El ancho se toma de PRODUCTO: reducir su Width/MinWidth (p. ej. de 2*/230 a 1.5*/190) y dar ~150 px a GANANCIA %.
S2. Los campos aceptan coma o punto decimal, se normalizan a 2 decimales, no aceptan negativos ni valores > 100000 y marcan borde rojo si el texto no vacío es inválido. Quedan habilitados solo si `CanMutateCatalog`.
S3. Al leer OCR, las líneas con producto sugerido muestran como ganancia inicial los márgenes efectivos del producto (Detal/Mayor según regla de staging: fallback ProfitPercentage y Mayor=Detal si no tiene mayoreo); las líneas sin match parten en 0. Al cambiar de producto con "Cambiar", se aplican los márgenes del diálogo/producto elegido.
S4. Al confirmar (flujo directo OCR y flujo staged), `ConfirmLineDto` envía los márgenes editados en la grilla (Override Detal/Mayor del preview, no los del staging), de modo que precios/costos aplicados reflejen esos porcentajes. Si hay texto inválido en un campo de margen de una línea aprobada, se bloquea el confirm con aviso.
S5. Backend `SupplierInvoiceLineMatchPreviewDto` agrega campos opcionales `OldProfitMarginRetail`/`OldProfitMarginWholesale` (márgenes efectivos del producto) y `PreviewMatchesAsync` los devuelve; se despliega hub no single-file y Desktop single-file. Tests, build Release 0/0, ANEXO CXXXVI y commits locales sin push.

## Tasks

- T1 | S5 | inline | DONE: `SupplierInvoiceLineMatchPreviewDto` con `OldProfitMarginRetail/OldProfitMarginWholesale` opcionales; `ResolveEffectiveProductMargins` compartido entre `CreateStagedLine` y `PreviewMatchesAsync`; test backend actualizado (20/10 con HasWholesale) | commit: 8.243
- T2 | S1-S4 | inline | DONE: `SupplierInvoiceLineViewModel` con `MarginRetailText/MarginWholesaleText`, parseo flexible 0..100000 a 2 decimales, flags de inválido, sync con Override; `ApplyPreviewMatch` y `ApplyLinkedProduct` aplican márgenes; `ChangeLinkedProduct` toma márgenes del diálogo; `ConfirmOcrPreviewAsync` valida y envía Overrides del preview; XAML columna GANANCIA % (Detal/Mayor) y PRODUCTO reducido a 1.5*/MinWidth185; tests Desktop actualizados +1 | commit: 8.243
- T3 | S5 | inline | DONE: build Release 0/0; focal 394 OK / 4 PG baseline; full 4935 OK / 67 PG baseline; XAML válido; hub desplegado no single-file (Core/Inventory/Backend hashes actualizados, health 200); Desktop single-file desplegado (prev6, hash FA6C1514...); ANEXO CXXXVI; commits locales sin push | commit: 8.243

## Log

L1. Pedido del mantenedor (verbatim): "agrega un espacio para poner los porcentajes de ganancia (de preferencia quitandole ancho al nombre de producto)"
L2. Interpretación: columna editable en la grilla de líneas con % de ganancia Detal y Mayor (los dos márgenes que ya maneja `SupplierInvoiceLineViewModel`), tomando ancho de la columna PRODUCTO; debe funcionar con el flujo directo OCR (8.241) enviando los overrides del preview al confirm, además del flujo staged existente.
L3. Verificación: build Release 0/0; nuevos/actualizados tests MatchingTests (márgenes efectivos en preview con HasWholesale), PreviewProductLinkTests (márgenes aplicados al match, Cambiar producto, edición con coma/punto y negativo/texto inválido, confirm directo enviando Overrides del preview 32/26 y 40/35); focal 394 OK/4 PG baseline; full 4935 OK/67 PG baseline; XML del XAML válido.
L4. Despliegue: hub no single-file (Core hash E2CD8F02..., Inventory.Module 40FB3393..., Backend.API 70910291..., PosBackendService Running, /health 200 Healthy/Connected, configs protegidas intactas). Desktop single-file hash FA6C15141F91CEFA9A39322A92910083DE3F343B4DD77A6E608FE894049E29AC copiado con backup Desktop.Client.prev6.exe; appsettings/logs preservados; el proceso abierto debe reiniciarse para tomar el binario nuevo.
L5. Límites: la columna se oculta si el rol no puede mutar catálogo (mismo criterio que FACTOR); valores vacíos conservan el último valor válido (para 0 escribir 0); el backend debe estar actualizado para que el preview reciba los márgenes del producto (se desplegó junto con Desktop).
L6. Commits locales (sin push): 53573d7c (feat(8.243) código+tests+feature doc) y commit de docs con ANEXO CXXXVI en docs/reporte.txt referenciando 53573d7c.
