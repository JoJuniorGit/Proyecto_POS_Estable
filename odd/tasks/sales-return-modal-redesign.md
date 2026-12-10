# Feature: Sales Return Modal Redesign + Integer Quantity Validation

Objective: redesign the `Registrar devolución` modal (Web.Frontend), remove the visible `Custodia (-)` field/banner, map custody transparently, and enforce integer quantities for unit products on the backend while allowing decimals for fractional/weight products.

- Branch: `V0.15` (worktree clean at `733183a`; preserve pre-existing changes).
- Delivery: **no automatic commits** (user instruction). No new npm/NuGet dependencies.
- Runners: `pwsh scripts/Run-FocusedTests.ps1`, `npm --prefix Web.Frontend test|run lint|run build`.

## Specs

### S1 — Backend contract already exposes the fractional flag
`ReturnableSaleItemDto` already exposes `IsFractional` (camelCase `isFractional`) at `Core/DTOs/SalesReturnDtos.cs:30`, populated from `Product.IsFractional` (`Core/Entities/Product.cs:50`) in `Sales.Module/Services/SalesReturnService.Queries.cs:38-47,62`. Do **not** duplicate the field. Acceptance: a test proves `ReturnableSaleItemDto.IsFractional` reflects the associated product for returnable items.

### S2 — Backend rejects fractional quantities for unit products
On return registration (`SalesReturnService.Execution.cs`, `ExecuteReturnAsync`), after the product map is loaded (`:308-311`) and before `ComputeReturnImpact` (`:322`), validate the **raw** request quantities (`GoodConditionQty`, `DamagedMermaQty`, `CustodyReleasedQty`) for every line whose product is `!IsFractional`: each must satisfy `qty % 1m == 0m`. Violations throw `ArgumentException` with a clear Spanish validation message (existing convention), mapped to HTTP `400` `ProblemDetails` by `Backend.API/Controllers/SalesReturnsController.cs:253-256`. Fractional/weight products keep decimals (POS precision: 4 decimals max, existing rounding in `SalesReturnService.Queries.cs:280-282`). Existing endpoints, payload fields, history immutability, CxC debt, and net credit behavior stay unchanged.

### S3 — Frontend integer mode for unit products (`!isFractional`)
- `<input>` uses `inputMode="numeric"` and `step="1"`.
- Decimal separators (`.`, `,`) plus `e`, `E`, `-`, `+` are blocked on keydown/change/paste; only digits `0..max` survive. Pasting `0.5`/`1.25` must never produce or submit a decimal (integer part retained).
- Steppers `−`/`+` change exactly `1`, clamped to `[0, available]`.
- Quantities and `DISP.` render as clean integers (no trailing decimals).
- Defense in depth before submit: if `!Number.isInteger(reingreso) || !Number.isInteger(merma)`, show inline exact message `Este producto se vende por unidad; ingrese solo cantidades enteras.` and keep `Confirmar devolución` disabled.

### S4 — Frontend decimal mode for fractional/weight products (`isFractional === true`)
- `<input>` uses `inputMode="decimal"`, `step="any"`; normalize comma/point, accept up to 3 decimals (current POS scale), reject negatives and scientific notation.
- Steppers `−`/`+` use a comfortable step (`0.5`), clamped exactly to `[0, available]`; `Máx` reaches the exact fractional max (e.g. `0,75`).
- Show a discreet unit/weight micro-label per row or in `DISP.` (e.g. pill `Peso / Fracción`, or `1,5 Kg`).

### S5 — Custodia visually eliminated
The modal must not render the banner `Esta factura tiene mercancía en Custodia...` nor the third column `Custodia (-)`. Zero functional loss: custody release is still sent to the API.

### S6 — Transparent custody mapping
Per item compute `deliveredAvail` (`availableDeliveredQuantity`), `custodyAvail` (`availableCustodyQuantity`), `totalAvail = deliveredAvail + custodyAvail`.
- `Reingreso` accepts up to `totalAvail`; validate `reingreso + merma <= totalAvail` and `merma <= deliveredAvail` (tolerance `0.0005`).
- `Merma` is limited to `deliveredAvail`; when `deliveredAvail <= 0` it is disabled with `title="Unidades aún en tienda: solo aplica reingreso"`.
- Payload decomposition: `custodyReleasedQty = min(reingreso, custodyAvail)`; `goodConditionQty = reingreso - custodyReleasedQty`; `damagedMermaQty = merma`. Payload keys remain `originalOrderItemId`, `goodConditionQty`, `damagedMermaQty`, `custodyReleasedQty`.

