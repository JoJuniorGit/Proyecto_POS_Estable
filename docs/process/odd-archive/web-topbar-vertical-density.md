# Optimización de Densidad Vertical en Web.Frontend (Topbar Única + Slots)

Objetivo: eliminar la duplicación de títulos y tasas BCV en `Web.Frontend` promoviendo `TopBar` a cabecera única con slots (`icon`, `title`, `tooltip`, `tabs`, `actions`), removiendo el `ThemeToggle` duplicado del `Sidebar` y fusionando las barras de búsqueda/filtro dentro de la tarjeta de tabla en las vistas prioritarias.
Branch: `V0.15`
Test runner: `npm run lint && npm test && npm run build` (en `Web.Frontend`)

## Specs

S1. `TopbarContext` (`TopbarProvider`, `useTopbarConfig`) integrado en `Layout.jsx` + `TopBar.jsx`:
  - Izquierda: ícono `28×28px` violeta suave, título único, botón/ícono discreto `ⓘ` con tooltip de ayuda, y slot `tabs` separado por divisor vertical.
  - Derecha: slot `actions` con divisor vertical, píldora única de tasa (oculta en `Single`, tooltip con equivalencia `1 USD = X Bs.S` y alerta si >24h), y único `ThemeToggle` de la app (eliminado del pie de `Sidebar.jsx`).
  - Responsive `< md` / `< lg`: wrap limpio sin desbordamiento horizontal; padding de `.app-content` compacto (`0.75rem 1.25rem`).

S2. `PendingPickupsPage`: elimina `EnterprisePageHeader`, inyecta `Retiros Pendientes` + `ⓘ` + `Refrescar` en `TopBar`, compacta la tira KPI y mantiene búsqueda/filtros dentro de la tarjeta de tabla.

S3. `PendingOrdersPage`: elimina `EnterprisePageHeader` y chip duplicado `Tasa BCV del Día`, inyecta `Pedidos Guardados` + `ⓘ` + `Anular Pedido` + `Actualizar` en `TopBar`, fusiona búsqueda + `En espera: N` + `Total de esta página` como banda superior de la tarjeta de tabla, y cambia cabecera `TOTAL FACTURA` → `TOTAL ESTIMADO`.

S4. `CreditReceivablesPage` (+ `CreditReceivablesPaidSection`): elimina `EnterprisePageHeader` y fila de `Tasa del día`, inyecta `Cuentas por Cobrar` + `ⓘ` + `tabs` (`Deudas Pendientes (N)` | `Deudas Pagadas (M)`) + `Actualizar` en `TopBar`, compacta KPIs y fusiona búsqueda/filtros dentro de la tarjeta de tabla en ambas pestañas.

S5. `HistoryPage` y `StockCountPage` (vista de sesiones): migran `EnterprisePageHeader` a `useTopbarConfig` para paridad total.

S6. Verificación: `npm run lint`, `npm test` (incluyendo `TopBar.test.js` y `Sidebar.test.js`) y `npm run build` en verde; modos Claro/Oscuro y responsive intactos.

## Tasks

| ID | Specs | Route | Estado | Commit |
| --- | --- | --- | --- | --- |
| T1 | S1 | inline | hecho | ANEXO CIV |
| T2 | S2 | inline | hecho | ANEXO CIV |
| T3 | S3 | inline | hecho | ANEXO CIV |
| T4 | S4 | inline | hecho | ANEXO CIV |
| T5 | S5, S6 | inline | hecho | ANEXO CIV |

## Log

L1 (2026-11-29): Pedido del usuario (resumido): unificar cabecera y tasa en `TopBar` mediante slots reutilizables, quitar `ThemeToggle` del `Sidebar`, compactar KPIs/padding y fusionar buscadores con sus tarjetas de tabla en `PendingPickupsPage`, `PendingOrdersPage`, `CreditReceivablesPage` y demás vistas de tablas (`HistoryPage`, `StockCountPage`), verificando con `lint`, `test` y `build`.

L2 (2026-11-29): Verificación en `Web.Frontend`: `npm run lint` (0 warnings, 0 errors), `npm test` (suite completa en verde, incluyendo `TopBar.test.js` con slots/tooltip, `Sidebar.test.js` y tests de vistas) y `npm run build` (`built in 1.36s`).

L3 (2026-11-29): Work unit cerrado y documentado en ANEXO CIV. Verificación final de la sesión: `dotnet build CommandCenter.slnx -c Release` 0/0; `npm test` 856/856; `npm run lint` 0/0; tests WPF enfocados 42/42. Suite .NET completa 4664 superadas y 62 fallos ambientales del carril PostgreSQL sin `TEST_POSTGRES_CONNECTION`.
