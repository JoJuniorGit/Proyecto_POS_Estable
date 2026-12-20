# Métodos configurables para vueltos y devoluciones (AllowForChange / AllowForRefund)

Branch: V0.15 · Delivery: sin commits automáticos (pedido explícito del usuario); entrega manual · Runners: wrappers .NET (`Run-DotNetTestsBatched.ps1`, `test-postgres-lane.ps1`) y `npm --prefix Web.Frontend` (ver S15)

## Specs

- **S1 (Backend · modelo y contratos).** Agregar en `Sales.Module/Entities/PaymentMethod.cs`:
  - `public bool AllowForChange { get; set; } = true;`
  - `public bool AllowForRefund { get; set; } = true;`
  Mapearlas en la configuración EF de `SalesDbContext`, y exponerlas en los DTOs del módulo (`PaymentMethodDto`, `CreatePaymentMethodDto`, `UpdatePaymentMethodDto`; en el pedido del usuario figuran como `CreatePaymentMethodRequest` / `UpdatePaymentMethodRequest`) y en el mapeo del `PaymentMethodsController`. `PaymentMethodService` las persiste y actualiza en TODAS sus rutas de escritura (`CreateAsync(PaymentMethodDto)`, `CreateAsync(PaymentMethod)`, `UpdateAsync(PaymentMethodDto)`, `UpdateAsync(PaymentMethod)`).
- **S2 (Backend · migración aditiva + backfill + seed).** Generar UNA migración EF aditiva con default `true` en ambas columnas y un `migrationBuilder.Sql(...)` de backfill sobre filas existentes:
  - Si `"IsCash" = false` y el nombre contiene `tarjeta`, `biopago`, `punto`, `tdd`, `tdc` o `pos` → `AllowForChange = false` y `AllowForRefund = false`.
  - `Efectivo`, `Divisas (USD)` y `Transferencia / Pago Móvil` quedan en `true`.
  - SQL compatible con SQLite y PostgreSQL: usar `LOWER("Name") LIKE '%...%'`, nunca `ILIKE` ni sintaxis exclusiva de un proveedor.
  - Actualizar el seed inicial (`SalesDbContext.HasData` y `MonetaryPaymentMethodSeeder`) aplicando la misma regla: Efectivo/Cash y Transferencia/Pago Móvil en `true`; Tarjeta/Card y Punto de Venta en `false`.
  - Verificar `dotnet ef migrations has-pending-model-changes` vacío, y compatibilidad con SQLite (`EnsureCreated`) y PostgreSQL 18.
- **S3 (Backend · validación autoritativa de vueltos).** En `SalesService.Checkout.Change.cs` (y `CheckoutCalculationService.cs` si allí se validan tramos) rechazar cualquier tramo de vuelto cuyo método tenga `AllowForChange == false`, con error de dominio claro en español (400/409):
  - Mensaje exacto: `El método de pago '{name}' no está habilitado para entregar vueltos.`
  - Cubre tanto `ChangeLegs` explícitos como la ruta automática de efectivo local. En `HoldOrders` no aplica: se verificó que no acepta `ChangeLegs`.
  - Confirmar que los cobros entrantes normales (`SalePayments`) NUNCA se bloquean por estas banderas.
- **S4 (Backend · validación autoritativa de devoluciones/reembolsos).** En `SalesReturnService.CashRefund.cs` / `SalesReturnService.Execution.cs` (y en `CustomerCreditService.Advances.cs` cuando la devolución de anticipo selecciona/entrega un método de pago), rechazar cualquier reembolso cuyo método tenga `AllowForRefund == false`:
  - Mensaje exacto: `El método de pago '{name}' no está habilitado para devoluciones o reembolsos.`
  - Los pagos entrantes de un cambio por mercancía no son reembolsos: no bloquean.
- **S5 (Backend · tests y PostgreSQL 18).** Probar:
  - CRUD de `PaymentMethod` persistiendo y actualizando `AllowForChange` / `AllowForRefund` de forma independiente.
  - Rechazo en servidor al entregar vuelto con método `AllowForChange == false` (ej. BioPago/Tarjeta) y reembolso con `AllowForRefund == false`; éxito cuando están en `true`.
  - Migración + backfill en la lane PostgreSQL 18 real (`scripts/test-postgres-lane.ps1`): Efectivo/Divisas/Pago Móvil en true; Tarjeta/BioPago/Punto/TDD/TDC/POS en false.