### S7 — Partition of exhausted items
Editable table shows only items with `totalAvail > 0`. Items with `totalAvail <= 0` move to a collapsed final block labelled `Ya devueltos / sin disponible (N) ▾`, read-only (no inputs, no `Máx`).

### S8 — Fixed 5-zone enterprise layout (920px)
Container `920px`, `max-height: 90vh`, flex column, `overflow: hidden`; only the item table scrolls (~5-6 rows visible). No Tailwind (project uses plain CSS/utilities); use `Modal maxWidth="920px"` + CSS.
1. Header: 36x36 rounded badge + title `Registrar devolución` + pill `Factura N° ...` (`tabular-nums`); compact client and historical rate chips (`Tasa factura: 1 $ = ...`, hidden in currency mode `Single`); right: `Devolver todo`, `Limpiar` (when selection > 0), ghost close `×`.
2. Items table: single rounded container; top bar title `Artículos elegibles` + micro-label `Precio histórico inmutable` + live pill `X de Y seleccionados`; fixed 6-column header: `PRODUCTO / PRECIO HIST.`, `DISP.`, `REINGRESO`, `MERMA`, `SUBTOTAL HIST.`, `ACCIÓN`; compact rows in `overflow-y-auto`, violet left accent when `reingreso + merma > 0`, thousands-separated unit price, micro-tag `En tienda: X` only if `custodyAvail > 0`, steppers and `Máx`.
3. KPI strip: `TOTAL DEVUELTO HISTÓRICO`, `ABONADO A DEUDA CxC` (neutral `0,00`, amber if `> 0`), `CRÉDITO NETO DISPONIBLE` (neutral `0,00`, emerald if `> 0`), all `tabular-nums`.
4. Two-column strip: `Motivo de devolución *` select; `Observaciones` + `Opcional` compact input/textarea.
5. Footer: left semantic state (neutral at open `Indique al menos 1 artículo para devolver.`, red only on real validation/API error, green summary when selected); right `Cancelar` + `Confirmar devolución` primary solid `#7C3AED`, hover `#6D28D9`, white text, neutral disabled in both themes.

### S9 — Visual and runtime constraints
Full dark/light support with contrast >= 4.5:1, `tabular-nums` on every figure, zero new npm/NuGet libraries, no neon/heavy shadows, no automatic commits. Keep shared `salesReturns.css` classes (`sr-card`, `sr-banner`, `sr-pos-exchange-banner`) untouched because Checkout/POS import them. Preserve the idempotency/uncertain-outcome flow and the exact source patterns asserted by `RegisterReturnModal.idempotency.test.js`.

### S10 — Backend tests
1. `ReturnableSaleItemDto` exposes `isFractional` correctly.
2. Return registration with decimal `0.5m` on a unit product is rejected with a validation error.
3. Return registration with decimal `0.5m` on a fractional/weight product succeeds.

### S11 — Frontend tests (`node:test`)
Pure logic extracted to `returnQtyRules.js` and tested: integer mode blocks `0.5`/`1.25` and accepts `1` with `±1`; fractional mode accepts `0.5`/`1.25`, respects max (e.g. `1.5`), sends exact decimal; custody `{custody:1, delivered:0}` maps the unit to `custodyReleasedQty` with merma disabled; exhausted items partition to the collapsed block. Source-level assertions: no `Custodia (-)`, no custody banner, `Ya devueltos / sin disponible` present.

### S12 — Closing gate (must pass)
- `dotnet build CommandCenter.slnx -c Release -m:1` → 0 errors / 0 warnings.
- `pwsh scripts/Run-FocusedTests.ps1 -Filter "FullyQualifiedName~SalesReturn"` → green.
- `npm --prefix Web.Frontend test` → green.
- `npm --prefix Web.Frontend run lint` → 0 warnings / 0 errors.
- `npm --prefix Web.Frontend run build` → success; `Backend.API/wwwroot/index.html` contains **0** byte `0x0D` (`\r`).

## Tasks

