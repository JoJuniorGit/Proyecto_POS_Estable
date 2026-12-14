# Payment Method Commissions — Free-Text Method + Enterprise Redesign

Objective: Redesign the Payment Method Commissions section in WPF and Web, allow manually typed new payment-method names with suggestions, preserve commission calculation, and keep WPF/Web at 1:1 visual parity including dark mode.

Branch: V0.15
Delivery strategy: ask-on-risk
Test runners:
- `dotnet build CommandCenter.slnx -c Release -m:1`
- `dotnet test CommandCenter.Tests/CommandCenter.Tests.csproj --filter "FullyQualifiedName~PaymentMethodFeeRule|FullyQualifiedName~PaymentMethodCommission|FullyQualifiedName~SettingsPaymentMethodFees|FullyQualifiedName~PaymentMethodManagement"`
- `npm --prefix Web.Frontend test`
- `npm --prefix Web.Frontend run lint`

## Specs

S1. Backend contract safety. Fee rules persist `PaymentMethodId` (FK), while `PaymentMethod` stores a string `Name`. A manually typed new name must be created through the existing atomic `POST /api/PaymentMethods` with its Commission block; existing methods use the existing fee-rule create/update endpoints. Do not add a free-label column, do not alter payment matching, and do not touch commission calculation/resolution.
S2. Backend name length. The current `PaymentMethod.Name` and create/update DTOs are limited to 50 characters. Expand the name contract to 80 characters via an EF migration and matching entity/DTO validation, preserving the functional unique index `LOWER(TRIM(Name)) WHERE IsDeleted=false` and the case-insensitive duplicate behavior. The UI validates trimmed, whitespace-collapsed names of 2–80 characters. Reject 81+ with a clean validation message. Existing names and rules remain valid.
S3. Manual method input. New-rule mode exposes an editable combo/input with suggestions from configured payment methods and names already used by fee rules, plus free text. Editing an existing rule preloads the current name in a clean read-only presentation because the backend rule update has no method field; show an explicit note that the method cannot be changed while editing.
S4. WPF form. Two clean rows inside a `#F8FAFC` card (`BorderBrush=#CBD5E1`, `BorderThickness=1`, `CornerRadius=10`, `Padding=18,16`):
- Row 1: `Método de pago` (`1.5*`), `Tipo de comisión` (`1*`), `Valor` (`0.9*`).
- Row 2: `Moneda` (`1*`), `Vigente desde` (`1*`), `Vigente hasta (opcional)` (`1*`).
- All controls `Height=40`, `CornerRadius=8`, `BorderBrush=#94A3B8` (focus `2px #6D28D9`), `Padding=12,0`, text `#0F172A`.
- `Valor` is a composite field with a `44px` right suffix block (`#F8FAFC`, left border `#CBD5E1`) showing `%` or the active currency.
- No MaterialDesign underline or purple date text. DatePickers use the enterprise box; `Vigente hasta` placeholder `"Sin vencimiento"`.
- Footer: top border `1px #E2E8F0`, `Padding=0,12,0,0`, `Margin=0,14,0,0`; left `Regla activa` toggle; right `Cancelar` (secondary, `Height=38`) and `Guardar Regla` (only solid primary, `Height=38`, hover `#5B21B6`, disabled when validation fails).
S5. WPF CTA state. With the form closed, show `+ Nueva Regla` as the only solid primary (`#6D28D9`, `Height=36`, `CornerRadius=8`). With the form open, hide it or turn it into a neutral secondary `Cerrar formulario`; `Guardar Regla` must be the only visible solid primary.
S6. WPF table. Remove any ghost bottom row/padding (`CanUserAddRows=False`). Header `#F8FAFC`, `Height=36`, `11px Bold #475569`, explicitly include centered `ACCIONES`. Eight columns in this order and alignment:
- `MÉTODO` `1.8*`, left, SemiBold `#0F172A`
- `TIPO` `1*`, consistent left/center
- `VALOR` `0.9*`, right, tabular digits, Bold `#0F172A`, e.g. `2,70 %`
- `MONEDA` `0.8*`, centered stadium pill `Height=26 CornerRadius=13 BorderThickness=1`: USD `#EFF6FF/#BFDBFE/#1D4ED8`, Bs.S `#F5F3FF/#DDD6FE/#6D28D9`
- `DESDE` `1*`, centered tabular
- `HASTA` `0.9*`, centered tabular, `—` `#94A3B8` when null
- `ESTADO` `0.95*`, centered stadium pill `Height=26 CornerRadius=13 BorderThickness=1`: Activa `#DCFCE7/#BBF7D0/#15803D`, Inactiva `#F1F5F9/#CBD5E1/#64748B`
- `ACCIONES` `Auto MinWidth=92`, centered, `30×30` icon buttons `CornerRadius=6`, edit hover `#F1F5F9`, delete hover `#FEF2F2/#DC2626`.
S7. Numeric validation. WPF and Web accept only digits, one decimal separator (`.` or `,`), max 2 decimals; block letters, spaces and negatives on input/paste. Percentage range `0–100`; fixed amount `> 0`. Combined rules, if the current UI exposes them, keep their existing fields and financial logic. Show inline error, red border `#DC2626`, and keep save disabled.
S8. Date validation. `Vigente hasta >= Vigente desde` when a finish date exists; show inline error and keep save disabled. Do not change backend overlap rules.
S9. Web parity. `PaymentMethodFeeRules.jsx` mirrors the WPF structure: one row of `1.5fr 1fr 0.9fr`, one row of `1fr 1fr 1fr`, collapse to one column below 768px. Same six labels, suffix block, active toggle, Cancel/Save, hidden or attenuated `+ Nueva Regla` while open. Reuse the existing atomic method+commission payload. Keep the synchronous `useRef` double-submit guard for save and delete.
S10. Web table. Exactly eight columns in the same order/alignment as S6, including `ACCIONES`. Currency and status use the same stadium pills. `HASTA` shows `—` when null. Use the same explanatory subtitle: `"Costo del negocio por cobros electrónicos. Nunca se suma al cliente ni al checkout."`
S11. Web themes. Light mode mirrors WPF exactly. Dark mode uses surfaces `#111827`/`#1E293B`, borders `#334155`, accent `#7C3AED`/`#8B5CF6`, with readable AA text and stadium pills.
S12. Tests. Add/update focused tests:
- Backend: new manual method name + commission succeeds and appears in the list; 80 accepted, 81 rejected; existing rules/matching preserved.
- WPF: manual name path creates the method + rule; numeric validation (letters, negatives, >100%, `.`/`,`); date-order validation; save disabled when invalid; table structure/pills; CTA state.
- Web: manual new name; numeric/range; date order; eight-column render; currency/status pills; dark-mode-safe classes; double-submit guard.
S13. Constraints. No new NuGet/npm packages. Preserve all previous uncommitted work. No automatic commit. Do not change commission calculation/resolution or sale payment fee snapshots.

