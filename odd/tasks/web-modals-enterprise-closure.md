# web-modals-enterprise-closure

Objective: close the last 6 Web.Frontend modals (`30`, `12`, `29`, `18`, `13`, `15`) plus micro-adjustments to `14` and `16`. Branch `V0.15`. Delivery: no automatic commits, no new npm dependencies.
Runners: `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint`, `npm --prefix Web.Frontend run build`, Playwright modal-gallery capture.

## Specs

Quoted strings are literal UI copy and must appear verbatim, including accents, punctuation, and spacing.

### S1 — 30 inventory-promotion

Dark surface `#151C2C` / border `#2A354B`; light surface `#FFFFFF` / border `#E2E8F0`. Title exact `Aplicar promoción / descuento`. Copy exact `Se aplicará una rebaja porcentual al precio detal USD de 1 producto / 2 productos en stock muerto.` with the `2 productos` fragment rendered in `font-semibold tabular-nums` (the count is pluralized; accents preserved). Label exact `Porcentaje de descuento *` with `%` suffix. Footer `Cancelar` + `Aplicar descuento`. Primary `#7C3AED`, hover `#6D28D9`; disabled state uses neutral colors. No initial focus on the `×` close button.

### S2 — 12 order-detail

Visible, left-aligned title `Detalle de pedido` / `Detalle de factura` (depending on document type), plus a document-number/status pill with `tabular-nums`. Labels exact `CLIENTE` and `CAJERO`. The root cause of amounts showing `0,00` must be audited (component projection vs fixture data) before fixing; keep backward compatibility. Footer hint `Esc para cerrar` + secondary `Cerrar`, right-aligned. No initial focus on the `×`.

### S3 — 29 product-picker

Title `Seleccionar productos`. Subtitle exact `Solo se podrán escanear los productos seleccionados. El conteo permanece ciego: no se muestran existencias ni costos.` Search focused (placeholder `Buscar por nombre o SKU...`). Styled, accessible checkboxes. Single `0 / 1000` counter in the `Seleccionados` head (one counter only). Empty copy exact `Aún no ha seleccionado productos.` Pagination flat `#7C3AED`, no neon glow. Footer `Cancelar` + `Confirmar selección (N)`, neutral disabled state at 0 selected.

### S4 — 18 credit-statement

Title `Estado de cuenta`. Client chip `María Rodríguez`. Balance `Bs.S 50,00 / 1,00 USD` (comma decimals). Hide USD equivalents in `Single` mode. KPIs `ESTADO`, `CUPO`, `DISPONIBLE`, `UTILIZACIÓN`, `MORA` in one 5-column row on desktop/tablet (`grid-cols-2 sm:grid-cols-5 gap-2.5`; the repo has no Tailwind — see L2 — translate to equivalent project CSS keeping 2 columns on mobile and 5 from `sm` up). `Activo` in emerald (`text-emerald-400` dark / `text-emerald-700` light). `MORA` neutral `$ 0,00 (0)` and red (`text-red-400` / `text-red-600`) only when `> 0`. Footer right-aligned secondary `Cerrar`.

### S5 — 13 edit-sale

Remove the emoji. Title `Editar productos del pedido`. Pill `#101` with `tabular-nums`. Add a highlighted `Nuevo total` only when it differs from `Total anterior`, placed next to `Total anterior` and `Saldo restante`. Footer `Cancelar` + `Guardar cambios`. No initial focus on the `×`.

### S6 — 15 return-ticket

Title `Comprobante de devolución`. Pill `DEV-000005`. Comma decimals: `Bs.S 75,00`, `Bs.S 215,00`. PDF download untouched. Footer `Cerrar` + `Descargar PDF`. No initial focus on the `×`.

### S7 — 14 register-return

Align the `REINGRESO` and `MERMA` column headers exactly with the row grid. Auto-expand `Ya devueltos / sin disponible (N)` only when `eligibleItems.length === 0`.

### S8 — 16 credit-payment

Chip exact spacing `María Rodríguez · V-12.345.678` (single space before the middle dot). Remove the automatic initial focus on the `×`.

### S9 — invariants

Preserve all API contracts, calculations, PDF download, `Single`/`Dual` behavior, and `data-testid` attributes. Full dark/light WCAG >= 4.5:1 contrast. `tabular-nums` on every figure. Zero new npm libraries. Zero emojis. No neon or heavy shadows. No automatic commits.

### S10 — gate

Focused tests cover: 30 pluralization/accents/percentage submit; 12 visible title and real amounts; 29 selection/deselection + single counter + disabled at 0; 14 auto-expand. Then run `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint` (0 warnings / 0 errors), `npm --prefix Web.Frontend run build`, and verify `0` byte `\r` in `Backend.API/wwwroot/index.html`. Visual capture in light + dark.