- T1 — Backend enforcement of integer quantities for unit products. Specs S1/S2. Route: delegated (`gentle-ai-worker`). Surfaces: `Sales.Module/Services/SalesReturnService.Execution.cs`, `Sales.Module/Services/SalesReturnService.Queries.cs`. No DTO changes (field exists). Status: **completed** — implemented at `Execution.cs:313-331` + helper `:660-669`; `Queries.cs` untouched. Non-Postgres suite 25/25; 6 `SalesReturnPostgresTests` fail at lane resolution because `TEST_POSTGRES_CONNECTION` is unset (environmental, pre-existing). No commits.
- T2 — Frontend modal redesign + pure quantity rules module. Specs S3-S9. Route: delegated (`gentle-ai-worker`). Surfaces: `Web.Frontend/src/components/returns/RegisterReturnModal.jsx`, `Web.Frontend/src/components/returns/RegisterReturnModal.css` (new), `Web.Frontend/src/components/returns/returnQtyRules.js` (new). Do not edit shared `salesReturns.css`. Status: **completed** — 5-zone 920px/90vh modal, `rr-*` CSS, integer/decimal input modes, custody decomposition, exhausted block, footer states; idempotency flow preserved; post-correction focused tests 11/11 + 6/6 + 4/4; lint 0/0; shared `salesReturns.css` untouched.
- T3 — Focused backend + frontend tests. Specs S10/S11. Route: delegated (`gentle-ai-worker`). Depends on T1/T2. Surfaces: `CommandCenter.Tests/Unit/SalesReturnUnitTests.cs`, `Web.Frontend/src/components/returns/returnQtyRules.test.js`, `Web.Frontend/src/components/returns/RegisterReturnModal.structure.test.js`, `Web.Frontend/src/components/returns/RegisterReturnModal.idempotency.test.js` (only if the redesign legitimately changes an asserted pattern). Status: **completed** — backend 25/25 non-Postgres (incl. good/merma/custody rejection and fractional success); `returnQtyRules` 11/11 (incl. negative/scientific paste regression); structure 6/6; idempotency 4/4. Postgres lane still environmental.
- T4 — Independent closing gate. Spec S12 + verdict per S#. Route: delegated (`gentle-ai-verify`). Read-only. Depends on T3. Status: **completed** — S1-S11 pass; S4 blocker fixed and rechecked. Exact workspace gate: `dotnet build` 0 warnings/0 errors; focused 25/25 non-Postgres (6 Postgres lane-resolution only, env); web 1173/1173; lint 0/0; build success; `index.html` 0 CR bytes. RDD off (clone-local), no native review. No commits; authorized build regenerated tracked `Backend.API/wwwroot`.

## Log

L1 (2026-12-10) — User request, verbatim:

> ### REGLA INQUEBRANTABLE DE ORQUESTACIÓN (ORQUESTADOR PURO)
> Actúas **exclusivamente como Orquestador y Coordinador**.
> - **PROHIBIDO ejecutar tareas directamente:** NO edites archivos, NO corras builds ni tests por tu cuenta.
> - **Delegación obligatoria:** Despacha subagentes de código en esfuerzo **`medium`** (usa `Hydrogen` si está disponible; en su defecto el subagente configurado).
> - **Reglas estrictas:**
>   * Conserva intactos los endpoints y contratos existentes de devoluciones (no rompas facturas con mercancía en custodia ni el cálculo histórico inmutable, deuda CxC o crédito neto disponible).
>   * Soporte completo **Modo Oscuro y Modo Claro** (WCAG AA/AAA >= 4.5:1), modo `Single`/`Dual`, `tabular-nums` en todas las cifras, cero librerías npm/NuGet nuevas, cero sombras neón/pesadas y sin commit automático.
>   * Compuerta obligatoria: `dotnet build CommandCenter.slnx -c Release -m:1`, `scripts/Run-FocusedTests.ps1` (para backend si se tocó DTO/servicio), `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint` (`0 warnings / 0 errors`) y `npm --prefix Web.Frontend run build` (confirmando `0` bytes `\r` en `Backend.API/wwwroot/index.html`).
>
> ### OBJETIVO — REDISEÑO VISUAL MÁXIMO DE «REGISTRAR DEVOLUCIÓN», ELIMINACIÓN VISUAL DE «CUSTODIA» Y VALIDACIÓN ENTEROS VS. FRACCIONABLES (`Web.Frontend` + Contrato Backend)
> (Frentes 1-3 detallados en la solicitud original: contrato/validación backend; rediseño enterprise del modal con validación por tipo de producto, mapeo transparente de custodia, partición de agotados y layout fijo de 5 zonas; pruebas focalizadas y compuerta final.)

