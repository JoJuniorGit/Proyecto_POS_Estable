# OCR de facturas: orientación EXIF y búsqueda de rotaciones por resultado

Objective: en el hub (OCR de facturas de proveedor), aplicar la orientación EXIF al decodificar imágenes y, si el pipeline actual no produce líneas usables, probar 90°/180°/270° y quedarse con la mejor orientación.
Branch: V0.20-mobile-remoto (base ad9ec806)
Delivery strategy: ask-on-risk
Test runner: C:\Users\Amadeo\.dotnet\dotnet.exe test (Release, -p:NuGetAudit=false)

## Specs

S1. EXIF: "al decodificar imágenes aplicar la orientación EXIF (Orientation 1-8: rotaciones 90/180/270 y espejos). Usar SkiaSharp (SKCodec.EncodedOrigin; ya es dependencia transitiva de PDFtoImage; confirmar) o un parser EXIF equivalente; no agregar dependencias si se puede evitar. Para 90°/270° usar una rotación que intercambie dimensiones (Cv2.Rotate/transpose), no el Rotate same-size actual. PDF no tiene EXIF (no aplica)."

S2. Rotaciones por resultado: "en OcrExtractionService, si Primary/Raw/AdaptiveFallback no producen líneas usables, probar 90°/180°/270° (con preprocesado/deskew + OCR) y quedarse con la orientación que más líneas usables y confianza dé. Cortocircuito: si la imagen derecha ya da líneas usables, no pagar costo extra. El resultado (líneas, RawExtractedText, detectados y PreprocessedPreviewPng) debe corresponder a la orientación elegida."

S3. OSD opcional: "solo si es simple y no reemplaza lo anterior: osd.traineddata + PageSegMode.AutoOsd; si no, las rotaciones alcanzan. No agregues un binario grande sin necesidad." (No se agrega osd.traineddata; se resuelve con rotaciones.)

S4. Tests: "orientación 90/180/270, JPEG con EXIF Orientation 6/8, elección de mejor orientación, que la imagen derecha no haga rotaciones extra, que no se rompa PDF/Raw/AdaptiveFallback. Mantener 182 tests Ocr/Tesseract y suite focal en verde; build 0/0."

S5. Tabla de ejemplos: correr OCR real (OcrExtractionService + Tesseract/OpenCV, publish no single-file) sobre las 7 JPEG sueltas y las 3 del ZIP; tabla con lo observado (archivo, dimensiones, EXIF orient, orientación usada, líneas totales, líneas usables, RIF, proveedor, N° factura, tasa, tiempo, detalle de líneas con confianza); antes/después para las que antes daban 0; resumen; aclarar que Tesseract sobre manuscrito es best-effort y la vista previa manual sigue siendo el camino para corregir. Guardar en ANEXO/handoff y pegar en la respuesta final.

S6. Restricciones y entrega: "NO compiles el APK ni toques Mobile.Client"; no tocar opencode.json, capturas ni docs/Productos_Plantilla_Importacion.xlsx; no commitear docs/ejemplos; build Release 0/0 (-p:NuGetAudit=false); suite Ocr/Tesseract y focal en verde; deploy del hub con PublishSingleFile=false preservando appsettings*.json, secrets.json, certs, logs, Receipts, nssm.exe; reiniciar PosBackendService; /health 200; ANEXO CXXXI en docs/reporte.txt referenciando el commit; commit local sin push.

## Tasks

- T1 | S1, S4 | inline | DONE: `Cv2.ImDecode` (OpenCV 4.13) ya aplica EXIF 1-8 (verificado con tests EXIF 2-8 y 6/8 contra la base ad9ec806; no se re-aplica para evitar doble rotacion); `ImagePreprocessor.RotateQuarterTurns` usa `Cv2.Rotate` con intercambio de dimensiones para 90/180/270; comentario en ImagePageDecoder | commit: 8.238
- T2 | S2, S3, S4 | inline | DONE: `OcrExtractionService` + partial `.Orientation.cs`: si Primary/raw/adaptativo dan 0 usables prueba 90/180/270 con la misma escalera, elige por (usables, confianza) y cortocircuita si la derecha da usables; preview/raw/hints de la orientacion elegida; sin osd.traineddata; tests Ocr/Tesseract 201/201 | commit: 8.238
- T3 | S5, S6 | inline | DONE: harness no single-file antes/despues sobre 10 ejemplos (tabla en ANEXO CXXXI); build Release 0/0; focal Ocr|Tesseract|SupplierInvoice 500/500 no-PG (4 fallos PG baseline), full 4906/67 PG baseline; hub desplegado no single-file, PosBackendService Running, /health 200; ANEXO CXXXI y commit local | commit: 8.238

## Log

L1. Pedido del mantenedor (verbatim):
Actuá como agente de implementación en el repo C:\Users\Amadeo\Documents\GitHub\Proyecto_POS_Estable,
rama V0.20-mobile-remoto (base ad9ec806). Leé AGENTS.md y las guías docs/coding-guidelines-*;
seguí el flujo del repo (feature doc, tests-first, ANEXO en docs/reporte.txt, commit local; sin push).

