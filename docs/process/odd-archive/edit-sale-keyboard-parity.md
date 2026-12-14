# Editar Productos del Pedido — paridad de atajos WPF ↔ Web

Objetivo: operar el modal de edición de pedidos sin ratón con F2/F4/F8, ↑/↓, +/− y Supr, sin secuestrar texto editable ni filtrar eventos al POS subyacente, en Desktop.Client (WPF) y Web.Frontend.
Rama: V0.15 · Entrega: work units locales; sin commit automático (pedido explícito) · Runner: wrappers `scripts/Run-*Tests.ps1` + `npm --prefix Web.Frontend test`.

## Specs

S1 — F2 enfoca y selecciona el texto del buscador del modal; responde siempre, incluso dentro de un campo editable.
S2 — ↑/↓ seleccionan la fila activa de la tabla cuando el desplegable de búsqueda está cerrado; al abrir y al agregar un ítem queda seleccionada la primera fila o la última agregada.
S3 — `+` (`Add`/`OemPlus`) y `−` (`Subtract`/`OemMinus`) aplican el mismo `step` de la línea y recalculan Mayor/Detal en vivo; nunca alteran una línea con Precio Manual.
S4 — `Supr` elimina la fila seleccionada, incluidas las de Precio Manual, y reajusta la selección a la fila adyacente.
S5 — F8 ejecuta Cancelar y cierra el modal; F4 ejecuta Guardar cambios solo si `CanSave`/`canSave` y no hay guardado en curso.
S6 — `Supr`, `+` y `−` no interfieren al escribir en buscador o inputs editables; F2/F4/F8 se consumen siempre (`e.Handled` / `preventDefault`).
S7 — Cero fugas al POS: captura global con limpieza (web) y `PreviewKeyDown` (WPF); en WPF el POS recupera el foco operativo al cerrar.
S8 — Hints compactos: `Buscar... (F2)`, `Cancelar (F8)`, `Guardar cambios (F4)` y leyenda `↑/↓ · +/− · Supr`, sin perder densidad, sticky header, `data-testid` ni contraste AA/AAA.
S9 — Pruebas: resolver puro de atajos en ambos clientes, bloqueo de cantidad manual y compuerta completa (`build`, suites, lint, build web y 0 `\r` en `Backend.API/wwwroot/index.html`).

## Tasks

- T1 | S1-S7 | WPF: resolver puro `EditSaleDialogKeyboard` + `PreviewKeyDown` del modal, selección de fila, comandos bloqueados en Precio Manual, foco POS al cerrar | inline | hecho
- T2 | S8 | WPF: hints y leyenda en XAML | inline | hecho
- T3 | S1-S7 | Web: resolver puro de atajos, listener capture con cleanup, selección activa, stepper por teclado | inline | hecho
- T4 | S8 | Web: hints, leyenda y fila activa accesible (tema claro/oscuro) | inline | hecho
- T5 | S9 | Pruebas WPF (`EditSaleDialogKeyboardTests` + comando manual) y web (`EditSaleModal.shortcuts.test.js`) | inline | hecho
- T6 | S9 | Compuerta: build Release, suites .NET, web test/lint/build, 0 `\r` en index.html, ANEXO | inline | hecho

## Log

