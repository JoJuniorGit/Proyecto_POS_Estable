# Wave 1 Audit Remediation

Objective: implement Wave 1 audit fixes #1, #2, #3, #4, #5, #6 with three parallel disjoint-scope workers, then run one sequential Release + Web verification gate. Branch: current worktree. Delivery: local only, no Git commits. Test runners: `pwsh scripts/Run-DotNetTestsBatched.ps1` and `npm --prefix Web.Frontend test`.

## Specs

- S1 (#1): Credit remainder is financed only when `CheckoutCalculationService.IsUnderpaidInBothDomains(remainingBalanceUsd, remainingBalanceBsS, exchangeRate)` is true. A fully USD-paid sale with a Bs.S rounding gap creates zero debt/receivable. Existing credit checkout financing tests stay green.
- S2 (#2): `PUT /api/sales/{id}/items` uses `IsDirectManualPriceAllowedAsync(cancellationToken)` instead of hardcoded Admin/Manager. Policy restricted to Admin rejects Manager custom `UnitPrice` with 403/blocked-without-token; Admin, or Manager when policy allows, succeeds.
- S3 (#3): Web partial-payment retries in `PendingOrdersPage.jsx` freeze `{ idempotencyKey, payloadSnapshot }` per logical payment intent (saleId + payment lines/amounts, not live ticking exchange rate), reuse both across network/timeout/5xx retries after a rate tick, and clear on 2xx, modal close, confirmed 4xx, or explicit amount/method edit.
- S4 (#4): Supplier invoice staging idempotency is atomic with staging inside one `InventoryDbContext` transaction using the `IdempotentRequests` table pattern from `InventoryService.Import.cs`; duplicate key replays original invoice without a second draft; same key with different payload conflicts (409).
- S5 (#5): `scripts/test-postgres-lane.ps1` delegates to `Run-DotNetTestsBatched.ps1 -Project $testProject -Configuration Release -Lane Postgres`, preserving `TEST_POSTGRES_CONNECTION`, exit code, and cleanup.
- S6 (#6): All 16 singleton screen ViewModels implement `ISessionResettable`; logout/session change resets cached collections, loaded/dirty/filter/pagination/draft state, and refreshes role-derived properties. Pos adapter delegates to existing `ResetSession()`.

## Tasks

- T1 (#1,#2,#4): Agent 1A — backend Sales/Inventory services, controllers, backend tests; status: completed; route: delegated (parallel writer reason). Files: SalesService.Checkout.cs, SalesController.HoldOrders.cs, SupplierInvoicesController.cs, SupplierInvoiceService.Staging.cs, SupplierInvoiceService.cs, Core/Interfaces/ISupplierInvoiceService.cs, plus CreditSaleCheckoutTests.cs, ProtectedActionAuthorizationTests.cs, ConcurrencyPhase4Tests.cs, SupplierInvoiceStageIdempotencyTests.cs.
- T2 (#6): Agent 1B — WPF singleton ViewModels reset; status: completed; route: delegated (parallel writer reason). Files: new ISessionResettable.cs, MainViewModel.cs, 16 singleton screen VMs, MainViewModelSessionResetTests.cs, plus MVVMTK0034 fixes in UsersManagement/StockCount/CashDrawer/Settings/PendingOrders VMs.
- T3 (#3,#5): Agent 1C — PendingOrders partial-payment snapshot key + postgres lane delegation; status: completed; route: delegated (parallel writer reason). Files: PendingOrdersPage.jsx, PendingOrdersPage.idempotency.test.js, scripts/test-postgres-lane.ps1.
- T4: Sequential verification gate (Web + .NET Release, no commits); status: completed; route: inline.

## Log

- L1: User requested Wave 1 implementation (#1, #2, #3, #4, #5, #6) via 3 parallel subagents with zero file overlap, zero new packages, no automatic Git commits, then one sequential Release & Web verification gate.
- L2: Pre-existing worktree modifications present before Wave 1; agents must not revert or touch them.
- L3: Verification evidence — parser OK; Web tests 1598/1598 pass; Web lint 0 warnings/0 errors; Vite build OK; Release solution build 0 warnings/0 errors; Run-DotNetTestsBatched NoDocker 11/11 batches, 6667 tests passed. Focused fixes applied for MVVMTK0034 direct ObservableProperty field references, CreditSaleCheckout BCV anchor (official rate 100), and SupplierInvoiceStageIdempotency test MvcOptions SuppressAsyncSuffixInActionNames=false.
