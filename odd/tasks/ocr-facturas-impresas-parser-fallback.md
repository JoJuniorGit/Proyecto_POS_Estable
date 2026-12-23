# OCR facturas impresas: parser sin encabezado, alias de columnas y Raw rotado/2x

Objective: corregir la detección de líneas de producto en las facturas impresas de ejemplo (ARAS, J&R, OCCI, Santa Bárbara, Frigorífico Juan Pablo), obviando SERG y Montaña Dorada: alias/precedencia de columnas, fallback headerless para fórmula libre y recibo, Raw rotado en 2x y selección que no cuente basura de baja confianza como usable.
Branch: V0.20-mobile-remoto (base 28029745)
Delivery strategy: ask-on-risk
Test runner: C:\Users\Amadeo\.dotnet\dotnet.exe test (Release, -p:NuGetAudit=false)

## Specs

S1. Bug de rotación Raw: en `OcrExtractionService.RecognizeDocumentAsync` el modo Raw debe usar la página orientada/rotada (hoy `sourceImage = processed ?? decoded` descarta la rotación), con test que pruebe Raw rotado.

S2. Alias y precedencia de encabezados en `InvoiceTableParser`: reconocer `CANT`/`CANTIDAD` con prioridad sobre `UNIDAD`/`UNID` (unidad de medida), `V.UNIT`/`P.UNIT`/`UNIT` como costo unitario, y alias exactos útiles (`PU`, `PROD`); sin romper plantillas ni keywords genéricos existentes.

S3. Fallback sin encabezado en `InvoiceTableParser` para facturas “formula libre” impresas: cuando no hay header ni anchors heredados, inferir bandas por geometría de filas de producto (código, descripción, cantidad y costo unitario) y emitir líneas; una página sin filas de producto sigue devolviendo vacío (test existente `PageWithoutTemplateOrGenericHeader_ProducesNoLines`).

S4. OCR de las impresas: (a) el modo Raw escala 2x las imágenes chicas (ambas dimensiones ≤1800) con `Cv2.Resize` cúbico para recuperar texto pequeño de formularios/recibos; (b) fallback headerless para el recibo térmico de Frigorífico Juan Pablo: emparejar fila `cant x Bs unit` con la fila siguiente `nombre ... Bs total` y emitir la línea con nombre, cantidad y costo (o al menos nombre si falta la cantidad).

S5. Selección sin basura: al comparar orientaciones/fallbacks, no contar como usables líneas con identificador de baja confianza (nombre con `NameConfidence` < umbral o código concatenado/no creíble); una candidata con líneas basura no debe ganarle a Raw bueno. El resultado final devuelto sigue siendo el de la orientación elegida (líneas, RawExtractedText, detectados y preview coherentes).

S6. Tests-first: alias/precedencia, headerless fórmula libre, recibo, Raw rotado + upscale, umbral de basura; mantener en verde los 201 tests Ocr/Tesseract existentes y la suite focal; build Release 0 errores/0 advertencias. Validar con harness real no single-file sobre los ejemplos (obviando SERG y Montaña Dorada), desplegar el hub no single-file y verificar /health 200, ANEXO CXXXII en docs/reporte.txt referenciando el commit, commit local sin push. No tocar Mobile.Client/APK, opencode.json, capturas, xlsx ni commitear docs/ejemplos.

## Tasks

- T1 | S1, S5 | inline | DONE: Raw usa `oriented` y `ImagePreprocessor.UpscaleForOcr` (2x si ambos lados ≤1800); `IsUsableLine` con umbral de nombre/código/barcode creíbles; `IsStrongCandidate` cortocircuita solo candidatas fuertes (multi-línea ≥55, simple ≥80, o ≥5 nombres claros de recibo); `RawBlock` con `IOcrEngine.RecognizeBlockAsync` (Tesseract PSM SingleBlock) | commit: 8.239
- T2 | S2, S3, S4 | inline | DONE: alias/precedencia en `InvoiceTableParser` (`CANT` antes de `UNIDAD`, `V.UNIT`/`P.UNIT`/`UNIT`/`PU` como costo, `PU` exacto); `InvoiceTableParser.Headerless.cs`: fórmula libre inferida por geometría (código/descripción/cantidad/costo) + recibo por anclas de moneda derecha/izquierda; filtro de token único de empaque sin valores; tests | commit: 8.239
- T3 | S6 | inline | DONE: build Release 0/0; Ocr/Tesseract/Review 214/214; focal 513 OK/4 PG baseline; full 4919 OK/67 PG baseline; native smoke 1/1; harness publicado no single-file sobre 10 ejemplos; hub desplegado no single-file + health 200; ANEXO CXXXII | commit: 8.239