- L1 (2026-12-12, verbatim — pedido del mantenedor): "OBJETIVO GENERAL Implementar paridad completa de atajos de teclado en el modal de edición de pedidos (`Editar Productos del Pedido`) tanto en `Desktop.Client` (WPF) como en `Web.Frontend`, garantizando operación ágil sin ratón, respeto a reglas de negocio y aislamiento de eventos respecto al POS subyacente. ..."
- L2 (2026-12-12): exploración read-only. WPF: `EditSaleDialog.xaml(.cs)` + `EditSaleDialogViewModel` + `EditableSaleItemVm`; el POS ya bloquea atajos con `HasOpenModalDialog` y restaura foco por mensajes. Web: `EditSaleModal.jsx` (modal sin atajos propios), `SearchBar` con `focus()` imperativo, `usePosHotkeys` bloquea funciones con modal abierto. Tests web = node:test + SSR (sin DOM), de ahí el resolver puro.
- L3 (2026-12-12): implementación y cierre. WPF: `EditSaleDialogKeyboard` resuelve F2/F4/F8/↑/↓/+/−/Supr; el modal lo consume en `PreviewKeyDown`, selecciona primera fila/last added, reajusta tras Supr y bloquea cantidad manual también en `EditableSaleItemVm`. Foco devuelto a PendingOrders vía `EditSaleDialogClosedMessage`. Web: `resolveEditSaleShortcut` + listener capture/cleanup, fila activa `selected`/`aria-selected`, step compartido, `isSavingRef` contra doble guardado, hints y leyenda. Evidencia: build Release 0/0; NoDocker 5812/5812; web 1457/1457; lint 0/0; vite build OK; index.html 0 CR; ANEXO CXLV. Sin commit (pedido explícito).
- L4 (2026-12-12, follow-up): **SearchBar con navegación por flechas**. `resolveSuggestionKeyAction` (wrap-around, Enter sobre la activa o primera, Escape cierra) + `activeIndex` reseteado al cambiar consulta/resultados/limpiar; `SuggestionList` marca `is-active`, `role=listbox/option` y `aria-activedescendant` con scrollIntoView. Pruebas `SearchBar.keyboard.test.js` (8). Gate: web 1465/1465; lint 0/0; build OK; index.html 0 CR; `dotnet build` 0/0. ANEXO CXLVI. Sin commit.
- L5 (2026-12-12, follow-up): **columnas y validación numérica**. WPF `RegisterReturnDialog` y web `RegisterReturnModal` eliminan `SUBTOTAL HIST.` y `ACCIÓN`; el ancho se reparte con REINGRESO/MERMA simétricas. Los 3 inputs de cantidad del modal WPF usan `QuantityInputBehavior` con `AllowDecimals={Binding IsFractional}` y 3 decimales. Auditoría: POS inline, EditSale, ManualPrice, PartialDelivery, CreditReturn y AdjustStock ya cumplen; web QuantityInput/RegisterReturn/CreditReturn/PartialDelivery/ManualPrice también; StockCount backend rechaza decimales en no fraccionarios. Nuevo `RegisterReturnDialogUiTests`. Gate: NoDocker 5815/5815; web 1466/1466; lint 0/0; build OK; 0 CR; build .NET 0/0. ANEXO CXLVII. Sin commit.
- L6 (2026-12-12, follow-up): **custodia sin +stock y filas por origen**. Backend: `InventoryService.Returns` ya no suma custodia al stock; crea movimiento kardex 0 y solo `GoodConditionQty` incrementa stock. `ComputeReturnImpact` rechaza merma sin entregado con mensaje explícito. DTO gana alias `DeliveredAvailableQty`/`CustodyAvailableQty`. WPF/web eliminan CUSTODIA, restauran SUBTOTAL/ACCIÓN y parten filas Entregado/En custodia (mixta = 2 filas), con Máx por fila, Devolver todo, merma deshabilitada en custodia y micro-resumen de impacto. Gate: build 0/0; NoDocker 5823/5823; web 1471/1471; lint 0/0; build OK; 0 CR. Postgres lane intentado pero bloqueado por falta de TEST_POSTGRES_CONNECTION. ANEXO CXLVIII. Sin commit.
- L7 (2026-12-12, follow-up final): **recorte de SUBTOTAL HIST. y ACCIÓN**. Por pedido posterior se eliminan ambas columnas (y el Máx por fila) en WPF y web; quedan PRODUCTO, DISP., REINGRESO / LIBERAR y MERMA (SIN STOCK), con ancho 44/12/22/22 en web y star widths equivalentes en WPF. Se mantienen filas por origen, Devolver todo (Máx), merma deshabilitada en custodia e impacto. Gate: build 0/0; NoDocker 5823/5823; web 1471/1471; lint 0/0; build OK; 0 CR. ANEXO CXLIX. Sin commit.
