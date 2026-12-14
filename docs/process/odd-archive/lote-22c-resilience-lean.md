# Lote 22C — WPF/Web resilience, checkout UX and Lean cleanup

Objective: close eight findings on branch `V0.15` without new dependencies and without automatic commits.
Working tree: LOTE 21/22A/22B changes are uncommitted; preserve them.
Test runners: `pwsh scripts/Run-FocusedTests.ps1` / `Run-DotNetTestsBatched.ps1`; `npm --prefix Web.Frontend ...`; never raw `dotnet test` without `--blame-hang-timeout`.

## Specs

### S1 — WPF timeout replay (Frente 1)
- Remove the override-partial success heuristic based on `TotalPaidUSD` (`CheckoutViewModel` ~1019-1021, 1176-1189).
- On timeout/uncertain state, retry the **same payment batch with its original `Idempotency-Key`** (or query the real idempotent replay). Do not infer success from an increase in `TotalPaidUSD`, which another terminal can produce.
- Preserve the key across timeout/HttpRequestException/5xx until the outcome is known; close only on a confirmed replay/success; show a clear error on failure.
- Add a test: override-partial timeout, concurrent payment from another terminal makes `TotalPaidUSD` reach the threshold, but this batch did not commit; the client must not mark success and must re-POST with the same key.

### S2 — WPF SignalR reconnect and rate refresh (Frente 1)
- In `ExchangeRateService`, when `HubConnection.Closed` fires after automatic reconnect exhaustion, if the session is active and not disposed, schedule a bounded backoff reconnect loop (5s → 15s → 30s → 60s max), cancelable on logout/dispose.
- Trigger a reconnect attempt when the health check reports recovery; on a successful reconnect, refresh the current rate via the HTTP API.
- Keep session-change/logout behavior intact; no duplicate loops.
- Add tests for the backoff/reconnect/rate-refresh path and cancellation.

### S3 — Web SignalR restart (Frente 2)
- `services/signalr.js` must not reuse a connection in `Disconnected` after retry exhaustion. Rebuild it with bounded backoff while the session is authenticated; retry on online/health recovery; refresh the rate via API after reconnect.
- Keep `pos_unauthorized`/ForceDisconnect and auth gating intact.
- Add a test for the Disconnected restart/reconnect path.

### S4 — Cart isolation (Frente 2)
- On every authenticated-user id change or logout, clear the active sale, recovery snapshot/data, selected item and `pendingExchange` immediately; clear the cached/stored cart state so the next cashier cannot see the previous one.
- Avoid clearing a valid same-user restored cart on initial mount; track the previous user id.
- Add a provider-level test for logout/user switch.

### S5 — Single balance source (Frente 2)
- `CheckoutModal` must feed the header total, paid and remaining balances and the payment form from the same fresh server preview (`preview.totalBsS`/remaining), not from stored Bs.S totals at an old rate.
- Preserve exchange-mode behavior and the existing preview gate; no stale rate mixing.
- Add a test where stored Bs.S and current rate diverge: header and form show the same preview-backed balance.

### S6 — Single modal gate (Frente 2)
- Centralize `isAnyModalOpen` including checkout and local confirmations (clear cart/exit); pass it to both `usePosHotkeys` and `useScannerTrap`.
- Destructive hotkeys and scanner bursts must be ignored behind any dialog. Keep Escape routing and input-focus guards.
- Add tests for hotkeys and scanner while checkout/confirm modals are open.

### S7 — PDF consolidation (Frente 3)
- Replace the six local PDF escape implementations in `Sales.Module/Receipts` (and the equivalent Closure/StockKardex copies if present in the touched generators) with `PdfTextEscape.Escape`; preserve WinAnsi accents such as `Café` in every document. Delete the local escape methods.
- Extract the repeated PDF container construction (objects, offsets, xref, trailer) into one shared `PdfDocumentWriter` used by the 10/11 generators; keep each page’s content intact, including multi-page layouts.
- Add tests: every generator produces a structurally valid PDF (startxref/xref/objects) and preserves `Café`; replace the renderer-only coverage with generator/controller coverage.

