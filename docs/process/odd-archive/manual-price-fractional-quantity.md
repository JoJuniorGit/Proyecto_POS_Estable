# Precio Manual (F6) — cantidad entera vs. fraccionaria (Web + WPF)

Objetivo: que el campo **Cantidad** del modal de Precio Manual permita decimales solo en productos
`IsFractional == true` (máx. 3 decimales, punto o coma) y exija enteros `>= 1` en el resto, con
paridad Web ↔ WPF, sin romper Idempotency-Key, `ReplaceSaleItemId` ni el flujo `403 ManualPriceOverride`.

Branch: `V0.15`. Delivery: work units locales, sin commit automático.
Test runners: `dotnet build CommandCenter.slnx -c Release -m:1`; `dotnet test` (focused + suite);
`npm --prefix Web.Frontend test`; `npm --prefix Web.Frontend run lint`.

## Specs

- S1. DTOs: los productos y líneas que alimentan ambos modales deben propagar `isFractional` /
  `IsFractional` y la unidad cuando el DTO ya la expone (`ProductQuickInfoDto.UnitOfMeasure`,
  `SaleItemDto.UnitOfMeasure`); no crear propiedades de BD nuevas.
- S2. Backend: `SalesService.AddItemAsync` acepta decimales con hasta 3 decimales en productos
  `IsFractional == true` (redondeo oficial a 3) y rechaza `qty % 1m != 0m` en `IsFractional == false`.
  `AuthorizationContextCanonicalizer` debe hashear la misma cantidad exacta aprobada (0.25, 0.5,
  1.350) sin `ContextMismatch`; no introducir truncado silencioso en el cliente.
- S3. Web — producto no fraccionario: etiqueta `Cantidad * (entera)`; el input no permite `.`, `,`
  ni caracteres no numéricos (también al pegar); si el valor es inválido, `<= 0` o decimal, el botón
  de confirmar queda deshabilitado y se muestra `Este producto solo admite cantidades enteras.`
- S4. Web — producto fraccionario: etiqueta `Cantidad * (peso / decimal)` mostrando la unidad si el
  DTO la incluye (ej. `· Kg`); input de texto con `inputMode="decimal"`, acepta `.` y `,`, estados
  intermedios (`""`, `"0."`, `"0,"`) y máx. 3 decimales; válido `> 0` (`0.250`, `0.5`, `1.75`).
- S5. WPF — no fraccionario: etiqueta `Cantidad * (entera)`; el TextBox filtra `.`, `,` y no
  numéricos (teclado y pegado) y el VM rechaza decimales con `Este producto solo admite cantidades enteras.`
  deshabilitando confirmar.
- S6. WPF — fraccionario: etiqueta `Cantidad * (peso / decimal)` con unidad si existe; `QuantityText`
  acepta `.` y `,`, estados intermedios y máx. 3 decimales; válido `> 0`.
- S7. Cambio de producto/precarga: al abrir F6 sobre una línea fraccionaria del carrito se precarga
  exactamente su cantidad (ej. `0.750`, sin truncar a 1) y se conserva `ReplaceSaleItemId`; si se
  cambia a un producto no fraccionario, la cantidad se reinicia a `"1"` o se invalida inmediatamente.
- S8. Total de línea reactivo con cantidad decimal (`Precio deseado × Cantidad`, redondeo oficial del
  POS) en USD y Bs.S, en ambos clientes.
- S9. No romper: `Idempotency-Key` (misma clave en 403 → startWait → retry), `ReplaceSaleItemId`,
  ni el contrato `403 ManualPriceOverride` (`AuthorizationContext.quantity` exacta).
- S10. Pruebas: node:test (web) para entero/fraccionario, payload y contexto 403; xUnit para
  `ManualPriceDialogViewModelTests`, `PosViewModelManualPriceTests`, canonicalizer/coordinador;
  `dotnet build` 0/0; `npm test` y `npm run lint` 0 warnings/0 errors.

## Tasks

