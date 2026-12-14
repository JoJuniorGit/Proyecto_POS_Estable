# Web modals 24/25/27 CTA blocking + 19–30 polish

Branch: V0.15 · Delivery: local worktree changes only, no automatic commit · Runner: `node:test` + `oxlint` + `vite build`

## Specs

### S1 — `24-cash-in` CTA blocked until valid

`Confirmar ingreso` MUST stay `disabled` with the neutral token while the amount is `<= 0` (or not a valid integer when the local currency requires integers), `Concepto / Descripción` is empty after `.trim()`, or the modal is submitting. It MUST enable the solid green token only when both required fields are valid.

Neutral token (already provided by `.cf-btn:disabled`):
- Light: `bg-[#E2E8F0] border-[#CBD5E1] text-[#94A3B8] cursor-not-allowed`
- Dark: `bg-[#283144] border-[#334155] text-[#64748B] cursor-not-allowed`

Active token: `cf-btn--income` `#059669` hover `#047857`.

Exact strings preserved: `Ingreso de efectivo a caja`, `Confirmar ingreso`, `Concepto / Descripción *`, `0 / 40`.

### S2 — `25-cash-out` CTA blocked until valid

`Confirmar retiro` MUST stay `disabled` with the neutral token while the amount is `<= 0` (or not a valid integer when required), `Concepto / Descripción` is empty after `.trim()`, or the modal is submitting. It MUST enable the solid red `#DC2626` (hover `#B91C1C`) only when both required fields are valid.

Exact strings preserved: `Retiro de efectivo de caja`, `Confirmar retiro`, `Concepto / Descripción *`, `0 / 40`.

### S3 — `27-petty-cash-expense` CTA blocked until complete

`Confirmar gasto` MUST stay `disabled` with the neutral token while any required `*` field is missing/invalid — `Monto <= 0`, no `Categoría operativa`, empty `Concepto del gasto`, empty `Beneficiario o proveedor`, empty `Referencia del comprobante` — or while submitting. It MUST enable the primary `#7C3AED` (hover `#6D28D9`) only when the form is complete and valid.

The neutral disabled token must resolve to the same values as S1 (light `#E2E8F0/#CBD5E1/#94A3B8`, dark `#283144/#334155/#64748B`).

### S4 — Composite input seam removal (`19`, `20`, `22`, `23`, `24`, `25`, `27`, `30`)

The inner `<input>` of every composite amount field MUST NOT paint its own border, outline, ring, shadow, or radius on focus. The outer container owns the border and violet focus ring exactly like `04-manual-price` (`.mp-currency-wrap` / `.mp-currency-prefix` / `.mp-currency-input`): outer `overflow-hidden`, `focus-within:border-violet-500 focus-within:ring-2 focus-within:ring-violet-500/30` equivalent; inner `border-0 outline-none ring-0 shadow-none bg-transparent` and `rounded-l-none` when a prefix exists or `rounded-r-none` when a suffix exists.

Minimum required CSS contract:
- `.regmod-currency-input` gets `border-radius: 0; box-shadow: none;` (covers 19, 20, 23, 26).
- `.cf-amount-input` gets `border-radius: 0; box-shadow: none;` (covers 24, 25).
- `.pcm-currency-field` composite shell for 27 (see S5) keeps the inner ATM input borderless/radiusless/transparent on base and `:focus`.
- `.ih-percentage-input` (30) gets `border-radius: 0; box-shadow: none;` and no focus ring of its own.

No API, validation, `data-testid`, `Single`/`Dual`, or business contract may change.

### S5 — Static prefix block with subtle vertical divider (`22`, `27`)

`22-cash-drawer-open` (`Bs.S` and `$`) and `27-petty-cash-expense` (`Bs.S` / `$`) MUST use the same composite pattern as 23–26: a static prefix block separated from the numeric input by a subtle vertical divider, `placeholder="0,00"`, `tabular-nums`, and a clean focus with no seam.

Contract:
- 22 wrapper: `className="cf-currency-field cf-currency-field--split"`; CSS promotes `.atm-prefix` to a static block (`position: static`, `border-right`, `background`, `padding`) and keeps `.atm-amount-input` borderless/radiusless with `padding-left: 12px !important`.
- 27 wrapper: `className="pcm-currency-field"` around `AtmAmountInput`; CSS makes `.atm-input-wrapper` the bordered shell and `.atm-prefix` the static divider block; inner input borderless/radiusless/transparent on base and focus.

Dark tokens: border `#334155`, prefix background `#0F172A`, prefix text `#CBD5E1`.

### S6 — `20-advance-refund` header pill on the title row