## Log

L1. Pedido del mantenedor (verbatim): "haz las correcciones (obviando el caso de serg y montaña dorada)".
L2. Contexto aprobado de la revisión previa: el OCR sí lee filas en ARAS/J&R/OCCI pero el parser exige encabezado con ≥2 anclas; alias faltantes (`V.UNIT`, `P.TOTAL`, `UNIDAD` compite con `CANT`); bug `sourceImage = processed ?? decoded` en Raw rotado; `CountUsableLines` cuenta basura de baja confianza; Frigorífico usa formato recibo por pares; Santa Bárbara está girada y requiere upscale. Se excluyen SERG (impresión desvanecida) y Montaña Dorada (manuscrita).
L3. RED/GREEN tests-first: 7 fallos iniciales (5 parser headerless/alias/recibo + 2 servicio Raw rotado/upscale y basura); GREEN final `Ocr|Tesseract|SupplierInvoiceOcrReview` 214/214 (+13 tests), native smoke 1/1. Build Release 0/0. Focal `Ocr|Tesseract|SupplierInvoice` 513 OK / 4 fallos PostgreSQL baseline; full 4919 OK / 67 fallos (4986; +13 vs 8.238).
L4. Durante la validación real se ajustaron: bug Raw rotado (`sourceImage = processed`), upscale 2x Raw, `RawBlock` SingleBlock para tablas (Santa Bárbara 270), `FindLeadingCodeIndex` ignora ruido `o`/`|` y códigos con <4 dígitos (evita filas de dirección `4-10`), inferencia de bandas ignora palabras a la derecha del bloque de descripción/unidad, y se descartan tokens únicos de empaque sin valores (`20HX2D`). Se quitó alias `PROD` porque rompía el layout SUMERDICA de los ZIP (fila `PROD` se tomaba como SupplierCode).
L5. Harness real publicado no single-file sobre los 10 ejemplos (después): ARAS 3 líneas (3 usables, 0°), J&R 2 (2, 0°), OCCI 7 (7, 0°), Frigorífico 11 nombres de producto (11, Raw 2x), Santa Bárbara 270° RawBlock 9 líneas (8-9 usables, 41s); ZIP 09.15.53(1)=11, 09.15.54=10, 09.15.53=7 (270°); SERG y Montaña Dorada no optimizados por pedido (resultados irrelevantes). Antes de 8.239 ARAS/J&R/OCCI/Frigorífico daban 0 líneas usables.
L6. Límites observados: en ARAS/OCCI el OCR pierde comas decimales y suma marcas de verificación en CANT/V.UNIT (p. ej. 100 por 1,00; 69624 por 6,9624), por lo que los valores numéricos siguen siendo best-effort y la vista previa editable el camino; en Frigorífico solo la primera fila emparejó cantidad/unitario (el resto nombres sin qty/costo); Santa Bárbara produce 8-9 líneas con nombres/códigos ruidosos y tarda ~41s por evaluar orientaciones/modos; ZIP conserva comportamiento previo.
L7. Hub desplegado: publish Backend.API no single-file con `-p:PublishSingleFile=false` copiado con robocopy preservando appsettings*.json, secrets.json, nssm.exe, certs, logs, Receipts; hashes de DLLs iguales al publish; PosBackendService Running; /health 200 Healthy/Connected.
L8. Commits locales (sin push): ba79ce8c (feat(8.239) codigo+tests+feature doc) y commit de docs con ANEXO CXXXII en docs/reporte.txt referenciando ba79ce8c.
