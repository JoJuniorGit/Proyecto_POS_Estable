# Facturas Desktop: casilla IVA 16% por línea y casilla maestra

Objective: agregar en la grilla de facturas una casilla "IVA 16%" por línea (para marcar si el precio/costo de la factura incluye IVA) y una casilla maestra en el encabezado para marcar/desmarcar todas; al marcar una línea, el costo unitario se calcula como precio de factura / 1,16 (neto) y se usa en costos, márgenes sugeridos, staging y confirm.
Branch: V0.20-mobile-remoto (base 4047fe2b)
Delivery strategy: ask-on-risk
Test runner: C:\Users\Amadeo\.dotnet\dotnet.exe test (Release, -p:NuGetAudit=false)

## Specs

S1. `SupplierInvoiceLineViewModel.HasVat` (default false) con casilla por línea en la columna `IVA 16%` (visible si CanMutateCatalog). Al marcarla: `EffectiveUnitCostDocument = round(EditUnitCostDocument * 1.16, 4, AwayFromZero)` (suma 16% extra al costo final); `UnitCostUSD`, costos sugeridos, comparación de costo y `ToStageLine`/`ToConfirmLine` usan ese costo con IVA. Al desmarcarla vuelve al costo de factura sin ajuste. Funciona en preview OCR/manual y en líneas staged (confirm envía corrección de UnitCostDocument aunque el editor esté deshabilitado).
S2. Casilla maestra en el encabezado de la columna `IVA 16%`: propiedad `AreAllLinesVat` tri-estado (true todas, false ninguna/sin líneas, null parcial), setter marca/desmarca todas las líneas; `HasVatLines` habilita el master; cambios por línea actualizan el master.
S3. Tooltip/label explican la regla: marcar suma 16% de IVA extra al costo final (costo unitario x 1,16). No se persiste un campo IVA en producto ni en BD; el ajuste queda aplicado en el costo enviado al staging/confirm.
S4. Tests: line VM divide 116→100 en UnitCostUSD y ToStageLine/ToConfirmLine; master marca/desmarca todas y refleja parcial; build Release 0/0; XAML válido; Desktop single-file desplegado; ANEXO CXL; commits locales sin push.

## Tasks

- T1 | S1,S2 | inline | DONE: `SupplierInvoiceLineViewModel.HasVat` (default false) + `VatMultiplier=1.16m` + `EffectiveUnitCostDocument` (precio factura/1,16 redondeo4); UnitCostUSD/proyecciones/ToStageLine usan costo neto; ToConfirmLine envía corrección de costo cuando HasVat aunque editor deshabilitado; ViewModel `HasVatLines`/`AreAllLinesVat` tri-estado + guard bulk; XAML columna `IVA 16%` con checkbox por línea y checkbox maestro antes de APROBAR; tooltips explican la regla | commit: 8.247
- T2 | S4 | inline | DONE: 2 tests nuevos (VatCheckbox 116→100 en UnitCostUSD/ToStageLine/ToConfirmLine y reversión; VatMasterCheckbox marca/desmarca todas y refleja parcial); build Release 0/0; XAML válido; full 4950 OK / 67 PG baseline; Desktop single-file desplegado (prev9, hash 67C08E8F...); ANEXO CXL; commits locales | commit: 8.247

## Log

L1. Pedido del mantenedor (verbatim): "me acordé, tambien agrega una casilla para marcar si el producto tiene iva y una que los marque o desmarque todos"
L2. Aclaración elegida por el mantenedor: "Ajustar costo con IVA" (al marcar la línea, el costo unitario se ajusta con IVA 16%). Implementación acordada: checkbox marcado = precio/costo de factura incluye IVA 16% → costo unitario neto = precio / 1,16, redondeado a 4 decimales; default desmarcado; master marca/desmarca todas.
L3. Verificación: build Release 0/0; XAML válido; 2 tests nuevos (VatCheckbox 116→100 en UnitCostUSD/ToStageLine/ToConfirmLine y reversión al desmarcar; VatMasterCheckbox todas/parcial/ninguna); full 4950 OK / 67 PG baseline (5017; +2 tests vs 8.246). Desktop single-file desplegado con backup Desktop.Client.prev9.exe y hash 67C08E8FE596FDB3DC69B27CD74632CE4FA053ECCB50F4C8EA7C959524BF42E2; hub sin cambios.
L4. Límites: el ajuste se aplica al costo en staging/confirm y a los cálculos de la vista previa; no persiste un campo "tiene IVA" en el catálogo ni en la línea; la columna se oculta si el rol no puede mutar catálogo; default desmarcado (el maestro permite marcar todas rápidamente). Los Excel no se modificaron para IVA (se marca en la vista previa antes de confirmar).
L5. Commits locales (sin push): 822c9ef6 (feat(8.247) código+tests+feature doc) y commit de docs con ANEXO CXL en docs/reporte.txt referenciando 822c9ef6.
L6. Corrección del mantenedor (verbatim): "la casilla de iva es para sumar porcentaje extra al costo final". Se cambia EffectiveUnitCostDocument de dividir entre 1,16 a multiplicar por 1,16 (16% extra al costo final); se actualizan tooltips, tests (100→116 al marcar; reversión a 100) y se redepliega Desktop; commit 870cb1b2 (fix(8.248)) + ANEXO CXLI. Desktop single-file desplegado con backup prev10 y hash A6D76F122B08D995C4EAB7A798BC979633805EC98FBB740D02A1CA2342F5C3C3.