The `María Rodríguez` customer pill MUST sit in the same horizontal title group as `Devolución en efectivo de anticipo` via a `display:flex; flex-wrap:wrap; align-items:center; gap:2`-style row (`gap-2` = 8px), eliminating the empty vertical gap below the icon badge. Parity with `21-advance-ticket` and `28-petty-cash-cancel`.

Contract: title becomes a wrapper `span.adv-title-row` containing the title text and the existing `modal-header-pill adv-client-chip`; `headerExtra` on this modal is removed. CSS lives in `credit-advances.css`.

### S7 — `26-cash-advance` copy and initial focus

- Replace ASCII `->` with `→` (`\u2192`) in `Existencia actual: Bs.S 7.500,00 → Existencia tras el avance: Bs.S 7.500,00`.
- Unify the amount help text to exactly `Solo números enteros sin decimales (ej. 10, 50, 100).`
- Initial focus MUST land on the `2. Monto entregado al cliente *` input, not on the physical-method `<select>`. Use `data-autofocus` on `#cash-advance-amount`.

### S8 — Character counters spacing (`27`, `28`)

Counters MUST render `0 / 500`, `0 / 150`, `0 / 100` (27) and `0 / 500` (28), with spaces around `/`, matching `0 / 40` in 24/25 and `0 / 300` in 11.

### S9 — Focused tests and mandatory gates

Add/update `node:test` tests in `Web.Frontend` proving:
1. `24-cash-in`, `25-cash-out`, and `27-petty-cash-expense` keep their CTA `disabled` with an empty form.
2. The shared guards enable the CTA only with valid required fields (zero/negative amount, whitespace-only text, missing category, and decimal amount under integer-cash rules all reject).
3. Existing strings/counters/payload/idempotency assertions remain green.

Mandatory gates, 100% clean:
- `npm --prefix Web.Frontend test`
- `npm --prefix Web.Frontend run lint` (0 warnings / 0 errors)
- `npm --prefix Web.Frontend run build`, then confirm `0` bytes `\r` in `Backend.API/wwwroot/index.html`.

Global constraints: zero new npm libraries, `tabular-nums` on numeric displays, no redesign of the approved modal structure, preserve `Single`/`Dual`, all `data-testid`, and full Dark/Light support with WCAG AA/AAA >= 4.5:1. No automatic commit.

## Tasks

- T1 (S1, S2) — `24`/`25` CTA guards + shared cash guard. Route: delegated (P1). Status: completed. Evidence: `registerFormLogic.js` + both modals wired; focused 10/10.
- T2 (S3, S8-27, S5-27 class) — `27` CTA guard, counters, `pcm-currency-field` wrapper. Route: delegated (P1). Status: completed. Evidence: guard + `data-testid="petty-cash-expense-submit"` + spaced counters + wrapper; focused 10/10.
- T3 (S4, S5-22, S6 CSS) — shared composite CSS, 22 split prefix, 30 input cleanup, 20 title-row CSS. Route: delegated (P2). Status: completed. Evidence: 6 files, focused 10/10, dark/light capture pass.
- T4 (S6, S7, S8-28) — 20 title row JSX, 26 arrow/help/focus, 28 counter. Route: delegated (P3). Status: completed. Evidence: focused 5/5; `FOCUS ... id=cash-advance-amount` in both themes.
- T5 (S9) — new guard tests + existing test updates + full gates. Route: delegated (P4). Status: completed with external caveat. Evidence: 15/15 new guard tests; full 1219/1220; lint 0/0; build OK; CR=0. Sole failure is a concurrent external `CreditReturnModal` title drift (mtime 2:19:15, outside this task).
- T6 (S9 visual) — dark/light modal gallery capture + CTA/focus readback. Route: delegated (P5 verifier). Status: completed. Evidence: 20/20 PNGs, all 10 slugs pass both themes; disabled CTA tokens and cash-advance focus confirmed from computed logs.

## Log

### L1 — User request (verbatim)

### REGLA INQUEBRANTABLE DE ORQUESTACIÓN (ORQUESTADOR PURO)
Actúas **exclusivamente como Orquestador y Coordinador**.
- **PROHIBIDO ejecutar tareas directamente:** NO edites archivos, NO corras builds ni tests por tu cuenta.
- **Delegación obligatoria:** Despacha subagentes de código en esfuerzo **`medium`** (usa `Hydrogen` si está disponible; en su defecto el subagente de implementación configurado).
- **Reglas estrictas:**
  * Conserva intactos todos los contratos de API, validaciones de negocio, modo `Single`/`Dual`, `data-testid` y soporte completo **Modo Oscuro y Modo Claro** (WCAG AA/AAA >= 4.5:1).
  * **NO rediseñes** la estructura aprobada de los modales; aplica estrictamente los bloqueos de CTA y micro-ajustes especificados.
  * Token obligatorio para CTA deshabilitado: oscuro `bg-[#283144] border-[#334155] text-[#64748B] cursor-not-allowed` / claro `bg-slate-200 border-slate-300 text-slate-400 cursor-not-allowed` (**nunca color activo con campos `*` vacíos**).
  * Cero librerías npm nuevas, `tabular-nums` en cifras y sin commit automático.
  * Compuerta obligatoria: `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint` (`0 warnings / 0 errors`) y `npm --prefix Web.Frontend run build` (confirmando `0` bytes `\r` en `Backend.API/wwwroot/index.html`).