### S8 — Lean dependency/abstraction removal (Frente 3)
- Remove the four unused direct references: `Microsoft.Extensions.DependencyInjection`, `Hosting`, `Http` from `Desktop.Client.Core.csproj`; `Microsoft.AspNetCore.SignalR.Client` from `CommandCenter.Wpf.E2ETests.csproj`. Confirm a clean build.
- Inline the sale-receipt path in `ReceiptsController` (direct `SaleReceiptPdfGenerator.BuildPdf`, like the credit paths), delete `IReceiptDocumentRenderer.cs`, `SaleReceiptRenderer.cs`, its DI registration and renderer-exclusive tests; update controller test construction.
- Keep the receipt behavior/filename/content contract unchanged.

### S9 — Tests and gate (Frente 4)
- .NET: timeout/replay, SignalR reconnect/rate refresh, 10 PDF generators valid + Café.
- Web (`node:test`): cart cleanup, checkout balance, modal gating for hotkeys/scanner, signalr restart.
- Gate: `dotnet build CommandCenter.slnx -c Release -m:1` 0/0; `Run-DotNetTestsBatched.ps1 -Configuration Release -MaxBatchSize 1000 -Lane NoDocker`; `npm --prefix Web.Frontend test`; `npm run lint` 0/0; `npm run build`; `index.html` 0 CR bytes.
- Final Lean balance and exact file list.
- No commit.

## Tasks

- T1 — Frente 1: S1–S2. [completed] Delegated direct, parallel with T2/T3. Timeout replay and WPF SignalR reconnect/rate refresh implemented.
- T2 — Frente 2: S3–S6. [completed] Delegated direct, parallel with T1/T3. Web SignalR restart, cart isolation, preview balance and modal gate implemented.
- T3 — Frente 3: S7–S8. [completed] Delegated direct, parallel with T1/T2. 10 named PDF generators consolidated; renderer removed; 4 unused refs removed.
- T4 — Frente 4: S9. [completed] Build 0/0; NoDocker 5478/5478; Web 1122/1122; lint 0/0; Vite clean; 0 CR; verifier PASS.

## Log

- L1 (2026-12-09): User requested LOTE 22C: WPF timeout idempotent replay and SignalR reconnect, Web signalr/cart/checkout/modal resilience, PDF consolidation, unused references and renderer removal, plus tests/gate. No new dependencies; no automatic commit.
- L2: Mapping: override-partial timeout uses `TotalPaidUSD` heuristic and discards the batch response; WPF `Closed` does nothing after auto-reconnect; Web signalr reuses `Disconnected`; CartContext has no user-change cleanup; CheckoutModal never consumes `preview.totalBsS`; scanner has no modal gate; 11 PDF builders duplicate escapes/containers; renderer covers only the sale receipt; csproj refs are unused.
- L3 (2026-12-09): Implemented T1–T4, no commit. S1: removed TotalPaid heuristic, same-key replay on timeout; S2: single-flight 5/15/30/60 WPF reconnect with rate refresh; S3: web signalr rebuilt after Disconnected with backoff/online/health; S4: cart/recovery/pendingExchange cleared on user change/logout; S5: header/form share fresh preview total; S6: single modal gate covers checkout/clear/exit; S7: 10 named generators use PdfDocumentWriter + PdfTextEscape (Café preserved); S8: sale receipt inlined, renderer/DI/tests removed, 4 unused refs removed.
- L4: Final gate build 0/0, NoDocker 5478/5478, Web 1122/1122, lint 0/0, Vite clean, index.html 0 CR, verifier PASS. Postgres lane skipped (no `TEST_POSTGRES_CONNECTION`). Lean authored balance +2083/−891 = +1192 net. Working tree includes uncommitted LOTE 21/22A/22B/22C changes.
