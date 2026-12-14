# Lote 14B — Clientes Web y WPF

Branch: `V0.15`. Delivery strategy: `ask-on-risk` (no auto-commit, no push; the user forbids automatic commits). Runners: `dotnet build CommandCenter.slnx -c Release -m:1`, affected `dotnet test`, `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint`.

## Specs

### S1 — Money parser: thousands separator
`parseAmount` and money inputs must treat the Venezuelan/active format correctly and document an unambiguous rule: the pattern `^\d{1,3}(\.\d{3})+(,\d+)?$` is ALWAYS thousands.

Required examples:
- `"1.500"` -> `1500` (`150000` cents)
- `"1.234"` -> `1234`
- `"12.345,67"` -> `12345.67`
- `"1,50"` -> `1.50` (valid decimal, unchanged)
- `"1.5"` -> `1.5` (valid decimal when the context uses dot decimal, unchanged)

Applies to `src/utils/formatters.js` (`parseAmount`, `amountToCents`), `src/components/credit/creditLogic.js`, `src/components/credit/CreditPaymentModal.jsx`, `src/components/checkout/PaymentForm.jsx`. Do not break negative handling, currency prefixes, or the ATM cent-scale behavior. `PaymentForm` must stop corrupting mixed formats (e.g. `"12.345,67"` must parse, not become `12.345.67`).

### S2 — Web ZXing scanner callback
At `src/components/pos/BarcodeScannerModal.jsx` the continuous ZXing decode callback must call the getter:
`const text = zxingResult?.getText?.()?.trim(); if (!text) { codeVisibleRef.current = false; return; } handleDecodedCode(text);`
Remove the duplicated cleanup block in `stopActiveStream` (the second `revocationListenerRef` cleanup around the former lines 162-168). Keep the single remaining cleanup.

### S3 — Pending orders partial payments with credit balance
`src/pages/PendingOrdersPage.jsx` must map `paymentList` including `customerCreditCurrency` and `amount`, in parity with `CheckoutModal.jsx`, so partial credit payments keep their currency and primary amount when submitted.

### S4 — Single Bs.S/USD helper + serialized quantity updates
- Consolidate the three duplicated Bs.S<->USD conversion helpers into one source of truth in `src/utils/money.js`. `bsToUsd` must preserve the real 4-decimal precision, aligned with backend `PricingCalculator.EffectiveUsdFromBsS` (divide by rate, round to 4 decimals, away from zero), with an exact comment saying so. `CartContext.jsx` and `formatters.js` must delegate to it instead of reimplementing.
- `src/components/pos/QuantityInput.jsx` must keep the typed text local and send `onUpdateQty` on blur/Enter only (or debounce + serialize to a single in-flight request), so per-keystroke calls cannot collide on `xmin` or overwrite out of order.

### S5 — Web client version without 426 lockout
- `Web.Frontend` must inject the real build version from Vite (source of truth `Directory.Build.props` -> `1.0.0`, no hardcoded `'1.0.0'` literal in `src/services/api.js`) and send it in `X-Client-Version`.
- `Backend.API/Middleware/VersionCheckMiddleware.cs` must exempt the embedded Web client (same-origin / platform `Web`) from the `426 ClientVersionObsolete` gate, while an outdated Desktop client still receives `426`.

### S6 — SignalR session lifecycle on user change
- The WPF shell/session manager must subscribe to `ForceDisconnected` on both `ExchangeRateService` and `AuthorizationHubService` and force immediate logout + screen cleanup when an admin revokes the session.
- `ExchangeRateService.OnSessionChanged` must stop (`StopAsync()`) and reconnect `_hubConnection` with the new identity, or disconnect on logout, so a new cashier never inherits the previous user's channel.

### S7 — `async void` handlers hardened
Wrap the registered `async (r, m) => ...` lambdas (or invoked methods) in `PosViewModel`, `PendingOrdersViewModel`, `PendingPickupsViewModel`, `CreditReceivablesViewModel`, `InventoryViewModel` with `try/catch (ObjectDisposedException)`; log unexpected exceptions instead of crashing the UI thread when a ViewModel is disposed.

### S8 — Self role selector in WPF user editor
`UsersManagementViewModel.cs` + `UserEditorModal.xaml`: disable the role selector when the authenticated user edits their own account.

## Tasks

