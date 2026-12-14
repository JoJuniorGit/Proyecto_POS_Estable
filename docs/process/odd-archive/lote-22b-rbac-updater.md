# Lote 22B — RBAC, partial patches, login rate limit and production updater

Objective: close six findings on branch `V0.15` without new dependencies and without automatic commits.
Working tree: LOTE 21 and LOTE 22A changes are uncommitted; preserve them.
Test runners: `pwsh scripts/Run-FocusedTests.ps1` for iteration; `pwsh scripts/Run-DotNetTestsBatched.ps1` for the final gate; never raw `dotnet test` without `--blame-hang-timeout`.

## Specs

### S1 — Customer IsActive RBAC (Frente 1)
- `Core/DTOs/CustomerDto.cs` `UpdateCustomerDto.IsActive` becomes `bool?`; omitted means no change.
- `SalesController.Customers.UpdateCustomerAsync` must ignore any `IsActive` value when the caller is not `Admin`/`Manager` (Cashier cannot deactivate/reactivate). Admin/Manager may change it.
- `SalesCustomerService.UpdateCustomerAsync` applies `IsActive` only when `HasValue`.
- Preserve existing cédula/name/credit validation and the default-customer rules.
- Exact acceptance: Cashier sending `"isActive": false` or omitting it leaves an active/blocked customer unchanged; Admin can change it.

### S2 — Partial user update (Frente 1)
- `Core/DTOs/UserDto.cs` `UpdateUserDto.Role` becomes `UserRole?` and `IsActive` becomes `bool?`; omitted means preserve the persisted value.
- `UserService.UpdateUserAsync` computes effective role/active from the DTO only when present, and uses those effective values for:
  - root-admin guards, self-deactivation, last-active-admin protection;
  - role/active assignment, credential/role-change detection and security-stamp rotation.
- Keep `Name`/`Cedula` required and password optional; a payload with only name/cédula preserves `Role = Manager` and `IsActive = false`.
- Preserve the last-active-admin protection and session invalidation behavior.

### S3 — Return cost masking (Frente 1)
- When the caller is not `Admin`/`Manager`, mask both return cost fields (`ReturnableSaleItemDto.UnitCostAtSaleUsd`, `SalesReturnItemDto.UnitCostAtSale`) to `null` in **every** return response: returnable, preview, list, detail/result and execute response.
- Apply the same masking to nested return summaries exposed by sale-history detail to a Cashier (if they carry cost), using the controller's role resolution.
- Do not change service-side profitability calculations; mask only at the response boundary. Use `null` for nullable cost fields.
- Admin/Manager keep real costs.

### S4 — Login rate limit precedence (Frente 1)
- `Backend.API/Startup/PipelineExtensions.cs` must apply the general `200 rpm` policy only to endpoints that do not already declare `[EnableRateLimiting]` or `[DisableRateLimiting]` (inspect `endpointBuilder.Metadata`).
- `AuthController` keeps its `AuthRateLimit` (10/min); 11 login requests from the same IP in one minute must return `429 Too Many Requests`, not be overridden by the 200 rpm policy.
- Add an integration test with the real pipeline and a stubbed `IAuthService` if necessary; assert requests 1–10 are non-429 and request 11 is 429.

### S5 — Single-file updater package (Frente 2)
- `UpdaterService/UpdatePackageExtractor.cs` package guard accepts `Backend.API.exe` OR `Backend.API.dll` at the zip root; reject if neither exists; keep rejecting `Desktop.Client.exe` in `--targetDir`.
- `scripts/build-release.ps1` already publishes `Backend.API.exe`; no new package layout is required. Update tests/factory to cover the `.exe` package.

### S6 — Backup retention and post-start rollback (Frente 2)
- Separate backup cleanup from `CommitStaging`: keep the binary backup directory intact after commit until `PosBackendService` starts, reaches `Running`, and remains healthy briefly (stability check).
- On successful healthy start: delete the backup and return 0.
- On start failure or immediate crash: restore the previous binaries from the backup (including files removed/pruned by the update), restart the previous service, log the rollback, keep the backup for diagnosis, and return a non-zero exit code.
- Only delete the backup after a healthy new service. Do not delete it in `CommitStaging` or in the extractor’s `finally`.
- Preserve the existing commit exception rollback and the `Desktop.Client.exe`/service-name guards.

### S7 — Tests and gate (Frente 3)
- Focused tests:
  1. Cashier customer edit with `isActive:false`/omitted does not change state; Admin can.
  2. Partial user update with only name/cédula preserves `Role=Manager`/`IsActive=false`.
  3. Returns endpoints mask costs for Cashier and keep them for Admin/Manager.
  4. Real-pipeline login: 429 on the 11th request.
  5. Updater: single-file `.exe` package passes the guard; start failure after commit rolls back binaries and restarts the old service; success deletes the backup.
- Final gate: `dotnet build CommandCenter.slnx -c Release -m:1` (0/0) and `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -MaxBatchSize 1000 -Lane NoDocker`.
- No commit.

## Tasks

- T1 — Frente 1: S1–S4. [completed] Delegated direct, parallel with T2. Customer IsActive RBAC, partial user update, return cost masking and login rate-limit precedence implemented and covered.
- T2 — Frente 2: S5–S6. [completed] Delegated direct, parallel with T1. `.exe`/`.dll` package guard, retained backup, stability check and post-start rollback implemented.
- T3 — Frente 3: S7. [completed] Build 0/0; NoDocker 5463/5463; verifier PASS; Postgres skipped (no connection).

## Log

- L1 (2026-12-09): User requested LOTE 22B: customer/user RBAC on partial updates, return cost masking, login rate-limit precedence, single-file updater package, and updater rollback after a failed service start. No new dependencies; no automatic commit.
- L2: Mapping: `UpdateCustomerDto.IsActive` is non-nullable/default true and no role gate; `UpdateUserDto` fields default, so omitted role/active demote/reactivate; returns expose nullable cost fields and no masking; global `RequireRateLimiting` is appended after controller metadata and likely overrides `AuthRateLimit`; production publish is `Backend.API.exe` while the extractor demands `.dll`; `CommitStaging` deletes the backup before `Program` starts the service, and start failure leaves new binaries in place.
- L3 (2026-12-09): Implemented T1–T3, no commit. S1: nullable customer `IsActive`, Cashier gate before service; S2: nullable user Role/IsActive with effective-value guards; S3: shared return-cost masker on all return responses, replay and nested history; S4: conditional General rate-limit convention, AuthRateLimit 10/min preserved and 11th login 429; S5: `.exe` or `.dll` package guard; S6: backup kept after commit, pruned files moved to backup, stability check, post-start rollback and old-service restart, success deletes backup.
- L4: Final gate build 0/0, NoDocker 5463/5463, verifier PASS. Postgres lane skipped (no `TEST_POSTGRES_CONNECTION`). Working tree includes uncommitted LOTE 21/22A/22B changes.