- **S6 (WPF · mapeo cliente).** Mapear `AllowForChange` y `AllowForRefund` en los DTOs/servicios cliente de métodos de pago (`Desktop.Client.Core/Services/IPaymentService.cs`, `Desktop.Client.Core/Models/RefundPayoutClientModels.cs` y servicios asociados).
- **S7 (WPF · configuración).** En la vista/modal de gestión de Métodos de Pago (crear y editar) agregar dos toggles claros e independientes: `Permitir para vueltos` y `Permitir para devoluciones`; mostrar pills/indicadores compactos en la lista para ver la configuración de un vistazo. Los toggles persisten vía `PaymentMethodService` (comandos en `SettingsViewModel` con revert ante error, igual que los existentes).
- **S8 (WPF · filtro de vueltos).** En `ChangeDistributionViewModel.cs` / XAML filtrar los métodos del combo estrictamente por `IsActive && AllowForChange` (conservando el filtro de moneda existente). Mantener intacta la restricción de `IsCashOperationsLocked` para métodos `IsCash == true` (hoy se aplica aguas arriba en `CheckoutViewModel.SelectablePaymentMethods`): no debilitarla ni duplicarla de forma inconsistente. Si no hay métodos habilitados, mostrar aviso claro y deshabilitar agregar/confirmar.
- **S9 (WPF · filtros de devolución/reembolso).** En `RegisterReturnViewModel`, `CreditReceivablesViewModel` y la devolución de anticipos (si elige método) filtrar los métodos seleccionables por `IsActive && AllowForRefund`, componiendo con `IsCashOperationsLocked` cuando el flujo tenga acceso a ese estado.
- **S10 (WPF · tests).** Verificar:
  - `ChangeDistributionViewModel`: BioPago/Tarjeta con `AllowForChange = false` no aparecen; Efectivo/Divisas/Pago Móvil sí.
  - Filtrado en devoluciones por `AllowForRefund`.
  - Guardado de ambos toggles desde el ViewModel de Métodos de Pago.
- **S11 (Web · configuración).** En la pantalla/modal de Métodos de Pago de Web agregar los dos toggles independientes `Permitir para vueltos` y `Permitir para devoluciones` (crear y editar) y badges discretos en la tabla/tarjetas, 1:1 con WPF. Persistir ambos campos vía el cliente de API.
- **S12 (Web · filtro de vueltos).** En `ChangeDistributionModal.jsx` filtrar opciones estrictamente por `isActive && allowForChange` (respetando `isCashOperationsLocked` para métodos físicos, que ya compone `filterChangeMethods`) y mostrar un estado vacío claro si ningún método aplica.
- **S13 (Web · filtros de devolución/reembolso).** En `RegisterReturnModal.jsx` (y modales de reembolso de crédito/anticipo que elijan método de devolución) filtrar opciones estrictamente por `isActive && allowForRefund`, respetando `isCashOperationsLocked`.
- **S14 (Web · tests).** Cubrir persistencia de ambos switches en Métodos de Pago, exclusión de métodos con `allowForChange: false` en `ChangeDistributionModal` y exclusión de métodos con `allowForRefund: false` en `RegisterReturnModal`.
- **S15 (Compuerta secuencial final).** Al terminar los tres frentes, ejecutar en orden y sin paralelismo:
  1. `dotnet build CommandCenter.slnx -c Release` → 0 warnings / 0 errors.
  2. `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000` → 0 failed, 0 skipped.
  3. `pwsh scripts/test-postgres-lane.ps1` → 0 failed, 0 skipped en PostgreSQL 18 real.
  4. `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint` (0/0), `npm --prefix Web.Frontend run build` y `npm --prefix Web.Frontend run test:e2e` → 0 failed.
  5. `pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/pilot-e2e/run-pilot-e2e.ps1` → `PASS=15, FAIL=0, MANUAL_HARDWARE=2` y 0 BDs temporales.
  Reportar: migración creada, archivos tocados, conteos exactos por compuerta y `git status` sin archivos protegidos modificados.
- **S16 (Restricciones).** Sin paquetes nuevos y sin commits automáticos. No romper `scripts/pilot-e2e/*`, `Web.Frontend/e2e/pilot-counter-script.spec.js` ni `tests/PilotUiAutomation/*` (no se editan). No afectar cobros normales ni debilitar `IsCashOperationsLocked`.
- **S17 (Compatibilidad con el guard existente `AllowsRefundPayout`).** Decisión de diseño: `AllowForChange` es independiente. `AllowForRefund` se compone con el guard previo `AllowsRefundPayout` (AND) en los flujos de reembolso: se agrega la nueva validación/filtro sin eliminar la existente, de modo que la seguridad de reembolsos de dinero nunca se debilita y el contrato de `scripts/pilot-e2e/seed-pilot.mjs` sigue vigente. La validación nueva se evalúa primero para que un método con ambas banderas falsas produzca el mensaje nuevo. En los clientes, un payload sin el campo nuevo se interpreta como `true` (valor por defecto de la entidad/DB), pero un `false` explícito siempre excluye. Supuesto: el usuario no pidió retirar `AllowsRefundPayout`.

