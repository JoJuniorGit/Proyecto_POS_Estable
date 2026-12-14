# Settings Views Polish

Objective: audit and improve the configuration views of the local WPF client and the Web client. Branch: V0.15. Delivery: work-unit commits on the feature branch. Test runners: `npm --prefix Web.Frontend test` / `pwsh scripts/Run-DotNetTestsBatched.ps1`.

## Specs

S1. Audit the configuration views of the local WPF version and the Web version.
S2. Use the `/impeccable init` context (PRODUCT.md + DESIGN.md) as the design authority for the audit and the fixes.
S3. Improve the configuration section views as much as possible within the existing design system, without changing product behavior.
S4. Keep WPF/Web parity in copy, structure and component vocabulary where the platform allows it.
S5. Every visual change keeps the existing tokens: Command Violet primary, 12px cards / 8px controls, flat rest state, status color only for status.

## Tasks

| ID | Spec | Route | Status | Evidence |
|----|------|-------|--------|----------|
| T1 | S1-S3 | inline | done | Detector clean; seven findings recorded in Log L2 |
| T2 | S3-S5 | inline | done | Rail renders `settingsSections.icon` via lucide; `.set-tab-icon` + active accent; test asserts 4 icons |
| T3 | S3-S5 | inline | done | `.set-qr-empty` placeholder when HTTPS is unavailable; SSR test added |
| T4 | S3-S5 | inline | done | `ManualPriceRolesSection` uses `set-card-head`, `ent-pill is-success`, `set-check-row`, `set-callout--danger`; zero inline styles |
| T5 | S3-S5 | inline | done | Inline `marginTop`/`marginBottom` removed; `set-section-label` groups in payments and system panels |
| T6 | S3-S5 | inline | done | Error alerts use `role="alert"`, success keeps `role="status"` |
| T7 | S3-S4 | inline | done | Banner moved to its own Auto row (`SettingsView.xaml:76-80,107,120`) |

## Log

L1. User request (verbatim): audita las vistas de configuracion de la version local WPF y WEb con "/impeccable init" para mejorarlas vistas de la seccion al maximo

L2. Audit evidence (file:line):
- `Web.Frontend/src/pages/settingsSections.js:5,11,17,23` declare `icon` per section; `SettingsPage.jsx:206-236` never renders it. WPF tabs carry `PackIcon` per section (`SettingsView.xaml:136`), so the Web rail loses the icon cue.
- `SettingsPairing.jsx:91-103`: without HTTPS `activePayload` is empty, so `renderPairingQr` never runs and `.set-qr-frame` stays an empty white box.
- `ManualPriceRolesSection.jsx:64-125`: raw inline styles and hex colors (`#15803d`, `#dc2626`), `.set-critical-main` used on a non-critical card, no `set-card-head` structure.
- `SettingsPage.jsx:272,297`: `marginTop:16px` on top of `.set-panel { gap:16px }` produces 32px breaks in the payments panel.
- `SettingsPage.jsx:192-196`: error messages announced with `role="status"` (polite) instead of `role="alert"`.
- `SettingsView.xaml:106-116`: the read-only banner lives in row 0 with `VerticalAlignment="Bottom"` and a fixed `Margin="0,64,0,0"`, overlapping the header once the row grows.
- `SettingsView.xaml:97` subtitle lists "zona horaria"; `SettingsPage.jsx:189` lists "mantenimiento del sistema": drift between platforms.

L3. Verification evidence:
- `npm --prefix Web.Frontend test` -> 1127/1127 pass, 0 fail.
- `npm --prefix Web.Frontend run lint` -> 0 warnings, 0 errors (347 files).
- Focused settings suites -> 14/14 (includes the two new RED-first tests).
- `dotnet build CommandCenter.slnx -c Release` -> 0 warnings, 0 errors.
- `Run-DotNetTestsBatched.ps1 -Lane WpfUi` -> 38/38 pass.
- `Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000` -> 5593 tests, 10/10 batches, 0 failures.
- `impeccable detect --json` over the changed JSX -> `[]` (no deterministic findings).
- `npm --prefix Web.Frontend run build` -> production bundle regenerated in `Backend.API/wwwroot`.

L4. Decisions:
- Header subtitles left platform-accurate instead of identical: WPF owns the time zone setting, Web owns service maintenance. Copy parity would have described controls the other platform does not expose.
- No commit: the working tree already carries a large uncommitted batch from previous lotes (reporte.txt C7: "Sin commit: el arbol de trabajo queda para revision"), so this change stays in the same review batch.
- Section icons map to lucide `CircleDollarSign`, `CreditCard`, `Wifi`, `Settings2`, mirroring the WPF `PackIcon` kinds.

Risk: none (UI-only; no data, security, contract, or concurrency surface).