## Tasks

- T1 — 30 + 12 (specs S1-S2), route delegated `gentle-ai-worker`, status `completed` — working tree, no commit; focused 94/94 (L3/L4) + full gate green (L5); visual light/dark 30/12 confirmed.
- T2 — 29 + 18 (S3-S4), route delegated `gentle-ai-worker`, status `completed` — working tree, no commit; focused 94/94 (L3/L4) + full gate green (L5); visual light/dark 29/18 confirmed.
- T3 — 13 + 15 + 14/16 micro-adjustments (S5-S8), route delegated `gentle-ai-worker`, status `completed` — working tree, no commit; focused 94/94 (L3/L4) + gate green (L5); visual light/dark checked, with the 13/15 pill/× overlap recorded as the T4 blocker.
- T4 — focused tests + gate (S10), route delegated `gentle-ai-worker`, status `completed` — all gates pass (L6): focused 6/6, full suite 1204/1204, lint 0/0, build OK, 0 `\r` bytes, capture 16/16; the 13/15 pill/× overlap is fixed at the source (`EditSaleModal.css:18` / `ReturnTicketModal.css:26`, header right padding 56 px) and S1 now bolds the whole `N productos` fragment (`InventoryHealthPage.jsx:596-598`); visual 13/15/30 clean in light and dark; depends on T1-T3.

## Log

### L1 — User request (verbatim)

> ### OBJETIVO — PROMPT 3 DE CIERRE: COMPLETAR LOS ÚLTIMOS 6 MODALES (`30`, `12`, `29`, `18`, `13`, `15`) + MICRO-AJUSTES DE `14` Y `16` (`Web.Frontend`)

Full prompt: session request dated 2026-12-10 ("PROMPT 3 DE CIERRE"); exact literals are preserved in ## Specs.

### L2 — Recon (orchestrator)

Confirmed files (repository-relative):

- `Web.Frontend/src/pages/InventoryHealthPage.jsx` — modal 30 `PromotionModal` (current title lacks the accent: `Aplicar promocion / descuento`).
- `Web.Frontend/src/components/shared/OrderDetailModal.jsx` — modal 12.
- `Web.Frontend/src/components/stockcount/ProductPickerModal.jsx` — modal 29.
- `Web.Frontend/src/components/credit/CreditStatementModal.jsx` — modal 18.
- `Web.Frontend/src/components/pos/EditSaleModal.jsx` — modal 13.
- `Web.Frontend/src/components/returns/ReturnTicketModal.jsx` — modal 15.
- `Web.Frontend/src/components/returns/RegisterReturnModal.jsx` — modal 14.
- `Web.Frontend/src/components/credit/CreditPaymentModal.jsx` — modal 16.
- Gallery wiring: `Web.Frontend/src/dev/modalGalleryCatalog.js`, `Web.Frontend/src/dev/ModalGallery.jsx`, `Web.Frontend/src/dev/modalGalleryFixtures.js`, `Web.Frontend/src/dev/modalGalleryMocks.js`, `Web.Frontend/modal-gallery.html`, `Web.Frontend/e2e/modal-gallery.capture.spec.js`.

Gallery mapping (1-based index of `MODAL_GALLERY_ITEMS`): 12 `order-detail`, 13 `edit-sale`, 14 `register-return`, 15 `return-ticket`, 16 `credit-payment`, 18 `credit-statement`, 29 `product-picker`, 30 `inventory-promotion`.

No Tailwind in the project: `Web.Frontend/package.json` has no Tailwind dependency and no config exists — styling is project CSS.

No `Hydrogen` agent available in this environment; the configured implementation subagent is `gentle-ai-worker`.

Initial git state: `git status --short` empty; branch `V0.15`.

### L3 — Frente 4A audit/tests

Scope: focused tests for 30/12/29/14 plus full working-tree audit of 30/12/29/18/13/15/14/16. Source files were not edited; only the four test files below and this logbook.

Tests added/extended:

- `Web.Frontend/src/pages/InventoryHealthPage.promotionModal.test.js` (new, 6 tests): exact title/label/copy for 1 and 2 products, `ih-promotion-count` + `tabular-nums`, `%` suffix + numeric value, CTA disabled at `0/101/blank/-5` and truncated selection, enabled at `1/55/100`, source wiring to `onPercentageChange`/`onApply` and focus on the percentage input.
- `Web.Frontend/src/components/shared/OrderDetailModal.pending.test.js` (+5 tests, fixture `orderDetail`): visible title + `F-00279` pill + `Parcial`, `CLIENTE`/`CAJERO`, `Bs.S 75,00` / `Bs.S 150,00` / `Bs.S 65,00` / `$ 10,00` / `Bs.S 500,00` and no `0,00` cells, `Esc para cerrar` + right-aligned `Cerrar`, single edge-to-edge surface.
- `Web.Frontend/src/components/stockcount/ProductPickerModal.test.js` (+2 assertions blocks): `1 / 1000` exactly once + enabled confirm with a selection; `0 / 1000` once + disabled `Confirmar selección (0)`; source-level `pp-checkbox` + `pp-row` contract.
- `Web.Frontend/src/components/returns/returnQtyRules.test.js` (+2 tests): `shouldExpandExhaustedByDefault(editable, exhausted)` true only with exhausted > 0 and editable = 0; non-array tolerance.
- `Web.Frontend/src/components/returns/RegisterReturnModal.structure.test.js` (+1 test): imports and calls the helper from an effect guarded by `saleData`, deps `[saleData, editableItems, exhaustedItems]`.

Focused gate (exact, foreground):

