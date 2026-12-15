# Customer Address (Dirección) — optional field end-to-end
Branch: V0.15 (no automatic commits per user instruction). Delivery: 2 parallel subagents (zero file overlap) + sequential Release/Web gate by parent.
Test runners: `pwsh scripts/Run-FocusedTests.ps1`, `pwsh scripts/Run-DotNetTestsBatched.ps1`, `npm --prefix Web.Frontend test`.

## Specs
- S1: Property name: C# `string? Address` / JSON `address` (camelCase).
- S2: Type & limit: nullable string, max `300` characters (`character varying(300)` in PostgreSQL).
- S3: Normalization: trim leading/trailing whitespace; empty or whitespace-only values normalize to `null`.
- S4: Character rules: free text (allow letters, accents, numbers, `#`, `.`, `,`, `-`, `/`, `°`, spaces — do **NOT** add numeric-only restrictions); enforce `maxLength` / `MaxLength` = `300` cleanly on typing and paste.
- S5: Backwards compatibility: strictly optional on create/update requests (omitting `address` or sending `null`/`""` must keep all existing callers, "Cliente General", and existing tests working without changes).
- S6: Return `400 Bad Request` with a clear Spanish validation message (e.g. `"La dirección no puede exceder 300 caracteres."`) if trimmed length exceeds `300`.
- S7: Additive EF migration `AddCustomerAddress`; `PendingModelChangesTests` stays green; existing PostgreSQL rows migrate with `NULL`.
- S8: WPF: `CustomerEditorModal` and `CustomerPickerDialog` get optional `Dirección (opcional)` TextBox `MaxLength="300"`; display only when non-empty.
- S9: Web: `CustomerModal` placeholder `"Ej. Urb. El Centro, Calle 5, Casa #12 (opcional)"`; quick-create (`CustomerSelectorCard`, `HoldSaleModal`) compact optional input; read-only display only when truthy.
- S10: Parallel safety: Neither agent may run full-solution `dotnet build` / `dotnet test`, `npm --prefix Web.Frontend run build`, or mutating `git` commands in parallel. Add zero new NuGet or npm packages and make no automatic Git commits.
- S11: Preserve pre-existing uncommitted work in the tree (baseline captured by parent 2026-12-14); Agent B files CustomerSelectorCard.jsx/HoldSaleModal.jsx/CustomerModal.jsx already carry unrelated dirty changes — never revert or reformat them wholesale.

## Tasks
- T1 | S1-S8, S10-S11 | Agent A (.NET/WPF, delegated, parallel) | status: done — CustomerAddressTests 12/12, PendingModelChangesTests 2/2, migration 20261215032642_AddCustomerAddress
- T2 | S1-S5, S9-S11 | Agent B (Web, delegated, parallel) | status: done — focused Web 40/40 pass, customerAddress.test.js new
- T3 | S10 | Parent sequential gate: git status overlap check, Web test/lint/build, .NET Release build + NoDocker lane, Postgres lane if configured | status: done (Postgres lane pending: TEST_POSTGRES_CONNECTION not configured)

## Log
- L1 (2026-12-14, verbatim core request): "Add an optional `Address` (`Dirección`) field to the Customer profile across the PostgreSQL schema, ASP.NET Core API, WPF desktop client, and React Web client using **2 parallel subagents with zero file overlap**, followed by one sequential Release & Web verification gate. Add zero new NuGet or npm packages and make no automatic Git commits." Shared contract: "Property name: C# `string? Address` / JSON `address` (camelCase)." / "Type & limit: nullable string, max `300` characters (`character varying(300)` in PostgreSQL)." / "Normalization: trim leading/trailing whitespace; empty or whitespace-only values normalize to `null`." (Full request text retained in session; Agent A/B sections S1-S11 above.)
- L2: Baseline `git status --short` captured before delegation (dirty Web files + untracked inputSanitizers/WpfInputFormatting tests + `odd/`). Zero-overlap check at gate compares against this baseline. Risk: item 1 (additive persisted column migration) + item 3 (consumer DTO contract, additive/optional only).
- L3 (2026-12-15): T1/T2 done by parallel subagents (zero overlap: A=.cs/.xaml, B=.jsx/.js; a concurrent third process editing input-formatting files was observed and left untouched). T3 gate: Web 1568/1568 pass, lint 0/0, build OK; `dotnet build CommandCenter.slnx -c Release` 0/0 (after restore for Backend.API assets cleaned by parallel process); NoDocker lane 6563 tests 11/11 batches PASS incl. PendingModelChangesTests (2/2 focused by Agent A). Postgres lane PENDING locally — TEST_POSTGRES_CONNECTION not configured; run `PendingModelChangesTests`/`PostgresMigrationLaneTests` (-Lane Postgres) where configured. No commits made (user instruction).
