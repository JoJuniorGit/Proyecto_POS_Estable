# Lote 21 — Audit closure (14 findings)

Objective: implement the LOTE 21 audit findings across four fronts on branch `V0.15`.
Delivery: no automatic commits. Leave the working tree for review and final gate.
Test runners: `pwsh scripts/Run-FocusedTests.ps1`, `pwsh scripts/Run-DotNetTestsBatched.ps1`, `npm --prefix Web.Frontend ...`.

## Specs

### S1 — CSV formula injection (Frente 1)
- `Sales.Module/Services/ReceivablesExportService.cs` must use `Core.Helpers.CsvSanitizer.EscapeField` for every CSV field and delete the local `EscapeCsv`.
- Customer names, payment method summaries and references starting with `=`, `+`, `-`, `@` must be neutralized when opened in Excel.
- Preserve the `;` separator and the UTF-8 BOM.

### S2 — Strict export mode, memory cap and streaming (Frente 1)
- `mode` accepts only `invoice` or `payment`, case-insensitive and trimmed. Any other value throws `ArgumentException`; `ReceivablesController` returns `400 Bad Request`.
- CSV must be written page by page; do not accumulate the full history in a single `List<PaidReceivableItemDto>` or `List<string[]>`.
- Add a shared `Core.Constants.ExportLimits.MaxRows = 50_000`; `StockKardexService.MaxExportRows` and `ReceivablesExportService` use it. Exceeding the cap returns a clear validation error. XLSX and PDF obey the same cap.
- Stop paging if `HasMore == true` but the page has no items.

### S3 — Time zone in exports and sale history (Frente 1)
- Constructor: `ReceivablesExportService(ICreditService creditService, ITimeZoneProvider? timeZoneProvider = null)`.
- Resolve the store time zone once per export; use it for `LocalDate`, `LocalDateTime` and the file-name stamp. Fallback remains Venezuela.
- `SaleHistoryDto.DateLocal` must be settable with a nullable backing field and the current Venezuela fallback. `SalesHistoryService` maps it through its existing `ITimeZoneProvider?` for list and detail. `MapToHistoryDetail` callers set it or receive it explicitly.

### S4 — Legacy WebView logout (Frente 1)
- `Web.Frontend/src/context/AuthContext.jsx` `buildLogoutRequest` uses `createRequestSignal(5000)` from `api.js`, returns `{ signal, headers, cleanup }`, and `logout` calls `cleanup()` in `finally`.
- With `AbortSignal.timeout = undefined`, `POST /api/auth/logout` must still be sent and clear the `HttpOnly pos_jwt` cookie.

### S5 — No automatic retry for unkeyed DELETE (Frente 1)
- `Web.Frontend/src/services/api.js` `isRetryableMethod` retries `GET`/`HEAD`, or any method carrying a non-empty `Idempotency-Key`.
- `DELETE` without `Idempotency-Key` is not retried. Parity with `Desktop.Client.Core/Services/ResilienceHandler.cs`.

### S6 — Lean cash drawer reads (Frente 2)
- Add `GetActiveSessionHeaderAsync` returning only `Id`, `Status`, `OpeningExchangeRate`; no `Include`, no balance queries. Use it in `ExchangeRateWriteService` and `SalesService.CreditPayments`.
- `Cashier` active-session endpoint must not load `Transactions` or compute balances.
- `Admin`/`Manager` active-session endpoint loads at most the last `30` physical transactions in SQL, without unnecessary `Sale` entities, and exposes server-side totals for physical income/expense. WPF `CashDrawerViewModel` uses those totals; `ActiveSession.Transactions` is only for recent rows.
- The paginated history endpoint remains the source for the full ledger.

### S7 — Atomic stock count scan (Frente 2)
- `StockCountService.ScanAsync` uses `ExecuteUpdateAsync` on relational providers: `CountedQuantity = CountedQuantity + delta`, floor `>= 0`, update `UpdatedAt`.
- Handle unique-index race (`PostgresException` `23505`) with a bounded retry (2–3 attempts) when two tablets create the same SKU row.
- Keep the read-modify-write path for `InMemory` tests.
- Never lose units and never go below zero.

### S8 — Non-blocking backup volume warning (Frente 2)
- Add `BackupStorageAdvisor`: compare the effective backup directory root with the PostgreSQL data directory (`Backup:PostgresDataDirectory` or `PGDATA`), falling back to the system drive when unknown. UNC `\\server\share` and other volumes return `false`.
- Expose `backupOnSameVolume` and a readable warning in `/api/health/details` and in the backup overview DTO.
- Add a `BackupOnSameVolume` warning alert to `BackupOverviewDto.Alerts` so the existing Admin UI shows it. Do not block backups or installs.

### S9 — SecurityStamp only on mutations (Frente 2)
- Remove `[RequireSecurityStampValidation]` from `SalesController` class level. The middleware already forces immediate validation for `POST`/`PUT`/`PATCH`/`DELETE`; do not add per-action attributes.
- Update tests that assert the class-level attribute. Add regression coverage that `GET` uses the cached stamp and mutations force immediate validation.
- Do not change other controllers in this lote.

### S10 — Dead cache invalidation (Frente 2)
- Remove only the dead `product_sku_*` removal from `InventoryService.InvalidateProductSkuCache`; keep the live `product_quick_*` invalidation.
- Remove the unused `CacheKeys.ActiveCashDrawerSession`.
- Update tests that seed/assert `product_sku_*`; keep `product_quick_*` coverage.

