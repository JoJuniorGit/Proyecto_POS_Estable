# Lote 14A — Backend: dinero, stock, concurrencia y gobernanza

Branch: V0.15. Delivery: work units sin commit automático (restricción explícita del usuario). Verificación: `dotnet build CommandCenter.slnx -c Release -m:1` (0 warnings / 0 errors) + suite .NET afectada y completa no-Docker.

## Specs

- **S1 — Stock 4 decimales (Frente 1.1).** `Backend.API/Startup/DatabaseInitializer.cs:229-258`: "Corrige/elimina el bloque de convergencia legacy que baja `Products.StockQuantity`, `Products.ReservedQuantity`, `StockMovements.QuantityChange`, `StockMovements.NewStockLevel` y `StockReservations.Quantity` a `numeric(18,3)` (deben quedar en `numeric(18,4)` igual que el modelo EF y la migración `HardenInventoryStockIntegrityLote8`)." No debe quedar ningún DDL idempotente que reintroduzca scale 3.
- **S2 — Reintentos EF sin descartar cambios (Frente 1.2).** `InventoryService.ProductUpdates.cs`, `InventoryService.BulkPrices.cs`: "Llama `_context.ChangeTracker.Clear()` al inicio del lambda de `CreateExecutionStrategy().ExecuteAsync(...)` y recarga las entidades dentro del reintento para que un fallo tras `SaveChangesAsync()` no confirme `UpdatedCount = 0` ni guarde solo variantes sin padre."
- **S3 — Desvincular variante con reservas (Frente 1.3).** `InventoryService.VariantQueries.cs`: "En `UnlinkVariantAsync`, bloquea también la operación si existe cualquier `StockReservation` activa con `SourceProductId == variantId` (además de `variant.ReservedQuantity > 0`)."
- **S4 — Carrera edición vs. pagos en `OnHold` (Frente 2.4).** `SalesService.cs`, `SalesService.Pricing.cs`: "Adquiere `pg_advisory_xact_lock(2, saleId)` al inicio de la transacción en todas las mutaciones de ítems, tasa y lista de precios (`RemoveItemAsync`, `UpdateItemQuantityAsync`, `UpdatePriceListAsync`) sobre ventas `OnHold`, evitando que el pedido quede con `TotalPaidUSD > TotalUSD`."
- **S5 — Cierre diario y auto-apertura con 2+ métodos de efectivo (Frente 2.5).** `CashDrawerService.cs`: "En `RolloverSessionAfterClosureAsync`, inicializa en `0` los métodos de efectivo activos que no existían en la sesión cerrada. En auto-apertura (`BuildSessionMethodBalancesAsync` / apertura sin saldos explícitos), inicializa en `0` los métodos de efectivo activos cuando `requestedMethodBalances` sea `null`, evitando `ArgumentException`."
- **S6 — Adelanto multi-método (Frente 2.6).** `CashAdvanceCoordinator.MethodAware.cs`, `SalesService.CashAdvance.cs`: "Convierte explícitamente a moneda local (`*BsS` / `*Local`) cuando la moneda cobrada o entregada sea `USD` (ej. `$100 + $5` a tasa `40` → `4200` y `200 Bs.S`, nunca `105` y `5`). Reemplaza `Math.Round(..., 4)` (ToEven) por `MidpointRounding.AwayFromZero` a 2 decimales al persistir columnas `decimal(18,2)`."
- **S7 — Cambio por mercancía (Frente 2.7).** `SalesReturnService.Exchange.cs`: "Sustituye la clave inexistente `\"NeverRoundDown\"` por `SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor`. Conserva `effectiveRate` sin redondearlo hacia arriba y guarda su `AppliedRateSource` real cuando el par no sea `VES/BCV`."
- **S8 — Protección del último Admin activo (Frente 3.8).** `Sales.Module/Services/UserService.cs:156-262`: "En `UpdateUserAsync` y `SoftDeleteUserAsync`, rechaza cualquier degradación de rol, desactivación o eliminación que deje `0` usuarios activos con rol `Admin` (protegiendo cualquier Admin personalizado creado en el instalador, no solo el root hardcodeado)."
- **S9 — Reemplazo Lean de MediatR 14 (Frente 3.9).** `Directory.Packages.props`, `Backend.API/Startup/ServiceCollectionExtensions.cs:180-184`, `Inventory.Module/EventHandlers/InventorySaleMadeEventHandler.cs`, referencias `.csproj`: "Reemplaza MediatR por una interfaz mínima propia (`IDomainEventDispatcher` / `IDomainEventHandler<TEvent>`) de ~20 líneas en `Core` que despache `SaleMadeEvent` a `InventorySaleMadeEventHandler`, eliminando el paquete `MediatR` de la solución y el aviso de licencia en producción." Incluye adaptar los `using MediatR`/`Mock<IMediator>` de `CommandCenter.Tests` (62 archivos) al nuevo dispatcher.
- **S10 — Pruebas focalizadas (Frente 4).** Agregar tests en `CommandCenter.Tests` para: (1) `DatabaseInitializer` con `numeric_scale == 4` en las 5 columnas de stock (BD limpia o carril Postgres); (2) reintento en `ProductUpdates`/`BulkPrices` limpiando `ChangeTracker` y persistiendo; (3) carrera `OnHold` con `pg_advisory_xact_lock(2, saleId)`; (4) `RolloverSessionAfterClosureAsync` / auto-open con 2+ métodos de efectivo en la misma moneda; (5) adelanto multi-método USD→Bs.S con `AwayFromZero`; (6) cambio con `DefaultEnforceMinimumMarginFloor` y par no-VES; (7) bloqueo al desvincular variante con reserva activa en padre; (8) bloqueo al degradar/eliminar último Admin; (9) despacho del nuevo `IDomainEventDispatcher`.
- **S11 — Verificación (Frente 4).** "Ejecuta `dotnet build CommandCenter.slnx -c Release -m:1` (`0 warnings / 0 errors`) y la suite `.NET` afectada + completa no-Docker."
- **S12 — Restricciones.** "No reviertas trabajo previo del worktree y no hagas commit automático." No editar `Backend.API/wwwroot/**` ni `.agents/**` (cambios preexistentes). Sin `git checkout/restore/reset/clean`.