- T1 — S1-S4 Web money/scanner/pending/quantity fixes — delegated (Frente 1) — completed: 8 files; web suite 1017/1017, lint 0/0.
- T2 — S5 Web version + middleware exemption — delegated (Frente 2) — completed: 3 files; Backend.API build 0/0; Vite temp build injected `1.0.0`.
- T3 — S6-S8 Desktop SignalR/session/async void/self role — delegated (Frente 3) — completed: 11 files; Desktop build 0/0; 68 existing focused tests pass (Debug).
- T4 — Verification tests + build/test/lint — delegated (Frente 4) — completed: new web + .NET tests; full solution build 0/0; 55 affected .NET tests; web 1056/1056; lint 0/0 (332 files).

## Log

### L1 — User request (verbatim, 2026-12-07)

### REGLA INQUEBRANTABLE DE ORQUESTACIÓN (ORQUESTADOR PURO)
Actúas **exclusivamente como Orquestador y Coordinador**.
- **PROHIBIDO ejecutar tareas directamente:** delega todo en subagentes **`Hydrogen`** en esfuerzo **`medium`**.
- No reviertas trabajo previo del worktree y no hagas commit automático.

---

### OBJETIVO — LOTE 14B (CLIENTES WEB Y WPF)
Corregir los fallos críticos de dinero, escáner, versionado, concurrencia de UI y ciclo de vida de sesión en `Web.Frontend`, `Backend.API` (solo middleware de versión Web) y `Desktop.Client*`.

#### Frente 1 — `Web.Frontend`: Parser de Dinero, Escáner, Saldo a Favor y Concurrencia UI (Subagente 1, `Hydrogen` `medium`)
1. **Parser de miles `"1.500"` ≠ `1.50` (`src/utils/formatters.js:197-202`, `src/components/credit/creditLogic.js:453-457`, `CreditPaymentModal.jsx:632-642`, `PaymentForm.jsx:67-68`):**
   - Corrige `parseAmount` / entrada de montos para interpretar correctamente el formato venezolano/activo (separador de miles `.` vs. decimal `,`, o reutilizando `AtmAmountInput` donde corresponda): `"1.500"` debe parsear a `1500` (`150000` céntimos), `"1.234"` a `1234` y `"12.345,67"` a `12345.67`, sin romper entradas decimales válidas como `"1,50"` o `"1.5"` cuando la moneda/contexto use punto decimal (define y documenta regla inequívoca: patrón `^\d{1,3}(\.\d{3})+(,\d+)?$` es siempre miles).
2. **Escáner Web modo ZXing (`src/components/pos/BarcodeScannerModal.jsx:557` y `:162-168`):**
   - Corrige `!zxingResult.getText.trim()` → `const text = zxingResult?.getText?.()?.trim(); if (!text) { ... }`.
   - Elimina el bloque de limpieza duplicado en `:162-168`.
3. **Abonos parciales con saldo a favor en Pedidos Pendientes (`src/pages/PendingOrdersPage.jsx`):**
   - Incluye `customerCreditCurrency` y `amount` al mapear `paymentList` (en paridad con `CheckoutModal.jsx`).
4. **Consolidar helpers Bs.S/USD y serializar `QuantityInput` (`src/utils/money.js`, `src/utils/formatters.js`, `src/context/CartContext.jsx`, `src/components/pos/QuantityInput.jsx`):**
   - Unifica los 3 helpers duplicados de conversión Bs.S↔USD en una única fuente de verdad con precisión real de 4 decimales en `bsToUsd` (alineado a `EffectiveUsdFromBsS` del backend) y comentario exacto.
   - En `QuantityInput.jsx`, mantén el texto localmente y envía `onUpdateQty` al perder foco / `Enter` (o con debounce + serialización de 1 sola petición en vuelo) para evitar colisiones `xmin` y sobreescrituras fuera de orden.

#### Frente 2 — Versionado Web (`X-Client-Version`) sin Lockout `426` (Subagente 2, `Hydrogen` `medium`)
5. **Eliminar bloqueo `426` en navegador (`Web.Frontend/src/services/api.js:396`, `Backend.API/Middleware/VersionCheckMiddleware.cs:41-80`, `Web.Frontend/vite.config.js`):**
   - Inyecta la versión real de compilación en el bundle Web desde Vite (en vez de hardcodear `'1.0.0'`) **y** en `VersionCheckMiddleware.cs` exime de la puerta `426 ClientVersionObsolete` a las peticiones provenientes del cliente Web embebido (same-origin / plataforma `Web`) que ya se despliega junto al servidor.

#### Frente 3 — `Desktop.Client` / `Desktop.Client.Core`: Sesión SignalR, Crashes `async void` y Último Admin (Subagente 3, `Hydrogen` `medium`)
6. **`ForceDisconnected` y cierre de SignalR al cambiar de usuario (`ExchangeRateService.cs`, `AuthorizationHubService.cs`, shell/sesión WPF):**
   - Suscribe el shell/gestor de sesión WPF al evento `ForceDisconnected` de ambos servicios para forzar logout inmediato y limpieza de pantalla cuando un admin revoque la sesión.
   - En `ExchangeRateService.OnSessionChanged`, detén (`StopAsync()`) y reconecta `_hubConnection` con la nueva identidad (o desconecta al cerrar sesión) para que un cajero nuevo nunca herede el canal del anterior.
