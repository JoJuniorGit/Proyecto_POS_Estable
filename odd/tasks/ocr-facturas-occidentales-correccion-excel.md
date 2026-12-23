# OCR facturas: selección Raw para OCCI, reconciliación precio/total y Excel de corrección

Objective: corregir la selección de candidato OCR cuando Primary produce cantidades sospechosas (OCCI), reconciliar precios con total/cantidad cuando el total cierra a 2 decimales, y entregar Excel de corrección por factura para Frigorífico, Santa Bárbara y OCCI cuando el OCR no puede garantizar todos los valores.
Branch: V0.20-mobile-remoto (base 667ac9a5)
Delivery strategy: ask-on-risk
Test runner: C:\Users\Amadeo\.dotnet\dotnet.exe test (Release, -p:NuGetAudit=false)

## Specs

S1. `OcrExtractionService` marca como sospechosas las líneas con cantidad > 10000 o < 0, o costo unitario > 1000000 o < 0; un candidato con líneas sospechosas no cortocircuita como fuerte y pierde contra un candidato con igual/mejor cantidad de líneas usables sin sospechosas. Así OCCI deja de quedarse con Primary (que devuelve cantidades 24000/12200/22765) y pasa a Raw (cantidades 1/1/1/4/1/2/2).
S2. `InvoiceTableParser` reconciliación aritmética: si cantidad y total son positivos y `round(total/cantidad, 2) * cantidad == total` exactamente, el precio elegido difiere de ese cociente en <= 0.05 y el cociente redondeado a 2 decimales es positivo, se reemplaza el costo unitario por ese cociente (corrige OCCI 1,2200→1,23 y 0,6200→0,63; no toca 0,7900 cuando el total OCR 1,5900 no cierra con 2 decimales).
S3. Excel de corrección para el mantenedor: tres archivos `.xlsx` cargables en el flujo "Cargar factura" (primera hoja con encabezados `Código`, `Descripción`, `Cantidad`, `Precio Unitario`): Frigorífico (12 productos), Santa Bárbara (8 productos con códigos) y OCCI (7 productos); Código/Descripción prellenados, columnas Cantidad y Precio Unitario vacías y resaltadas para que el mantenedor escriba lo que ve; hoja de instrucciones. No se modifican docs/ejemplos ni archivos preexistentes.
S4. Tests nuevos de selección Raw y reconciliación; build Release 0/0; validación real OCCI con servicio; hub desplegado no single-file; ANEXO CXXXVIII; commits locales; Excel entregado bajo docs/correccion_ocr/.

## Tasks

- T1 | S1 | inline | DONE: OcrExtractionService.Orientation con `SuspiciousNumericLines` (qty > 10000/<0 o cost > 1000000/<0), `IsStrongCandidate` exige 0 sospechosas y `IsBetterCandidate` resta sospechosas de usables; test nuevo Primary sospechoso vs Raw plausible | commit: 8.245
- T2 | S2 | inline | DONE: reconciliación en NumericNormalization: si round(total/qty,2)*qty == total exacto y difiere del costo elegido en <=0.05, usa el cociente a 2 decimales; test nuevo (1.2200→1.23, 0.6200→0.63, 0.7900 queda 0.79 con total 1.5900) | commit: 8.245
- T3 | S3 | inline | DONE: 3 libros ClosedXML en docs/correccion_ocr/ (FRIGORIFICO_CORRECCION.xlsx 12 filas, SANTA_BARBARA_CORRECCION.xlsx 8 filas con códigos, OCCI_CORRECCION.xlsx 7 filas), encabezados Código/Descripción/Cantidad/Precio Unitario, celdas amarillas vacías, hoja Instrucciones | archivos entregados (no versionados)
- T4 | S4 | inline | DONE: build Release 0/0; full 4946 OK / 67 PG baseline; OCCI real por servicio: 7 filas, cantidades 1/1/1/4/1/2/2, precios 2.4000/1.23/2.2766(impreso2.3766 residual)/2.1700/2.4000/0.790/0.63 en 3.8s; Frigorífico y Santa siguen dependiendo de Excel; hub desplegado no single-file; ANEXO CXXXVIII; commits locales | commit: 8.245

## Log

L1. Pedido del mantenedor (verbatim): "bodegon carniceria y santa barbara tienen problemas con la cantidad y el precio, occi tiene problemas con las cantidades y algunos precios. si no logras detectar correctamente cuales son los errores hazme un excel para yo poner el precio y cantidad que veo"
L2. Diagnóstico: OCCI en servicio real estaba usando Primary (cantidades basura 24000/12200/22765) porque Primary era considerado fuerte; Raw2 produce códigos/nombres/cantidades correctas y precios con puntuación corregida, con errores de dígito aislados (1.2200 vs 1.23; 2.2766 vs 2.3766; 0.6200 vs 0.63). Frigorífico (térmico 334x1280) Tesseract no lee las líneas de cantidad ni varios precios en ninguna variante probada (raw/2x/3x/4x, gray, Otsu, block, sharp); Santa Bárbara rotada 270° pierde columnas numéricas/cantidades (varias variantes). Se corregirá OCCI y se entregará Excel para carga manual por factura.
L3. Validación real final: OCCI servicio 3.8s (Primary→Raw) devuelve 7 filas con cantidades 1/1/1/4/1/2/2 y costos 2.4000/1.23/2.2766/2.1700/2.4000/0.790/0.63; único dígito residual en fila 3 (impreso 2.3766). Frigorífico sigue con 11 nombres y sin cantidades/precios fiables (1.9s); Santa sigue con 9 filas ruidosas (~37s). Excel: docs/correccion_ocr/FRIGORIFICO_CORRECCION.xlsx, SANTA_BARBARA_CORRECCION.xlsx, OCCI_CORRECCION.xlsx (primera hoja Factura con encabezados mapeables y hoja Instrucciones; celdas Cantidad/Precio Unitario vacías en amarillo).
L4. Pruebas: OcrExtractionOrientationTests nuevo (Primary sospechoso vs Raw plausible) y OcrTableParserNumericPunctuationTests nuevo (reconciliación 1.23/0.63/0.79); build Release 0/0; full 4946 OK / 67 PG baseline (5013; +2 tests vs 8.244). Hub desplegado no single-file (Inventory hash 085D5C24..., Core 6195090C..., Backend 29D8D05C..., PosBackendService Running, /health 200).
L5. Límites: OCCI fila 3 mantiene dígito OCR erróneo (2.2766 vs 2.3766) y nombres con typos leves; Frigorífico/Santa no se resuelven por OCR y usan el Excel manual; los Excel no se versionaron en git (quedan entregados en docs/correccion_ocr/).
L6. Commits locales (sin push): 554b2fc5 (fix(8.245) código+tests+feature doc) y commit de docs con ANEXO CXXXVIII en docs/reporte.txt referenciando 554b2fc5.