L2 (2026-12-10) — Exploration findings:
- `ReturnableSaleItemDto.IsFractional` already exists and is populated (`Core/DTOs/SalesReturnDtos.cs:30`, `SalesReturnService.Queries.cs:38-47,62`); no DTO change needed. Backend gap is enforcement only.
- Return validation/rounding lives in `SalesReturnService.Queries.cs:244-379`; execute loads the product map at `SalesReturnService.Execution.cs:308-311` before `ComputeReturnImpact` at `:322`. `ArgumentException` → 400 ProblemDetails (`SalesReturnsController.cs:253-256`).
- Existing return tests: `CommandCenter.Tests/Unit/SalesReturnUnitTests.cs` (SQLite in-memory, `ProductBuilder.AsFractional`), integration `SalesReturnPostgresTests.cs`.
- Frontend: `RegisterReturnModal.jsx` (880px, `sr-*` CSS, banner + `Custodia (-)`), idempotency test is static source-regex and asserts exact snippets. `salesReturns.css` is shared with Checkout/POS. No Tailwind. Tokens: `--btn-solid:#7C3AED`, hover `#6D28D9`; `.ent-*`/`.chk-*` fixed-header patterns available. Tests use `node:test` + `react-dom/server`, no jsdom.
- Runtime has no `Hydrogen` agent; delegation uses `gentle-ai-worker`/`gentle-ai-verify` (same precedent as prior `odd/tasks` features).

L3 (2026-12-10) — T1 completed (partial): `ExecuteReturnAsync` validates raw `GoodConditionQty`/`DamagedMermaQty`/`CustodyReleasedQty` (`% 1m == 0m`) for `!IsFractional` products after the product map load and before `ComputeReturnImpact`; `ArgumentException` message `La cantidad de '{name}' debe ser un número entero porque se vende por unidad.`; fractional products unchanged; no DTO/endpoint/payload/financial changes. Evidence: build 0 warnings/0 errors; `SalesReturn` non-Postgres 19/19 pass; 6 `SalesReturnPostgresTests` fail at `PostgresTestLane.RequireResolution()` because `TEST_POSTGRES_CONNECTION` is unset (environmental). No commits.

L4 (2026-12-10) — T2 completed: `RegisterReturnModal` rebuilt as 920px/90vh five-zone layout, new `rr-*` CSS (`RegisterReturnModal.css`), pure helpers `returnQtyRules.js` (8 exports), integer/decimal input modes, transparent custody decomposition, exhausted block. Shared `salesReturns.css` untouched; idempotency test 4/4 green; lint 0/0. T3 launched for focused tests.

L5 (2026-12-10) — T3 completed; T4 partial. T4 verdict: S1-S3, S5-S11 pass; S4 blocker (paste of `-1.5`/`1e-3`/`1e5` became `1.5`/`13`/`15`); S12 web full suite 1172/1172, lint 0/0, build success, `index.html` 0 CR bytes; exact `dotnet build` failed only in the verifier scratch at fresh restore with pre-existing `NU1903` (`Microsoft.Bcl.Cryptography` 10.0.2, `TreatWarningsAsErrors=true`), diagnostic `NuGetAudit=false` 0/0. Correction batch launched: sanitizer reject + regression test + `Limpiar` visibility, plus backend merma/custody rejection probe. RDD is off (clone-local), so no native review lifecycle. Recheck will rerun the exact gate in the real workspace.

L6 (2026-12-10) — Closed. Corrections: `sanitizeQtyInput` now clears the field on `-`/`+`/`e`/`E` (both modes; probes `''`/`''`/`''`, parse 0; integer separator behavior preserved); `Limpiar` gated only by `totalSelected > 0`; backend theory rejects fractional merma/custody on unit products (25/25 non-Postgres). Final exact workspace gate: `dotnet build` 0 warnings/0 errors (the earlier `NU1903` was a scratch fresh-restore artifact); focused `SalesReturn` 25 pass + 6 Postgres lane-resolution failures only (`TEST_POSTGRES_CONNECTION` unset, environmental); non-Postgres 25/25; web 1173/1173; lint 0/0; Vite build success; `index.html` 0 CR bytes. `salesReturns.css` unmodified; HEAD `733183a`; branch `V0.15`; no commits. Authorized build regenerated tracked `Backend.API/wwwroot` (uncommitted). Remaining unverified: Postgres lane and browser-level visual QA. RDD off.