| ID | Specs | Route | Estado | Commit |
| --- | --- | --- | --- | --- |
| T1 | S2, S10 | inline backend + tests de contrato | completado | — |
| T2 | S4, S7, S8 | inline Web (logic + modal) | completado | — |
| T3 | S3, S4, S7, S10 | inline Web tests | completado | — |
| T4 | S5, S6, S8 | inline WPF (VM + XAML) | completado | — |
| T5 | S1, S7 | inline WPF (PosViewModel fallback) | completado | — |
| T6 | S10 | inline WPF tests | completado | — |
| T7 | S10 | build + suites | parcial (build + focused; suite completa pendiente) | — |

## Log

- L1 (2026-12-06): Pedido del usuario, verbatim:
  > Ajusta el campo de **Cantidad** en el modal de **Precio Manual (`F6`)** tanto en **`Web.Frontend`** (`ManualPriceModal.jsx`) como en **`Desktop.Client` / `Desktop.Client.Core`** (`ManualPriceDialog.xaml` + `ManualPriceDialogViewModel.cs`) para que **permita decimales únicamente en productos que se venden por peso / fraccionarios (`IsFractional == true`)** y exija estrictamente **enteros (`>= 1`)** en el resto (`IsFractional == false`). No agregues dependencias nuevas, no rompas `Idempotency-Key`, `ReplaceSaleItemId` ni el flujo `403 ManualPriceOverride`, y no hagas commit automático.
  >
  > ### 1. Fuente de Verdad y Verificación de Contrato (`Backend` + DTOs de Cliente)
  > - Verifica que los DTOs de producto y línea del carrito que alimentan `ManualPriceModal` (Web) y `ManualPriceDialogViewModel` (WPF) propaguen correctamente `isFractional` / `IsFractional` (y la unidad de medida si el DTO ya la expone; no inventes propiedades nuevas en BD).
  > - Verifica en `SalesService.AddItemAsync` y `AuthorizationContextCanonicalizer.cs` la escala decimal exacta soportada para `Quantity` en productos `IsFractional == true` (ej. 3 decimales en `SaleItem` / `numeric(18,3)`), asegurando que:
  >   * Enviar `0.25`, `0.5` o `1.350` en un producto `IsFractional == true` se acepte tanto en alta directa como en el hash de `ManualPriceOverride` sin `ContextMismatch` ni truncado silencioso.
  >   * Enviar cualquier cantidad con parte decimal (`qty % 1m != 0m`) en un producto `IsFractional == false` siga siendo rechazado en servidor (defensa en profundidad).
  > - **Cuando `IsFractional == false` (productos por unidad):**
  >   * Etiqueta clara: **`Cantidad * (entera)`**.
  >   * **Bloqueo de decimales al escribir/pegar:** impide ingresar `.`, `,` o caracteres no numéricos (en Web usa `inputMode="numeric"` y sanitiza/rechaza decimales; en WPF filtra la entrada en `QuantityText` o marca error inmediato sin permitir confirmar).
  >   * Validación: debe ser un número entero `>= 1`. Si el valor es inválido, `<= 0` o decimal, deshabilita el botón de confirmar y muestra mensaje inline claro (`"Este producto solo admite cantidades enteras."`).
  > - **Cuando `IsFractional == true` (productos por peso / fraccionarios):**
  >   * Etiqueta clara: **`Cantidad * (peso / decimal)`** (mostrando la unidad si el DTO ya la incluye, ej. `kg`).
  >   * **Edición fluida sin saltos de cursor:** maneja el input como texto dedicado (`quantityText` / `QuantityText` con `UpdateSourceTrigger=PropertyChanged` en WPF, `inputMode="decimal"` en Web) aceptando tanto punto `.` como coma `,` como separador decimal (permitiendo estados intermedios como `"0."`, `"0,"` o `""` mientras el usuario teclea) y limitando a la precisión soportada por el backend (máx. 3 decimales).
  >   * Validación: debe ser `> 0` (ej. `0.250`, `0.5`, `1.75`).
  > - **Cambio de producto o precarga desde el carrito:**
  >   * Si el usuario abre `F6` sobre una línea ya existente en el carrito con peso decimal (ej. `0.750`), precarga exactamente `0.750` sin truncarlo a `1`.
  >   * Si el usuario usa el botón **`Cambiar`** dentro del modal y pasa de un producto fraccionario (con cantidad `0.5`) a un producto no fraccionario (`IsFractional == false`), reinicia la cantidad a `"1"` (o marca validación inmediatamente) para impedir que quede un decimal colado en un producto por unidad.
  > - **Total de línea reactivo:**
  >   * El panel **`Total línea (Cant: N)`** debe recalcularse en tiempo real con cantidades decimales (`Precio deseado × Cantidad`, con el redondeo oficial del POS) tanto en `USD` como en `Bs.S`.
  >
  > ### 3. Pruebas y Verificación Obligatoria
  > - **Web (`Web.Frontend` — `node:test`):**
  >   1. Producto con `isFractional: false`: etiqueta indica cantidad entera, bloquea/rechaza `1.5` o `0,5`, deshabilita envío y acepta enteros (`1`, `3`).
  >   2. Producto con `isFractional: true`: acepta `0.5`, `0,75`, `1.250`, actualiza el total de línea reactivamente y envía la cantidad decimal exacta en el payload (y en el contexto de autorización `403 -> startWait`).
  >   3. Cambiar de un producto fraccionario con `0.5` a uno no fraccionario limpia/ajusta la cantidad a entera.
  > - **WPF (`CommandCenter.Tests` — `xUnit`):**
  >   1. Actualiza/agrega tests en `ManualPriceDialogViewModelTests` y `PosViewModelManualPriceTests` validando: bloqueo de decimales cuando `IsFractional == false`, aceptación de `.` y `,` cuando `IsFractional == true` (con recálculo de `LineTotal*`), precarga decimal al reemplazar una línea del carrito (`ReplaceSaleItemId`) y coherencia del valor decimal enviado a `AddItemAsync` y al hash de autorización.
  > - **Compilación y suites:**
  >   * `dotnet build CommandCenter.slnx -c Release -m:1` (`0 warnings / 0 errors`).
  >   * Pruebas `.NET` afectadas (`ManualPriceDialogViewModelTests`, `PosViewModelManualPriceTests`, `PosViewModelAuthorizationTests`, `Authorization*`, `SalesService*`).
  >   * `npm --prefix Web.Frontend test` y `npm --prefix Web.Frontend run lint` (`0 warnings / 0 errors`).

