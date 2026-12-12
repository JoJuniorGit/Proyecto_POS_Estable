# Ejemplos reales de proveedores — 06-E

**No versionados.** Estos archivos contienen datos comerciales reales de proveedores
(códigos, costos, márgenes y facturas). Permanecen en el disco del mantenedor y están
excluidos por `.gitignore`; **no se commitean sin autorización explícita**. Los tests usan
fixtures sintéticos generados en código, con la misma forma pero sin datos reales.

Los hashes SHA-256 permiten identificar el material sin copiar su contenido al repositorio.

## 1. Listas de precio Excel

### 1.1 `INVENTARIO DROMEGA 04-12-26.xlsx`

- SHA-256: `BEF5FC265506A80F4FA4F02298468A670A5EDBE0E05026D5659761EA3C32BCFC`
- Hoja: `Listado` (4.565 filas); encabezado en la **fila 10**.
- Columnas: `COD BARRAS` (A), `CODIGO` (B), `NUEVO` (C), `DESCRIPCION` (D),
  `PRINCIPIOACTIVO` (E), `LAB` (F), `DIASCRED` (G), `DIASPT` (H), `PRECIO UNIT` (I, Bs.S),
  `OFERTA` (J), `PRECIOBS` (K, Bs.S), `PRECIOUSD` (L, USD), `INVENTARIO` (M),
  `FEC LOTE` (N), `PEDIDO` (O).
- Tasa impresa: `Tasa BCV : 935.4819` en `H4`.
- Valores esperados (fila → código / código de barras / descripción / precio de venta USD):
  - 12 → `011264` / `733739001054` / `5-HTP CAP X 60 NOW` / `20.96`
  - 13 → `012062` / `7594001450054` / `ACEITE DE COCO X 30 ML RECETTEMARK` / `1.99`
  - 14 → `012063` / `7594001450061` / `ACEITE DE COCO X 60 ML RECETTEMARK` / `3.66`
- Columna elegida por el parser: `PRECIOUSD` (USD explícito; nunca `PRECIO UNIT`/`PRECIOBS`,
  que están en Bs.S).

### 1.2 `MD LLANOS MAYOR 25-11-2026.xlsx`

- SHA-256: `987655A70FFD017C3D98CCC9D98D4D564EAD4F234431AF81CFD4EFE3FBE22524`
- Hoja: `Lista de Precios` (1.676 filas); encabezado en la **fila 3**.
- Columnas: `Codigo` (A), `Nombre` (B), `Precio` (C, USD), `Alicuota Impuesto` (D),
  `PEDIDO` (E), `MONTO TOTAL` (F). Sin código de barras.
- Valores esperados:
  - 4 → `PHS260` / `ACEITE CHICCO C/VIT E x 110cc` / `3.00`
  - 5 → `PHS033` / `ACEITE CHICCO x 100cc` / `3.1875`
  - 6 → `4548` / `ACEITE DE COCO x30ml - BIOFARCO` / `3.9875`
- No hay símbolo de moneda en el encabezado: el fallback es USD (la referencia del POS).

### 1.3 `TRUJILLO LISTADO DE PRECIOS LAB SIEGFRIED AL 24-11-2026.xlsx`

- SHA-256: `84B5F2096ACA8BBB36BCEFB61C72E657F139330621D1225158B9A43CCFB452C1`
- Hoja: `Hoja1` (4.303 filas); encabezado en la **fila 6**.
- Columnas: `CODIGO` (A), `PRODUCTO` (B), `PRECIO VENTA $` (C, USD), `PRECIO VENTA EN BS
  TASA BCV ...` (D), `DESCUENTO ADICIONAL %` (E), `PRECIO VENTA $ DESPUES DE DESCUENTO`
  (F), `PRECIO VENTA CON DESCUENTO EN BS ...` (G), `PEDIDO` (H), `TOTAL EN $` (I),
  `TOTAL EN BS` (J), `CODIGO DE BARRAS` (K), `PRINCIPIO ACTIVO` (L), `LOTE` (M),
  `FECHA VENCIMIENTO` (N).
- Tasa impresa: `919.8227` en `C4`.
- Valores esperados:
  - 7 → `060103111012` / `ACEMUK 100ML JARABE` / `24.6446` / barcode `7795380043091`
  - 8 → `060103106103` / `ACEMUK 200 MG X 10 COMP EFERVECENTES` / `20.1826` /
    barcode `7795380002333`
- Columna elegida: `PRECIO VENTA $` (USD). Las columnas de descuento no se usan como
  precio: el parser prefiere la primera columna clara de venta en USD.

## 2. Facturas JPEG

8 imágenes sueltas y 3 dentro de
`WhatsApp Unknown 2026-12-12 at 13.19.11.zip`. La primera es una factura manuscrita de
Distribuidora Montaña Dorada con montos en Bs.S y líneas cantidad/descripción/unitario/total.
No se derivan valores esperados de OCR de estas fotos: el OCR manuscrito es best-effort y
requiere revisión humana. No se usan como fixture automático.

Hashes individuales en el historial de la sesión; el ZIP:
`A98138F0B6D090C66FC859CD6ABBB81C22059B284A1D95307A1295F66B450281`.

## 3. Decisión de sanitización

- Los archivos reales **no** se versionan ni se copian a `CommandCenter.Tests`.
- Los fixtures de test son sintéticos: hojas con los tres layouts (encabezado en fila 10,
  3 y 6), una lista en Bs.S con tasa, una en CSV y filas inválidas/duplicadas.
- Si el mantenedor autoriza publicar ejemplos sanitizados, se crearán archivos nuevos con
  códigos/nombres/precios ficticios; nunca se editarán los originales.
