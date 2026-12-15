# Model A — Admin-only cash visibility, per-user close permissions, next-shift opening fund, per-user breakdown
Branch: V0.15 | Delivery: no automatic commits (user instruction overrides ODD work-unit commits); sequential gate after parallel agents | Test runners: pwsh scripts/Run-FocusedTests.ps1 / Run-DotNetTestsBatched.ps1, npm --prefix Web.Frontend test
Forecast authored lines: >400 (full-stack Model A); delivery strategy ask-on-risk, publishing remains human decision.

## Specs
S1 Admin-only cash balance & drawer/petty-cash movement visibility: "non-Admin never sees available cash, opening funds, or movements".
S2 Clean active-session reset + explicit next-shift opening fund: "cash movements and petty cash start clean on the new session, initialized with optional operator-specified opening fund"; fields `nextOpeningFundLocal` / `nextOpeningFundUsd` (`decimal?`, `>= 0` when provided, `null` = legacy behavior, `0` = zero open) on `CloseSessionRequest`, `CreateClosureRequest`, `CloseShiftRequest`.
S3 Two separate per-user configurable close permissions: "`CanCloseCashDrawer` and `CanCloseDailySales`, defaulting to `false` for every non-Admin user (existing and new), grantable by Admin to both `Manager` and `Cashier` (`Driver` always `false`; `Admin` always `true` and non-revocable)"; JSON `canCloseCashDrawer` / `canCloseDailySales` on `UserDto`/`CreateUserDto`/`UpdateUserDto`/`/api/auth/login`/`/api/auth/me`.
S4 Admin-only per-user breakdown + Store Grand Total: "`GET /api/dailyclosure/{id}/cashier-breakdown`" and "`GET /api/dailyclosure/by-date/cashier-breakdown?date=yyyy-MM-dd`", DTO `DailyClosureCashierBreakdownDto` with `users`, `unattributed` (`cashierName: "Sin atribuir"`), `storeGrandTotal`, invariant `sum(users) + unattributed === storeGrandTotal`.
S5 Constraints: "Add zero new NuGet or npm packages and make no automatic Git commits." Parallel safety: agents must NOT run full-solution builds/tests in parallel; sequential Release & Web gate at end. Preserve `ClosureDtoBoundaryTests` golden JSON and the 3-arg `RolloverSessionAfterClosureAsync` overload / `DailyClosureTransactionTests`.

## Tasks
- T1 (S1-S5) Agent A backend/EF/permissions/breakdown — route: delegated (parallel writer trigger a) — pending
- T2 (S1-S5) Agent B Web React — route: delegated (parallel writer trigger a) — pending
- T3 (S1-S5) Agent C WPF Desktop — route: delegated (parallel writer trigger a) — pending
- T4 (S5) Sequential gate: zero-overlap git status, Web test/lint/build, .NET Release build + NoDocker, Postgres lane if configured — route: parent inline after T1-T3 — pending

## Log
L1 User original request verbatim: the full Model A prompt (GENERAL OBJECTIVE through SEQUENTIAL FINAL GATE) in this session — 3 parallel subagents zero file overlap (A backend/migration, B Web, C WPF), shared API contract for `canCloseCashDrawer`/`canCloseDailySales`, `nextOpeningFundLocal`/`nextOpeningFundUsd`, `DailyClosureCashierBreakdownDto`, zero new packages, no automatic Git commits, sequential final gate.
Evidence: Engram project `proyecto_pos_estable` (cwd match, git_remote). Git branch V0.15; pre-existing dirty `scripts/start.bat` preserved untouched. Risk line (parent plan): item 1 (persisted format/backfill), item 2 (security RBAC), item 3 (public API contracts) — backend names high-risk items; independent verifier only if gate/escalation names them per Verification trigger.
Next: launch T1+T2+T3 in parallel (disjoint surfaces), then T4.
