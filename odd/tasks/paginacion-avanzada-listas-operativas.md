# Feature: Advanced catalog-style pagination for operational lists

Branch: V0.15. Delivery strategy: ask-on-risk. Test runner: `dotnet test` + `npm test` (Web.Frontend). Route: delegated per task.

## Specs

- **S1 — Pedidos Guardados (WPF + Web).** The list uses the catalog-style advanced pagination bar (first/previous/numbered pages/next/last, page summary, go-to page) at **25 rows per page**, with server-side paging. The existing search must match the whole dataset, not the current page: server filters by sale id, customer name, and customer cedula/RIF.
- **S2 — Retiros Pendientes / Mercancía en Custodia (WPF + Web).** Same advanced pagination at **25 rows per page**, server-side. Search (invoice/customer/cedula), status filter (all / not picked up / partial) and sort (newest / oldest / most pending units) execute on the server over the whole dataset. The status chip counts reflect the whole search-filtered dataset, not only the current page.
- **S3 — Cuentas por Cobrar, deudas pendientes (WPF + Web).** Same advanced pagination at **25 rows per page** using the existing server `page`/`pageSize` contract; search/status/overdue filters run server-side and reset to page 1. Server totals (`totalOpenUSD`, `totalOverdueUSD`, `openCount`, `todayRate`) remain authoritative.
- **S4 — Cuentas por Cobrar, deudas pagadas (WPF + Web).** Replace the current previous/next-only footer with the advanced pagination bar at the existing **25 rows per page** server-side contract. Filters reset to page 1.
- **S5 — Behavior.** Search/filter/status/sort changes reset to page 1. Page navigation never loads partial pages into memory for these lists. Out-of-range pages clamp after a reload. No changes to money arithmetic, RBAC, sale flows, or unrelated layout.
- **S6 — Verification.** `dotnet build CommandCenter.slnx -c Release` 0 errors/0 warnings; `dotnet test` 100%; `npm test` 100%; `npm run build`; focused checks for the new server query params and page reset behavior.

## Tasks

- [x] T1 (delegated) — Backend: add server-side search/filter/sort/count contracts for pending sales and pending pickups; keep CxC contracts as-is. Commit/evidence: backend tests. Specs: S1, S2.
- [x] T2 (delegated) — Web: services + the three pages (pending orders, pickups, credit pending/paid) with the shared `Pagination` component and 25/page server queries. Specs: S1-S5.
- [x] T3 (delegated) — WPF: client services/DTOs + the three ViewModels (pending orders, pickups, credit pending/paid state) with catalog-style pagination state and server filters. Specs: S1-S5.
- [x] T4 (delegated) — WPF: pagination bar XAML in `PendingOrdersView`, `PendingPickupsView`, `CreditReceivablesView`, `CreditReceivablesPaidView`. Specs: S1-S4.
- [x] T5 — Verification: builds, full test suites, visual smoke of both clients, report failures honestly. Evidence: dotnet build 0/0; Web 843/843; dotnet test 4635 pass / 62 environmental Postgres-lane failures; npm run build OK. Web visual smoke not completed (host node OOM); unit + build evidence accepted.

## Log

- L1 (user, verbatim): "a las listas de las secciones de \"Pedidos Guardados\", \"Retiros Pendientes (Mercancía en Custodia)\" y \"Cuentas por Cobrar (CxC)\" tengan la paginacion avanzada de catalogo tanto WPF como WEB"
- L2 (user, verbatim): "A" — chose server-side pagination with search/filters moved to the backend (real catalog parity).
- L3 (decision): pending sales/pickups get server-side paging at 25/page; CxC pending/paid reuse their existing server paging contract. Pickup status counts will travel as response headers to keep the array payload compatible.
- L4 (2026-11-28, T1): backend adds `search` to /api/sales/pending and `search`/`status`/`sort` to /api/sales/pending-pickups; X-Total-Count is filtered, pickup chips use X-Not-Picked-Count/X-Partial-Count. 16 focused tests added; build 0/0.
- L5 (2026-11-28, T2): web lists paginate 25/page with the shared Pagination; search/status/sort server-side; CxC sends page/pageSize. Web suite 843/843; npm build OK.
- L6 (2026-11-28, T3/T4): WPF uses `PaginatedListViewModelBase` (catalog window/navigation), 300 ms search debounce, page reset on filters, header-driven pickup chips, four catalog-style XAML bars. Focused non-Postgres suites 139/139.
- L7 (2026-11-28, T5): full `dotnet test` = 4635 passed, 62 failed, all 62 are the PostgreSQL-lane environment guard ("TEST_POSTGRES_CONNECTION" not configured). No assertion failures outside that lane. WPF page-scoped money/KPI totals were relabeled "de esta página" where the UI implies an aggregate.
- L8 (2026-11-28, caveat): pickup KPI cards and pending-orders page money totals remain page-scoped by design; only status chip counts are dataset-wide (server headers).

