# Web modals 17 credit-return closure + 01–16 micro-details

Branch: V0.15 · Delivery: local worktree changes only, no automatic commit · Runner: `node:test` + `oxlint` + `vite build`

## Specs

### S1 — `17-credit-return` header

Fixed left-aligned header (`px-5 py-3.5 border-b` equivalent), 34×34 violet badge with returns SVG, title exactly `Devolución de venta a crédito`, context chips (`Factura V1`, `María Rodríguez`, highlighted `Saldo vigente: $ 60,00` in readable amber), `Devolver todo` button when applicable, and a ghost `×` close button `32×32px` with initial focus on the first quantity input, never on `×`.

### S2 — `17-credit-return` lines table

No hard white divider between rows: use subtle `border-slate-700/60` dark / `border-slate-200` light. Add `−` / `+` steppers and a compact `Máx` button clamped to `[0, vendido]`. Strict type validation at parity with `14-register-return`: integers only when `!isFractional` (block `.` and `,`), valid decimals when `isFractional === true`.

### S3 — `17-credit-return` summary and reason

`Valor estimado a devolver` card with `tabular-nums` amount and a sober note. Move the `0 / 500` counter (spaces around `/`) to the right of `Motivo de la devolución`, with an `Opcional` pill and `<textarea rows={2}>`.

### S4 — `17-credit-return` footer and CTA

Anchored footer (`border-t`). Left: semantic status (`Indique al menos 1 unidad para devolver.` at 0; unit/amount summary when `> 0`). Right: `Cancelar` secondary + `Registrar devolución` disabled in neutral when `totalQuantity <= 0`, `#7C3AED` (hover `#6D28D9`) when `totalQuantity > 0`.

### S5 — `01-checkout` micro-details

Initial focus on the main `Monto (Bs.S)` input in the right column, not on the `Bolsillo USD` `Máx` input. Custody checkbox square: `w-4 h-4 min-w-[16px] min-h-[16px] shrink-0 aspect-square`. Cash hint exactly `Efectivo: solo enteros (ej: 10 o 10,00).`

### S6 — `09-authorization-wait` price format

`Precio USD` uses local decimal comma (`$ 3,50`, not `$ 3.50`); review the visual harness fixture if the value arrives preformatted.

### S7 — `15-return-ticket` header and date

`DEV-000005` pill on the same horizontal title row as `Comprobante de devolución` (`flex flex-wrap items-center gap-2`, parity with `21-advance-ticket` and `12-order-detail`). Ticket date in Spanish (`es-VE`, e.g. `11/12/2026, 01:30 a. m.` or `dd/MM/yyyy HH:mm` with no English `AM/PM`).

### S8 — `16-credit-payment` inner input

Remove the duplicated inner border of the `Monto del abono (Bs.S)` input on focus (`border-0 outline-none ring-0 shadow-none focus:ring-0 focus:outline-none bg-transparent rounded-l-none`), leaving the violet focus ring only on the parent wrapper.

### S9 — Tests and mandatory gates

Verify/add `node:test` coverage for `17` (CTA disabled at 0, integer vs fractional validation, payload submission) and update any assertion affected by `$ 3,50`, `10,00` or the `es-VE` date. Then run, 100% clean:
- `npm --prefix Web.Frontend test`
- `npm --prefix Web.Frontend run lint` (0 warnings / 0 errors)
- `npm --prefix Web.Frontend run build`, then confirm `0` bytes `\r` in `Backend.API/wwwroot/index.html`.

Global constraints: reuse the unified Web.Frontend visual tokens (`#7C3AED` / `#6D28D9`, neutral disabled light `#E2E8F0/#CBD5E1/#94A3B8`, dark `#283144/#334155/#64748B`, `×` ghost `32×32px` with no initial autofocus), do not redesign `01`, `09`, `15`, `16`, preserve API/PDF/Single/Dual/`data-testid` contracts, zero new npm libraries, `tabular-nums` on figures, no automatic commit.

## Tasks

- T1 (S1–S4) — verify `17-credit-return` against the four points; fix only missing gaps. Route: delegated (P1). Status: completed. Evidence: prior implementation already satisfied all four points; no edits; focused 19/19.
- T2 (S5–S8) — verify/fix the four micro-details in `01`, `09`, `15`, `16`. Route: delegated (P2). Status: completed. Evidence: 01/09/15 already satisfied; 16 got `border-radius: 0` + focused CSS tests (58/58). Visual pass then fixed checkbox `padding:0/box-sizing:border-box`, dark active segment `#FFFFFF`, light CxC KPI `#475569` (24/24 focused).
- T3 (S9 tests + gates) — focused tests, full suite, lint, build, CR. Route: delegated (P3). Status: completed. Evidence: 1241/1241 tests, lint 0 warnings/0 errors, build OK, CR=0, 17 focused 19/19.
- T4 (S9 visual) — dark/light gallery capture and visual readback for `01`, `09`, `15`, `16`, `17`. Route: delegated (P4 verifier). Status: completed. Evidence: 10 initial PNGs (5 modals × 2 themes) + 4 recheck PNGs; checkbox 16.0×16.0 both themes, dark Contado 5.70:1, light KPI 7.01:1, 01 focus `pf-amount`, 09 `$ 3,50`, 15 pill/date es-VE, 16 no inner seam, 17 all four points pass.

