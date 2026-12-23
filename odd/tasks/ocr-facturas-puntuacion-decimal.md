# OCR de facturas impresas: recuperar puntos/coma decimales perdidos

Objective: corregir la lectura numérica de facturas impresas cuando Tesseract pierde la coma/punto decimal (p. ej. ARAS: cantidad `4,00` leída `4007` por el check manuscrito y precio `4,2632` leído `42632`) normalizando cantidad, costo unitario y total desde el formato de columna y la aritmética de la fila.
Branch: V0.20-mobile-remoto (base a78cdc34)
Delivery strategy: ask-on-risk
Test runner: C:\Users\Amadeo\.dotnet\dotnet.exe test (Release, -p:NuGetAudit=false)

## Specs

S1. En filas de facturas impresas (ruta con encabezado y ruta headerless/fórmula libre), si un token numérico de cantidad o costo unitario llega sin separador decimal (solo dígitos) pero la columna tiene formato decimal inferible (por otros tokens con separador o por el total de la fila), reconstruir el valor con la escala correcta. Ejemplo ARAS: cantidad `100` → `1,00`, `4007` → `4,00`; costo `69624` → `6,9624`, `42632` → `4,2632`, `24935` → `2,4935`.
S2. Los checkmarks manuscritos pegados a la cantidad que Tesseract fusiona como dígito extra (p. ej. `4,00✓` → `4007`) se descartan usando el total de la fila y/o el ancho anómalo del token; sin evidencia suficiente no se recorta un dígito legítimo.
S3. La normalización no altera tokens que ya traen separador decimal válido ni valores enteros legítimos sin evidencia de formato decimal; respeta plantillas OCR con regla decimal explícita (Comma/Dot) y `CostAmountRule.LineTotal`.
S4. Tests-first: tests unitarios de parser con filas tipo ARAS headerless (tokens sin coma + checkmark fusionado) y tipo OCCI con encabezado (cantidad/columna con comas, precio sin coma y total con coma); regresión suite de parser; build Release 0/0; desplegar hub no single-file; ANEXO CXXXV; commit local sin push.

## Tasks

- T1 | S1-S3 | inline | DONE: `InvoiceTableParser.NumericNormalization.cs` con `NormalizeNumericPunctuation`: selección de token de cantidad/costo/total (total por mediana de columna derecha para ignorar dígitos sueltos del margen), inferencia de decimales por columna (mayoría estricta), candidatos por escala/recorte de checkmark/interpretación literal, aritmética cantidad*costo≈total con desempate por formato, fallback cociente total/costo para cantidad ruidosa con `%`; integrado en `Parse` (bandas de encabezado) y `TryParseHeaderlessFormulaLibre`; se omite con regla decimal explícita o `CostAmountRule.LineTotal` | commit: 8.242
- T2 | S4 | inline | DONE: 3 tests nuevos en `OcrTableParserNumericPunctuationTests` (encabezado tipo OCCI, encabezado con `190,%`/`2.004`/`0,790`, headerless tipo ARAS); 54/54 parser; build Release 0/0; full 4934 OK / 67 PG baseline; hub desplegado no single-file (hash Inventory.Module D18D1A32...) y health 200; ANEXO CXXXV; commits locales sin push | commit: 8.242

## Log

L1. Pedido del mantenedor (verbatim): "me di cuenta que no está detectando bien los puntos/comas. por ejemplo en el caso de aras pone la cantidad entera sin detectar cuales son decimales (en el caso del agua mineral canaima 5L pone 4007 en cantidad pese a que son 4.00), y pasa lo mismo con el precio"
L2. Diagnóstico (solo lectura): en ARAS la imagen impresa muestra CANT `1,00`/`4,00`/`1,00` con checkmarks manuscritos, V.UNIT y P.TOTAL con 4 decimales. Tesseract raw2 devuelve cantidades `100`/`4007` (checkmark fusionado) y precios `69624`/`42632`/`24935`; el total `6,9624`/`17,0528`/`2,4935` sí conserva coma. En OCCI pasa igual: cantidades `100` y precios `24000`/`12200`/`22766` mientras otras filas/totales conservan 4 decimales. Variantes de preprocesado (gray/CLAHE/Otsu/adaptive/sharp a 2x) no recuperan la puntuación de forma consistente, por lo que se corrige en el parser.
L3. Decisión: normalización pura en `InvoiceTableParser` (sin cambiar motor OCR ni dependencias): inferir decimales por columna desde tokens explícitos, normalizar el total, generar candidatos de escala/recorte de checkmark para cantidad y costo, elegir el par que mejor cumple cantidad*costo≈total; conservar tokens explícitos válidos cuando no hay evidencia mejor.
L4. Hallazgos de validación real (raw2): ARAS quedó exacto (qty 1.00/4.00/1.00; cost 6.9624/4.2632/2.4935). OCCI: cantidades 1.00/1.00/1.00/4.00/1.00/2.00/2.00; la fila 1 con cantidad `190,%` se reconstruyó por cociente total/precio; fila 6 `2.004`+`0,790`→2.00/0.79; quedan errores de dígito OCR ajenos a puntuación (1.2200 vs 1.2300; 2.2766 vs 2.3766). J&R conserva 2 líneas (1.00/12.4000) y Frigorífico conserva 11 nombres con 10/96.84 en la primera. El total se elige por mediana de la columna derecha porque un `2` suelto del margen en ARAS robaba el total de la fila 2; `2.4935�,` se reescribe canónico porque el parser crudo lo interpretaba como 24935.
L5. Límites: solo corrige puntuación/escala, no sustituciones de dígitos del OCR; solo aplica con regla Auto y CostAmountRule.UnitCost; sin total ni separadores explícitos en la columna no divide enteros (conservador); sin cambios de motor/preprocesado ni de Desktop.
L6. Commits locales (sin push): 57559063 (feat(8.242) parser OCR + tests + feature doc) y commit de docs con ANEXO CXXXV en docs/reporte.txt referenciando 57559063.