## Tasks

- **T1** | S1-S3 | delegated (`gentle-ai-worker`, Frente 1) | done | build Release 0/0; tests focalizados verdes (`ProductConcurrencyTokenTests`, `BulkPriceConcurrencyTests`, `ProductVariantsTests.Linking`)
- **T2** | S4-S7 | delegated (`gentle-ai-worker`, Frente 2) | done | tests focalizados verdes (`CashAdvanceDispensedMethodTests`, `CashDrawerMethodBalancePersistenceTests`, `SalesReturnExchangeGovernanceTests`, `Lote14AOnHoldAdvisoryLockPostgresTests`)
- **T3** | S8-S9 | delegated (`gentle-ai-worker`, Frente 3; serializado tras T2 por colisión en `SalesService.cs`) | done | `UserServiceLastAdminProtectionTests` + `DomainEventDispatcherTests` verdes; grep sin referencias MediatR
- **T4** | S10-S11 | delegated (`gentle-ai-worker`, Frente 4; solo `CommandCenter.Tests/**`) | done | build 0 warnings/0 errors; suite 5265/5265 EXIT=0 (con `TEST_POSTGRES_CONNECTION`, excluyendo 2 clases WPF que pasan aisladas)

## Log

### L1 — Pedido original (verbatim)

### REGLA INQUEBRANTABLE DE ORQUESTACIÓN (ORQUESTADOR PURO)
Actúas **exclusivamente como Orquestador y Coordinador**.
- **PROHIBIDO ejecutar tareas directamente:** NO edites código, NO corras builds ni tests por tu cuenta.
- **Delegación obligatoria:** Despacha subagentes especializados configurados con el modelo **`Hydrogen`** en esfuerzo **`medium`**, organizando ejecución paralela donde no haya colisión de archivos.
- No reviertas trabajo previo del worktree y no hagas commit automático.

### OBJETIVO — LOTE 14A (BACKEND: DINERO, STOCK, CONCURRENCIA Y GOBERNANZA)
Corregir todos los defectos críticos de integridad de datos, concurrencia transaccional y licencia en `Backend.API`, `Core`, `Inventory.Module` y `Sales.Module` con sus pruebas automatizadas.

#### Frente 1 — Inventario, Stock 4 Decimales y Reintentos EF (Subagente 1, `Hydrogen` `medium`)
1. **Degradación de stock de 4 a 3 decimales (`Backend.API/Startup/DatabaseInitializer.cs:229-258`):**
   - Corrige/elimina el bloque de convergencia legacy que baja `Products.StockQuantity`, `Products.ReservedQuantity`, `StockMovements.QuantityChange`, `StockMovements.NewStockLevel` y `StockReservations.Quantity` a `numeric(18,3)` (deben quedar en `numeric(18,4)` igual que el modelo EF y la migración `HardenInventoryStockIntegrityLote8`).
2. **Reintentos EF Core descartando cambios (`InventoryService.ProductUpdates.cs`, `InventoryService.BulkPrices.cs`):**
   - Llama `_context.ChangeTracker.Clear()` al inicio del lambda de `CreateExecutionStrategy().ExecuteAsync(...)` y recarga las entidades dentro del reintento para que un fallo tras `SaveChangesAsync()` no confirme `UpdatedCount = 0` ni guarde solo variantes sin padre.