## Tasks

- [x] T1 Backend (Agente A) · S1-S5, S17 · route: delegated · surfaces: `Sales.Module` (entidad, DbContext, DTOs, servicios de checkout/devolución/crédito, seeder, migraciones), `Backend.API/Controllers/PaymentMethodsController.cs`, tests backend en `CommandCenter.Tests` · status: completed · evidence: migración `20261219130654_AddPaymentMethodChangeRefundFlags`; NoDocker 7048 descubiertas / 12 lotes PASS; Postgres 175 descubiertas / 2 lotes PASS
- [x] T2 WPF (Agente B) · S6-S10, S17 · route: delegated · surfaces: `Desktop.Client.Core`, `Desktop.Client`, tests WPF en `CommandCenter.Tests` · status: completed · evidence: NoDocker 12/12 PASS; tests `WpfPaymentMethodChangeRefundFlagsTests` y `WpfChangeDistributionAllowForChangeTests`
- [x] T3 Web (Agente C) · S11-S14, S17 · route: delegated · surfaces: `Web.Frontend/src` · status: completed · evidence: `npm test` 1754 pass / 0 fail / 0 skipped; lint 0/0; build OK; e2e 7 passed / 2 capturas skipped / 0 failed
- [ ] T4 Compuerta secuencial final · S15 · route: inline (parent) · status: partial · evidence: build 0 warnings/0 errors; NoDocker 12/12; Postgres 2/2; Web OK; pilot e2e BLOQUEADO por un `Backend.API` elevado preexistente (PID 11924) que ocupa el puerto 5000 y no puede detenerse desde esta sesión (acceso denegado; el propio script del pilot intenta liberarlo y también falla)

## Log

