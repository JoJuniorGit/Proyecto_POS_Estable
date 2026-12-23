# Importación Excel: columna Divisor (paquete → unidad) y actualización de plantillas

Objective: que los archivos Excel/CSV de factura puedan traer una columna `Divisor` (1 = sin conversión; N = unidades por paquete) que alimente `StageLineDto.ConversionFactor` automáticamente al cargar, y agregar esa columna a las plantillas de corrección existentes preservando los valores ya ingresados por el mantenedor.
Branch: V0.20-mobile-remoto (base 159a138d)
Delivery strategy: ask-on-risk
Test runner: C:\Users\Amadeo\.dotnet\dotnet.exe test (Release, -p:NuGetAudit=false)

## Specs

S1. `SupplierInvoiceService.Parsing` detecta automáticamente (sin requerir mapeo manual ni cambio de contrato backend) una columna de divisor con encabezado normalizado `divisor`, `factor`, `divisorpaquete`, `factordivisor`, `factorconversion` o `conversionfactor`; si la celda tiene valor numérico > 0 lo asigna a `StageLineDto.ConversionFactor`; vacía = null (factor 1); texto inválido/<=0 lanza InvalidDataException con número de fila y "divisor".
S2. Las plantillas `docs/correccion_ocr/FRIGORIFICO_CORRECCION.xlsx`, `SANTA_BARBARA_CORRECCION.xlsx` y `OCCI_CORRECCION.xlsx` agregan columna `Divisor` (valor 1 por defecto, editable en amarillo) preservando los códigos, descripciones, cantidades y precios ya cargados por el mantenedor; se actualiza la hoja Instrucciones.
S3. Corrección detectada en Frigorífico: los importes que el mantenedor puso en Precio Unitario son el total neto de línea impreso a la derecha (ej. 9455,52 con cantidad 10), no el precio unitario; la plantilla conserva ese total en una columna `Total línea` de referencia y deja `Precio Unitario` = Total línea / Cantidad redondeado a 4 decimales (costo unitario neto). Santa Bárbara y OCCI no modifican sus valores, solo agregan Divisor.
S4. Tests nuevos de parsing xlsx/csv con Divisor y divisor inválido; build Release 0/0; Desktop single-file desplegado; ANEXO CXXXIX; commits locales; Excel actualizados verificando que los valores del mantenedor siguen presentes.

## Tasks

- T1 | S1 | inline | DONE: `SupplierInvoiceService.Parsing.FindDivisorColumn` auto-detecta encabezados con `divisor`/`factor` (Divisor, Factor, Factor de conversión, etc.) sin cambiar DTO/backend; parsea valor >0 a `StageLineDto.ConversionFactor`; vacío=null; inválido/<=0 lanza InvalidDataException con fila y "divisor"; 2 tests nuevos xlsx/CSV | commit: 8.246
- T2 | S2,S3 | inline | DONE: 3 Excel actualizados preservando datos: Frigorífico Precio Unitario = Total línea/Cantidad (4 decimales redondeo), Total línea original en columna F de referencia, Divisor=1 en E; Santa/OCCI datos preservados + Divisor=1; OCCI además precargado con valores impresos verificados (FAVEP 2.3766) y código fila 6 corregido 105356; hoja Instrucciones actualizada | archivos entregados
- T3 | S4 | inline | DONE: build Release 0/0; full 4948 OK / 67 PG baseline; Desktop single-file desplegado (prev8, hash F8C1E4C8...); hub sin cambios (ya 8.245); ANEXO CXXXIX; commits locales | commit: 8.246

## Log

L1. Pedido del mantenedor (verbatim): "en el caso de occi la correcíon es la que dices (2,3766), a los otros dos ya les agregué los valores correspondientes en el excel, dime si hay alguna corrección posible y de paso agrega un campo divisor (para casos donde la unidad sea un paquete)"
L2. Revisión de Excel del mantenedor: Frigorífico tiene cantidades 10/10/10/30/18/6/6/10/18/4/4/3 y en Precio Unitario los totales netos de línea (9455,52/8667,67/... suman el SUBTTL 134127,39); Santa Bárbara tiene Unidades y Precio Un. impresos correctos (3,846.42, 2,091.51, ..., 600.14); OCCI sigue vacío. Se corrige Frigorífico a precio unitario neto = total/cantidad, preservando el total en columna de referencia, y se agrega Divisor a los tres.
L3. OCCI confirmado por el mantenedor (FAVEP 2,3766): el OCR actual sigue devolviendo 2,2766 en esa fila (dígito), por lo que OCCI_CORRECCION.xlsx se precargó con sus 7 cantidades/precios impresos verificados (1/2.4, 1/1.23, 1/2.3766, 4/2.17, 1/2.4, 2/0.79, 2/0.63) y Divisor=1; código fila 6 corregido a 105356.
L4. Pruebas: build Release 0/0; parsers xlsx/CSV Divisor (6) e inválido (0) pasan; full 4948 OK / 67 PG baseline (5015; +2 tests vs 8.245). Desktop single-file desplegado con backup Desktop.Client.prev8.exe y hash F8C1E4C8083FF2E5A0E0BD9D51778F7999DE5F0463D86686E7B0F4106E8AC92C; hub sin cambios (8.245).
L5. Límites: Divisor=1 no convierte; valor >1 multiplica cantidad y divide costo unitario al confirmar (semántica ya existente de ConversionFactor). Frigorífico usa costo unitario neto (total línea/cantidad) para que el subtotal coincida con la factura; si el mantenedor prefiere costo con IVA, puede reemplazar Precio Unitario por el impreso bruto (ej. 1096,84). Los Excel no se versionaron.
L6. Commits locales (sin push): f669037a (feat(8.246) parser Divisor + tests + feature doc) y commit de docs con ANEXO CXXXIX en docs/reporte.txt referenciando f669037a.