### OBJETIVO — BLOQUEO DE CTAs VACÍOS (`24`, `25`, `27`) + PULIDO UNIFORME DEL BLOQUE `19`–`30` (`Web.Frontend`)

#### Frente 1 — Bloqueo Obligatorio de CTAs Vacíos en `24`, `25` y `27` (Subagente 1, paralelo con Frentes 2 y 3)

1. **`24-cash-in` (`Ingreso de efectivo a caja`):**
   - Mantén **`Confirmar ingreso`** deshabilitado (`disabled`) con el token neutro mientras el monto sea `<= 0` (o no entero válido) **o** `Concepto / Descripción` esté vacío (`.trim().length === 0`) **o** esté enviando.
   - Habilita el verde sólido únicamente cuando ambos campos obligatorios `*` sean válidos.

2. **`25-cash-out` (`Retiro de efectivo de caja`):**
   - Mantén **`Confirmar retiro`** deshabilitado (`disabled`) con el token neutro mientras el monto sea `<= 0` (o no entero válido) **o** `Concepto / Descripción` esté vacío (`.trim().length === 0`) **o** esté enviando.
   - Habilita el rojo `#DC2626` (hover `#B91C1C`) únicamente cuando ambos campos obligatorios `*` sean válidos.

3. **`27-petty-cash-expense` (`Registrar gasto de caja chica`):**
   - Mantén **`Confirmar gasto`** deshabilitado (`disabled`) con el token neutro mientras falte cualquiera de los campos obligatorios `*` (`Monto <= 0`, `Categoría operativa` sin seleccionar, `Concepto del gasto` vacío, `Beneficiario o proveedor` vacío o `Referencia del comprobante` vacía) **o** esté enviando.
   - Habilita el CTA primario `#7C3AED` (hover `#6D28D9`) únicamente cuando el formulario esté completo y válido.

#### Frente 2 — Unificación de Inputs Compuestos (Cero Doble Borde / Costura al Enfocar) (`19`, `20`, `22`, `23`, `24`, `25`, `27`, `30`) (Subagente 2, paralelo con Frentes 1 y 3)

4. **Eliminar borde/esquina interna en inputs compuestos al recibir foco (`19-register-advance`, `20-advance-refund`, `23-cash-drawer-close`, `24-cash-in`, `25-cash-out`, `30-inventory-promotion`):**
   - Inspecciona el estilo de los inputs compuestos (`Bs.S | 0,00`, `$ | 0,00`, `Bs.S | 0`, `10 | %`) donde el `<input>` interno pinta su propio borde o `border-radius` frente al prefijo/sufijo, generando una costura curva visible al enfocar.
   - Deja el `<input>` interno totalmente limpio (`border-0 outline-none ring-0 shadow-none focus:ring-0 focus:outline-none bg-transparent` y `rounded-l-none` si lleva prefijo o `rounded-r-none` si lleva sufijo), delegando el borde exterior y el anillo violeta únicamente al contenedor padre (`overflow-hidden focus-within:border-violet-500 focus-within:ring-2 focus-within:ring-violet-500/30`), exactamente igual al estándar de `04-manual-price`.

5. **Unificar bloque de prefijo con divisor vertical (`22-cash-drawer-open`, `27-petty-cash-expense`):**
   - Alinea los campos de monto de `22-cash-drawer-open` (`Bs.S` y `$`) y `27-petty-cash-expense` (`Bs.S` / `$`) al mismo patrón compuesto con bloque de prefijo separado por divisor vertical sutil usado en `23`–`26`, conservando sus placeholders `0,00`, `tabular-nums` y foco limpio sin costura.

#### Frente 3 — Micro-Detalles de Cabecera, Contadores, Copy y Foco (`20`, `26`, `27`, `28`) (Subagente 3, paralelo con Frentes 1 y 2)

6. **`20-advance-refund` (`Devolución en efectivo de anticipo`):**
   - Sube la pill del cliente (**`María Rodríguez`**) a la misma fila horizontal del título **`Devolución en efectivo de anticipo`** (`flex flex-wrap items-center gap-2`), eliminando el salto vertical vacío debajo del badge (paridad con `21-advance-ticket` y `28-petty-cash-cancel`).