## Tasks

T1. Backend name contract (delegated, backend writer): expand `PaymentMethod.Name`/DTO max length 50→80 with EF migration and tests; verify atomic method+commission endpoint still supports the full commission payload and existing rules.
T2. WPF functional input (delegated, WPF writer): free-text + suggestions, existing-method resolution, atomic method+commission creation for new names, read-only method on edit, validation and commands.
T3. WPF visual redesign (same WPF writer): 2×3 form, enterprise controls/date pickers, CTA state, table columns/pills, no ghost row.
T4. WPF tests (same WPF writer): focused VM/UI contract tests.
T5. Web functional/visual (delegated, web writer): suggestions + free text, atomic creation, 2×3 responsive form, numeric/date validation, CTA state, 8-column table/pills, light/dark.
T6. Web tests (same web writer): node:test coverage for the above.
T7. Verification (parent + independent verifier): build, focused suites, lint, web build, integration seam, no regressions.

## Route

Delegated direct, three parallel writers with disjoint edit surfaces:
- Backend writer: backend entity/DTO/migration/service/controller if needed + backend tests.
- WPF writer: WPF XAML/styles/ViewModel/fee-rule tests.
- Web writer: React component/CSS/API helper/tests.
Parent owns git, integration, full verification, no commit.

## Log