- **L1 (pedido original del usuario, verbatim):**

  > OBJETIVO GENERAL (MÉTODOS CONFIGURABLES PARA VUELTOS Y DEVOLUCIONES)
  > Hacer configurable por cada `PaymentMethod` qué métodos están habilitados para entregar **vueltos (`AllowForChange`)** y cuáles para **devoluciones/reembolsos (`AllowForRefund`)** en **Backend**, **WPF** y **Web**, aplicando validación autoritativa en servidor, sin afectar cobros normales ni romper bloqueos operativos (`IsCashOperationsLocked`), `scripts/pilot-e2e/*`, `Web.Frontend/e2e/pilot-counter-script.spec.js` ni `tests/PilotUiAutomation/*`. Sin paquetes nuevos ni commits automáticos.
  >
  > 1. Backend — Agente A (`Sales.Module`, `Backend.API`, `CommandCenter.Tests`)
  > - **Modelo y Migración EF (`dotnet ef`, aditiva):**
  >   - Agregar `bool AllowForChange { get; set; } = true;` y `bool AllowForRefund { get; set; } = true;` en `PaymentMethod`, su configuración EF y DTOs de lectura/creación/edición (`PaymentMethodDto`, `CreatePaymentMethodRequest`, `UpdatePaymentMethodRequest`).
  >   - Generar 1 migración EF aditiva con default `true` y un `Sql(...)` de backfill seguro sobre filas existentes que ponga `AllowForChange = false` y `AllowForRefund = false` cuando `"IsCash" = false` y el nombre contenga `tarjeta`, `biopago`, `punto`, `tdd`, `tdc` o `pos` (dejando `Efectivo`, `Divisas (USD)` y `Transferencia / Pago Móvil` en `true`). Actualizar también el seed inicial para aplicar la misma regla.
  >   - Verificar `dotnet ef migrations has-pending-model-changes` vacío y compatibilidad en SQLite (`EnsureCreated`) y PostgreSQL 18.
  > - **Validación autoritativa en servidor (cero bypass):**
  >   - En `SalesService.Checkout.Change.cs` / `CheckoutCalculationService.cs` (y `HoldOrders` si acepta `ChangeLegs`): rechazar con error de dominio claro en español (`400`/`409`) cualquier tramo de vuelto cuyo método tenga `AllowForChange == false` (`"El método de pago '{name}' no está habilitado para entregar vueltos."`).
  >   - En `SalesReturnService.CashRefund.cs` / `SalesReturnService.Execution.cs` (y reembolsos de anticipo de cliente en `CustomerCreditService.Advances.cs` si selecciona método de pago): rechazar con error claro cualquier reembolso cuyo método tenga `AllowForRefund == false` (`"El método de pago '{name}' no está habilitado para devoluciones o reembolsos."`).
  >   - Confirmar que cobros entrantes normales (`SalePayments`) nunca se bloqueen por estas banderas.
  > - **Tests Backend y PostgreSQL 18:**
  >   - Probar CRUD de `PaymentMethod` persistiendo y actualizando `AllowForChange` / `AllowForRefund` independientemente.
  >   - Probar rechazo en servidor al intentar entregar vuelto con método `AllowForChange == false` (ej. BioPago/Tarjeta) y reembolso con `AllowForRefund == false`, y éxito cuando están en `true`.
  >   - Confirmar migración + backfill en `test-postgres-lane.ps1` (PostgreSQL 18 real).
  >
  > 2. WPF — Agente B (`Desktop.Client.Core`, `Desktop.Client`, tests WPF en `CommandCenter.Tests`)
  > - **Configuración en Métodos de Pago:**
  >   - Mapear `AllowForChange` y `AllowForRefund` en los DTOs/servicios cliente de métodos de pago.
  >   - En la vista/modal de gestión de Métodos de Pago (crear y editar), agregar dos toggles claros e independientes: **`Permitir para vueltos`** y **`Permitir para devoluciones`**, y mostrar pills/indicadores compactos en la lista para ver la configuración de un vistazo.
  > - **Filtrado en modales operativos:**
  >   - En `Distribuir vuelto` (`ChangeDistributionViewModel.cs` / XAML): filtrar los métodos del combo estrictamente por `IsActive && AllowForChange` (manteniendo intacta la restricción de `IsCashOperationsLocked` para métodos `IsCash == true`). Si no hay métodos habilitados, mostrar aviso claro y deshabilitar agregar/confirmar.
  >   - En los flujos de devolución / reembolso (`RegisterReturnViewModel`, `CreditReceivablesViewModel` y reembolso de anticipos si aplica): filtrar los métodos seleccionables por `IsActive && AllowForRefund` (componiendo con `IsCashOperationsLocked`).
  > - **Tests WPF:**
  >   - Verificar filtrado en `ChangeDistributionViewModel` (BioPago/Tarjeta con `AllowForChange = false` no aparecen; Efectivo/Divisas/Pago Móvil sí), filtrado en devoluciones (`AllowForRefund`) y guardado de ambos toggles en el ViewModel de Métodos de Pago.
  >
  > 3. Web — Agente C (`Web.Frontend/src/**`)
  > - **Configuración en Métodos de Pago:**
  >   - En la pantalla/modal de gestión de Métodos de Pago en Web, agregar los dos toggles independientes **`Permitir para vueltos`** y **`Permitir para devoluciones`** (crear y editar) y badges discretos en la tabla/tarjetas (1:1 con WPF).
  > - **Filtrado en modales operativos:**
  >   - En `ChangeDistributionModal.jsx`: filtrar opciones estrictamente por `isActive && allowForChange` (respetando `isCashOperationsLocked` para métodos físicos) y mostrar estado vacío claro si ningún método aplica.
  >   - En `RegisterReturnModal.jsx` (y modales de reembolso de crédito/anticipo que elijan método de devolución): filtrar opciones estrictamente por `isActive && allowForRefund` (respetando `isCashOperationsLocked`).
  > - **Tests Web:**
  >   - Cubrir persistencia de ambos switches en Métodos de Pago, exclusión de métodos con `allowForChange: false` en `ChangeDistributionModal` y exclusión de métodos con `allowForRefund: false` en `RegisterReturnModal`.
  >
  > 4. Delegación Final
  > - Despachar los 3 subagentes en paralelo con propiedad de archivos disjunta (`Backend` → A, `WPF` → B, `Web` → C; sin correr builds ni tests en paralelo).
  > - Ejecutar compuerta secuencial completa al terminar:
  >   1. `dotnet build CommandCenter.slnx -c Release` (`0 warnings / 0 errors`)
  >   2. `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000` (`0 failed, 0 skipped`)
  >   3. `pwsh scripts/test-postgres-lane.ps1` (`0 failed, 0 skipped` en PostgreSQL 18 real)
  >   4. `npm --prefix Web.Frontend test`, `lint` (`0/0`), `build` y `test:e2e` (`0 failed`)
  >   5. `pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/pilot-e2e/run-pilot-e2e.ps1` (`PASS=15, FAIL=0, MANUAL_HARDWARE=2`, `0` BDs temporales)
  > - Reportar migración creada, archivos tocados, conteos exactos por compuerta y confirmar `git status` sin archivos protegidos modificados.

