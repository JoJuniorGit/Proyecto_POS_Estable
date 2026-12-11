# Bloque 5 de vistas web: 12-cierre-diario, 13-rentabilidad, 14-salud-inventario-productos

Objetivo: corregir la presentación y el copy de las superficies web 12/13/14 sin cambiar contratos de negocio, handlers ni DTOs del backend.
Rama: V0.15 — Entrega: work units locales; push/PR a decisión del mantenedor — Runner: `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint`, `npm --prefix Web.Frontend run build`.

## Specs

S1 — 12 inputs. Reemplazar los inputs oscuros/desbordados por un input compuesto limpio (`w-full max-w-[220px] min-w-0 overflow-hidden rounded-lg border`) con prefijo `Bs.S`/`$`, fondo claro/oscuro correcto, `tabular-nums` alineado a la derecha y 0 px de desbordamiento en 1280–1440 px y pantallas estrechas.

S2 — 12 copy y arqueo. Quitar el anglicismo: `Cierre Ciego de Caja (Blind Close)` → `Cierre ciego de caja`. Auditar la duplicidad `Efectivo USD` vs `Efectivo USD contado`: si es el mismo concepto consolidar sin romper el payload y usar la nota `Opcional: si se deja vacío se conserva el cierre sin arqueo USD.`; si el backend exige ambos, rotular la diferencia. En `Single`, ocultar filas USD y `Tasa del Día (Informativa)`.

S3 — 12 tipografía y CTA. Sans-serif + `tabular-nums` en cédula, badges y tasa; tarjetas planas `shadow-none`; CTA `Procesar cierre` en `#7C3AED` con hover `#6D28D9`.

S4 — 13 encabezado y exportaciones. Eliminar el encabezado duplicado y mover `Actualizar` al Topbar con `useTopbarConfig`. Exportaciones unificadas `CSV`, `Excel`, `PDF` (`XLSX` se rotula `Excel`).

S5 — 13 copy y contraste. `Cobros sin fee` → `Cobros sin comisión`. Corregir contraste WCAG en utilidad/KPIs con emerald-700/400, amber-700/400 y blue-700/400. El switch Devengado/Percibido/Ambos activo usa `bg-[#7C3AED] text-white font-semibold`.

S6 — 13 layout y Single. Eliminar sombras (`shadow-none`); reorganizar los 13 KPIs sin hueco huérfano (4+4+3 o filas completas); envolver el estado vacío en una tarjeta plana de 1 px; en `Single`, ocultar `DIFERENCIA FX (INFORMATIVA)` reajustando la fila.

S7 — 14 ortografía y trato formal. Restaurar tildes en `Rotación`, `ALTA/MEDIA ROTACIÓN`, `Aplicar promoción / descuento`, `días`, `Categoría(s)`, `Distribución`, `búsqueda`. Estado vacío formal: `Ajuste la categoría, la ventana de ventas o el umbral de stock muerto, o limpie la búsqueda para ampliar el universo analizado.`

S8 — 14 encabezado, leyenda y CTA. Eliminar el `<h1>` duplicado y mover `Actualizar` al Topbar. Mostrar la leyenda de ventana una sola vez en `FILTROS DEL REPORTE` (`Ventana: 90 días · Stock muerto ≥ 60 días`). CTA `Aplicar promoción / descuento` deshabilitado neutro con 0 productos elegibles/seleccionados y activo `#7C3AED` con ≥1 aplicable.

S9 — 14 contraste, sombras y paginador. Corregir contraste en porcentajes (emerald-700, amber-700, red-700 / 400 en oscuro). Quitar sombras e integrar el paginador en el pie `border-t` de la tarjeta (`1 producto` / `{n} productos`). Respetar el símbolo dinámico en `CAPITAL INMOVILIZADO` y `Valor total`.

S10 — Tests, capturas y compuerta. Tests `node:test`: 12 sin `Blind Close`, oculta USD/tasa en `Single`, payload correcto; 13 sin `fee`, botón `Excel`, oculta `DIFERENCIA FX` en `Single`; 14 tildes, trato formal, leyenda única, CTA deshabilitado con 0 elegibles. Compuerta completa (test/lint/build, 0 bytes `\r`). Regenerar 12/13/14 claro/oscuro con el harness y verificar: inputs limpios sin desborde; KPIs sin hueco ni `fee`; ortografía, CTA neutro y paginador anclado.

## Tasks