7. **`26-cash-advance` (`Adelanto de efectivo`):**
   - Reemplaza la flecha ASCII `->` por la flecha tipográfica **`→`** (`Existencia actual: Bs.S 7.500,00 → Existencia tras el avance: Bs.S 7.500,00`).
   - Unifica la ayuda bajo el monto a **`Solo números enteros sin decimales (ej. 10, 50, 100).`** (corrige `Solo Enteros`).
   - Dirige el foco inicial al abrir el modal al input **`2. Monto entregado al cliente *`** (en lugar del `<select>` del método físico).

8. **`27-petty-cash-expense` y `28-petty-cash-cancel`:**
   - Unifica el formato espaciado de los contadores de caracteres: **`0 / 500`**, **`0 / 150`** y **`0 / 100`** (con espacio alrededor de `/`, paridad exacta con `0 / 40` en `24`/`25` y `0 / 300` en `11`).

#### Frente 4 — Pruebas Focalizadas y Compuerta Final (Subagente 4, tras Frentes 1–3)
1. Añade/actualiza tests unitarios (`node:test`) en `Web.Frontend` confirmando que `24-cash-in`, `25-cash-out` y `27-petty-cash-expense` mantienen su CTA `disabled` con formulario vacío y lo habilitan al completar los campos obligatorios válidos.
2. Ejecuta y exige salida 100% limpia:
   - `npm --prefix Web.Frontend test`
   - `npm --prefix Web.Frontend run lint` (`0 warnings / 0 errors`)
   - `npm --prefix Web.Frontend run build` (comprobar `0` bytes `\r` en `Backend.API/wwwroot/index.html`).
3. Reporta archivos tocados, pruebas ejecutadas y confirmación visual en **Modo Oscuro y Modo Claro**.

### L2 — Orchestration decision

The three fronts share files (`CashInModal.jsx`, `CashOutModal.jsx`, `PettyCashExpenseModal.jsx`, `AdvanceCashRefundModal.jsx`, `credit-advances.css`). To run writers in parallel without edit collisions, the work is partitioned by file ownership while preserving every requested outcome: P1 owns the cash/petty-cash JSX and guards; P2 owns all shared CSS plus the 22 JSX class; P3 owns 20/26/28 JSX. Exact cross-owner contracts are fixed above (`pcm-currency-field`, `cf-currency-field--split`, `adv-title-row`).

### L3 — Baseline

Working tree already dirty from prior work; these changes are additive and no commit will be created. Existing relevant tests: `CashInModal.test.js`, `CashOutModal.test.js`, `PettyCashExpenseModal.test.js`, `CashAdvanceModal.test.js`, `AdvanceCashRefundModal.enterprise.test.js`, `InventoryHealthPage.promotionModal.test.js`, `CashDrawerOpenModal.test.js`.

### L4 — Verification evidence (2026-12-11)

- P1: added `isCashTransactionDraftValid` / `isPettyCashExpenseDraftComplete`; wired `disabled={loading || !canSubmit}` on 24/25/27; 27 wrapper `pcm-currency-field`; counters `0 / 500`, `0 / 150`, `0 / 100`; focused 10/10.
- P2: inner seam resets on `.regmod-currency-input` / `.cf-amount-input` / `.pcm-currency-field` / `.ih-percentage-input`; 22 static prefix `cf-currency-field--split`; `.adv-title-row`; focused 10/10.
- P3: 20 title+pill row; 26 `→`, exact help, `data-autofocus` on amount; 28 counter `0 / 500`; focused 5/5.
- P4: new `cashCtaGuards.test.js` 15/15; existing tests updated; full suite 1219 pass / 1 fail; lint 0 warnings / 0 errors; build success; `CR=0`.
- Sole full-suite failure: `src/components/credit/creditComponents.mount.test.js` expects `/Devolución de Venta a Crédito/` while the concurrent external edit `CreditReturnModal.jsx` (mtime 02:19:15, outside this task's surfaces) renders `Devolución de venta a crédito`. Not caused by this task; not modified here.
- P5: `artifacts/web-modales-cta/` 20/20 PNGs (10 slugs × light/dark); 20 pill row, 22 divider, 24/25/27 neutral disabled CTA, 26 amount focus + arrow/help, 27/28 counters, 30 suffix all pass. Computed CTA logs: light `bg=rgb(226, 232, 240) fg=rgb(148, 163, 184) disabled=true`; dark `bg=rgb(40, 49, 68) fg=rgb(100, 116, 139) disabled=true`.
- No commit created. No new npm library. No source changes outside the declared surfaces.