- `npm --prefix Web.Frontend run test:focused -- src/pages/InventoryHealthPage.promotionModal.test.js src/components/shared/OrderDetailModal.pending.test.js src/components/stockcount/ProductPickerModal.test.js src/components/returns/returnQtyRules.test.js src/components/returns/RegisterReturnModal.structure.test.js src/components/returns/RegisterReturnModal.idempotency.test.js src/services/salesReturnApi.test.js src/components/pos/EditSaleModal.accountRate.test.js src/components/pos/QuantityInput.test.js src/components/credit/CreditPaymentModal.test.js src/components/credit/creditComponents.mount.test.js src/components/credit/DualSecondaryCurrencyCreditWeb.test.js` -> `94 tests | pass 94 | fail 0` (1 batch, OK).
- `npm --prefix Web.Frontend run lint` -> `Found 0 warnings and 0 errors` (371 files).
- Not run (out of this task's gate): `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run build`, Playwright capture, `\r` check in `Backend.API/wwwroot/index.html`. T4 remains `pending`.

Defects (ordered, `file:line`):

1. **S5 / 13 — `Nuevo total` renders even when unchanged.** `Web.Frontend/src/components/pos/EditSaleModal.jsx:419-425` renders the summary row unconditionally; only the `is-changed` class is conditional (`newTotalChanged`, lines 230-231). S5 requires the row to appear/highlight **only when it differs** from `Total anterior`; when items are untouched it still shows the same total. Highest-impact open defect.
2. **Line endings — `Web.Frontend/src/components/pos/EditSaleModal.jsx` is 100% CRLF (436 CRLF, 0 LF-only; repo standard is LF).** `git diff` emits `warning: ... CRLF will be replaced by LF the next time Git touches it`. No other changed/untracked file is CRLF or mixed (all checked: LF). Normalize before commit.
3. **S2 / 12 — fixture totals do not reconcile with line items.** `Web.Frontend/src/dev/modalGalleryFixtures.js:356-357` sets `primaryTotal: 10` / `localTotal: 500` while its two items (`:340-351`, from `pickup` `:301-326`) sum `Bs.S 215,00` / `$ 4,30` at rate 50. The modal renders non-zero real values, but the footer contradicts the table; the superseded leveling doc expected `215,00 / 4,30`. Low severity, gallery-only.
4. **Rogue artifact to remove — `odd/tasks/web-modal-leveling-12-18.md` (untracked).** It is a superseded duplicate logbook, not the official `odd/tasks/web-modals-enterprise-closure.md`; it carries conflicting criteria (e.g. it says `Nuevo total` is always shown and highlighted when changed, while official S5 says "only when it differs"; its 12 acceptance pins `215,00 / 4,30`). Not deleted by this worker; maintainer decision.
5. **S8 / 16 — literal chip spacing.** `Web.Frontend/src/components/credit/CreditPaymentModal.jsx:483-484` renders `<strong>{customerName}</strong><span>· {customerDocument}</span>`; the DOM text is `María Rodríguez· V-12.345.678` with no literal space before `·`. The visual gap comes only from `Web.Frontend/src/components/credit/credit.css:1428` (`gap: 4px`). Visual result matches S8; text extraction/screen readers see no separator space. Low severity.

Cross-cutting observations:

- Heavy-shell shadow: `InventoryHealthPage.css:392,399`, `ProductPickerModal.css:13,20`, `CreditStatementModal.css:18,25` use `box-shadow: 0 24px 60px` (dark alpha 0.55). This matches the pre-existing modal-shell pattern (`HoldSaleModal.css:34`, `ManualPriceModal.css:20`, `VariantSelectorModal.css:11`), so it is consistent, not a new drift; flag only if "no heavy shadows" is read strictly.
- No new npm deps (`Web.Frontend/package.json` untouched), no emojis in changed files (surrogate-pair scan clean), no removed `data-testid`, `tabular-nums` on the audited figures, no neon/text-shadow, no commits (HEAD `f8550e0`).

Spec verdict: S1 PASS, S2 PASS (fixture-coherence caveat), S3 PASS, S4 PASS, S5 FAIL (defect 1), S6 PASS, S7 PASS, S8 PASS (defect 5 is literal-text caveat), S9 PASS (shadow note). Test-authoring note: the first focused run had 1 RED (`OrderDetailModal.pending` test 3) caused by an over-broad `/0,00/` assertion matching `50,00`; fixed in the test, not a source defect. No final RED tests.

### L4 — Correction

Scope: close audited defects 1-6 from L3 plus verify 7-8. Only the allowed edit surfaces were touched.

Fixes (ordered):

1. **S5 / 13 — `Nuevo total` only when changed.** `Web.Frontend/src/components/pos/EditSaleModal.jsx:420-428` now wraps the summary row in `{newTotalChanged && (...)}`; the `is-changed` class and total math (`computeEditSaleSummary`) are unchanged.
2. **S5/S6 / 13+15 — edge-to-edge shell.** `Web.Frontend/src/components/pos/EditSaleModal.jsx:270` passes `className="es-modal-shell"`; `Web.Frontend/src/components/pos/EditSaleModal.css:7-49` adds the scoped shell (padding 0, flex column, 88vh, overflow hidden `!important`), header/footer `margin: 0` + `#E2E8F0` (`#2A354B` dark) borders, body with own scroll, and rich-header close repositioned at 50%. `Web.Frontend/src/components/returns/ReturnTicketModal.jsx:10,85` imports/passes `rt-modal-shell`; `Web.Frontend/src/components/returns/ReturnTicketModal.css:3-56` mirrors the shell. Shared `.modal-close-btn` stays 32×32 ghost with ring only on `:focus-visible`; initial focus stays on `[data-autofocus]`/first editable (never `×`) because `Modal.jsx` focus logic was untouched. Ticket `<pre className="adv-thermal-box">` and PDF download untouched.
3. **S1/S2 — gallery fixture coherence.** `Web.Frontend/src/dev/modalGalleryFixtures.js:338-366`: `orderDetail` keeps `primaryTotal: 10` / `localTotal: 500` and adds a third reconciling line (Aceite Vatel 1L, 3 × 95 = 285 Bs.S / 5,7 USD), so lines sum 500 Bs.S / 10 USD. Chosen over the preferred 4,3/215 totals because the already-green `OrderDetailModal.pending` test (outside this task's edit surfaces) pins `$ 10,00` and `Bs.S 500,00`; `pickup` is not mutated.
4. **S9 — soft shadows.** Replaced heavy `0 24px 60px` / `0 24px 56px` / `0 24px 64px` with `0 8px 24px rgba(15, 23, 42, 0.16)` (light) / `0 8px 24px rgba(0, 0, 0, 0.42)` (dark) in `InventoryHealthPage.css:392,399`, `OrderDetailModal.css:21,41`, `ProductPickerModal.css:13,20`, `CreditStatementModal.css:18,25`; the new `ReturnTicketModal.css:13,20` starts soft. `RegisterReturnModal.css` / `CreditPaymentModal` shells untouched.
5. **Stale logbook removed.** Deleted untracked `odd/tasks/web-modal-leveling-12-18.md`; nothing else was deleted.
6. **LF normalization.** `Web.Frontend/src/components/pos/EditSaleModal.jsx` rewritten programmatically (read UTF-8, `\r\n` → `\n`, write UTF-8): `CR=0 LF=439`. No other file line endings touched.
7. **S8 / 16 verified, no edit.** Chip still renders `<strong>María Rodríguez</strong><span>· V-12.345.678</span>` with the existing `gap: 4px` visual space and the amount input at `CreditPaymentModal.jsx:744` carries `data-autofocus`, so `×` is not the initial focus.
8. **S7 / 14 verified, no edit.** `shouldExpandExhaustedByDefault` remains imported and called from the `saleData`-guarded effect (`RegisterReturnModal.jsx:30,150`); the focused structure/returnQty tests stay green.

Focused gate (exact, foreground):

- `npm --prefix Web.Frontend run test:focused -- src/pages/InventoryHealthPage.promotionModal.test.js src/components/shared/OrderDetailModal.pending.test.js src/components/stockcount/ProductPickerModal.test.js src/components/returns/returnQtyRules.test.js src/components/returns/RegisterReturnModal.structure.test.js src/components/returns/RegisterReturnModal.idempotency.test.js src/services/salesReturnApi.test.js src/components/pos/EditSaleModal.accountRate.test.js src/components/pos/QuantityInput.test.js src/components/credit/CreditPaymentModal.test.js src/components/credit/creditComponents.mount.test.js src/components/credit/DualSecondaryCurrencyCreditWeb.test.js` -> `94 tests | pass 94 | fail 0` (1 batch, OK).
- `npm --prefix Web.Frontend run lint` -> `Found 0 warnings and 0 errors` (371 files).

Residual risks: gallery `orderDetail` now shows three article lines (needed for the frozen 10/500 test contract); visual confirmation of the 13/15 header/footer edges still requires the T4 Playwright capture. No commits made.

### L5 — Final gate

Scope: final gate + visual verification of the working tree. HEAD `f8550e0`, branch `V0.15`; no source or test files were edited by this worker (no stale expectation was found), only this logbook and `artifacts/web-modales/` regenerated by the capture spec.

Gate (exact commands, foreground/sequential):

1. `npm --prefix Web.Frontend test` -> `1204 | pass: 1204 | fail: 0 | skipped: 0 | cancelled: 0 | todo: 0`; `Lotes ejecutados: 3/3`; `Estado final: OK (0 lotes fallidos)`.
2. `npm --prefix Web.Frontend run lint` -> `Found 0 warnings and 0 errors.` (371 files, 76 rules, 52 ms).
3. `npm --prefix Web.Frontend run build` -> `vite v8.3.6`, 2251 modules, `✓ built in 1.42s`; assets regenerated under `Backend.API/wwwroot/assets/` (e.g. `index-D3-u4NlM.css`, `OrderDetailModal-Cj4-YApH.css`). `Backend.API/wwwroot/index.html`: exists, 1652 bytes, rewritten 2026-12-10 20:38:50.
   - `$bytes = [System.IO.File]::ReadAllBytes("Backend.API/wwwroot/index.html"); ($bytes | Where-Object { $_ -eq 13 }).Count` -> `0`.
4. Capture (`CAPTURE_WEB_MODALS=1`, `MODAL_GALLERY_THEMES=light,dark`, 8-slug filter) -> `1 passed (25.6s)`; 8 modals × 2 themes = 16 OK, 0 FAIL; 16 PNGs in `artifacts/web-modales/{light,dark}/` + README.

FOCUS lines (identical in light and dark; none on a close button):

- `order-detail` -> `DIV.modal-container.card.odm-modal[role=dialog]`
- `edit-sale` -> `INPUT.search-input.pos-search-input`
- `register-return` -> `SELECT#_r_0_-reason.rr-input`
- `return-ticket` -> `BUTTON.regmod-btn.regmod-btn--primary` (Descargar PDF)
- `credit-payment` -> `INPUT#_r_0_-amount.cxc-pay-amount-input`
- `credit-statement` -> `DIV.modal-container.card.csm-modal[role=dialog]`
- `product-picker` -> `INPUT.form-input` (search, visible focus ring)
- `inventory-promotion` -> `INPUT#ih-promotion-percentage.ih-percentage-input`

Visual confirmation (both themes unless stated):

- 30: solid dark surface measured `rgb(21,28,44)` = `#151C2C`, border `rgb(42,53,75)` = `#2A354B`, `background-image: none` (no translucent gray); light white surface; left badge + exact title `Aplicar promoción / descuento`; exact copy with plural `productos`; `<strong class="ih-promotion-count">2</strong>` (weight 600, tabular-nums); composite `%` suffix field; anchored `Cancelar` + `Aplicar descuento`; focus on the percentage input.
- 12: `Detalle de pedido` title, `F-00279` + `Parcial` pills, `CLIENTE`/`CAJERO`; real amounts 75,00/150,00, 65,00/65,00, 95,00/285,00, total `Bs.S 500,00` / `$ 10,00` (lines reconcile); `Esc para cerrar` + right `Cerrar`; single edge-to-edge surface, no nested header/footer boxes.
- 29: left header + exact subtitle; search focused with visible ring; checkboxes `appearance: none`, 16×16, styled (dark `#0F172A` bg / `#475569` border); exactly one `0 / 1000` counter and one `Seleccionados` head; `Aún no ha seleccionado productos.`; flat violet pagination, no glow; anchored footer with disabled `Confirmar selección (0)`.
- 18: `Estado de cuenta`, `María Rodríguez` chip, `Bs.S 50,00 / 1,00 USD` present; one 5-column KPI strip (CSS 2 columns <640 px, 5 from 640 px) ESTADO/CUPO/DISPONIBLE/UTILIZACIÓN/MORA; `Activo` emerald (`rgb(52,211,153)` dark), `MORA` `$ 0,00 (0)` neutral (`rgb(248,250,252)` dark); right-aligned `Cerrar`; header reserves 56 px so chip/× do not collide.
- 13: no emoji (lucide pencil); title `Editar productos del pedido`; pill `#101`; `Nuevo total` absent because the fixture total is unchanged (150 + 65 = 215 = persisted 215); header/footer edge-to-edge; search focused. **Defect:** pill box `[990..1039]` vs close `[1015..1047]` -> 24 px overlap (close paints over the pill's right border), measured with Playwright at 1440×900; header computed `padding-right: 20px` instead of the rich header's 44 px.
- 15: title `Comprobante de devolución`, pill `DEV-000005`, comma decimals `Bs.S 75,00` / `Bs.S 215,00`, untouched thermal `<pre>`, edge-to-edge header/footer, `Descargar PDF` primary (initial focus, not ×). **Defect:** pill `[845..934]` vs close `[910..942]` -> 24 px overlap, same `padding-right: 20px` cause.
- 14: eligible grid is a real `<table>`, so `REINGRESO`/`MERMA` `<th>` share the row grid; fixture has 0 eligible items, so `Ya devueltos / sin disponible (2)` auto-expands (`aria-expanded=true`, two rows) as S7 requires; footer disabled `Confirmar devolución` with the exact hint.
- 16: chip renders visually as `María Rodríguez · V-12.345.678` (visible 4 px CSS gap before the dot); focus is the amount input `#_r_0_-amount`, never ×.

T4 blocker (source defect; not fixable from this worker's allowed surfaces): the two new shells set the header shorthand `padding: 14px 20px` (`Web.Frontend/src/components/pos/EditSaleModal.css:18`, `Web.Frontend/src/components/returns/ReturnTicketModal.css:26`); specificity (0,2,0) beats `.modal-header--rich { padding-right: 44px; }` (`Web.Frontend/src/components/register/RegisterModals.css:24-29`), so the 44 px reservation is lost while the close button still occupies `right: 12px` + 32 px. Result: pill/× collision in 13 and 15. Fix direction (source, for the parent): use `padding-block`/`padding-left` or restore `padding-right: 44px` in both shell header rules, then re-run the capture and the visual check for 13/15. `credit-statement` keeps its own 56 px and is clean.

Additional residual risks:

- 16 literal DOM text is still `María Rodríguez· V-12.345.678` (no literal space before `·`; the visual gap comes from `gap: 4px`). S8 literal-text caveat carried from L3/L4.
- 30: the `font-semibold` wrapper contains only the number (`<strong>2</strong> productos`); the noun is regular. If S1's "`2 productos` fragment" is read to include the noun, this is a small literal deviation.
- The capture spec `rmSync`s `artifacts/web-modales/` by design, so the old flat PNGs are replaced by the `light/` + `dark/` layout.
- No commits; no new npm dependencies.

### L6 — Final overlap fix and gate

Scope: close the only T4 blocker (13/15 header pill/× overlap) and the S1 fragment literal, then re-run the entire gate and visual check. Only the allowed edit surfaces were touched.

Fixes (ordered):

1. **13 / 15 — header padding reserves the close button.** `Web.Frontend/src/components/pos/EditSaleModal.css:18-19` and `Web.Frontend/src/components/returns/ReturnTicketModal.css:26-27`: header padding `14px 20px` -> `14px 56px 14px 20px` (32 px close button at `right: 12px` + 12 px gap), dark border overrides untouched. The 24 px pill/close overlap is gone; header/footer remain edge-to-edge.
2. **S1 / 30 — whole fragment highlighted.** `Web.Frontend/src/pages/InventoryHealthPage.jsx:596-598`: `<strong className="ih-promotion-count">{count} {count === 1 ? 'producto' : 'productos'}</strong>`; `tabular-nums`/semibold CSS unchanged, exact sentence unchanged.
3. **Test regexes updated to the new markup.** `Web.Frontend/src/pages/InventoryHealthPage.promotionModal.test.js:53,64` match `<strong class="ih-promotion-count">1 producto</strong>` / `2 productos`; the other 4 tests are untouched.

Gate (exact commands, foreground/sequential):

1. `npm --prefix Web.Frontend run test:focused -- src/pages/InventoryHealthPage.promotionModal.test.js` -> `6 tests | pass 6 | fail 0`.
2. `npm --prefix Web.Frontend test` -> `1204 | pass: 1204 | fail: 0 | skipped: 0 | cancelled: 0 | todo: 0`; 3/3 batches, `Estado final: OK`.
3. `npm --prefix Web.Frontend run lint` -> `Found 0 warnings and 0 errors.` (371 files).
4. `npm --prefix Web.Frontend run build` -> `vite v8.3.6`, 2251 modules, `✓ built in 1.30s`; assets regenerated under `Backend.API/wwwroot/assets/` (`index-vVWjIReB.css`, `InventoryHealthPage-bV4-8xfG.js`, `InventoryHealthPage-D70wP4ma.css`).
5. `$bytes = [System.IO.File]::ReadAllBytes("Backend.API/wwwroot/index.html"); ($bytes | Where-Object { $_ -eq 13 }).Count` -> `0`.
6. Capture (`CAPTURE_WEB_MODALS=1`, `MODAL_GALLERY_THEMES=light,dark`, 8-slug filter) -> `1 passed (22.7s)`; 16/16 OK, PNGs in `artifacts/web-modales/{light,dark}/`.

FOCUS lines (identical in light and dark; none on a close button):

- `order-detail` -> `DIV.modal-container.card.odm-modal[role=dialog]`
- `edit-sale` -> `INPUT.search-input.pos-search-input`
- `register-return` -> `SELECT#_r_0_-reason.rr-input`
- `return-ticket` -> `BUTTON.regmod-btn.regmod-btn--primary` (Descargar PDF)
- `credit-payment` -> `INPUT#_r_0_-amount.cxc-pay-amount-input`
- `credit-statement` -> `DIV.modal-container.card.csm-modal[role=dialog]`
- `product-picker` -> `INPUT.form-input`
- `inventory-promotion` -> `INPUT#ih-promotion-percentage.ih-percentage-input`

Visual confirmation (both themes, PNG inspection):

- 13: pill `#101` ends well left of the `×` with a clear gap (no touch/overlap), header/footer borders span edge-to-edge; title/pill/totals unchanged, no emoji.
- 15: title on its own line and pill `DEV-000005` below it, `×` isolated at top-right with a wide gap, header/footer edge-to-edge; thermal block and `Descargar PDF` untouched.
- 30: the whole `2 productos` fragment renders bold (both words), value `10` in the `%` field, exact title/copy, violet primary.

T4 is `completed`. Residual risks carried forward: the 16 literal DOM text still has no literal space before `·` (visual gap from `gap: 4px`); the gallery `orderDetail` fixture keeps its three-line reconciliation; no commits; no new npm dependencies.

### L7 — Post-closure literal gaps (2026-12-10)

Scope: close the two remaining literal deviations against the mantenedor's original request (`S5` / modal 13, `S8` / modal 16) after L6. No commits; no new npm dependencies; no other modals touched.

1. **S8 / 16 — literal space in the customer chip (closed).**
   - `Web.Frontend/src/components/credit/CreditPaymentModal.jsx:482-487`: the chip content is wrapped in a single inner `<span>`; the document becomes a plain text node `` ` · ${customerDocument}` `` after `<strong>`, so the DOM text is `María Rodríguez · V-12.345.678` (real space before the middle dot). The outer `gap: 4px` and the `strong` styling are unchanged.
   - `Web.Frontend/src/components/credit/creditComponents.mount.test.js`: test 3 now passes `customerDocument="V-12345678"` and asserts `visibleText(html)` matches `/Ana Pérez · V-12345678/`; the existing assertions are kept. `visibleText` now also strips tags (it only stripped SSR comments), so the assertion evaluates the visible text and not the tag boundary.
   - RED observed: pre-fix DOM was `<strong>Ana Pérez</strong><span>· V-12345678</span>`; the literal regex failed. GREEN: `creditComponents.mount.test.js` 5/5.

2. **S5 / 13 — "Nuevo total" always visible (closed).**
   - `Web.Frontend/src/components/pos/EditSaleModal.jsx:420-426`: removed only the `{newTotalChanged && (...)}` wrapper around the summary row; `newTotalChanged`, the `is-changed` class and `computeEditSaleSummary` are untouched. The row keeps `formatSecondary(newTotalBsS)` and, in Dual, `formatPrimary(newTotalEffectiveUsd)`.
   - SSR conflict resolved with the approved option A: the pure module-level `buildEditableItems(sale, accountRate)` holds the exact normalization previously inlined in the `useEffect` (`unitPrice ?? unitPriceUSD`, `quantity || 1`, `resolveUnitPriceBsS`, `isFractional`, `displayProductName`, `unitOfMeasure`, rounded subtotals; `[]` without `sale?.items`). `items` now starts as `useState(() => buildEditableItems(sale, accountRate))` and the effect reuses the helper on `sale`/`exchangeRate`/`accountRate` changes, keeping `setError(null)`.
   - `Web.Frontend/src/components/pos/EditSaleModal.accountRate.test.js`: test 8 extended (`Nuevo total:`, `Bs.S 3.000,00`, `is-changed`); new test 10 renders `{ ...sale, totalBsS: 3000, effectiveTotalUSD: 60 }` and asserts the row is present with `Bs.S 3.000,00` and no `is-changed`.
   - RED observed: with the wrapper-only change, React SSR does not run `useEffect`, so `items` stayed `[]` and the row rendered `Bs.S 0,00` with `is-changed` for both fixtures; test 8 failed `/Bs\.S 3\.000,00/` and test 10 failed `doesNotMatch(/is-changed/)`. GREEN after the helper/lazy init: both tests pass; the row shows `Bs.S 3.000,00` (`($ 60,00)` in Dual) and carries no `is-changed` when the sale total matches.

Focused gate (exact, foreground):

- `npm --prefix Web.Frontend run test:focused -- src/components/credit/creditComponents.mount.test.js` -> `5 tests | pass 5 | fail 0` (Gap 1).
- `npm --prefix Web.Frontend run test:focused -- src/components/credit/creditComponents.mount.test.js src/components/pos/EditSaleModal.accountRate.test.js` -> `15 tests | pass 15 | fail 0` (final GREEN).
- `npm --prefix Web.Frontend run lint` -> `Found 0 warnings and 0 errors.` (371 files).

Files touched in L7: `CreditPaymentModal.jsx`, `creditComponents.mount.test.js`, `EditSaleModal.jsx`, `EditSaleModal.accountRate.test.js`, this logbook. No commits; no new npm dependencies.

### L8 — Final gate after literal fixes (2026-12-10)

Scope: full web gate over the current tree (L6 closure plus L7 literal fixes). No source or test edits, no commits, no new dependencies. Commands run sequentially in foreground.

- `npm --prefix Web.Frontend test` -> 3/3 batches; 1205 tests, pass 1205, fail 0, skipped 0, cancelled 0, todo 0; `Estado final: OK (0 lotes fallidos)`.
- `npm --prefix Web.Frontend run lint` -> `Found 0 warnings and 0 errors.` (371 files, 76 rules, 12 threads, 57ms).
- `npm --prefix Web.Frontend run build` -> vite v8.3.6, `2251 modules transformed`, `built in 1.47s`; `Backend.API/wwwroot` regenerated as expected.
- CR bytes in `Backend.API/wwwroot/index.html` -> `CR_COUNT=0`; `SIZE_BYTES=1652` (28 lines).
- `git diff --check` -> exit 0, no output. `git status --short` remains as expected: `wwwroot` regeneration plus the L6/L7 source and logbook changes; nothing cleaned, staged or committed.
- Visual capture (from `Web.Frontend`, temp output, `artifacts/web-modales/` untouched): `CAPTURE_WEB_MODALS=1`, `MODAL_GALLERY_THEMES=light,dark`, `MODAL_GALLERY_FILTER=edit-sale,credit-payment`, `MODAL_GALLERY_OUTPUT=C:\Users\Lenovo IdeaPad 3\AppData\Local\Temp\opencode\web-modales-literal-fix`; `npx playwright test e2e/modal-gallery.capture.spec.js` -> `1 passed (11.7s)`.
  - `FOCUS light edit-sale` -> `INPUT.search-input.pos-search-input` (buscador).
  - `FOCUS light credit-payment` -> `INPUT#_r_0_-amount.cxc-pay-amount-input` (monto).
  - `FOCUS dark edit-sale` -> `INPUT.search-input.pos-search-input`.
  - `FOCUS dark credit-payment` -> `INPUT#_r_0_-amount.cxc-pay-amount-input`.
  - Every FOCUS line reports `tag=INPUT`; the `×` button never receives initial focus.
  - Visual check (four PNGs): the credit-payment chip reads `María Rodríguez · V-12.345.678` in both themes (literal space before the dot); `edit-sale` shows `Nuevo total: Bs.S 215,00 ($ 4,30)` in both themes and no `is-changed` highlight because the sale total is unchanged.
  - Scratch PNGs: `light/13-edit-sale.png` (52884 B), `light/16-credit-payment.png` (107012 B), `dark/13-edit-sale.png` (53780 B), `dark/16-credit-payment.png` (107587 B).

HEAD: `f8550e0`; no commit was created. Files touched by this gate: only this logbook entry (append); the authorized capture regenerated the gitignored `Web.Frontend/test-results/` and `Web.Frontend/playwright-report/` scratch dirs. `artifacts/web-modales/` was not touched. Risk: none.