- T1 | S1, S2, S3 | F1 12: cierre diario (inputs compuestos, copy, arqueo USD, tipografía, CTA) | delegated (W1) | completed: `RegisterClosePage.block5.test.js` 6/6 y focalizados 21/21; input compuesto, `resolveVisibleMethods`, copy sin anglicismo, arqueo USD rotulado, tarjetas planas y CTA violeta.
- T2 | S4, S5, S6 | F2 13: rentabilidad (Topbar, exportaciones, contraste, KPIs, Single) | delegated (W2) | completed: 23/23 focalizados; encabezado único, `Actualizar` en Topbar, toolbar CSV/Excel/PDF, contraste AA, switch violeta, 13 KPIs 4+4+3 / 10 KPIs 4+4+2, empty card y FX oculto en Single.
- T3 | S7, S8, S9 | F3 14: salud de inventario (tildes, Topbar, leyenda única, CTA, paginador) | delegated (W3) | completed: 19/19 focalizados; tildes/trato formal, `Actualizar` + CTA en Topbar, leyenda única, CTA neutro con 0 elegibles, porcentajes 700/400, sin sombras y paginador anclado.
- T4 | S10 | Tests, capturas claro/oscuro, compuerta y cierre | delegated (W4, tras T1–T3) | completed: 63/63 focalizados; lint 0/0; build web OK; `dotnet build CommandCenter.slnx -c Release` 0/0; 0 bytes `\r`; capturas claro/oscuro 12/13/14 verificadas. Suite web 1348/1349 con 1 fallo ajeno en `RegisterPage` (`Tasa Actual`, otro bloque).

## Log

- L1 (2026-12-11, verbatim — pedido del mantenedor): "OBJETIVO
Corregir Bloque 5: 12-cierre-diario, 13-rentabilidad, 14-salud-inventario-productos.

Frente 1 — 12-cierre-diario (Subagente 1, paralelo)

Fix crítico inputs: reemplazar inputs oscuros/desbordados por input compuesto limpio (w-full max-w-[220px] min-w-0 overflow-hidden rounded-lg border) con prefijo Bs.S/$, fondo claro/oscuro correcto, texto tabular-nums alineado a la derecha, 0px desbordamiento en 1280–1440px y pantallas estrechas.

Quitar anglicismo: Cierre Ciego de Caja (Blind Close) → Cierre ciego de caja. Auditar duplicidad Efectivo USD vs Efectivo USD contado: consolidar si mismo concepto (con nota “Opcional: si se deja vacío se conserva el cierre sin arqueo USD.”) sin romper payload, o rotular diferencia si backend exige ambos. En Single, ocultar filas USD y Tasa del Día (Informativa).

Sans-serif + tabular-nums en cédula, badges y tasa; tarjetas planas shadow-none; CTA Procesar cierre en #7C3AED/hover #6D28D9.

Frente 2 — 13-rentabilidad (Subagente 2, paralelo)

Eliminar encabezado duplicado; mover Actualizar al Topbar; exportaciones unificadas CSV, Excel, PDF (XLSX→Excel).