L1 (user request, verbatim):
Rediseña visual y funcionalmente la sección **Comisiones de Medios de Pago** en **`Desktop.Client` / `Desktop.Client.Core` (WPF)**, habilita el **ingreso manual del nombre de un método de pago nuevo**, y alinea los mismos cambios **1:1 en `Web.Frontend`** (soportando Modo Claro y Modo Oscuro). Mantén principios *Lean* (cero paquetes NuGet/npm nuevos), conserva intacta la lógica financiera de cálculo de comisiones, no reviertas trabajo previo y no hagas commit automático.

### 1. Entrada Manual de Nuevo Método de Pago (Contrato Compartido Backend + WPF + Web)
- **Verificación obligatoria del contrato en Backend antes de tocar UI:**
  * Inspecciona el controlador, DTO, servicio y entidad de reglas de comisión (`PaymentMethodCommission*`):
    - Si la regla persiste el método por **nombre (`string`)**, acepta cualquier nombre válido ingresado manualmente tras aplicar `Trim()`, colapsar espacios dobles, validar longitud (`2–80` caracteres) y comparar duplicados/solapamientos de vigencia de forma insensible a mayúsculas (`StringComparison.OrdinalIgnoreCase`).
    - Si actualmente existe una lista cerrada o validación estricta contra `PaymentMethods`, ajusta la validación/contrato de forma limpia y segura para permitir nombres manuales de nuevos métodos (sin romper la compatibilidad con reglas ya existentes ni con el matching de pagos registrados).
- **Experiencia de entrada combinada (Sugerencias + Texto Libre) en ambos clientes:**
  * Reemplaza el selector cerrado por un **campo combinado con sugerencias + escritura libre**:
    - Muestra como sugerencias los métodos de pago configurados actualmente en el negocio (ej. `BioPago`, `Tarjeta de Débito (TDD)`, `Tarjeta de Crédito (TDC)`, `Transferencia / Pago Móvil`, `Zelle`, etc.).
    - Permite al usuario **escribir libremente el nombre de un método de pago nuevo** (ej. `"Cashea"`, `"Binance Pay"`, `"Zelle"`) sin obligarlo a salir de esta pantalla.
    - Al editar una regla existente, precarga el nombre actual sin bloquear el texto con apariencia deshabilitada (salvo que la regla de negocio prohíba renombrar el método al editar; en ese caso indícalo explícitamente con estilo `ReadOnly` limpio).

### 2. Rediseño Visual y Validación en WPF (`Desktop.Client` / `Desktop.Client.Core`)
Aplica el estándar **Enterprise / Alta Visibilidad (WCAG AA/AAA)** en paridad con `Métodos de Pago Aceptados` e `Historial de Copias`:

1. **Cabecera sin doble CTA compitiendo:**
   - Mantiene badge `36×36px` (`#F5F3FF` / `#6D28D9`) + título **`Comisiones de Medios de Pago`** + subtítulo `"Costo del negocio por cobros electrónicos. Nunca se suma al cliente ni al checkout."`.
   - Cuando el formulario de creación/edición esté **cerrado**, muestra **`+ Nueva Regla`** como botón primario sólido (`#6D28D9`, `Height="36"`, `CornerRadius="8"`).
   - Cuando el formulario esté **abierto**, cambia el estado del botón superior (ocúltalo o pásalo a secundario neutro `Cerrar formulario`) para que **`Guardar Regla`** sea el **único botón morado primario** visible.