7. **Blindaje de handlers `async void` en `WeakReferenceMessenger` (`PosViewModel.cs`, `PendingOrdersViewModel.cs`, `PendingPickupsViewModel.cs`, `CreditReceivablesViewModel.cs`, `InventoryViewModel.cs`):**
   - Envuelve los lambdas `async (r, m) => ...` (o los métodos invocados) en `try/catch (ObjectDisposedException)` y registra excepciones inesperadas sin tumbar el hilo de UI al destruir un ViewModel.
8. **Selector de rol propio en editor WPF (`UsersManagementViewModel.cs:305-345`, `UserEditorModal.xaml:184-190`):**
   - Deshabilita el selector de rol cuando el usuario autenticado se edita a sí mismo.

#### Frente 4 — Pruebas y Verificación (Subagente 4, `Hydrogen` `medium`, tras cerrar Frentes 1–3)
- Agrega pruebas en `Web.Frontend` (`node:test`):
  1. `parseAmount` / `amountToCents` / `CreditPaymentModal` con `"1.500"`, `"1.234"`, `"12.345,67"`, `"1,50"`.
  2. Callback ZXing en `BarcodeScannerModal.jsx`, abono con saldo a favor en `PendingOrdersPage`, `usePosHotkeys.js`, `QuantityInput` sin ráfagas por tecla y `bsToUsd` a 4 decimales.
- Agrega pruebas en `CommandCenter.Tests`: `VersionCheckMiddleware` (Web exento, Desktop antiguo `426`), `ForceDisconnected` + reconexión en `ExchangeRateService`, `ObjectDisposedException` controlado en ViewModels y bloqueo de rol propio en `UsersManagementViewModel`.
- Ejecuta `dotnet build CommandCenter.slnx -c Release -m:1`, pruebas `.NET` afectadas, `npm --prefix Web.Frontend test` y `npm --prefix Web.Frontend run lint` (`0 warnings / 0 errors`).

### L2 — Orchestrator note (2026-12-07)

No `Hydrogen` agent exists in this runtime's agent registry; the project subagents are `gentle-ai-worker` / `gentle-ai-explore` / `gentle-ai-verify`. Delegation proceeds through those subagents at the configured effort. No automatic commits (user instruction) and no revert of prior worktree work.

### L3 — Verification evidence (2026-12-07)

Frentes 1-4 completed through `gentle-ai-worker` subagents. No commit was made (`HEAD` remains `4802f69`); prior worktree changes preserved.

- S1: `parseAmount`/`amountToCents`/`PaymentForm`/`CreditPaymentModal` tests prove `"1.500"` -> 1500 (150000 cents), `"1.234"` -> 1234, `"12.345,67"` -> 12345.67, `"1,50"`/`"1.5"` unchanged.
- S2: `extractDecodedText` tests; both ZXing callbacks use the getter; duplicate cleanup removed.
- S3: `buildPendingAbonoPayments` keeps `customerCreditCurrency` and `amount`.
- S4: `bsToUsd(100, 3) === 33.3333` with backend midpoint parity; `QuantityInput` commits only on blur/Enter, no per-keystroke `onUpdateQty`.
- S5: `Lote14BVersionCheckMiddlewareTests`: Web (header or same-origin) exempt; old Desktop still `426 ClientVersionObsolete`; current Desktop passes. `profitabilityApi.js` hardcoded version consolidated.
- S6: `Lote14BForceDisconnectedTests` + `MainViewModel` tests: revocation logs out once and returns to login; user switch stops/restarts the exchange-rate hub; logout disconnects.
- S7: post-dispose async messenger messages escape nothing and log.
- S8: `IsEditingSelf` true only for the authenticated user; role ComboBox disabled via `InverseBoolConverter`.
- Spot checks by the orchestrator: 20/20 `Lote14B` .NET tests in Release; 67/67 focused web tests.
- Full verification: `dotnet build CommandCenter.slnx -c Release -m:1` 0/0; affected .NET tests 55/55; `npm --prefix Web.Frontend test` 1056/1056; `npm --prefix Web.Frontend run lint` 0/0.

Pending (not authorized by the requested verification list): regenerate the served bundle with `npm --prefix Web.Frontend run build` before deploying, because `Backend.API/wwwroot` still contains the previous build artifacts. No commit, no push, no PR.