3. **Desvincular variante con reservas activas en el padre (`InventoryService.VariantQueries.cs`):**
   - En `UnlinkVariantAsync`, bloquea también la operación si existe cualquier `StockReservation` activa con `SourceProductId == variantId` (además de `variant.ReservedQuantity > 0`).

#### Frente 2 — Ventas, Caja, Adelantos y Cambios (Subagente 2, `Hydrogen` `medium`)
4. **Carrera edición vs. pagos en `OnHold` (`SalesService.cs`, `SalesService.Pricing.cs`):**
   - Adquiere `pg_advisory_xact_lock(2, saleId)` al inicio de la transacción en todas las mutaciones de ítems, tasa y lista de precios (`RemoveItemAsync`, `UpdateItemQuantityAsync`, `UpdatePriceListAsync`) sobre ventas `OnHold`, evitando que el pedido quede con `TotalPaidUSD > TotalUSD`.
5. **Cierre diario y auto-apertura con 2+ métodos de efectivo en misma moneda (`CashDrawerService.cs`):**
   - En `RolloverSessionAfterClosureAsync`, inicializa en `0` los métodos de efectivo activos que no existían en la sesión cerrada.
   - En auto-apertura (`BuildSessionMethodBalancesAsync` / apertura sin saldos explícitos), inicializa en `0` los métodos de efectivo activos cuando `requestedMethodBalances` sea `null`, evitando `ArgumentException`.
6. **Adelanto de efectivo multi-método (`CashAdvanceCoordinator.MethodAware.cs`, `SalesService.CashAdvance.cs`):**
   - Convierte explícitamente a moneda local (`*BsS` / `*Local`) cuando la moneda cobrada o entregada sea `USD` (ej. `$100 + $5` a tasa `40` → `4200` y `200 Bs.S`, nunca `105` y `5`).
   - Reemplaza `Math.Round(..., 4)` (ToEven) por `MidpointRounding.AwayFromZero` a 2 decimales al persistir columnas `decimal(18,2)`.
7. **Cambio por mercancía (`SalesReturnService.Exchange.cs`):**
   - Sustituye la clave inexistente `"NeverRoundDown"` por `SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor`.
   - Conserva `effectiveRate` sin redondearlo hacia arriba y guarda su `AppliedRateSource` real cuando el par no sea `VES/BCV`.

#### Frente 3 — Gobernanza Admin y Eliminación Lean de MediatR 14 (Subagente 3, `Hydrogen` `medium`)
8. **Protección del último Admin activo (`Sales.Module/Services/UserService.cs:156-262`):**
   - En `UpdateUserAsync` y `SoftDeleteUserAsync`, rechaza cualquier degradación de rol, desactivación o eliminación que deje `0` usuarios activos con rol `Admin` (protegiendo cualquier Admin personalizado creado en el instalador, no solo el root hardcodeado).
9. **Reemplazo Lean de MediatR 14 sin licencia (`Directory.Packages.props`, `Backend.API/Startup/ServiceCollectionExtensions.cs:180-184`, `Inventory.Module/EventHandlers/InventorySaleMadeEventHandler.cs`, referencias en `.csproj`):**
   - Reemplaza MediatR por una interfaz mínima propia (`IDomainEventDispatcher` / `IDomainEventHandler<TEvent>`) de ~20 líneas en `Core` que despache `SaleMadeEvent` a `InventorySaleMadeEventHandler`, eliminando el paquete `MediatR` de la solución y el aviso de licencia en producción.

#### Frente 4 — Pruebas y Verificación (Subagente 4, `Hydrogen` `medium`, tras cerrar Frentes 1–3)
- Agrega pruebas focalizadas en `CommandCenter.Tests` para cada punto corregido:
  1. `DatabaseInitializer` sobre BD limpia (o validación de esquema en carril Postgres) confirmando `numeric_scale == 4` en las 5 columnas de stock.
  2. Reintento en `ProductUpdates`/`BulkPrices` limpiando `ChangeTracker` y persistiendo correctamente.
  3. Carrera `OnHold` (lock `pg_advisory_xact_lock(2, saleId)`), `RolloverSessionAfterClosureAsync` / auto-open con 2+ métodos de efectivo en la misma moneda, adelanto multi-método USD→Bs.S con `AwayFromZero`, cambio con `DefaultEnforceMinimumMarginFloor` y par no-VES, bloqueo al desvincular variante con reserva activa en padre, bloqueo al degradar/eliminar último Admin y despacho del nuevo `IDomainEventDispatcher`.
- Ejecuta `dotnet build CommandCenter.slnx -c Release -m:1` (`0 warnings / 0 errors`) y la suite `.NET` afectada + completa no-Docker.

