# Ganancia por defecto 30% configurable en Ajustes

Objective: que las líneas nuevas/sin producto de facturas usen un porcentaje de ganancia por defecto del 30% (Detal y Mayor), y que ese porcentaje sea editable en Ajustes (Políticas de Precios y Redondeo).
Branch: V0.20-mobile-remoto (base ef15b6bb)
Delivery strategy: ask-on-risk
Test runner: C:\Users\Amadeo\.dotnet\dotnet.exe test (Release, -p:NuGetAudit=false)

## Specs

S1. Setting `Pricing.DefaultProfitMarginPercent` con default 30 (%): `PricingPoliciesDto.DefaultProfitMarginPercent = 30m` (constante `DefaultProfitMarginFallback`), rango válido 0..100000 (constante `MaxProfitMarginPercent`). Backend GET/PUT `/api/settings/pricing-policies` lee/persiste el valor con CultureInfo.InvariantCulture; ausente/ilegible/fuera de rango en GET cae a 30; PUT inválido responde 400 sin persistir.
S2. Ajustes Desktop (pestaña Precios/Políticas de Precios y Redondeo): campo editable "Ganancia por defecto (%)" (TextBox `DefaultProfitMarginText`) con coma o punto, redondeo 2 decimales, rango 0..100000, borde rojo/flag `HasInvalidDefaultProfitMarginInput` si inválido; auto-guarda junto con el resto del bloque de políticas (4 campos) y revierte si el PUT falla. Deshabilitado si el usuario no puede mutar configuración.
S3. Vista previa de facturas (Desktop): las líneas OCR y manuales sin producto vinculado (Crear producto / sin match) inician con el porcentaje configurado en Detal y Mayor (30 por defecto); los productos vinculados/sugeridos conservan sus márgenes. Pasar a "Crear producto" desde Cambiar usa el porcentaje por defecto. El valor se carga al abrir la vista desde `GetPricingPoliciesAsync` (fallback 30 si falla). El confirm directo sigue enviando los Overrides del preview.
S4. Tests backend (GET/PUT/validación/fallback), tests SettingsViewModel (carga, auto-guardado de 4 campos, inválido no guarda) y tests factura (default 30 sin settings, configurado 27.5 respetado, producto vinculado conserva márgenes, manual usa default, create-new usa default); build Release 0/0; XAML válido; hub no single-file y Desktop single-file desplegados; ANEXO CXXXVII; commits locales sin push.

## Tasks

- T1 | S1 | inline | DONE: `SettingKeys.Pricing.DefaultProfitMarginPercent`; `PricingPoliciesDto.DefaultProfitMarginFallback=30m`, `MaxProfitMarginPercent=100000m`, propiedad `DefaultProfitMarginPercent=30`; SettingsController GET parsea invariante/fallback30 y PUT valida 0..100000 y persiste invariante; tests GET/PUT/inválidos/roundtrip | commit: 8.244
- T2 | S2 | inline | DONE: SettingsViewModel.Pricing con `DefaultProfitMarginText`, `DefaultProfitMarginPercent`, `HasInvalidDefaultProfitMarginInput`, parseo flexible/redondeo2/rango, auto-guardado del bloque de 4 campos y revert; SettingsView.xaml campo "Ganancia por defecto (%)" en tarjeta Políticas de Precios y Redondeo; tests de carga/auto-save/inválidos | commit: 8.244
- T3 | S3 | inline | DONE: SupplierInvoiceViewModel carga `DefaultProfitMarginPercent` de GetPricingPoliciesAsync (fallback30), `CreatePreviewLine`/`LoadStagedInvoice` aplican default a líneas sin producto, `ApplyPreviewMatch` conserva default si no hay márgenes, Cambiar→Crear producto aplica default; confirm directo sigue enviando Overrides; tests default30/configurado27.5/manual/producto vinculado conserva márgenes | commit: 8.244
- T4 | S4 | inline | DONE: build Release 0/0; XAML Settings/SupplierInvoice válidos; focal SettingsPricingPolicies|SupplierInvoice 411 OK / 4 PG baseline; full 4944 OK / 67 PG baseline; hub y Desktop desplegados; ANEXO CXXXVII; commits locales | commit: 8.244

## Log

L1. Pedido del mantenedor (verbatim): "pon que por defecto la ganancia sea del 30%, haz que el porcentaje por defecto sea editable en configuración"
L2. Interpretación: el porcentaje por defecto aplica a las líneas sin producto vinculado / producto nuevo de la vista previa de facturas (Detal y Mayor); el valor vive en la tarjeta "Políticas de Precios y Redondeo" de Ajustes, es persistente en SystemSettings y por defecto 30%.
L3. Verificación: tests backend PricingPolicies (default30, configurado37.5, fallback con texto/-1/100001, PUT25.5 persistido, roundtrip42.75, PUT inválido 400 sin persistir); SettingsViewModel (+2 tests: carga42.5, auto-save "35,5" con bloque completo, inválidos no guardan); facturas (+2 tests: sin match/manual 30%, configurado27.5 con producto vinculado conservando32/26, create-new usa default30). Build Release 0/0; XAML SettingsView/SupplierInvoiceView válidos; focal 411 OK/4 PG baseline; full 4944 OK/67 PG baseline.
L4. Despliegue: hub no single-file (Core hash E12D196E..., Backend.API 5A1B4611..., PosBackendService Running, /health 200, configs protegidas intactas); Desktop single-file hash B4589332D68F17A986CDC160CF71091EF3500FBB6723207930DD027BC5CD3997 con backup Desktop.Client.prev7.exe; reiniciar Desktop abierto.
L5. Límites: el cambio aplica a líneas nuevas/sin producto (OCR, manuales y staged sin resolver); productos vinculados conservan sus márgenes; si GetPricingPolicies falla se usa 30. El valor se carga al abrir la vista de factura (si se cambia en Ajustes con la vista ya abierta, reabrir la vista para tomar el nuevo default).
L6. Commits locales (sin push): c7afe2d1 (feat(8.244) código+tests+feature doc) y commit de docs con ANEXO CXXXVII en docs/reporte.txt referenciando c7afe2d1.