2. **Formulario en 2 Filas Limpias (Cero Subrayados MaterialDesign y Cero Espacio Muerto):**
   - Contenedor del formulario: `Background="#F8FAFC"`, `BorderBrush="#CBD5E1"`, `BorderThickness="1"`, `CornerRadius="10"`, `Padding="18,16"`, encabezado discreto **`Nueva regla de comisión`** / **`Editando regla: {Método}`** (`13px Bold #334155`).
   - **Fila 1 — Grid limpio de 2 líneas balanceadas (3 + 3 columnas en lugar de 6 controles apretados):**
     * **Línea 1:**
       1. **`Método de pago`** (`Width="1.5*"`): `ComboBox` editable (`IsEditable="True"`, `StaysOpenOnEdit="True"`, placeholder `"Seleccione o escriba un método nuevo..."`), caja uniforme `Height="40"`, `Background="#FFFFFF"`, `BorderBrush="#94A3B8"` (`1.2px`, foco `2px #6D28D9`), **`Padding="12,0"`**, texto `#0F172A`, `FocusVisualStyle="{x:Null}"`.
       2. **`Tipo de comisión`** (`Width="1*"`): `ComboBox` (`Porcentaje (%)`, `Monto fijo`, etc.) con misma caja `Height="40"`, `BorderBrush="#94A3B8"`, `Padding="12,0"`.
       3. **`Valor`** (`Width="0.9*"`, etiqueta dinámica `Porcentaje` o `Monto fijo` según el tipo): contenedor compuesto `Height="40"`, `Background="#FFFFFF"`, `BorderBrush="#94A3B8"`, `TextBox` interno con **`Padding="12,0,10,0"`** + bloque sufijo derecho `Width="44"` (`#F8FAFC`, borde izquierdo `#CBD5E1`) mostrando **`%`** o la moneda activa (`USD`/`Bs.S`).
          - **Validación numérica estricta:** solo dígitos `0–9` y un separador decimal (`.` o `,`, máx. 2 decimales), bloqueando letras/espacios/negativos en `PreviewTextInput` y `DataObject.Pasting`; rango `0–100` si es porcentaje (`> 0` si es monto fijo), con borde rojo `#DC2626` y mensaje inline en error.
     * **Línea 2:**
       4. **`Moneda`** (`Width="1*"`): `ComboBox` (`USD`, `Bs.S`) con misma altura `40px` y borde `#94A3B8`.
       5. **`Vigente desde`** (`Width="1*"`): **`DatePicker` con caja Enterprise idéntica** (`Height="40"`, `Background="#FFFFFF"`, `BorderBrush="#94A3B8"`, `CornerRadius="8"`, `Padding="12,0"`, texto **`#0F172A`**, ícono calendario `#475569` — **elimina el subrayado MaterialDesign y el texto morado**).
       6. **`Vigente hasta (opcional)`** (`Width="1*"`): mismo `DatePicker` Enterprise de `40px` con placeholder `"Sin vencimiento"`. Valida que `Vigente hasta >= Vigente desde` si se indica fecha fin.
   - **Fila de pie del formulario (borde superior `1px #E2E8F0`, `Padding="0,12,0,0"`, `Margin="0,14,0,0"`):**
     * **Izquierda:** control horizontal limpio **`Regla activa`** (toggle switch compacto `40×22px` o checkbox alineado en línea con su texto, eliminando la fila huérfana actual).
     * **Derecha (`Gap 10px`):** **`Cancelar`** (secundario `#FFFFFF`, borde `#94A3B8`, `Height="38"`) + **`Guardar Regla`** (único primario sólido `#6D28D9`, hover `#5B21B6`, `Height="38"`, deshabilitado vía `CanExecute` si hay error de validación).

3. **Tabla Enterprise Pulida (Sin Fila Vacía al Final y Con Píldoras Estadio):**
   - Elimina cualquier espacio/fila fantasma en el borde inferior de la tabla (`CanUserAddRows="False"`, sin padding inferior sobrante).
   - Cabecera (`Background="#F8FAFC"`, `Height="36"`, `11px Bold #475569`), agregando explícitamente el encabezado **`ACCIONES`** (centrado).
   - Proporciones y alineación exacta (encabezado = contenido):
     * **`MÉTODO`** (`Width="1.8*"`, izquierda, `SemiBold #0F172A`).
     * **`TIPO`** (`Width="1*"`, izquierda o centro consistente).
     * **`VALOR`** (`Width="0.9*"`, **derecha**, dígitos tabulares `Bold #0F172A`, ej. `2,70 %`).
     * **`MONEDA`** (`Width="0.8*"`, **centrado**, píldora estadio `Height="26" CornerRadius="13" BorderThickness="1"` idéntica a `Métodos de Pago Aceptados`: `USD` `#EFF6FF`/`#BFDBFE`/`#1D4ED8`, `Bs.S` `#F5F3FF`/`#DDD6FE`/`#6D28D9`).
     * **`DESDE`** y **`HASTA`** (`Width="1*"` y `Width="0.9*"`, centrados, dígitos tabulares, `—` en `#94A3B8` cuando no hay fin).
     * **`ESTADO`** (`Width="0.95*"`, **centrado**, píldora estadio `Height="26" CornerRadius="13" BorderThickness="1"`: `Activa` `#DCFCE7`/`#BBF7D0`/`#15803D`, `Inactiva` `#F1F5F9`/`#CBD5E1`/`#64748B`).
     * **`ACCIONES`** (`Width="Auto" MinWidth="92"`, **centrado**, botones icónicos `30×30px` `CornerRadius="6"` con hover `#F1F5F9` en Editar y `#FEF2F2`/`#DC2626` en Eliminar).