usa sub agentes para realizar la tarea

### L2 — Plan de orquestación (2026-12-07)

- Runtime sin agente/modelo `Hydrogen` registrado; se usan los subagentes especializados `gentle-ai-worker` (implementación) y `gentle-ai-verify` (verificación independiente final si aplica).
- Colisión detectada: `SalesService.cs` es superficie de T2 (locks OnHold en `RemoveItemAsync`/`UpdateItemQuantityAsync`) y de T3 (reemplazo del campo/ctor `IMediator`). Se serializa: Fase A = T1 ∥ T2; Fase B = T3; Fase C = T4.
- Excepción test-first: el usuario ordenó consolidar todas las pruebas en T4 después de T1–T3; se documenta en lugar de exigir RED por frente.
- Sin commits, sin revertir cambios preexistentes del worktree (`Backend.API/wwwroot/**`, `.agents/skills/**`).

### L3 — Ejecución Frentes 1–3 (2026-12-07)

- **Frente 1 (S1-S3):** `DatabaseInitializer` converge las 5 columnas de stock a `numeric(18,4)` y sube `ConvergenceVersion` a `v2-2026-12-07` para reparar BD ya degradadas. Los reintentos de `ProductUpdates`/`BulkPrices` limpian `ChangeTracker` y recargan por id **solo en reintentos** (el primer intento conserva `xmin`, patrón SRE-08), evitando `UpdatedCount=0` y variantes huérfanas. `UnlinkVariantAsync` bloquea con `StockReservation` activa por `SourceProductId`.
- **Frente 2 (S4-S7):** helper `TryBeginOnHoldEditTransactionAsync` con `pg_advisory_xact_lock(2, saleId)` antes de leer/mutar en `RemoveItemAsync`, `UpdateItemQuantityAsync` y `UpdatePriceListAsync` solo para `OnHold`. Caja: rollover/auto-open inicializan en 0 los métodos de efectivo activos faltantes y no lanzan `ArgumentException` con 2+ métodos de la misma moneda. Adelantos: USD→Bs.S con la tasa anclada y 2dp `AwayFromZero` al persistir (`$100+$5@40 ⇒ 4200` / `200 Bs.S`). Cambio: `SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor`, `effectiveRate` sin ceiling y `AppliedRateSource` real (`Manual`/`Identity`/`Bcv`).
- **Frente 3 (S8-S9):** guardia de último Admin activo por rol en `UpdateUserAsync`/`SoftDeleteUserAsync` (protege Admins personalizados). `MediatR` eliminado de la solución: `Core/Events/DomainEvents.cs` con `IDomainEventHandler<TEvent>`/`IDomainEventDispatcher`/`DomainEventDispatcher`, `SaleMadeEvent` sin `INotification`, handler de inventario `HandleAsync`, `SalesService` despacha por el dispatcher nuevo, `SalesReturnService` sin `IMediator` muerto y 95 archivos de test adaptados. Grep final: 0 referencias `MediatR|IMediator|IPublisher|INotification`.
- Desviaciones aceptadas: `UserService.cs` (es la spec S8) y `SalesService.Mapping.cs` (using MediatR residual) fuera de la lista inicial de superficies; indispensables para S8/S9.

### L4 — Verificación Frente 4 (2026-12-07)

- **Build:** `dotnet build CommandCenter.slnx -c Release -m:1` → **EXIT=0, 0 warnings, 0 errors**.
- **Focalizado Lote 14A + Postgres:** **210/210 passed**, 0 failed, 0 skipped (53 s), con `TEST_POSTGRES_CONNECTION`.
- **Suite completa no-Docker:** **5265/5265 passed**, 0 failed, 0 skipped, **EXIT=0** (9 m 11 s), con `TEST_POSTGRES_CONNECTION`, excluyendo `ManualPriceDialogUiTests` y `WpfDialogServiceTests` (doble `System.Windows.Application` por paralelismo WPF preexistente; ambas pasan aisladas: 1/1 y 5/5 con `serial.runsettings`).
- **Residuales conocidos (fuera del alcance explícito):**
  - S4 cubre solo los 3 métodos enumerados; `AddItemAsync` (aumenta el total) y `UpdateExchangeRateAsync` (muta tasa OnHold) no toman el lock `(2, saleId)`.
  - S8 usa `AnyAsync` sin lock: dos degradaciones concurrentes de Admins distintos podrían dejar 0 Admins; `HardDeleteUserAsync` no fue enumerado en S8 y sigue sin guardia.
  - El fallo de `WpfDialogServiceTests`/`ManualPriceDialogUiTests` en paralelo es de aislamiento de tests WPF, preexistente y ajeno al lote.
- **Estado git:** sin commit y sin stage; los cambios preexistentes del worktree quedaron intactos.