IMPORTANTE: no compiles el APK ni toques Mobile.Client; el mantenedor pidió expresamente no compilar
el APK hasta que lo indique. El cambio es solo del hub (backend) y su OCR.

## Contexto verificado
- OCR del hub en Inventory.Module/Services/Ocr/:
  - ImagePageDecoder.cs: decodifica imágenes con Cv2.ImDecode(fileBytes, ImreadModes.Color) y encodea PNG;
    IGNORA la orientación EXIF.
  - ImagePreprocessor.cs: deskew por líneas Hough; NormalizeToHalfQuadrant (±45°), MaxTextLineAngleDegrees=30;
    Rotate() usa WarpAffine con el mismo tamaño (no sirve para 90°/270°); Preprocess, PreprocessAdaptiveFallback,
    PreprocessWithTemplate (este último aplica RotationDegrees solo si hay plantilla de proveedor).
  - OcrExtractionService.cs: ExtractAsync corre Primary; si CountUsableLines(lines)==0 (nombre/código/barras)
    prueba Raw y AdaptiveFallback; NO prueba rotaciones; devuelve OcrExtractionResultDto (líneas, RIF/proveedor/
    factura/tasa, RawExtractedText, PreprocessedPreviewPng).
  - TesseractOcrEngine.cs: TesseractEngine con spa+eng, EngineMode.Default, Process(pix) (PageSegMode.Auto);
    sin OSD; tessdata (Backend.API/tessdata y hub instalado) solo tiene eng.traineddata y spa.traineddata
    (no hay osd.traineddata).
- El publish del backend DEBE ser no single-file (-p:PublishSingleFile=false): Tesseract 5.2.0/InteropDotNet
  usa Assembly.Location y en single-file falla con TargetInvocationException/ArgumentNullException path1.
  scripts/build-release.ps1 ya quedó con PublishSingleFile=false para Backend.API y el hub instalado quedó
  no single-file; no lo vuelvas a single-file.
- docs/ejemplos/ (real, gitignored; no commitear): 7 JPEG sueltos manuscritos
  (WhatsApp Image 2026-12-04 at 08.53.17.jpeg, 08.57.26, 09.17.12, 09.17.53, 09.18.45, 09.23.47, 09.29.23)
  y 3 más en WhatsApp Unknown 2026-12-12 at 13.19.11.zip. Medición previa: la 08:53 dio 12 líneas
  (RIF J-50264127-0), las demás 0 o 7; Tesseract sobre manuscrito es best-effort. docs/ejemplos/README.md
  no define valores esperados de OCR.
- SDK .NET: C:\Users\Amadeo\.dotnet\dotnet.exe (el de Program Files no tiene SDK). Build/tests con
  -c Release -p:NuGetAudit=false. Suite completa: 67 fallos PostgreSQL sin TEST_POSTGRES_CONNECTION
  (línea base). Tests Ocr/Tesseract actuales: 182/182.

## Objetivo
1. EXIF: al decodificar imágenes aplicar la orientación EXIF (Orientation 1-8: rotaciones 90/180/270 y espejos).
   Usar SkiaSharp (SKCodec.EncodedOrigin; ya es dependencia transitiva de PDFtoImage; confirmar) o un parser
   EXIF equivalente; no agregar dependencias si se puede evitar. Para 90°/270° usar una rotación que
   intercambie dimensiones (Cv2.Rotate/transpose), no el Rotate same-size actual. PDF no tiene EXIF (no aplica).
2. Rotaciones por resultado: en OcrExtractionService, si Primary/Raw/AdaptiveFallback no producen líneas
   usables, probar 90°/180°/270° (con preprocesado/deskew + OCR) y quedarse con la orientación que más
   líneas usables y confianza dé. Cortocircuito: si la imagen derecha ya da líneas usables, no pagar costo
   extra. El resultado (líneas, RawExtractedText, detectados y PreprocessedPreviewPng) debe corresponder a
   la orientación elegida.
3. OSD opcional (solo si es simple y no reemplaza lo anterior): osd.traineddata + PageSegMode.AutoOsd; si no,
   las rotaciones alcanzan. No agregues un binario grande sin necesidad.
4. Tests: orientación 90/180/270, JPEG con EXIF Orientation 6/8, elección de mejor orientación, que la imagen
   derecha no haga rotaciones extra, que no se rompa PDF/Raw/AdaptiveFallback. Mantener 182 tests Ocr/Tesseract
   y suite focal en verde; build 0/0.

## Tabla de ejemplos (obligatoria en la entrega)
Corré el OCR real (OcrExtractionService + Tesseract/OpenCV, publish no single-file) sobre cada una de las
7 JPEG sueltas y las 3 del ZIP y devolvé una tabla con lo OBSERVADO (sin inventar):
Archivo | Dimensiones | EXIF orient | Orientación usada | Líneas totales | Líneas usables | RIF | Proveedor |
N° factura | Tasa | Tiempo | Detalle de líneas (nombre / cant / costo / código / barcode / confianza).
Incluí antes/después de la orientación para las que antes daban 0 y un resumen de qué facturas se leen
mejor. Aclarar que Tesseract sobre manuscrito es best-effort y que la vista previa manual sigue siendo el
camino para corregir. Guardá la tabla en el ANEXO/handoff y pegala en la respuesta final.