- **L2 (decisión de arquitectura, 2026-12-19):** `AllowForRefund` se compone con `AllowsRefundPayout` (AND) en vez de reemplazarlo, para no debilitar el guard de reembolsos de dinero existente ni el contrato del pilot (S17). `AllowForChange` es independiente. En clientes, campo ausente = `true` (default de la entidad); `false` explícito siempre excluye.
- **L3 (línea base, 2026-12-19):** rama `V0.15`, `git status` limpio, sin cambios previos.
- **L4 (plan de ejecución):** tres workers `gentle-ai-worker` en paralelo con superficies disjuntas (T1-T3); sin `dotnet build/test` ni suites en los workers durante la fase paralela (restricción del usuario). El agente A puede ejecutar únicamente `dotnet ef` (generación de migración y `has-pending-model-changes`). La compuerta completa T4 corre secuencialmente después, en el padre.
- **L5 (corrección, 2026-12-19):** la primera migración generada usaba `HasDefaultValue(true) + HasSentinel(true)` en el modelo; EF omitía el `false` explícito del seed en `EnsureCreated` y el test SQLite de `Card` lo observó con `AllowForRefund=True`. Se quitó el default del modelo (se conserva en `AddColumn defaultValue: true` de la migración), se regeneró la migración como `20261219130654` con el `UpdateData` correcto y el backfill portable `LOWER("Name") LIKE`, y `has-pending-model-changes` quedó vacío.
- **L6 (corrección, 2026-12-19):** fixtures que convergían por Id el seed `Card` (banderas false) a métodos de efectivo heredaban `AllowForChange=false`: se restauran las banderas en `Lote6ReconciliationUnitTests`, `Lote4FinancialSecurityUnitTests`, en el seed PostgreSQL de `TestDatabaseFactory` (consciente de columnas para cortes de migración previos) y en `EnableElectronicPayoutAsync`.
- **L7 (corrección, 2026-12-19):** `PostgresCashSessionConcurrencyTests.SetOperationalLockAndClose_...` fallaba de forma determinista por una carrera preexistente (`CashDrawerSession:Modified`, xmin) entre el cierre y el lock operativo: el advisory lock serializa la sección crítica pero la instancia rastreada conservaba el `xmin` viejo (el identity map devolvía la entidad cacheada). En `CashDrawerService.OpeningClosing.cs` se descarta la instancia y se recarga fresca tras el lock; la clase completa pasa 4/4.
- **L8 (compuerta, 2026-12-19):** build Release 0 warnings / 0 errors; NoDocker 12/12 lotes PASS (0 failed, 0 skipped); Postgres 18 real 2/2 lotes PASS (0 failed, 0 skipped); Web test 1754 pass / 0 fail / 0 skipped, lint 0/0, build OK, e2e 7 passed / 2 skipped / 0 failed.
- **L9 (bloqueo, 2026-12-19):** el pilot e2e no puede arrancar: un `Backend.API` preexistente y elevado (PID 11924) ocupa `[::]:5000`; el script del pilot lo intenta detener al inicio y falla por acceso denegado, igual que esta sesión. Se necesita que el usuario cierre ese proceso o ejecute el pilot con privilegios suficientes; no se modificó ningún archivo protegido.
- **L10 (corrección de upgrade, 2026-12-19):** el arranque real contra una base ya migrada con la primera versión de la migración (mismo esquema, otro Id) fallaba con `42701: ya existe la columna «AllowForChange»`. La migración `20261219130654` ahora es idempotente en Npgsql (`ADD COLUMN IF NOT EXISTS`, `ALTER COLUMN ... SET DEFAULT TRUE`), conserva `AddColumn` para otros proveedores y normaliza de forma idempotente (todo `true` salvo tarjeta/POS electrónicos no-efectivo). Verificado sobre un clúster PostgreSQL 18 real: base migrada al corte anterior + columnas agregadas con default `false` + fila de historia de la migración vieja → la migración aplica sin error, deja `Cash` true/true, `Card` false/false y default `true`; `PaymentMethodChangeRefundFlagsPostgresTests` y `PostgresMigrationLaneTests` pasan 2/2; build Release 0 warnings / 0 errors.