- L2 (2026-12-06): Exploración. `ManualPriceDialogViewModel` ya expone `IsFractional`, valida enteros y
  precarga `initialQuantity`; `PosViewModel.AddManualPriceSuggestionAsync` ya pasa `ReplaceSaleItemId` y
  `initialQuantity`. Gaps: el XAML no usa `QuantityInputBehavior`; el fallback de
  `TryBuildCatalogProductAsync` no propaga `IsFractional`/`UnitOfMeasure` de la línea; el label WPF dice
  `(fraccionaria)`; la Web usa `type="number"` sin sanitizar, no muestra unidad y no coerciona la cantidad
  al cambiar de producto. Backend ya rechaza decimales en no fraccionarios (`ValidateAndAdjustQuantity` y
  coordinator) y redondea a 3 decimales; faltan pruebas de aceptación 0.25/0.5/1.350 en el hash.

- L3 (2026-12-06): Implementado. Web: sanitizeQuantityText/validateManualPriceQuantity/coerceQuantityTextForProduct + input de texto con inputMode, bloqueo de . y , en enteros, etiqueta con unidad, reset al cambiar producto y total reactivo. WPF: QuantityInputBehavior en ManualPriceDialog, label con unidad, límite de 3 decimales y propagación de IsFractional/UnitOfMeasure en el fallback de PosViewModel. Pruebas: npm test 985/985; lint 0; dotnet build Release 0/0; focused 177/177 (ManualPriceDialog/UI, PosViewModelManualPrice, AuthorizationCoordinator, Lote10, PosViewModelAuthorization, PriceList, SalesService) con PostgreSQL. Suite completa .NET no ejecutada.