Cambiar Cobros sin fee → Cobros sin comisión; corregir contraste WCAG en utilidad/KPIs (emerald-700/400, amber-700/400, blue-700/400); switch Devengado/Percibido/Ambos activo bg-[#7C3AED] text-white font-semibold.

Eliminar sombras (shadow-none); reorganizar 13 KPIs sin hueco huérfano (4+4+3 o filas completas); envolver estado vacío en tarjeta plana 1px; en Single, ocultar DIFERENCIA FX (INFORMATIVA) reajustando fila.

Frente 3 — 14-salud-inventario-productos (Subagente 3, paralelo)

Ortografía/trato formal: restaurar tildes en Rotación, ALTA/MEDIA ROTACIÓN, Aplicar promoción / descuento, días, Categoría(s), Distribución, búsqueda; estado vacío formal: Ajuste la categoría, la ventana de ventas o el umbral de stock muerto, o limpie la búsqueda para ampliar el universo analizado.

Eliminar <h1> duplicado; mover Actualizar al Topbar; mostrar leyenda de ventana una sola vez en FILTROS DEL REPORTE (Ventana: 90 días · Stock muerto ≥ 60 días).

CTA Aplicar promoción / descuento deshabilitado neutro con 0 productos elegibles/seleccionados; activo #7C3AED con ≥1 aplicable. Corregir contraste en porcentajes (emerald-700, amber-700, red-700 / 400 oscuro). Quitar sombras e integrar paginador en pie 
border-t
 de la tarjeta (1 producto/{n} productos). Respetar símbolo dinámico en CAPITAL INMOVILIZADO y Valor total.

Frente 4 — Tests, capturas y compuerta (Subagente 4, tras F1–F3)

Tests node:test: 12 sin (Blind Close), oculta USD/tasa en Single, payload correcto; 13 sin fee, botón Excel, oculta DIFERENCIA FX en Single; 14 tildes, trato formal, leyenda única, CTA deshabilitado con 0 elegibles.

Ejecutar compuerta completa (test/lint/build, 0 bytes \r).

Si hay harness, regenerar 12/13/14 claro/oscuro verificando: inputs limpios sin desborde; KPIs sin hueco ni fee; ortografía, CTA neutro y paginador anclado.

Reportar resolución de las dos filas Efectivo USD en 12, archivos tocados y resultados de compuerta."

- L2 (2026-12-11): línea base focalizada verde: 12 = 15/15, 13/14 = 23/23. Archivos objetivo: `RegisterClosePage.{jsx,css}`, `ProfitabilityPage.{jsx,css}`, `InventoryHealthPage.{jsx,css}` y sus tests. Superficies disjuntas para W1/W2/W3; W4 verifica y captura.
- L3 (2026-12-11): resolución de duplicidad USD en 12: el backend exige ambos conceptos. `payloadAmounts` declara el efectivo por método (insumo del rollover de gaveta) y `actualClosingBalanceUsd` alimenta el arqueo físico USD vs. esperado (`ExpectedClosingBalanceUsd`/`DifferenceUsd`). Se mantienen ambos y se rotula la diferencia: el bloque separado se identifica como arqueo físico independiente y conserva la nota de opcionalidad; no se toca el contrato.

- L4 (2026-12-11): T1/T2/T3 implementadas en paralelo con superficies disjuntas. T1: `resolveVisibleMethods` filtra USD en Single y alimenta formulario, pre-envío, chequeo de ceros y payload; input compuesto con prefijo segmentado; `Cierre ciego de caja`; arqueo USD rotulado como conteo independiente; 21/21 focalizados. T2: `EnterprisePageHeader` eliminado; refresh visible en Topbar; exportaciones `CSV/Excel/PDF` con `xlsx` interno; `Cobros sin comisión`; paleta 700/400; switch #7C3AED; helper `kpiSpanClass` (11→4+4+3, 10→4+4+2); empty card plana; 23/23 focalizados. T3: tildes y trato formal, encabezado eliminado, `Actualizar` + CTA en Topbar, leyenda única `Ventana: 90 días · Stock muerto ≥ 60 días`, CTA neutro con 0 elegibles, contraste 700/400, paginador dentro de la tarjeta con singular `producto`, símbolo `symbolFor('USD')`; 19/19 focalizados. Seam check combinado: **63/63 tests, 0 fallos**. Ajustes del padre: `Actualizar` visible en el Topbar de 13 y altura `ent-btn-sm` del CTA de 14. Archivos normalizados a LF (0 bytes `\r`). Queda T4: suite completa, lint, build, `dotnet build` y capturas claro/oscuro.

- L5 (2026-12-11): T4 ejecutada inline porque el subagente verificador falló por red (`getaddrinfo ENOTFOUND opencode.ai`), no por el código. Evidencia final: focalizados **63/63**; `npm --prefix Web.Frontend run lint` **0 warnings/0 errors**; `npm --prefix Web.Frontend run build` OK; `dotnet build CommandCenter.slnx -c Release` **0 advertencias/0 errores**; **0 bytes `\r`** en los 15 archivos del bloque. Suite web completa: **1348/1349**, con un único fallo ajeno a este bloque en `src/components/register/DualSecondaryCurrencyRegisterWeb.test.js:163`: espera `Tasa Actual: COP … / USD` en `RegisterPage`, pero `RegisterPage.jsx` ya no pinta ese bloque por cambios concurrentes de otro bloque (confirmado en su diff: se removió el `{isDual && …}` con `Tasa Actual`). No se tocó `RegisterPage` ni su test. Capturas regeneradas en `artifacts/vistas-web-bloque5-light` y `artifacts/vistas-web-bloque5-dark` (cierre-diario, rentabilidad, salud-inventario-productos). Verificación visual: 12 sin "Blind Close", título "Cierre ciego de caja", inputs compuestos claros/oscuros sin desborde (se corrigió el fondo gris del tema claro moviendo el reset de `.atm-amount-input` a `@layer components`, porque `@layer pages` gana en declaraciones `!important`), CTA violeta y tarjetas planas; 13 con encabezado único, Actualizar en Topbar, CSV/Excel/PDF, "Cobros sin comisión", toggle violeta, 4+4+3 sin hueco y empty card plana; 14 con tildes, leyenda única, CTA neutro con 0 elegibles, sin sombras y paginador anclado al pie (0 productos / Página 1 de 1). El `npm run build` regeneró el bundle en `Backend.API/wwwroot` (59 rutas de assets); no se commiteó nada. T4 cierra con el fallo externo documentado.
