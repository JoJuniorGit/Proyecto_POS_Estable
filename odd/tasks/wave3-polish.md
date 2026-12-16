# Wave 3 Audit Remediation (NICE-TO-HAVE & POLISH)

Objective: implement Wave 3 `#16`, `#17`, `#18`, `#19`, `#20`, plus `SalesService.Pricing.cs:182-183` and `usePosHotkeys.js:147-171` via three parallel disjoint-scope workers and one sequential Release + Web verification gate. Branch: `V0.15` (working tree, no commits). Delivery: local only, no Git commits, zero new NuGet/npm packages (only remove unused `FlaUI.*` from `CommandCenter.Tests.csproj`). Forecast: ~300 authored changed lines (additions + deletions). Test runners: `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000` and `npm --prefix Web.Frontend test`.

## Specs

- S1 (#17): Prevent FK Errors on `PaymentMethodService.DeleteAsync` (`Sales.Module/Services/PaymentMethodService.cs:276-315`). Expand reference checks in `DeleteAsync` to cover **every** table referencing `PaymentMethodId` (including `PaymentMethodFeeRules`, `CashDrawerSessionMethodBalances`, `ReceivablePayments`, `CustomerCreditLots`/advances, `SalesReturns` `RefundPayoutMethodId`, etc. — or soft-delete whenever any referencing row exists so deleting an unused seeded method with a fee rule soft-deletes cleanly instead of throwing a confusing FK `400`). Add a unit test in `CommandCenter.Tests/Unit/PaymentMethodManagementTests.cs` confirming a payment method linked only to a fee rule (zero sales) soft-deletes cleanly (`IsActive = false`) without throwing an FK error.
- S2 (#18): Extract `scripts/TestRunner.Common.ps1` and remove unused `FlaUI` from `CommandCenter.Tests.csproj`. Extract the duplicated process-tree watchdog and helper functions shared by `scripts/Run-FocusedTests.ps1` (`:18-343`) and `scripts/Run-DotNetTestsBatched.ps1` (`:102-428`) into `scripts/TestRunner.Common.ps1` (dot-sourced by both scripts), keeping every CLI parameter and exit-code contract of both scripts 100% identical. Remove the unused `FlaUI.Core` and `FlaUI.UIA3` `PackageReference` lines from `CommandCenter.Tests/CommandCenter.Tests.csproj:28-29` (leaving `tests/CommandCenter.Wpf.E2ETests` untouched).
- S3 (minor fix): Preserve 8-Decimal Calculation Rate on Price-List Switch (`Sales.Module/Services/SalesService.Pricing.cs:182-183`). Pass the sale's existing 8-decimal calculation rate (when present) into `RecalculateTotalAsync` at `SalesService.Pricing.cs:182-183` so toggling price lists does not drop precision, and add a focused unit assertion in `PriceListTests` (`CommandCenter.Tests/PriceListTests*.cs` actual files at test project root).
- S4 (#16): Track Modal Counter Inside UI-Dispatched Delegate (`Desktop.Client/Services/WpfDialogService.cs:181-214`). In `ShowNotificationDialog`, when executing on a background thread (`Dispatcher.InvokeAsync`), acquire and dispose the modal tracker (`TrackModalDialog()`) **inside** the UI-thread delegate (around `ShowDialog()`) instead of before dispatching, so `HasOpenModalDialog` remains `true` for the full lifetime of the dialog and POS hotkeys cannot fire behind it. Keep existing `HasActiveUiDispatcher` and fatal circuit-breaker guards intact (`CommandCenter.Tests/WpfDialogServiceTests.cs:53-94`).
- S5 (#19): Support Decimal Cents in `CashTransactionDialog` (`Desktop.Client/Views/CashTransactionDialog.xaml:247`, `.xaml.cs:11,70-98`). Change `public long Amount { get; private set; }` to `public decimal Amount { get; private set; }` and replace `long.TryParse` at `:78` with `DesktopMoneyParser.TryParse` (matching `CashDrawerCloseDialog.xaml.cs:116-117`), accepting amounts like `1500,50` and `1500.50` while rejecting `<= 0` and invalid text. Switch `CashTransactionDialog.xaml:247` from `b:IntegerTextBoxBehavior.IsIntegerOnly="True"` to `NumericInputBehavior Kind="Money"` (like `CashDrawerCloseDialog.xaml`), preserving every label/width/placeholder/`MaxLength="40"` string asserted by `CommandCenter.Tests/Unit/CashLegacyDialogsTests.cs:95-123`. Add unit tests verifying `1500,50` and `1500.50` parse accurately into `1500.50m`.
- S6 (#20): Cross-Tab Logout Sync & Idempotent Shutdown Cleanups (`Web.Frontend/src/context/AuthContext.jsx:194-247`). Make `runShutdownCleanups()` idempotent and invoke it inside `clearLocalSession()` (so `logout`, `401` unauthorized handler at `:245-247`, and cross-tab logout all clean up timers, hubs, and cached session state without double-running). Broadcast a logout marker via `localStorage` (`pos_logout_broadcast` timestamp) on `logout`, and attach a `window.addEventListener('storage', ...)` listener in `AuthContext` (cleaned up on unmount) that calls `clearLocalSession()` in all other open tabs immediately when logout is broadcast or auth storage is cleared. Add tests in `Web.Frontend/src/context/AuthContext.test.js` verifying: (a) a simulated `storage` logout event clears the session and runs shutdown cleanups in another tab, and (b) `401` unauthorized runs shutdown cleanups once cleanly.
- S7 (minor fix): Allow `Escape` to Propagate Cleanly When Checkout Discard Confirm Is Active (`Web.Frontend/src/hooks/usePosHotkeys.js:147-171`). Review `handleKeyDown` (`:147-171`) so pressing `Escape` inside the checkout discard confirmation modal is not swallowed before the discard confirmation handler receives it, and add a focused unit test in `Web.Frontend/src/hooks/usePosHotkeys.test.js`.
- S8 (global constraints): Agents 3A, 3B, and 3C have zero file overlap and do not run full-solution `dotnet build`/`dotnet test`, `npm --prefix Web.Frontend run build`, or mutating `git` commands in parallel; all full gates run once sequentially afterward: `git status --short` overlap check, PowerShell AST parse validation of the three runner scripts, Web `npm --prefix Web.Frontend test`, `lint` (0 warnings/0 errors), `build`; `.NET` `dotnet build CommandCenter.slnx -c Release` (0 warnings/0 errors), `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000`, plus `pwsh scripts/test-postgres-lane.ps1` if `TEST_POSTGRES_CONNECTION` is configured. Zero new NuGet/npm packages (only remove unused `FlaUI.*`); no automatic Git commits.

## Tasks

- T1 (#17,#18,S3): Agent 3A — PaymentMethodService delete, shared test-runner module, FlaUI cleanup, price-list rate. Status: completed except S2 FlaUI removal blocked pending human decision (L6). Route: delegated (parallel writer reason: independent backend/scripts unit with disjoint edit surface). Surfaces: `Sales.Module/Services/PaymentMethodService.cs`, `Sales.Module/Services/SalesService.Pricing.cs`, `CommandCenter.Tests/CommandCenter.Tests.csproj`, `CommandCenter.Tests/Unit/PaymentMethodManagementTests.cs`, `CommandCenter.Tests/PriceListTests*.cs`, `scripts/TestRunner.Common.ps1` (new), `scripts/Run-FocusedTests.ps1`, `scripts/Run-DotNetTestsBatched.ps1`. Evidence: L4 (0 build warnings/errors, NoDocker green, AST parse OK).
- T2 (#16,#19): Agent 3B — WPF modal tracker in UI delegate + CashTransactionDialog decimal cents. Status: completed. Route: delegated (parallel writer reason: independent WPF unit with disjoint edit surface). Surfaces: `Desktop.Client/Services/WpfDialogService.cs`, `Desktop.Client/Views/CashTransactionDialog.xaml`, `Desktop.Client/Views/CashTransactionDialog.xaml.cs`, `CommandCenter.Tests/WpfDialogServiceTests.cs`, `CommandCenter.Tests/Unit/CashLegacyDialogsTests.cs`. Evidence: L4.
- T3 (#20,S7): Agent 3C — Web cross-tab logout sync + Escape propagation in usePosHotkeys. Status: completed. Route: delegated (parallel writer reason: independent web unit with disjoint edit surface). Surfaces: `Web.Frontend/src/context/AuthContext.jsx`, `Web.Frontend/src/context/AuthContext.test.js`, `Web.Frontend/src/hooks/usePosHotkeys.js`, `Web.Frontend/src/hooks/usePosHotkeys.test.js`, `Web.Frontend/src/utils/shutdownRegistry.js` (idempotency root fix), `Web.Frontend/src/utils/shutdownRegistry.test.js`. Evidence: L4.
- T4: Sequential Release & Web verification gate (no commits). Status: completed (FlaUI decision pending in L6; Postgres lane observations in L5). Route: inline.

## Log

- L1 (verbatim user request):
  GENERAL OBJECTIVE — WAVE 3 (NICE-TO-HAVE & POLISH)
  Implement Wave 3 (`#16`, `#17`, `#18`, `#19`, `#20`, plus `SalesService.Pricing.cs:182-183` and `usePosHotkeys.js:147-171`) using **3 parallel subagents with zero file overlap**, followed by one sequential Release & Web verification gate. Add zero new NuGet or npm packages (only remove unused `FlaUI.*` from `CommandCenter.Tests.csproj`) and make no automatic Git commits.

  **Parallel safety rule:** Agents 3A, 3B, and 3C must **NOT** run full-solution `dotnet build` / `dotnet test`, `npm --prefix Web.Frontend run build`, or mutating `git` commands in parallel. Leave all full gates to the sequential phase.

  ---

  AGENT 3A — Safe Payment-Method Delete, Shared Test-Runner Module, Remove Unused `FlaUI` & Price-List 8-Decimal Rate (`#17`, `#18` + `SalesService.Pricing.cs:182-183`)
  Exclusive file scope:
  - `Sales.Module/Services/PaymentMethodService.cs` (`:276-315`)
  - `Sales.Module/Services/SalesService.Pricing.cs` (`:182-183`)
  - `CommandCenter.Tests/CommandCenter.Tests.csproj` (`:28-29`), `CommandCenter.Tests/Unit/PaymentMethodManagementTests.cs`, `CommandCenter.Tests/Unit/PriceListTests*`
  - New `scripts/TestRunner.Common.ps1`, `scripts/Run-FocusedTests.ps1` (`:18-343`), `scripts/Run-DotNetTestsBatched.ps1` (`:102-428`)

  **Strict boundary:** Do **NOT** touch `Desktop.Client*`, `Web.Frontend/*`, `tests/CommandCenter.Wpf.E2ETests/*`, `scripts/test-postgres-lane.ps1`, or `scripts/build-release.ps1`.

  1. `#17` Prevent FK Errors on `PaymentMethodService.DeleteAsync` (`Sales.Module/Services/PaymentMethodService.cs:276-315`)
  - Expand reference checks in `DeleteAsync` to cover **every** table referencing `PaymentMethodId` (including `PaymentMethodFeeRules`, `CashDrawerSessionMethodBalances`, `ReceivablePayments`, `CustomerAdvances`, `SalesReturns`, etc. — or soft-delete whenever any referencing row exists so deleting an unused seeded method with a fee rule soft-deletes cleanly instead of throwing a confusing FK `400`).
  - Add a unit test in `PaymentMethodManagementTests.cs` confirming a payment method linked only to a fee rule (zero sales) soft-deletes cleanly (`IsActive = false`) without throwing an FK error.

  2. `#18` Extract `scripts/TestRunner.Common.ps1` & Remove Unused `FlaUI` From `CommandCenter.Tests.csproj`
  - Extract the duplicated process-tree watchdog and helper functions shared by `scripts/Run-FocusedTests.ps1` and `scripts/Run-DotNetTestsBatched.ps1` into `scripts/TestRunner.Common.ps1` (dot-sourced by both scripts), keeping every CLI parameter and exit-code contract of both scripts 100% identical.
  - Remove the unused `FlaUI.Core` and `FlaUI.UIA3` `PackageReference` lines from `CommandCenter.Tests/CommandCenter.Tests.csproj:28-29` (leaving `tests/CommandCenter.Wpf.E2ETests` untouched).

  3. Minor Fix — Preserve 8-Decimal Calculation Rate on Price-List Switch (`SalesService.Pricing.cs:182-183`)
  - Pass the sale's existing 8-decimal calculation rate (when present) into `RecalculateTotalAsync` at `SalesService.Pricing.cs:182-183` so toggling price lists does not drop precision, and add a focused unit assertion in `PriceListTests`.

  ---

  AGENT 3B — Modal Counter Inside UI Dispatcher & Decimal Cents in `CashTransactionDialog` (`#16`, `#19`)
  Exclusive file scope:
  - `Desktop.Client/Services/WpfDialogService.cs` (`:181-214`)
  - `Desktop.Client/Views/CashTransactionDialog.xaml` (`:247`), `Desktop.Client/Views/CashTransactionDialog.xaml.cs` (`:11,70-98`)
  - Tests ONLY in `CommandCenter.Tests`: `WpfDialogServiceTests.cs`, `Unit/CashLegacyDialogsTests.cs` (preserve all existing copy/layout assertions + add decimal cents tests)

  **Strict boundary:** Do **NOT** touch `Sales.Module/*`, `Backend.API/*`, `scripts/*`, `CommandCenter.Tests.csproj`, or `Web.Frontend/*`.

  1. `#16` Track Modal Counter Inside UI-Dispatched Delegate (`WpfDialogService.cs:181-214`)
  - In `ShowNotificationDialog`, when executing on a background thread (`Dispatcher.InvokeAsync`), acquire and dispose the modal tracker (`TrackModalDialog()`) **inside** the UI-thread delegate (around `ShowDialog()`) instead of before dispatching, so `HasOpenModalDialog` remains `true` for the full lifetime of the dialog and POS hotkeys cannot fire behind it.
  - Keep existing `HasActiveUiDispatcher` and fatal circuit-breaker guards intact (`WpfDialogServiceTests.cs:53-94`).

  2. `#19` Support Decimal Cents in `CashTransactionDialog` (`CashTransactionDialog.xaml:247`, `.xaml.cs:11,70-98`)
  - Change `public long Amount { get; private set; }` to `public decimal Amount { get; private set; }` and replace `long.TryParse` at `:78` with `DesktopMoneyParser.TryParse` (matching `CashDrawerCloseDialog.xaml.cs:116-117`), accepting amounts like `1500,50` and `1500.50` while rejecting `<= 0` and invalid text.
  - Switch `CashTransactionDialog.xaml:247` from `b:IntegerTextBoxBehavior.IsIntegerOnly="True"` to `NumericInputBehavior Kind="Money"` (like `CashDrawerCloseDialog.xaml`), preserving every label/width/placeholder/`MaxLength="40"` string asserted by `CashLegacyDialogsTests.cs:95-123`.
  - Add unit tests verifying `1500,50` and `1500.50` parse accurately into `1500.50m`.

  ---

  AGENT 3C — Cross-Tab Web Logout Sync & Escape Key in Checkout Discard Confirm (`#20` + `usePosHotkeys.js:147-171`)
  Exclusive file scope:
  - `Web.Frontend/src/context/AuthContext.jsx` (`:194-247`), `Web.Frontend/src/context/AuthContext.test.js`
  - `Web.Frontend/src/hooks/usePosHotkeys.js` (`:147-171`), `Web.Frontend/src/hooks/usePosHotkeys.test.js`

  **Strict boundary:** Do **NOT** touch any `.cs`, `.xaml`, `.csproj`, `.ps1`, or `Backend.API/wwwroot/*` files.

  1. `#20` Cross-Tab Logout Sync & Idempotent Shutdown Cleanups (`AuthContext.jsx:194-247`)
  - Make `runShutdownCleanups()` idempotent and invoke it inside `clearLocalSession()` (so `logout`, `401` unauthorized handler at `:245-247`, and cross-tab logout all clean up timers, hubs, and cached session state without double-running).
  - Broadcast a logout marker via `localStorage` (`pos_logout_broadcast` timestamp) on `logout`, and attach a `window.addEventListener('storage', ...)` listener in `AuthContext` (cleaned up on unmount) that calls `clearLocalSession()` in all other open tabs immediately when logout is broadcast or auth storage is cleared.
  - Add tests in `AuthContext.test.js` verifying: (a) a simulated `storage` logout event clears the session and runs shutdown cleanups in another tab, and (b) `401` unauthorized runs shutdown cleanups once cleanly.

  2. Minor Fix — Allow `Escape` to Propagate Cleanly When Checkout Discard Confirm Is Active (`usePosHotkeys.js:147-171`)
  - Review `handleKeyDown` (`:147-171`) so pressing `Escape` inside the checkout discard confirmation modal is not swallowed before the discard confirmation handler receives it, and add a focused unit test in `usePosHotkeys.test.js`.

  ---

  SEQUENTIAL WAVE 3 GATE (run once after Agents 3A, 3B, and 3C finish)
  1. Run `git status --short` and confirm zero file overlap across Agents 3A, 3B, and 3C.
  2. Parse-validate `scripts/TestRunner.Common.ps1`, `scripts/Run-FocusedTests.ps1`, and `scripts/Run-DotNetTestsBatched.ps1`.
  3. Run Web Gate: `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint` (`0 warnings / 0 errors`), and `npm --prefix Web.Frontend run build`.
  4. Run `.NET` Release Gate: `dotnet build CommandCenter.slnx -c Release` (`0 warnings / 0 errors`) and `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000`.
  5. If `TEST_POSTGRES_CONNECTION` is configured, run `pwsh scripts/test-postgres-lane.ps1` (verifying Wave 1 `#5` delegation runs the full Postgres lane including the ~19 previously skipped tests).
  6. Report touched/added files per agent, exact Web & `.NET` test counts, and confirm `CommandCenter.Tests.csproj` builds cleanly without `FlaUI`.
- L2: Pre-existing worktree modifications from Waves 1–2 exist across Backend.API, Sales.Module, Desktop.Client, scripts, installer, CI, tests, and Web.Frontend; agents must preserve them and touch only their declared surfaces. Actual `PriceListTests` files live at `CommandCenter.Tests/PriceListTests*.cs` (test project root), not `Unit/`. Actual `CashDrawerCloseDialog` lives at `Desktop.Client/Views/CashDrawerCloseDialog.xaml(.cs)`. `runShutdownCleanups()` lives in `Web.Frontend/src/utils/shutdownRegistry.js`, so that registry (+ its test) is added to Agent 3C's exclusive Web-only surface to make idempotency a root fix without overlap. No automatic Git commits; no new packages.
- L3: RED-before-GREEN per-fix observation is deferred to the single sequential gate because parallel workers may not run concurrent full `dotnet`/`npm` builds; Agent 3A may AST-parse its scripts, Agent 3C may run focused web tests. Verification evidence recorded in the gate log.
- L4 (2026-12-16) — Sequential Wave 3 gate evidence: (1) zero file overlap across Agents 3A/3B/3C confirmed via `git status --short`; only pre-existing Waves 1–2 modifications plus the 18 Wave-3 files (17 modified + `scripts/TestRunner.Common.ps1` added) are present; no scratch files; `CommandCenter.Tests.csproj` unchanged. (2) PowerShell AST parse OK for `scripts/TestRunner.Common.ps1`, `scripts/Run-FocusedTests.ps1`, `scripts/Run-DotNetTestsBatched.ps1` (0 errors). (3) Web gate: `npm --prefix Web.Frontend test` 1604/1604 pass (0 fail/skip/cancelled; +6 tests), `npm --prefix Web.Frontend run lint` 0 warnings/0 errors, `npm --prefix Web.Frontend run build` OK. (4) `.NET` Release gate: `dotnet build CommandCenter.slnx -c Release` 0 warnings/0 errors; `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000` 11/11 batches, 6698/6698 tests passed (0 failed, 0 skipped; +15 tests vs Wave 2's 6683). (5) `TEST_POSTGRES_CONNECTION` was unset; `scripts/test-postgres-lane.ps1` was still exercised because it self-provisions an isolated PostgreSQL 18 cluster. It delegated to `Run-DotNetTestsBatched.ps1 -Lane Postgres`, discovered 171 tests in 2 batches and ran both, but reported 6 failures outside Wave 3 scope (L5). (6) No Git commits; HEAD unchanged.
- L5 (2026-12-16) — Postgres lane details (unrelated to Wave 3 surfaces): 165/171 passed, 6 failed: `SalesReturnPostgresTests.Criterio3_y_4_KardexDoubleEntryMerma_And_CustodyReleaseClosesPendingPickup` (Expected 10, Actual 7), `SalesReturnPostgresTests.ElectronicRefund_RacingShiftClose_NeverOrphansInClosedShift` (Expected 2000, Actual 0), `PostgresRealLaneTests.RegisterCreditPaymentAsync_Class3Lock_BlocksSameCustomerUntilReleasedThenSettles` (NRE at `SalesService.CreditPayments.cs:189`), `PostgresRealLaneTests.ConcurrentAbonos_SameCustomer_SerializeAndRejectOverpayWithoutOverdrawing` (Expected 1, Actual 0), `CustomerCreditPostgresTests.Postgres_VoidAdvance_OpenAndClosedShift_And_PartiallyConsumedBlocked` (Expected OK, Actual Conflict), `CustomerCreditAdvanceSequenceTests.RegisterAdvanceAsync_Postgres_BackfillsSequenceOverMixedReceiptsAndGeneratesUniqueMonotonicConcurrently` (`42703: column "Address" of relation "Customers" does not exist` — test migrates only to `20261213195800_AddMoneyRefundPayoutColumns` before using current EF model with `Customer.Address`, pre-existing test drift). None of these tests or code paths were modified by Wave 3; no Wave 3 change is implicated.
- L6 (2026-12-16) — FlaUI blockage (needs human decision): `CommandCenter.Tests/CommandCenter.Tests.csproj:40` compiles `..\tests\CommandCenter.Wpf.E2ETests\Fixtures\*.cs`; `FullStackFixture.cs`, `TestHelper.cs`, and `WpfAppFixture.cs` use FlaUI.Core/FlaUI.UIA3 types, and `Integration/FullStackHubWebSocketTests.cs` + `Unit/E2E/GatingDecisionTests.cs` consume those fixtures. Removing only the two `PackageReference` lines breaks `CommandCenter.Tests` compilation (CS0246), while editing `tests/CommandCenter.Wpf.E2ETests/*` is forbidden by the strict boundary. Agent 3A left the csproj unchanged; Release build succeeds with FlaUI retained. Options: (1) keep FlaUI references and complete #18 with the PowerShell extraction only (recommended given strict boundary), (2) remove lines and accept compile failure, (3) authorize widening scope to decouple linked E2E fixtures/consumers from FlaUI before deletion.