### 3. Guía de Alineación 1:1 en `Web.Frontend` (Mantener WPF y Web Sincronizados)
Localiza la sección equivalente de **Comisiones de Medios de Pago** en `Web.Frontend` (en la página de Configuración / Métodos de Pago) y aplica exactamente las mismas reglas funcionales y visuales, respetando **Modo Claro** (espejo de WPF) y **Modo Oscuro** (superficies `#111827`/`#1E293B`, bordes `#334155`, acento `#7C3AED`/`#8B5CF6`):

1. **Paridad funcional en el campo `Método de pago`:**
   - Implementa la misma experiencia de **sugerencias + texto libre**: usa un input con lista de sugerencias (dropdown accesible o `<input type="text" list="payment-method-suggestions" ... />` con lista poblada desde los métodos de pago configurados + los nombres ya usados en reglas) y aplica la **misma sanitización** (`trim`, sin vacíos, longitud `2–80`, detección case-insensitive).
2. **Paridad de estructura del formulario (2 filas de 3 columnas en escritorio):**
   - `grid-template-columns: repeat(3, minmax(0, 1fr))` (o `1.5fr 1fr 0.9fr` en fila 1 y `1fr 1fr 1fr` en fila 2, colapsando a 1 columna en móvil `< 768px`).
   - Mismos 6 campos y etiquetas exactas: `Método de pago`, `Tipo de comisión`, `Valor` (con sufijo visual `%` o moneda pegado a la derecha y validación estricta de solo números + 1 separador decimal + rango `0–100` para porcentaje), `Moneda`, `Vigente desde` y `Vigente hasta (opcional)`.
   - Misma barra de pie del formulario: toggle **`Regla activa`** a la izquierda; **`Cancelar`** y **`Guardar Regla`** a la derecha (ocultando o atenuando `+ Nueva Regla` mientras el formulario está abierto).
   - Conserva bloqueo síncrono `useRef` contra doble envío al guardar/eliminar.
3. **Paridad visual en la tabla:**
   - Exactamente las mismas **8 columnas** con el mismo orden y alineación: `MÉTODO`, `TIPO`, `VALOR` (derecha, `tabular-nums`), `MONEDA` (píldora estadio), `DESDE`, `HASTA` (`—` si es nulo), `ESTADO` (píldora `Activa`/`Inactiva`) y **`ACCIONES`** (botones `30×30px` con `aria-label` y `title`).
   - Misma nota explicativa en cabecera (`"Costo del negocio por cobros electrónicos. Nunca se suma al cliente ni al checkout."`).

### 4. Pruebas y Verificación Obligatoria
- **Backend y WPF (`CommandCenter.Tests`):**
  1. Guardar una regla escribiendo manualmente un **nombre de método de pago nuevo** (ej. `"Zelle"` o `"Cashea"`) funciona de punta a punta y aparece en el listado.
  2. Validación del campo numérico rechaza letras, negativos y porcentajes `> 100`, aceptando `.` y `,` (`2.7`, `0,75`), y valida `Vigente hasta >= Vigente desde`.
  3. `dotnet build CommandCenter.slnx -c Release -m:1` (`0 warnings / 0 errors`) y pruebas relacionadas en `CommandCenter.Tests`.
- **Web (`Web.Frontend`):**
  1. Pruebas en `node:test` verificando ingreso manual de método nuevo, validación numérica/rango, validación de fechas y renderizado de las 8 columnas con píldoras de moneda/estado.
  2. `npm --prefix Web.Frontend test` y `npm --prefix Web.Frontend run lint` (`0 warnings / 0 errors`).