## Log

### L1 — User request (verbatim)

### REGLA INQUEBRANTABLE DE ORQUESTACIÓN (ORQUESTADOR PURO)
Actúas **exclusivamente como Orquestador y Coordinador**.
- **PROHIBIDO ejecutar tareas directamente:** NO edites archivos, NO corras builds ni tests por tu cuenta.
- **Delegación obligatoria:** Despacha subagentes de código en esfuerzo **`medium`** (usa `Hydrogen` si está disponible; en su defecto el subagente de implementación configurado).
- **Reglas estrictas:**
  * Reutiliza exactamente los tokens visuales unificados de `Web.Frontend` (`#7C3AED` hover `#6D28D9`, deshabilitado neutro `#283144` / `#334155` / `#64748B` en oscuro y `#E2E8F0` / `#CBD5E1` / `#94A3B8` en claro, `×` ghost `32×32px` sin foco inicial automático).
  * En `01`, `09`, `15` y `16` **NO rediseñes el layout aprobado**; aplica exclusivamente los micro-ajustes listados.
  * Conserva intactos los contratos de API, descarga PDF, soporte `Single`/`Dual`, `data-testid` y soporte completo **Modo Oscuro y Modo Claro** (WCAG AA/AAA >= 4.5:1).
  * Cero librerías npm nuevas, `tabular-nums` en todas las cifras y sin commit automático.
  * Compuerta obligatoria: `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint` (`0 warnings / 0 errors`) y `npm --prefix Web.Frontend run build` (confirmando `0` bytes `\r` en `Backend.API/wwwroot/index.html`).

---

### OBJETIVO — CERRAR `17-credit-return` + MICRO-DETALLES DEL BLOQUE `01`–`16` (`Web.Frontend`)

---

#### Frente 1 — Nivelación Enterprise de `17-credit-return` (`Devolución de Venta a Crédito`) (Subagente 1, paralelo con Frente 2)
*(Si ya fue nivelado en una corrida previa, verifica que cumpla los 4 puntos siguientes y corrige solo lo que falte.)*

1. **Cabecera Fija Alineada a la Izquierda (`px-5 py-3.5 border-b`):**
   - Badge `34×34px` violeta con ícono SVG de devolución + título **`Devolución de venta a crédito`** + chips de contexto (**`Factura V1`**, **`María Rodríguez`**, y pill destacada **`Saldo vigente: $ 60,00`** en ámbar legible) + botón **`Devolver todo`** (si aplica) + botón cerrar **`×` ghost** (foco inicial en el primer input de cantidad, nunca en `×`).
2. **Tabla `Líneas a devolver` (sin divisoria blanca dura + enteros vs. fraccionables):**
   - Reemplaza la divisoria blanca brillante entre filas por borde sutil (`border-slate-700/60` oscuro / `border-slate-200` claro).
   - Agrega steppers `− / +` o botón compacto `Máx` acotados a `[0, vendido]`.
   - Validación estricta por tipo de producto (paridad con `14-register-return`): **solo enteros** si `!isFractional` (bloqueando `.` y `,`); decimales válidos si `isFractional === true`.
3. **Resumen Financiero y Motivo Compacto:**
   - Tarjeta de **`Valor estimado a devolver`** con monto `tabular-nums` y nota sobria.
   - Mueve el contador **`0 / 500`** (con espacios) a la derecha de la etiqueta **`Motivo de la devolución`** + pill **`Opcional`**, usando `<textarea rows={2}>`.
4. **Barra de Pie Anclada (`border-t`) y CTA WCAG AA (sin rojo salmón):**
   - Izquierda: estado semántico (*"Indique al menos 1 unidad para devolver."* en `0`; resumen de unidades y monto cuando `> 0`).
   - Derecha: **`Cancelar`** (secundario) + **`Registrar devolución`** **deshabilitado en neutro** cuando `totalQuantity <= 0` y **`#7C3AED`** (hover `#6D28D9`) cuando `totalQuantity > 0`.

---

#### Frente 2 — 4 Micro-Detalles Acumulados en `01`, `09`, `15` y `16` (Subagente 2, paralelo con Frente 1)

5. **`01-checkout` (`Liquidar / Registrar Abono`):**
   - **Foco inicial:** mueve el foco automático al abrir desde el input `Máx` de `Bolsillo USD` hacia el input principal **`Monto (Bs.S)`** en la columna derecha.
   - **Checkbox cuadrado:** fija `w-4 h-4 min-w-[16px] min-h-[16px] shrink-0 aspect-square` en `Mercancía en Custodia (Pendiente por Retirar)` para eliminar el estiramiento horizontal.
   - **Coma decimal:** cambia `Efectivo: solo enteros (ej: 10 o 10.00).` → **`Efectivo: solo enteros (ej: 10 o 10,00).`**

