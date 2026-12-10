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