- **Verificación visual:** Comprueba WPF (100% y 125% DPI) y Web (Modo Claro y Modo Oscuro, escritorio y móvil) confirmando que los `DatePicker` ya no tienen subrayados ni texto morado, el campo numérico tiene separación clara de bordes, se puede escribir un método nuevo y ambas vistas lucen completamente alineadas.

L2 (contract verification and decision):
- `PaymentMethodFeeRule` persists `PaymentMethodId` FK; `PaymentMethod.Name` is a string with a 50-char limit and functional unique index `LOWER(TRIM(Name)) WHERE IsDeleted=false`.
- Fee-rule create requires `PaymentMethodId`; update has no method field. Atomic `POST /api/PaymentMethods` already creates method + commission and rolls back on failure.
- Decision: no free-label column and no new fee-rule field. New typed names use the atomic method+commission endpoint; existing names use the fee-rule endpoints. Expand method name max length 50→80 to satisfy S2. Editing a rule keeps the method read-only with an explicit note.
- Financial calculation/resolution files are out of scope: `Sales.Module/Services/PaymentMethodFeeResolver*`, `SalesService.Payments.cs:588`, `SalePayment`/`ReceivablePayment` fee snapshots, `SalesDbContext` fee mappings, `Core/Helpers/PricingHelper.cs`, `PaymentCalculator.cs`.
- Previous uncommitted work in SettingsView.xaml, SettingsStyles.xaml, SettingsViewModel.* and SettingsPage.css must be preserved.

L3 (delegation):
- Backend writer, WPF writer, and Web writer launched with disjoint edit surfaces; parent owns git and final verification. No commit.

L4 (partial-state audit after server restart):
- Backend T1 complete: entity/DTO max length 80, migration `20261207124538_ExpandPaymentMethodNameTo80Chars`, 80/81 and manual-name atomic tests. Solution build 0/0; 35 focused backend/WPF tests pass.
- WPF VM/validation/behavior partial but functional: `FeePaymentMethodName`, `NormalizeFeeMethodName`, suggestions, `CanSaveFeeRule`, `TryBuildFeeValues`, atomic `CreateMethodWithCommissionAsync`, `StrictDecimalInputBehavior`. XAML still has the old WrapPanel/closed ComboBox/old DatePickers/plain table and no new UI tests.
- Web helper/tests partial: `paymentMethodCommissionPayload.js` + tests and expanded `PaymentMethodFeeRules.test.js`; `PaymentMethodFeeRules.jsx`/CSS not implemented, so the web suite currently fails only that file (missing new exports/table/state).
- Remaining: WPF visual form/table/CTA/date-picker polish + tests; Web component/CSS implementation + tests. Parent will re-delegate these two disjoint units, then run full verification.

L5 (implementation complete, verification):
- Backend T1 complete: `PaymentMethod.Name` and create/update DTOs now 80 chars; migration `20261207124538_ExpandPaymentMethodNameTo80Chars`; atomic method+commission and 80/81 tests pass.
- WPF T2-T4 complete: free-text suggestions/read-only edit, 2x3 form, strict decimal behavior, boxed DatePickers with `PART_Calendar`, CTA state, 8-column table with stadium pills/30x30 actions, no ghost row. Parent fixed the `Valor` full-width behavior with Grid column-span triggers and the DatePicker calendar popup part.
- Web T5-T6 complete: suggestions + free text, atomic new-method creation reused from `SettingsPaymentMethods`, 2x3 responsive form, numeric/date validation, CTA state, 8-column table with pills, dark-mode-safe tokens, useRef guards. Parent aligned new-method `currency` and `requiresReference=false` with WPF.
- Verification: `dotnet build CommandCenter.slnx -c Release -m:1` 0 warnings/0 errors; 64 focused backend/WPF tests pass; full `npm test` 1017/1017; `npm run lint` 0/0; `npm run build` OK; generated `Backend.API/wwwroot` reverted.
- Intentional deviation: percentage 0 remains rejected (`>0`) for backend financial parity, despite the nominal 0–100 wording.
- Pending manual visual smoke: WPF 100%/125% DPI (DatePicker popup/focus, suggestion combo, 125% widths) and Web light/dark desktop/mobile.
- No commit.