6. **`09-authorization-wait` (`Esperando autorización remota...`):**
   - Unifica el formato de `Precio USD` a coma decimal local (**`$ 3,50`** en lugar de `$ 3.50`), revisando también el fixture del harness visual si el valor viene preformateado.

7. **`15-return-ticket` (`Comprobante de devolución`):**
   - Sube la pill **`DEV-000005`** a la misma fila horizontal del título **`Comprobante de devolución`** (`flex flex-wrap items-center gap-2`, paridad exacta con `AVC-000123` en `21-advance-ticket` y `F-00279` en `12-order-detail`).
   - Formatea la fecha del ticket en español (`es-VE`, ej. `11/12/2026, 01:30 a. m.` o `dd/MM/yyyy HH:mm` sin `AM/PM` inglés).

8. **`16-credit-payment` (`Registrar Abono CxC`):**
   - Elimina el borde interno duplicado del `<input>` dentro de **`Monto del abono (Bs.S)`** al enfocar (`border-0 outline-none ring-0 shadow-none focus:ring-0 focus:outline-none bg-transparent rounded-l-none`), dejando el anillo de foco violeta únicamente en el contenedor padre.

---

#### Frente 3 — Pruebas Focalizadas y Compuerta Final (Subagente 3, tras Frentes 1 y 2)
1. Verifica/agrega tests unitarios (`node:test`) para `17-credit-return` (CTA deshabilitado en `0`, validación entero vs. fraccionable, envío de payload) y actualiza cualquier aserción afectada por `$ 3,50`, `10,00` o fecha `es-VE`.
2. Ejecuta y exige salida 100% limpia:
   - `npm --prefix Web.Frontend test`
   - `npm --prefix Web.Frontend run lint` (`0 warnings / 0 errors`)
   - `npm --prefix Web.Frontend run build` (comprobar `0` bytes `\r` en `Backend.API/wwwroot/index.html`).
3. Reporta archivos tocados, pruebas ejecutadas y confirmación visual en **Modo Oscuro y Modo Claro**.

### L2 — Baseline and prior work

The working tree already contains a prior external implementation of `17`: `CreditReturnModal.jsx`, `CreditReturnModal.css`, `creditReturnLogic.js`, `creditReturnLogic.test.js`, `CreditReturnModal.wiring.test.js`, plus updates to `creditComponents.mount.test.js`. The four micro-details also appear largely applied in `PaymentForm.jsx`, `CheckoutModal.css`, `AuthorizationWaitModal.jsx`, `ReturnTicketModal.jsx/.css`, `CreditPaymentModal`/`credit.css`. T1/T2 must verify and fix only gaps, never redesign.

### L3 — Route and ownership

P1 owns only `credit/CreditReturn*`, `credit/creditReturnLogic*` and `creditComponents.mount.test.js`. P2 owns only `checkout/*`, `authorization/*`, `returns/*`, `CreditPaymentModal*` and `credit/credit.css`. Disjoint surfaces; no shared files.

### L4 — Verification evidence (2026-12-11)

- 17: S1–S4 already satisfied; no edits. Header 34×34 violet badge, exact sentence-case title, chips, amber balance, `Devolver todo`, 32×32 ghost close, first-qty focus; subtle row dividers, `−/+/Máx` clamped, integer `.`/`,` blocked, fractional decimals; summary `tabular-nums`, `0 / 500` + `Opcional`, rows=2; footer `border-t`, neutral disabled CTA, violet active. Focused 19/19.
- 01: `#pf-amount` is the only checkout `data-autofocus`; custody checkbox fixed to a computed 16.0×16.0 square with `padding:0`/`box-sizing:border-box`; cash hint already `Efectivo: solo enteros (ej: 10 o 10,00).`
- 09: `Precio USD` uses `formatNumberEs(..., 'Venezuelan')`; visual `$ 3,50` in both themes.
- 15: `DEV-000005` pill inside `.rt-title-row` (flex/wrap/center/gap 8px); date `es-VE` (`11/12/2026, 02:57 a. m.`), no English AM/PM.
- 16: inner `.cxc-pay-amount-input` now `border:0; border-radius:0; outline:none; box-shadow:none; background:transparent`; focus ring only on `.cxc-pay-amount-wrap:focus-within`; visual no seam.
- WCAG fixes found by the visual pass: dark active `Contado` now `#FFFFFF` on `#7C3AED` = 5.70:1 (was 3.84:1); light `.cxc-pay-kpi-secondary` now `#475569` ≈7.01:1 (was 4.38:1); dark KPI unchanged 6.42:1.
- Full gate: 1241/1241 tests, lint 0 warnings / 0 errors, build success, `CR=0`; 17 focused 19/19; 01/16 fixes focused 24/24; 01/09/15/16 focused 58/58.
- Visual artifacts: `artifacts/web-modales-17/` (10 PNGs) and `artifacts/web-modales-17-fix/` (4 recheck PNGs). No new npm libraries, no commit.