## Restricciones
- NO compiles el APK ni toques Mobile.Client (instrucción del mantenedor). No toques opencode.json, las
  capturas ni docs/Productos_Plantilla_Importacion.xlsx (preexistentes/untracked).
- No commitear los archivos reales de docs/ejemplos.
- Deploy del hub: publicar Backend.API con -p:PublishSingleFile=false (-c Release -r win-x64
  --self-contained true -p:PublishReadyToRun=false -p:RunAnalyzers=false -p:NuGetAudit=false), copiar a
  C:\Program Files (x86)\Sistema POS Administrador\BackendAPI preservando appsettings*.json, secrets.json,
  certs, logs, Receipts, nssm.exe; reiniciar PosBackendService; verificar /health 200. Si no tenés permisos,
  dejá el publish listo y documentá el comando.
- Commit local + ANEXO (último actual CXXX; el siguiente CXXXI) referenciando el commit; sin push.
- Reportá archivos cambiados, RED/GREEN, build, la tabla y limitaciones.

L2. Medición "antes" (base ad9ec806) con harness no single-file sobre los 10 ejemplos: EXIF=1 en todos; 08.53.17=12 líneas usables (RIF J-50264127-0), 09.18.45=7, zip 09.15.53 (1)=11, zip 09.15.54=10; 08.57.26, 09.17.12, 09.17.53, 09.23.47, 09.29.23 y zip 09.15.53 = 0 líneas usables.
L3. Decisión: OSD no se agrega (no hay osd.traineddata y las rotaciones alcanzan). SkiaSharp 4.150.1 ya es transitiva de PDFtoImage y expone SKCodec.EncodedOrigin; no se agregan dependencias.

L4. RED (tests-first): OcrExtractionOrientationTests 4 fallos (rotacion 90, mejor orientacion, empate por confianza, tope 12 intentos) antes de implementar; tests EXIF 2-8/6/8 de OcrPageDecoderTests ya pasaban en la base (OpenCV 4.13 aplica EXIF en ImDecode; premisa del contexto corregida). GREEN: tests Ocr|Tesseract|SupplierInvoiceOcrReview 201/201 (182 base + 19 nuevos).
L5. Hallazgo EXIF: el contexto indicaba que ImagePageDecoder ignoraba EXIF; los tests sinteticos con APP1 EXIF Orientation 2-8 (incluidos 6/8) pasaron contra ad9ec806 sin tocar codigo, confirmando que Cv2.ImDecode ya rota/espeja e intercambia dimensiones. Se fijo con tests y comentario; no se aplica una segunda rotacion manual para evitar doble transformacion. SkiaSharp 4.150.1 confirmado transitiva de PDFtoImage (se uso solo en el harness para leer EXIF).
L6. Build Release 0 errores / 0 advertencias con -p:NuGetAudit=false. Focal Ocr|Tesseract|SupplierInvoice: 500 superados / 4 fallos (SupplierInvoiceSimilarityBatchPostgresTests, SupplierInvoiceMigrationSmokeTests, SupplierInvoiceApplyIntegrationTests x2; carril PostgreSQL sin TEST_POSTGRES_CONNECTION). Full: 4906 superados / 67 fallos (misma linea base PostgreSQL; +19 tests nuevos).
L7. Harness real no single-file (OcrExtractionService + Tesseract/OpenCV, publish -p:PublishSingleFile=false) antes (ad9ec806) y despues: antes 4 archivos con usables (08.53.17=12, 09.18.45=7, zip 09.15.53(1)=11, zip 09.15.54=10) y 6 con 0; despues 08.57.26 0->10 (270 grados), zip 09.15.53 0->7 (270 grados), el resto conserva o sigue en 0 (09.17.53 y 09.29.23 eligen 90 grados por confianza sin lineas usables). Tabla observada completa en ANEXO CXXXI.
L8. Hub desplegado: publish Backend.API no single-file (-p:PublishSingleFile=false) copiado con robocopy excluyendo appsettings*.json, secrets.json, nssm.exe, certs, logs, Receipts (hashes de appsettings/secrets/nssm sin cambios); PosBackendService Running; /health 200 Healthy/Connected; OCR sin auth 400.
L9. OSD no agregado (no hay osd.traineddata; las rotaciones alcanzan). Limitacion: Tesseract manuscrito es best-effort; la vista previa manual editable sigue siendo el camino para corregir. Sin cambios en Mobile.Client/APK, opencode.json, capturas ni docs/Productos_Plantilla_Importacion.xlsx.
L10. Commit local ba81e2f9 (feat(8.238), sin push); ANEXO CXXXI en docs/reporte.txt con la tabla observada completa antes/despues; commit de docs aparte referenciando ba81e2f9.
