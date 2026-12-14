# Lote 22A — Financial integrity of previous payments, closures and seeds

Objective: close five financial-integrity findings on branch `V0.15` without new dependencies and without automatic commits.
Working tree note: LOTE 21 changes are uncommitted and must be preserved; do not revert them.
Delivery: no `git add`/`commit`/`push`; leave the tree for review.
Test runners: `pwsh scripts/Run-FocusedTests.ps1` for iteration; `pwsh scripts/Run-DotNetTestsBatched.ps1` for the final gate; never raw `dotnet test` without `--blame-hang-timeout`.

## Specs

### S1 — Previous payments valued from one coherent leg (Frente 1)
- Add one shared payment-valuation point in `Sales.Module/Services/CheckoutCalculationService.cs`, consumed by both preview and finalize.
- Value every payment from its USD anchor projected at the current closing exchange rate. If the USD leg is zero and the payment has a frozen `ExchangeRate`, derive USD from its local amount at that frozen rate; if no frozen rate is known, derive at the closing rate. Do not add the historical Bs.S leg on top of the projected leg.
- Never mutate persisted `SalePayment` rows or their historical `AmountBsS`/`ExchangeRate`.
- Exact acceptance example: sale `$10`; previous payment `$5` at rate `40`; settle at rate `30` with `150 Bs.S` -> total paid `300 Bs.S`, remaining `0`, change `0` (never `50 Bs.S`). Cover the inverse case where the rate rises.
- Preview and finalize must agree on `TotalPaidUSD`, `TotalPaidBsS`, `RemainingBalance*`, and `ChangeDue*` for the same inputs.
- Keep `ResolveConsistentPaymentAmounts` validation for new payments.

### S2 — Session lock for every payment write (Frente 1)
- Acquire the existing transactional cash-session lock (`ICashDrawerService.LockOpenSessionForWriteAsync`) in every sale and credit/abono payment write, including electronic/card/wallet tenders, before assigning `SalePayment.CreatedAt`, `ReceivablePayment.ReceivedAtUtc`, or cash-transaction timestamps.
- Cover checkout, single and batch hold payments, credit payments and credit voids. Resolve/create the active session when the current path does not.
- The lock must serialize with daily closure/rollover so an electronic payment cannot commit with a timestamp outside both sessions' reports.
- Keep the existing cash-drawer write/change logic separate from the lock decision.

### S3 — Manual close requires Report Z when there is activity (Frente 1)
- In `CashDrawerService.CloseSessionAsync`, after acquiring the session lock and before mutating, reject a manual close when the session has financial activity (sales, payments or movements excluding opening/closing) and no `DailyClosure` for that session. Throw `InvalidOperationException` with a clear message telling the user to run the Cierre Diario first; the global middleware maps it to `409 Conflict`.
- An empty session (no sales, no payments, no movements) may close manually; document this in the code/ANEXO.
- The rollover path that already has a `DailyClosure` must keep working. Do not create a DI cycle: `CashDrawerService` can read the `DailyClosures` DbSet from its existing `SalesDbContext`.
- Update every existing test that manually closes a session with sales/no Z (expect rejection or seed a `DailyClosure` for the success path).

### S4 — Do not resurrect inactive commission rules (Frente 2)
- In `Backend.API/Startup/DatabaseInitializer.cs` default fee-rule seeding, skip a `PaymentMethodId` when **any** rule already exists for it, active or inactive, regardless of date.
- Do not insert a new active default rule on a later day if the previous default was deactivated.
- Keep the unique index `(PaymentMethodId, EffectiveFromUtc)` safe; no duplicate insert.
- Add a test: deactivate the default rule, run the seed again on a later day, assert no new active rule and the inactive row remains.

### S5 — CSV formula neutralization (Frente 2)
- LOTE 21 already applied `Core.Helpers.CsvSanitizer.EscapeField` in `Sales.Module/Services/ReceivablesExportService.cs`. Verify it is still used for every CSV field and the local `EscapeCsv` is gone. No code change expected; report the evidence and keep the existing injection tests green.

### S6 — Tests and gate (Frente 3)
- Focused tests for S1–S5:
  1. `$10` sale, `$5` previous at rate `40`, settle at `30` with `150 Bs.S` -> `0` change and exact balance in preview and checkout; inverse rate.
  2. Electronic sale/credit payment acquires the session lock before assigning its timestamp and is not orphaned between closures.
  3. Manual close with sales and no `DailyClosure` is rejected; with a `DailyClosure`/rollover it completes.
  4. Deactivate a commission rule, run `DatabaseInitializer` seeding on the next day, no new active rule.
  5. CSV export neutralizes `=`, `+`, `-`, `@` prefixes.
- Final gate: `dotnet build CommandCenter.slnx -c Release -m:1` (0 warnings / 0 errors) and `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -MaxBatchSize 1000 -Lane NoDocker`.
- No commit.

## Tasks

- T1 — Frente 1: S1–S3. [completed] Delegated direct, parallel with T2. Preview uses persisted `sale.Payments`; new payments keep actual local; all payment writes lock before timestamps; manual close requires Z with activity.
- T2 — Frente 2: S4–S5. [completed] Commission seed blocks on any existing rule; CSV sanitizer verified as already applied in LOTE 21.
- T3 — Frente 3: S6. [completed] Build 0/0; NoDocker 5436/5436; verifier PASS after S1 and cash-void corrections; Postgres lane skipped (no connection).

## Log

- L1 (2026-12-09): User requested LOTE 22A: previous-payment valuation, session lock for electronic payments, manual close requiring Z, commission seed not resurrecting inactive rules, CSV sanitizer, and focused tests/gate. No new dependencies; no automatic commit.
- L2: Mapping: preview does not read `sale.Payments`; clients prepend persisted payments. Finalize uses persisted rows plus new payments. Previous Bs.S is frozen and mixed with current rate, producing false change. Electronic payments skip the drawer lock and timestamp before/after inconsistently. Manual `CloseSessionAsync` never checks `DailyClosure`. Commission seed skips active or same-date rules only. CSV sanitizer already applied in LOTE 21.
- L3 (2026-12-09): Implemented T1–T3, no commit. S1: shared valuation; preview counts persisted previous once and dedupes request rows; new payments keep actual local; exact `$10/$5@40/150@30 -> 0` and inverse 50 covered. S2: lock before timestamps for checkout, hold single/batch, credit payment/void; cash void without session restores baseline rejection; electronic no-session allowed. S3: manual close requires `DailyClosure` with activity; empty sessions allowed; rollover bypass. S4: seed skips any existing rule, inactive rules not resurrected. S5: verified no-op.
- L4: Final gate build 0/0, NoDocker 5436/5436, verifier PASS. Postgres lane skipped (no `TEST_POSTGRES_CONNECTION`). Working tree includes uncommitted LOTE 21 + LOTE 22A changes.