### S11 — Transport vs database exceptions (Frente 2)
- `NpgsqlException` and `DbException` map to `503` `DatabaseConnectionError`.
- Non-filesystem `IOException` maps to `503` `TransportError` (network/transport title), logged as warning. Filesystem IO keeps its current `500`.
- Respect `Response.HasStarted`.

### S12 — Remove StockReservation and ReservedQuantity (Frente 3)
- Pre-migration audit: `SELECT count(*) FROM "StockReservations";` and `SELECT count(*) FROM "Products" WHERE "ReservedQuantity" <> 0;`. If either is non-zero, stop and report for a human decision.
- Delete `Core/Entities/StockReservation.cs`, the `DbSet`, EF configuration/indexes/FKs, the `CK_Products_ReservedQuantity_NonNegative` check, and `Product.ReservedQuantity`.
- Update every reference: `ProductDto`, `ProductQuickInfoDto` (keep `AvailableQuantity`, redefine as `StockQuantity`), mappings, `ProductsController` mask, `ProductItemViewModel`, E2E mock, `InventoryService` partials (`CatalogQueries`, `VariantQueries`, `StockDeduction`, `ProductUpdates`, `ProductCrud`, `Import`), `StockCountService.Apply`, `DatabaseInitializer` numeric block and cash-advance seed normalization, cleanup SQL.
- Generate `RemoveUnusedStockReservations` with `dotnet ef migrations add ... --project Inventory.Module --startup-project Backend.API --context InventoryDbContext`. Verify `Down` and snapshot. `dotnet ef migrations has-pending-model-changes` must be clean.
- Update/remove tests that only create reservations or assert `ReservedQuantity`; update `WebApplicationFactorySmokeTests` numeric precision and `AvailableQuantity` expectations.
- Update `architecture-backend.md` and add the ANEXO in `docs/reporte.txt` (no commit).

### S13 — Tests and final gate (Frente 4)
- Focused tests during iteration; final gate:
  - `dotnet build CommandCenter.slnx -c Release -m:1` (0 warnings / 0 errors).
  - `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -MaxBatchSize 1000 -Lane NoDocker`.
  - `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -MaxBatchSize 1000 -Lane Postgres` if `TEST_POSTGRES_CONNECTION` exists.
  - `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint`, `npm --prefix Web.Frontend run build`.
  - Verify `Backend.API/wwwroot/index.html` contains zero `\r` bytes.
- New tests: CSV injection / mode 400 / cap / timezone; stock count concurrency and floor; cash header and Cashier/admin payload; backup same-volume/UNC; exception mapping; SecurityStamp GET vs mutation; Web logout legacy and DELETE retry policy.

## Tasks

- T1 — Frente 1: S1–S5. [completed] Delegated direct, parallel with T2.
- T2 — Frente 2: S6–S11. [completed] Delegated direct, parallel with T1.
- T3 — Frente 3: S12. [completed] Delegated direct after T2; migration `20261209061921_RemoveUnusedStockReservations` generated, not applied.
- T4 — Frente 4: S13. [completed] Build 0/0; NoDocker 5411/5411; Web 1101/1101; lint 0/0; build clean; 0 CR in index.html. Postgres lane and coverage skipped (no connection/artifact).

## Log

- L1 (2026-12-09): User requested exploration and a plan for LOTE 21 with no code changes, then commit/push of pending Lote 20B changes. The plan was delivered; pending changes were committed as `19f738d` and `43722d2` and pushed.
- L2 (2026-12-09): User approved implementation: "procede con la solucion".
- L3: Mapping findings: no `MaxExportRows` in receivables; `DateLocal` hardcoded; active session loads full ledger and WPF sums transactions; `StockCountService` read-modify-write; `InvalidateProductSkuCache` also clears live quick cache; `IOException` maps to DB error; `ReservedQuantity` blast radius is broader than the audit list; migration is destructive.
- L4 (2026-12-09): Implemented T1–T4 in the working tree, no commit. F1: CSV sanitizer + strict mode + shared 50k cap + page streaming/preflight + provider timezone + legacy logout + idempotency-aware retry. F2: lean header, Cashier no ledger, Admin last-30 + server totals, atomic stock scan with 23505 retry, backup same-volume warning, SalesController class stamp removed, dead sku key removed (quick kept), IOException/DbException split. F3: entity/column/table removed, all references and tests updated, migration generated (not applied), `has-pending-model-changes` clean. F4 gate: build 0/0, NoDocker 5411/5411, Web 1101/1101, lint 0/0, Vite build clean, 0 CR in index.html.
- L5 (2026-12-09): Review corrections: Cashier lean payload preserves `OpeningBalanceLocal/Usd`, `OpenedAt` and `OpenedAtLocal`; `docs/clear-products.ps1` no longer references `StockReservations`. Postgres lane skipped (no `TEST_POSTGRES_CONNECTION`); coverage skipped (no cobertura artifact).
- L6 (2026-12-09): Independent verifier returned PASS after two S3 fixes: `ConfirmPickupAsync` now sets `DateLocal` through the configured provider; the statement PDF now uses the provider zone. Re-gate: build 0/0, NoDocker 5413/5413, Web 1101/1101, lint 0/0, Vite build clean, 0 CR in index.html. Migration `20261209061921_RemoveUnusedStockReservations` generated and not applied. No commit; working tree left for review.
