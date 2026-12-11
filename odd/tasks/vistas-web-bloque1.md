# Bloque 1 de vistas web: Shell + 00-login + 01-pos + 02-pedidos-guardados

Objetivo: auditar y corregir la presentación de las tres primeras superficies web (shell/login, POS y pedidos guardados) sin cambiar contratos de negocio ni handlers existentes.
Rama: V0.15 — Entrega: work units locales; push/PR a decisión del mantenedor — Runner: `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint`, `npm --prefix Web.Frontend run build`, `dotnet build CommandCenter.slnx -c Release`.

## Specs

S1 - Shell + 00-login. La cabecera del sidebar muestra el nombre del comercio (`/api/settings/company-name`) o el fallback `CommandCenter`, con subtítulo `Sistema POS`; nunca el usuario. El pie no duplica la identidad cuando nombre = rol (case-insensitive): `Administrador (Administrador)` se reduce a `Administrador`. El pill de tasa del topbar usa `{símbolo secundario} {tasa} / {código primario}` (p. ej. `Bs.S 50,00 / USD`), tabular-nums, y permanece oculto en Single. Login: `<label>` visibles y asociados (`htmlFor`/`id`) para Usuario y Contraseña; tarjeta plana (`box-shadow: none`, borde limpio); CTA `Ingresar` con `#7C3AED` y hover `#6D28D9`.

S2 - 01-pos. Guardar (F4) con contraste WCAG: claro `amber-50`/`amber-400`/`amber-900`; oscuro `amber-500/15`/`amber-200`. Eliminar deshabilitado neutro y legible; destructivo al habilitar. CTAs con capitalización normal: `Cobrar (F1)`, `Guardar (F4)`. Barra de cliente alineada al borde izquierdo del área principal (no centrada). Fila de dos botones proporcionados h-10: `Precio manual (F6)` + `Eliminar`, conservando handlers y `data-testid`. Stepper de cantidad como una sola cápsula `overflow-hidden rounded-lg border`, input sin borde propio (`border-0`, `rounded-none`, divisores `border-x`), paridad con 13-edit-sale.

S3 - 02-pedidos-guardados. El contador `En espera` y el paginador nunca muestran 0 con pedidos visibles: `getPendingSalesPage` cae a `offset + items.length` cuando falta/0 `X-Total-Count`, y la página usa fallback a `orders.length`. El fixture dev (`modalGalleryMocks`) envía `X-Total-Count`. Pluralización `1 pedido` / `{n} pedidos` (pill y `Mostrando ...`). USD `$ 4,30` con `emerald-700` claro / `emerald-400` oscuro (o slate de paridad). Fecha `es-VE` `dd/MM/yyyy · HH:mm a. m.`. Separador `·` entre monedas en el pill de total de página, tabular-nums, USD oculto en Single.

S4 - Pruebas y compuerta. Tests `node:test`: 02 nunca 0 con ítems + pluralización; 00-login labels asociados; shell sin `Administrador (Administrador)` duplicado y sin tasa/USD en Single. Compuerta: test/lint/build web, build .NET Release 0/0, archivos tocados con LF (0 bytes `\r`). Capturas 00/01/02 en claro y oscuro si el harness está disponible.

## Tasks

- T1 | S1 | Shell + login (Sidebar, TopBar, LoginPage, settingsApi, mocks, tests) | inline | completado
- T2 | S2 | POS (SummaryPanel, PosPage, CSS, stepper) | inline | completado
- T3 | S3 | Pedidos guardados (página, filas, API fallback, fixture, tests) | inline | completado
- T4 | S4 | Compuerta + capturas + cierre | inline | completado con nota de árbol concurrente

## Log

- L1 (2026-12-11, verbatim): objetivo y frentes 1–4 del pedido del mantenedor (Shell/00-login, 01-pos, 02-pedidos-guardados, pruebas y compuerta).
- L2 (2026-12-11): causa raíz del contador confirmada: `modalGalleryMocks.js` responde `/api/sales/pending` sin `X-Total-Count`; `api.getWithMeta` lee 0 y la página pinta 0 aunque la fila exista. Se corrige el fixture y se agrega fallback `offset + items.length` en `getPendingSalesPage`.
- L3 (2026-12-11): T1-T3 completados. Evidencia: focalizados 36/36 (Sidebar/TopBar/Login/count/paginación/filas/SummaryPanel); `npm run lint` 0/0; `npm run build` OK; `dotnet build CommandCenter.slnx -c Release` 0 warnings/0 errores. Capturas 00/01/02 regeneradas en claro y oscuro (`artifacts/vistas-web` y `artifacts/vistas-web/dark`).
- L4 (2026-12-11): árbol compartido con el Bloque 2. Durante la ventana de edición la suite completa tuvo fallos transitorios ajenos (`PendingPickupsPage`, `CreditReceivablesPage`, `CatalogPage`); al estabilizarse el árbol, `npm --prefix Web.Frontend test` cerró 1293/1293. Los tests del Bloque 1 están verdes y no se tocaron archivos del Bloque 2.
