# Pending orders detail centralization (WPF + Web)

Objective: make Pedidos Guardados a read-only table with one eye action per row; open the order detail only from that eye; centralize Cobrar, Editar and Anular in the detail footer with WPF parity.
Branch: V0.15. Delivery: work-unit slices on the feature branch. Runners: `dotnet build CommandCenter.slnx -c Release` + `dotnet test`; `npm test` + `npm run lint` + `npm run build` in `Web.Frontend`.

## Specs

S1. WPF and Web remove every row action except the eye (`👁`): no `Cobrar`, no `⋯`, no `Editar`, no `Anular`, no inline-expansion chevron/`RowDetails`. Web also removes the topbar `Anular Pedido`.
S2. The eye button is 32×32 or 34×34, border `#94A3B8` (light) / subtle dark border, icon `#1E293B` light / `#E2E8F0` dark, hover `#EDE9FE` / `#6D28D9`. Tooltip / `aria-label` is exactly `Ver detalle del pedido`, with a stable AutomationId / data-testid.
S3. The actions column is 84–96 px wide, centered or header-aligned; the recovered width goes to `CLIENTE`.
S4. The detail opens only when the eye is pressed. Clicking order number, date, customer, total or empty row space never opens it; passive row selection/hover is allowed. No inline expansion remains.
S5. Detail header: `Pedido #{Id}`, `En espera`, creation date/time, `‹` / `›` navigation over the filtered current page, and `×` close with Esc and backdrop.
S6. Detail body: customer full name + cédula/RIF + phone when present; cashier/creator; item table `PRODUCTO`, `CANT.`, `P. UNIT.`, `SUBTOTAL`; previous payments/abonos only when they exist; financial summary with `Tasa vigente` and `Total equivalente` hidden in `Single`, and `Total estimado` in the primary currency.
S7. Detail footer, both platforms: `Anular` destructive secondary outline (never solid next to Cobrar), `Editar` neutral high-contrast secondary, `Cobrar` institutional primary `#6D28D9` / hover `#5B21B6` with white SemiBold text.
S8. `Anular` opens an explicit confirmation showing order number, customer and amount. Cancel keeps the detail open. Only after server success close the detail, refresh the table and KPIs/counts. A backend reason is captured only if the endpoint supports it (it does not today).
S9. `Editar` opens the existing edit-products modal (`EditOrderProductsDialog` in WPF / `EditSaleModal` in Web). On success, the open detail reloads with new items/totals and the table row/totals stay in sync.
S10. `Cobrar` opens `Finalizar Cobro` prefilled with the order and customer, preserving cash/credit, payment methods and custody when applicable. On completion close checkout and detail, refresh the list, KPIs and pagination.
S11. RBAC: each action checks permissions. If the role cannot act, hide or disable it with a clear tooltip; the eye always allows consulting. While Anular/Editar/Cobrar executes, disable footer actions and show loading to prevent duplicate submissions. A cross-terminal conflict shows a clear message, closes the detail when the order is no longer pending, and reloads. `‹`/`›` updates the highlighted row and footer state. `Single` hides rate and `$` equivalents.
S12. Acceptance: WPF builds 0 warnings/0 errors and its full suite is green (adding tests that row click does not open the drawer, only the eye does, and the three footer actions work). Web `npm run lint`, `npm test`, `npm run build` are green with tests for the exclusive eye trigger and charge/edit/cancel from the detail in light and dark mode.

## Tasks

T1. WPF table cleanup: remove row-click handler, Cobrar/⋯/menu, inline expansion; keep only the eye, 92 px actions column, redistribute to Cliente; clean dead styles/code-behind. S1-S4. Status: completed.
T2. WPF detail behavior: keep detail open during edit/checkout, close on successful completion, keep on cancel; add busy state/double-submit guard, payment guard for Anular, contact phone, RBAC tooltips, Esc layering. S5-S11. Status: completed.
T3. WPF tests: update drawer/checkout/edit/cancel tests and add exclusive-eye / row-click coverage. S12. Status: completed.
T4. Web table cleanup: desktop row and mobile card only eye; remove topbar Anular, `RowActionsMenu`, inline expanded rows/chevrons; CSS width and hover/dark tokens. S1-S4. Status: completed.
T5. Web detail UI: extend `OrderDetailModal` with phone, payments section, footer actions, busy/loading states and Single/Dual presentation. S5-S8. Status: completed.
T6. Web action integration: detail Cobrar/Editar/Anular wired to existing CheckoutModal/EditSaleModal/confirm flow with claim/release, detail refresh/close, list/KPI reload and concurrency handling. S8-S10. Status: completed.
T7. Web modal stack: Esc closes only the topmost modal (detail stays when a child modal is open). S5/S11. Status: completed.
T8. Web tests: rows only eye, no row click, detail footer actions, payment/phone rendering, modal Esc layering, light/dark classes. S12. Status: completed.
T9. Final verification: build/test/lint/build both platforms, report known PostgreSQL lane without `TEST_POSTGRES_CONNECTION`. S12. Status: completed (commit 01b818a).

## Log

L1 (2026-11-29, verbatim request): Centralización de Acciones en Detalle de Pedidos Guardados (Paridad WPF + Web). Unificar el flujo operativo de Pedidos Guardados en Desktop WPF y Web POS: la tabla solo consulta con una única acción visible por fila (ojo), el detalle se abre únicamente con el ojo, y Cobrar/Editar/Anular se centralizan en el detalle con paridad Web/WPF, RBAC, doble envío, concurrencia, navegación y régimen Single/Dual. El pedido completo, con criterios de aceptación, está en el mensaje del mantenedor del 2026-11-29.

L2 (2026-11-29, implementation decision): Se reutiliza el `OrderDetailModal` web existente (modal centrado) como equivalente permitido del Slide-Over WPF. `EditSaleModal` ya cubre búsqueda, alta/baja de líneas, stepper reactivo y guardado contra `PUT /api/sales/{id}/items`; solo se centraliza su acceso desde el detalle. La anulación usa el modal de confirmación propio existente y `POST /api/sales/{id}/cancel`.
L3 (2026-11-29, implementation): WPF: tabla con único ojo 32×32 y columna 92, fila sin handler de apertura; detalle conserva acciones, se mantiene abierto al editar/cobrar parcial y cierra al liquidar/anular; Anular bloqueado con abonos; busy state deshabilita footer y Escape; teléfono del cliente visible; crédito habilitado en checkout override. Web: filas/card solo ojo, topbar Anular eliminado, detalle con teléfono/pagos/footer, cobro/edición/anulación con claim/release y recarga, crédito en checkout override, pila de modales para Escape topmost y bloqueo de doble envío.
L4 (2026-11-29, verification): WPF `dotnet build` 0/0; tests nuevos de tabla/detalle/crédito verdes. Web `npm run lint` 0/0, `npm test` 876/876, `npm run build` OK. La suite WPF no-Postgres conserva únicamente los fallos del carril PostgreSQL sin `TEST_POSTGRES_CONNECTION` como fallo ambiental conocido.
L5 (2026-11-30, closure): commit `01b818a` en `V0.15` con todos los cambios pendientes y push a `origin/V0.15`. Verificación final Web 877/877, lint 0/0, build OK; WPF build 0/0 y 4705 tests no-Postgres verdes, con los 19 fallos ambientales del carril PostgreSQL sin conexión configurada.