L5. Second pass (user follow-up: "mejora la seccion de sistema y mantenimiento"). Evidence:
- `SettingsView.xaml:1765-1770` wrapped in `StackPanel Orientation="Horizontal"`: a `TextBlock` with `TextWrapping` inside a horizontal panel gets infinite width, so the backup alert was clipped mid-sentence in the running app. Replaced with a `Grid` (Auto/*).
- `SettingsView.xaml:1554-1558`: time zone row `1.1* | 16 | *` left a ~665px empty box holding "08:15 a. m."; columns are now `* | 16 | Auto` with `MinWidth=210`.
- `SettingsView.xaml` history grid had no empty state while the Web renders "Sin ejecuciones registradas."; added a centered overlay driven by `BackupHistory.Count` + `CollectionEmptyToVisibilityConverter`.
- `BackupsSection.css`: `.backup-alert-banner__text` used `white-space: nowrap; text-overflow: ellipsis`, truncating the same warning on Web; now wraps. `.backup-section` carried `margin-bottom: 18px` on top of the panel `gap: 16px` (34px break); removed. Dead `.backup-alert-banner__btn` removed.
- `BackupsSection.jsx`: the three action buttons used `btn-primary` / `btn-secondary`, but `.btn-secondary` does not exist anywhere in the Web styles and `.btn-primary` alone only sets a background, so "Probar Restauración" rendered as a browser-default button. Moved to `ent-btn ent-btn-primary` / `ent-btn ent-btn-secondary`. Feedback/error now use `role="status"` / `role="alert"`.

L6. Verification after L5: `dotnet build -c Release` 0/0; `Lane WpfUi` 41/41 (2/2 batches); Web focused 11/11; Web suite 1127/1127; lint 0/0; bundle rebuilt.

Risk (L5): none; presentation only, plus the dead CSS removal. Not visually verified on the running WPF app.

L7. Third pass — verified findings from the design critique (26/40, "Acceptable") that were unambiguous defects, not product decisions. Fixed:
- English enums leaked into a Spanish UI: `row.status` (`Succeeded`/`Failed`/`Running`), `row.operationType` and the verify-day list. Added `Web.Frontend/src/components/settings/backupLabels.js`, which mirrors `Desktop.Client.Core/Formatting/BackupDisplayFormatter.cs` verbatim (`Completada`, `No completada`, `En curso`, `Automática (al iniciar)`, `Domingo…Sábado`), covered by `backupLabels.test.js`. The API keeps the English values.
- `.set-row-inactive { opacity: 0.55 }` dimmed the whole payment row, dragging the "Inactivo" pill to 2.71:1 (2.40 dark) and the row text to 4.0:1, while the pills stay clickable. Replaced with a muted surface plus muted cell text; the status pill keeps full contrast.
- `.set-fee-mobile-grid span` was 10px `--set-subtle` (#94A3B8) = 2.45:1; now 11px `--set-muted`.
- `.set-page .ent-pill` default text `#64748B` on `#F1F5F9` measured 4.34:1 (below AA 4.5); now `--set-rail-text` = 6.9:1.
- At ≤1024 the tab rail was a single scrolling strip 834px wide in 712px of space, hiding the fourth section. Replaced with a 2×2 grid from 1024 down, wrapping labels.

L8. Deferred to a product decision (not taken unilaterally): the Web has no negative-stock, pricing/rounding or cash-advance-commission controls even though `SettingsController` already exposes `allow-negative-stock`, `pricing-policies` and `cash-advance-commission` (GET/PUT). "Moneda, Tasas y Formato" also promises rates without showing the BCV rate. Both need an IA decision, not a silent patch.

L9. Verification after L7: Web focused 13/13, full suite 1130/1130, lint 0/0 (349 files), bundle rebuilt. No XAML touched in this pass.

Risk (L7): arrows in the tab rail were replaced by a 2×2 grid; verified by CSS and unit tests, not by a rendered screenshot.

L10. Parity close (user approved "Añadir 5ª sección en Web"). The backend already exposed the three missing rules; only the Web client lacked them. Implemented:
- New `Web.Frontend/src/services/settingsApi.js` over `allow-negative-stock`, `pricing-policies` and `cash-advance-commission`, with the rounding enums sent by name and `parseCommissionPct` enforcing (0, 100]. Covered by `settingsApi.test.js` (7 cases).
- Fifth section `inventory` ("Inventario y Reglas de Venta", lucide `Package`) mirroring the WPF tab order: currency → payments → inventory → network → system.
- `SettingsInventoryRules.jsx`: negative-stock toggle with the amber warning when enabled, plus the advance-expiration and return-window cards moved out of Payments (WPF keeps them under Inventory).
- `SettingsPricingPolicies.jsx` in the currency section: USD and Bs.S rounding selects (`Sin redondeo`, `Psicológico USD (.99/.95/.75/.50/.25)`, `Entero`, `Múltiplo de 5`, `Múltiplo de 10`) and the margin-floor toggle, auto-saving with the ✓ Guardado pill like the WPF card.
- `SettingsCashAdvanceCommission.jsx` in Payments: transfer and cash percentages with inline validation.
- Inline field validation now exists in these cards (`aria-invalid` + `aria-describedby` + `role="alert"` callout), which also answers the critique's F12 for the moved forms.

L11. Verification after L10: focused 13/13 and 16/16 across suites, full Web suite 1137/1137, lint 0/0 (354 files), bundle rebuilt (`SettingsPage-*.js` grew to 81.6 kB). No backend change; no XAML change.

L12. Still open from the critique (needs its own decisions): "Tasas" has no BCV rate shown, open 11-field creation form, per-row saved state/undo, responsive pay-tables and backup cards, and the shell-level contrast items (sidebar Salir).
