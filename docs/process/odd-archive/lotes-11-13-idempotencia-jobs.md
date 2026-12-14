# Lotes 11–13 — Transaccionalidad, jobs, idempotencia Web y Desktop

Objetivo: implementar los Lotes 11, 12, 13A y 13B de `docs/Lotes365.txt` (líneas 373–568), sin commits automáticos, sin revertir trabajo previo y con un único pase de verificación/review al final.
Branch: `V0.15`. Delivery: sin commit/push (instrucción explícita). Runners: `dotnet build CommandCenter.slnx -c Release -m:1`, `dotnet test`, `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint`. PostgreSQL 18 local: `Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=123456` vía `TEST_POSTGRES_CONNECTION` (el carril crea bases aisladas).

## Specs

### S1 — Lote 11.1 [CRÍTICO] Consumo de tokens e idempotencia en la misma transacción
En los 5 flujos protegidos (`AddItemAsync`, `CompleteCreditSaleAsync`, `PettyCash` alta/cancelación, `ExecuteReturnAsync` y `RefundAdvanceCashAsync`):
- Verificar el replay de `IdempotencyKey` **antes** de intentar consumir el token de autorización (evitar `403 AlreadyConsumed` en reintentos de red tras commit).
- Mover el consumo condicional (`TryConsumeAsync`) y la persistencia de `IdempotentRequests` **dentro de la misma transacción de `SalesDbContext`** que la mutación financiera: un rollback por concurrencia/validación jamás quema la aprobación del supervisor y un commit financiero jamás deja el token sin consumir ni la idempotencia sin guardar.
- Alcance: `SalesController*.cs`, `PettyCashController.cs`, `SalesReturnsController.cs`, `CustomerCreditController.cs` y sus servicios en `Sales.Module`.

### S2 — Lote 11.2 [ALTA] Auditoría append-only e inmutabilidad de `ConsumedAt`
- En `TryConsumeAsync`: insertar una fila en la tabla append-only `AuthorizationAudits` registrando el consumo del token dentro de la misma transacción que actualiza `ConsumedAt`.
- Migración PostgreSQL con trigger `BEFORE UPDATE` sobre `"AuthorizationRequests"` que solo permita transicionar `"ConsumedAt"` de `NULL` a un timestamp (bloquear limpiarlo o modificarlo una vez consumido).

### S3 — Lote 11.3 [MEDIA] Barrido, replay a supervisores y limpieza Lean (~180–220 líneas)
- `AuthorizationService.ExpireStaleAsync` / `AuthorizationExpiryJob`: cerrar con estado terminal y auditoría las solicitudes `Approved` con `ConsumedAt IS NULL` y `ResolvedAt + tokenTtl` vencido.
- Exponer `GET /api/authorizations/pending` (solo `Admin,Manager`) y/o replay en `AuthorizationHub.OnConnectedAsync` para supervisores que se conectan tarde.
- Consolidar métodos repetidos `Create*Async` / `Consume*Async` en `AuthorizationCoordinator.cs` y `MapCurrent*Async` en `AuthorizationService.cs`.
- Helper compartido de tracking de conexiones entre `AuthorizationHub.cs` y `ExchangeRateHub.cs`, podando diccionarios vacíos en `OnDisconnectedAsync`.
- Broadcasts de ventas en `ExchangeRateHub` solo a grupos no-`Driver`.
- Verificar con grep si la ruta `SaleCancellation` está sin uso real antes de eliminarla o documentarla.

### S4 — Lote 11: pruebas y verificación obligatoria
Pruebas reales contra PostgreSQL 18 (y unitarias):
1. Doble consumo paralelo real del mismo token en PostgreSQL (exactamente 1 gana).
2. Rollback de negocio (saldo/concurrencia) deja el token sin quemar; reintento con mismo `Idempotency-Key` tras commit exitoso devuelve replay limpio (nunca `403`).
3. Trigger de PostgreSQL rechaza `UPDATE "AuthorizationRequests" SET "ConsumedAt" = NULL` tras consumo y verifica la fila de consumo en `AuthorizationAudits`.
4. El barrido cierra aprobaciones no consumidas vencidas y `GET /api/authorizations/pending` entrega solicitudes vigentes a supervisores.
- Ejecutar `dotnet build CommandCenter.slnx -c Release -m:1` (0 warnings / 0 errors), suite `.NET`, `npm test` y reportar líneas netas eliminadas.

### S5 — Lote 12.1 [CRÍTICO] BCV, fecha valor, tasa manual, pico y lock compartido
- Parser venezolano en `BcvScraperService.cs:106`: eliminar separadores de miles `.` antes de convertir la coma decimal `,` a `.`; verificar `"911,6243" -> 911.6243`, `"1.050,45" -> 1050.45`, `"1,050"` manejado inequívocamente según el formato de la fuente, sin producir jamás `1.05`.
- `Fecha Valor`: parsear la fecha efectiva del BCV y respetar la fecha efectiva de DolarApi; almacenar la tasa bajo su fecha efectiva real; **nunca** sobrescribir la fila de `venezuelaToday` con una tasa de fecha futura (fines de semana o publicación vespertina 4–5 PM). Confirmar que las consultas de tasa activa filtren `Date <= venezuelaToday`.
- `IsManualOverride` (o `Source`) en `ExchangeRateHistory` con migración default `false`; el job automático omite fechas marcadas manuales por un Admin.
- Guardia de variación relativa: rechazar automáticamente saltos `> 25%` contra la última tasa persistida, registrando alerta clara, salvo confirmación manual de Admin.
- Aplicar el mismo advisory lock de `BcvExchangeRateJob` en `POST /api/exchange-rate/sync-bcv` y eliminar las utilidades duplicadas `IsValidRate`/`RoundExchangeRateCeiling` del job.

### S6 — Lote 12.2 [CRÍTICO] `CreditMoraJob` sin colisión de locks
- Grep de todos los `pg_advisory_xact_lock` y `pg_try_advisory_lock` antes de elegir número. **No usar `(4, 0)`** (SalesReturnService) **ni `(5, 0)`** (DailyClosureService); asignar clase libre dedicada (ej. `(9, 0)`).
- Evaluar y confirmar mora **por cliente** bajo `pg_advisory_xact_lock(3, customerId)` (mismo lock que `RegisterCreditPaymentAsync`), evitando: (a) pago concurrente que deje al día a un cliente suspendido por `xmin` sin cambio en `Customer`; (b) que un solo conflicto aborte el barrido completo por 6 horas.

### S7 — Lote 12.3 [CRÍTICO] `ServiceRestartCoordinator`
- `Volatile.Write(ref _isScheduled, 0)` en toda ruta de error/catch para no bloquear `POST /api/administration/restart` con `409 Conflict` permanente.
- Resolver `sc.exe` con `Path.Combine(Environment.SystemDirectory, "sc.exe")` (sin `PATH`).
- Si no existe `nssm.exe`, reemplazar `sc.exe stop` + `sc.exe start` consecutivos por un proceso desacoplado que espere estado `STOPPED` antes de `start` (o fallar limpiamente con error explícito si `nssm.exe` es requerido).

### S8 — Lote 12.4 [ALTA] `OutboxProcessorJob` e índices
- Lanzar excepción (reintento y `DeadLetter` tras 5 intentos) cuando `hubContext == null` o `EventType` desconocido, en vez de marcar `Processed`.
- Al reclamar filas `Dispatching` vencidas (`> 90s`), incrementar `RetryCount` (a `DeadLetter` en el máximo) para impedir bucles infinitos por poison pills.
- Dividir la consulta de reclamo (`Pending` vs `Dispatching` vencidas) y añadir índices parciales (`WHERE "Status" = 'Dispatching'` y `WHERE "Status" = 'Processed'`) para eliminar el full-scan cada 2 segundos.

### S9 — Lote 12.5 [MEDIA] Archiver e IdempotencyCleanup
- `StockMovementArchiverJob.cs` y `StockMovementArchive.cs`: copiar `CreatedAt = movement.CreatedAt` y `UpdatedAt = movement.UpdatedAt` en `FromStockMovement`; ejecutar `ArchiveOldRecordsAsync` una vez tras `StartupReadiness.WaitUntilReadyAsync` antes del `PeriodicTimer` de 24h; pasar `CancellationToken.None` a `RollbackAsync`, eliminar el `finally` redundante y hacer único `IX_StockMovements_Archive_OriginalMovementId` en `InventoryDbContext.cs` + migración.
- `IdempotencyCleanupJob.cs`, `SalesService.Checkout.cs:1140` y `SalesService.HoldOrders.cs:908`: respetar `Idempotency:TtlHours` en vez de `AddHours(24)`; usar `FOR UPDATE SKIP LOCKED` y parámetro `DateTime.UtcNow` (SQLite y Postgres, no `NOW()`); capturar `OperationCanceledException` en el `Task.Delay` inicial.

### S10 — Lote 12: pruebas y verificación obligatoria
Pruebas unitarias y contra PostgreSQL 18:
1. Parser BCV con `"911,6243"`, `"1.050,45"`, tasa futura (`Fecha Valor` mañana no pisa hoy), tasa manual protegida y rechazo de pico `> 25%`.
2. `CreditMoraJob` concurrente con `RegisterCreditPaymentAsync` y `SalesReturnService` (sin bloqueo `(4, 0)`, sin suspensión fantasma, sin abortar clientes restantes).
3. `ServiceRestartCoordinator` recuperando `_isScheduled` tras fallo.
4. `OutboxProcessorJob` enviando evento desconocido a `DeadLetter` y cortando bucle en `Dispatching` vencido.
5. `StockMovementArchiverJob` preservando `CreatedAt`/`UpdatedAt` y primera ejecución inmediata; `IdempotencyCleanupJob` borrando por lotes con `DateTime.UtcNow`; `SalesService` respetando `Idempotency:TtlHours`.
- Ejecutar `dotnet build CommandCenter.slnx -c Release -m:1` (0 warnings / 0 errors) y suite `.NET` completa.

### S11 — Lote 13A.1 Helper compartido con fingerprint
- `Web.Frontend/src/utils/idempotency.js` (~25 líneas): exportar `generateIdempotencyKey(prefix?)` y `createIdempotentAttemptHolder()` (`getKey(signature)`, `reset()`, `hasPendingKey()`).
- Misma `signature` (serialización determinística del payload) => misma clave; cambio de `signature` => clave nueva; `reset()` limpia clave y firma solo tras `2xx` confirmado o cierre/descarte explícito del modal.
- Eliminar copias ad-hoc en `salesApi.js`, `creditApi.js`, `customerCreditApi.js`, `pettyCashApi.js`, `salesReturnApi.js`, `PendingOrdersPage.jsx`, `CashDrawerOpenModal.jsx` y `CashDrawerCloseModal.jsx`; todos reutilizan `utils/idempotency.js`.

### S12 — Lote 13A.2 Devoluciones Fase 2, puente de autorización y CxC
1. `RegisterReturnModal.jsx`, `CheckoutModal.jsx:886`, `salesReturnApi.js`, `salesReturnAuthorization.js`, `AuthorizationProvider.jsx`: corregir el cableado roto de `authCtx?.requestAuthorizationAndWait` para usar **`startWait`**; alinear `salesReturnAuthorization.js` con `pettyCashAuthorization.js:170-185` llamando `startWait({ context, retry })` y verificando `outcome?.ok === true && authorizedResult`; en `RegisterReturnModal.jsx` mantener `createIdempotentAttemptHolder()` en `useRef`, congelar la clave **antes del primer intento** y pasarla en `requestOptions.idempotencyKey` en el intento inicial y en el reintento autorizado (incluido `AuthorizationWaitModal.retryExecution`), limpiando solo tras `2xx` o cierre del modal.
2. `CreditReturnModal.jsx:112-115`, `CreditPaymentModal.jsx:333`, `creditApi.js`: reemplazar el `null` por clic por `createIdempotentAttemptHolder()` con firma de payload, limpiando solo tras `2xx` o cierre del modal.

### S13 — Lote 13A.3 Cierre de turno y cierre de gaveta
1. `shiftApi.js:52-54`, `RegisterClosePage.jsx:172-208`, `shiftRecovery.js:1-4`: aceptar y enviar `Idempotency-Key` en `closeShift` con `createIdempotentAttemptHolder()` en `RegisterClosePage.jsx` (limpiar solo en `2xx` o al editar montos declarados), permitiendo recuperar el Reporte Z exacto vía `X-Cache-Lookup: HIT`.
2. `shouldRecoverClosedShift`: **nunca** recuperar ante `400` genérico de validación; solo ante conflicto explícito de cierre ya existente (`409` o mensaje/código inequívoco de cierre duplicado) **y** validar que el reporte de `GET /api/shifts/current/report` corresponda al turno/fecha actual y al usuario en sesión antes de mostrarlo como Z recuperado.
3. `CashDrawerCloseModal.jsx:58-68`: reiniciar clave y monto digitado **solo cuando `isOpen` pase a `true`**, nunca cuando `expectedCashBsS` se actualice por SignalR mientras el cajero escribe o reintenta.

### S14 — Lote 13A.4 Checkout contado, crédito y liquidación de pedidos guardados
1. `PendingOrdersPage.jsx:567-634`, `CheckoutModal.jsx:421-460,949-952`: en `PendingOrdersPage.jsx:632` agregar **`throw err;`** tras `setError(...)` para que `CheckoutModal` muestre el error dentro del modal y conserve `checkoutKeyHolderRef`; limpiar `abonoBatchKeysRef.current.delete(saleId)` al cerrar/descartar el modal (`handleCloseCheckout`) y asignarle firma de payload para rotar si el cajero cambia abonos tras un fallo; en `CheckoutModal.jsx` llamar `checkoutKeyHolderRef.current.reset()` en el `useEffect` cuando `isOpen` pase a `false` o cambie `activeSale?.id`.
2. `CheckoutModal.jsx:777-800`, `creditApi.js:104-116`: pasar `idempotencyKey: checkoutKeyHolderRef.current.getKey(payloadSignature)` a `completeCreditSale` en el intento inicial y en el reintento autorizado tras `403 CreditOverLimit`.

### S15 — Lote 13A.5 Locks síncronos, `apiFetch` y reconciliación post-timeout / `422`
- `submitLockRef = useRef(false)` con `if (submitLockRef.current) return; submitLockRef.current = true; try { ... } finally { submitLockRef.current = false; }` al inicio de los handlers de envío en `CheckoutModal.jsx`, `HoldSaleModal.jsx`, `RegisterClosePage.jsx`, `CashDrawerCloseModal.jsx`, `RegisterReturnModal.jsx`, `CreditReturnModal.jsx` y `CreditPaymentModal.jsx`.
- `Web.Frontend/src/services/api.js:267-287,341-346`: `timeoutMs` opcional por llamada (`45000` para `/complete`, `/complete-credit`, `/payments/batch`, `/sales-returns`, `/shifts/close`; `15000` para lecturas). Ante `TypeError` de `fetch`, 1 reintento automático (~1s) solo si `shouldRetry` lo permite (GET/DELETE o POST con `Idempotency-Key`). Mapear `TimeoutError`, `AbortError` y caída de red a `"Conexión interrumpida. Puede reintentar con seguridad sin duplicar la operación."`.
- Reconciliación tras timeout / `422`: en Checkout y Devoluciones, ante `422` o resultado incierto en reintento, consultar `GET /api/sales/{id}` / `GET /api/sales-returns/sales/{id}`; si ya está confirmado, completar el flujo de éxito (limpiar carrito, mostrar recibo/ticket, cerrar modal y resetear clave).

### S16 — Lote 13A.6 Pruebas obligatorias (`node:test`)
- Corregir la prueba artificial `Web.Frontend/src/services/salesReturnApi.test.js:122-165` para probar la forma real de producción (sin inyectar la clave) verificando que `RegisterReturnModal` + `salesReturnAuthorization` + `startWait` envían exactamente la misma `Idempotency-Key` en el intento inicial, tras `403` y tras timeout.
- Cobertura: (1) `CheckoutModal` contado/crédito/liquidación/cambio: reutiliza clave tras `TypeError`/timeout, rota al editar pagos o `isPendingPickup`, bloquea doble clic síncrono con `useRef`, completa cierre y limpieza de carrito ante `200 OK` con `X-Cache-Lookup: HIT`, y `PendingOrdersPage` relanza error preservando la clave y limpia `abonoBatchKeysRef` al cerrar. (2) `RegisterClosePage` + `shiftApi` + `shiftRecovery` + `CashDrawerCloseModal`: envía/reutiliza `Idempotency-Key`, rota al editar conteo, NO recupera en `400` de validación ni muestra Z de turnos viejos, y no borra clave/monto al cambiar `expectedCashBsS`. (3) `RegisterReturnModal` + `salesReturnAuthorization` + `AuthorizationProvider`: `startWait({ context, retry })`, preservación de clave en `403` + timeout + reintento y bloqueo síncrono de doble clic. (4) `CreditReturnModal` y `CreditPaymentModal`: reutilización tras corte de red, rotación al editar y bloqueo síncrono. (5) `api.js`: override `timeoutMs`, 1 reintento en `TypeError` solo con `Idempotency-Key` y mensaje en español.
- Ejecutar `npm --prefix Web.Frontend test` y `npm --prefix Web.Frontend run lint` (0 warnings / 0 errors), reportando conteo exacto de pruebas y balance neto de líneas eliminadas/consolidadas.

### S17 — Lote 13B.1 Helper `IdempotentAttemptKey`
- Crear `Desktop.Client.Core/Helpers/IdempotentAttemptKey.cs` (~25 líneas, thread-safe) con `GetOrCreate(string signature)`, `Reset()` y `CurrentKey`; misma firma => misma clave; firma distinta => nuevo `Guid`; limpiar solo tras `2xx` confirmado o cierre/cancelación explícita del diálogo.
- Reutilizar en `CashDrawerService`, `CheckoutViewModel`, `DailyClosureViewModel`, `RegisterReturnViewModel`, `CreditReturnDialogViewModel`, `CreditPaymentDialogViewModel` y `PosViewModel.Orders`.

### S18 — Lote 13B.2 Eliminar duplicaciones directas de dinero
1. `CheckoutViewModel.cs:957-971`, `ISalesService`/`SalesService.cs:243-259`: eliminar el `foreach` que envía un `POST /api/sales/{id}/payments` por pago con `Guid.NewGuid()` distinto; agregar `AddPaymentsBatchToHoldSaleAsync(int saleId, ..., string? idempotencyKey)` llamando al endpoint atómico existente `POST /api/sales/{id}/payments/batch` con una única clave fingerprinted del `CheckoutViewModel`.
2. `RegisterReturnViewModel.cs:477-514`, `CreditReturnDialogViewModel.cs:93-102`, `SalesReturnClientService.cs`: sacar `Guid.NewGuid()` de `ConfirmAsync`; usar `IdempotentAttemptKey` con firma de líneas/resolución/notas en ambos ViewModels, preservando la clave tras errores de red y en el reintento desde `AuthorizationWaitDialog`, limpiándola solo tras `2xx` o cancelación explícita.
3. `CreditPaymentDialogViewModel.cs:328,372`, `CashDrawerService.cs:161-183`: reemplazar el `Guid.NewGuid()` por clic en `CreditPaymentDialogViewModel.ConfirmAsync` por `IdempotentAttemptKey` (limpiar solo en `2xx` o cierre); aplicar `IdempotentAttemptKey`/`GetStableKey` en `CashDrawerService.AddTransactionAsync` para evitar movimientos manuales duplicados tras timeout.

### S19 — Lote 13B.3 Cierre Diario WPF
- `IDailyClosureClientService`/`DailyClosureClientService.cs:25-42`: parámetro opcional `string? idempotencyKey = null` en `CreateClosureAsync` (usarlo cuando venga informado).
- `DailyClosureViewModel.cs:687-742`: mantener `IdempotentAttemptKey` y **congelar `ClosureDate`** para el mismo intento de cierre (evitar que un nuevo `DateTime.UtcNow` en el clic #2 altere el hash del `DailyClosureController` y devuelva `422`), limpiando ambos solo tras `2xx` o `LoadExpectedTotalsAsync`.
- Ante `409 Conflict` (cierre ya registrado): hidratar `LastCreatedClosure`/recargar totales (`LoadExpectedTotalsAsync`) y publicar `ShiftClosedMessage` en lugar de dejar el terminal bloqueado con error crudo.
- Cablear `CanExecute = nameof(CanConfirmClosure)` (`!IsLoading && !IsSaved && DetailRows.Count > 0`) en `ConfirmClosureCommand`.

### S20 — Lote 13B.4 Checkout, crédito, precio manual y hold
- `CheckoutViewModel.cs:597,948-1056`, `CheckoutViewModel.Exchange.cs`, `SalesService.cs:751-771`: sustituir el manejo sin firma de `_currentIdempotencyKey` por `IdempotentAttemptKey` con firma de pagos/flags (eliminar el bucle `422` si el cajero edita montos tras error); pasar `_currentIdempotencyKey` en **ambas** llamadas a `CompleteCreditSaleAsync` (`FinalizeCreditSaleAsync` L1020 y `RunCreditOverLimitAuthorizationAsync` L1054) para replay tras `403 CreditOverLimit` en vez de `403 AlreadyConsumed`.
- `SalesService.cs:72-87,225-241`, `PosViewModel.Orders.cs:169,218-226,462`: agregar `string? idempotencyKey = null` a `AddItemAsync` y `HoldSaleAsync`; congelar una clave única por flujo de espera en `RunAuthorizationWaitFlowAsync` y una clave fingerprinted en `HoldOrderAsync` (limpiada en `2xx` o al cambiar el carrito).

### S21 — Lote 13B.5 `CanExecute`, `ResilienceHandler` y reconciliación
- `CanExecute = nameof(CanConfirm)` en `CreditPaymentDialogViewModel.ConfirmAsync` y `CreditReturnDialogViewModel.ConfirmAsync` (`!IsProcessing`).
- `ResilienceHandler.cs:68-166`, `App.xaml.cs:253-373`: `CancellationTokenSource` **por intento** dentro de `ResilienceHandler` (`20s` normal, `45s` cierre/devoluciones/checkout pesados), separado del `cancellationToken` del llamador, para que un socket semiabierto no congele 100s ni aborte el `Task.Delay` de reintento; acotar reintentos interactivos de POST con clave (máx. 2 reintentos rápidos) para no congelar la caja ni disparar falsamente el circuit breaker fatal.
- `CheckoutViewModel.cs:990-997`, `DailyClosureViewModel.cs`, `RegisterReturnViewModel.cs`: mostrar `"Cobro Cancelado"` **solo** si el usuario canceló explícitamente (`_cts?.IsCancellationRequested == true`); ante timeout/error de red (`TaskCanceledException`/`HttpRequestException`) mantener diálogo y clave intactos mostrando `"Conexión interrumpida. Puede reintentar con seguridad sin duplicar la operación."`.
- Reconciliación tras timeout / `422`: consultar `GET /api/sales/{id}` / `GET /api/sales-returns/sales/{id}`; si ya está completado/devuelto, ejecutar el flujo de éxito completo (cerrar modal, `SaleCompletedNotificationMessage`, ticket y limpiar clave).

### S22 — Lote 13B.6 Pruebas obligatorias (`xUnit`)
- Invertir `CommandCenter.Tests/Unit/ClientHttpContractTests.cs:810-841` (`DailyClosure_CreateClosureAsync_GeneratesFreshIdempotencyKeyPerLogicalCall`) para afirmar reutilización en reintentos con misma clave/payload y rotación al cambiar payload.
- `SalesReturnWpfTests.cs` y `CreditCheckoutUxTests.cs`: reemplazar `It.IsAny<string?>()` por igualdad estricta de `IdempotencyKey`.
- Agregar pruebas: (1) `CheckoutViewModel` contado, lote parcial (`/payments/batch`), crédito, `403` sobre-límite -> aprobar -> reintento, cambio, rotación por firma, `X-Cache-Lookup: HIT` cerrando modal + `SaleCompletedNotificationMessage`, y distinción timeout/cancelación. (2) `PosViewModel.Orders`: precio manual `403` -> aprobar -> reintento y `HoldSaleAsync` con misma clave. (3) `DailyClosureViewModel` + `DailyClosureClientService`: misma clave y `ClosureDate` congelado, rotación al editar, recuperación `409` con `ShiftClosedMessage` + recarga, `CanConfirmClosure` deshabilitado en carga y tras guardar. (4) `RegisterReturnViewModel`, `CreditReturnDialogViewModel`, `CreditPaymentDialogViewModel`, `SalesReturnClientService` y `CashDrawerService.AddTransactionAsync`: misma clave tras `HttpRequestException`/timeout, rotación al editar y `CanConfirm` bloqueado en ejecución. (5) `ResilienceHandler`: timeout por intento reintenta con idéntica `Idempotency-Key` sin abortar `Task.Delay` ni reportar cancelación de usuario.
- Ejecutar `dotnet build CommandCenter.slnx -c Release -m:1` (0 warnings / 0 errors) y la suite afectada + completa no-Docker (`ClientHttpContractTests`, `Phase5ClientResilienceTests`, `SalesReturnWpfTests`, `DailyClosure*`, `Checkout*`, `Credit*`), reportando conteo exacto de pruebas y balance neto de líneas.

### S23 — Condiciones globales
- Sin commit automático en ningún lote.
- No revertir trabajo previo del worktree.
- No modificar `Web.Frontend` desde 13B ni `Desktop.Client*` desde 13A; no tocar lógica de negocio del backend desde los lotes de cliente; no agregar dependencias.
- Un único pase de verificación/review al final de los cuatro lotes.

## Tasks

- [ ] T11.1 — S1: consumo de tokens + idempotencia dentro de la transacción de negocio en los 5 flujos. Route: delegated (backend worker A). Surface: controllers y servicios listados en `## Route log`.
- [ ] T11.2 — S2: auditoría append-only en `TryConsumeAsync` + trigger PostgreSQL `BEFORE UPDATE` sobre `ConsumedAt`. Route: delegated (backend worker A).
- [ ] T11.3 — S3: barrido `Approved` no consumidas, `GET /api/authorizations/pending`, replay en hub, consolidación Lean, tracker compartido, broadcasts no-Driver, grep `SaleCancellation`. Route: delegated (backend worker A).
- [ ] T11.4 — S4: pruebas PG 18 + unitarias, build Release, suite .NET, `npm test`. Route: delegated (backend worker A).
- [ ] T12.1 — S5: parser BCV, fecha efectiva, `IsManualOverride`, guardia 25%, advisory lock compartido, dedupe utilidades. Route: delegated (backend worker B).
- [ ] T12.2 — S6: `CreditMoraJob` con lock `(3, customerId)` y clase libre para el barrido. Route: delegated (backend worker B).
- [ ] T12.3 — S7: `ServiceRestartCoordinator` reset de `_isScheduled`, `sc.exe` absoluto, secuencia stop→espera→start. Route: delegated (backend worker B).
- [ ] T12.4 — S8: `OutboxProcessorJob` sin marcar `Processed` en fallos, `RetryCount` en reclamos vencidos, consultas separadas e índices parciales. Route: delegated (backend worker B).
- [ ] T12.5 — S9: archiver `CreatedAt`/`UpdatedAt`, primera ejecución, rollback sin token, índice único; TTL configurado, `FOR UPDATE SKIP LOCKED`, `DateTime.UtcNow`, catch de cancelación. Route: delegated (backend worker B).
- [ ] T12.6 — S10: pruebas unitarias/PG 18 y build/suite completa. Route: delegated (backend worker B).
- [ ] T13A.1 — S11: helper `idempotency.js` con fingerprint y eliminación de duplicados. Route: delegated (web worker).
- [ ] T13A.2 — S12: puente `startWait`, clave en devoluciones/cambios y CxC. Route: delegated (web worker).
- [ ] T13A.3 — S13: cierre de turno con `Idempotency-Key`, `shiftRecovery` estricto y cierre de gaveta. Route: delegated (web worker).
- [ ] T13A.4 — S14: liquidación de pedidos, `throw err`, limpieza de claves y crédito. Route: delegated (web worker).
- [ ] T13A.5 — S15: locks síncronos, `timeoutMs`, reintento de red y reconciliación. Route: delegated (web worker).
- [ ] T13A.6 — S16: pruebas `node:test`, `npm test`, lint. Route: delegated (web worker).
- [ ] T13B.1 — S17: `IdempotentAttemptKey` y adopción. Route: delegated (desktop worker).
- [ ] T13B.2 — S18: batch de abonos, devoluciones, CxC y movimientos de gaveta. Route: delegated (desktop worker).
- [ ] T13B.3 — S19: cierre diario con clave/`ClosureDate` estables, `409` y `CanExecute`. Route: delegated (desktop worker).
- [ ] T13B.4 — S20: checkout/crédito con firma, precio manual y hold. Route: delegated (desktop worker).
- [ ] T13B.5 — S21: `CanExecute`, timeout por intento y reconciliación. Route: delegated (desktop worker).
- [ ] T13B.6 — S22: pruebas xUnit, build y suite. Route: delegated (desktop worker).
- [ ] T23 — S23: verificación/review único sobre el diff completo. Route: inline + delegated verifier.

## Route log

- Backend worker A (Lote 11) surfaces: Backend.API/Controllers/SalesController.cs, Backend.API/Controllers/SalesController.Credit.cs, Backend.API/Controllers/PettyCashController.cs, Backend.API/Controllers/SalesReturnsController.cs, Backend.API/Controllers/CustomerCreditController.cs, Backend.API/Controllers/AuthorizationsController.cs, Backend.API/Services/AuthorizationCoordinator.cs, Backend.API/Services/IAuthorizationCoordinator.cs, Backend.API/Services/SignalRAuthorizationNotifier.cs, Backend.API/Hubs/, Backend.API/Jobs/AuthorizationExpiryJob.cs, Sales.Module/Services/AuthorizationService.cs, Sales.Module/Interfaces/IAuthorizationService.cs, Sales.Module/Services/SalesService.cs, Sales.Module/Services/SalesService.CreditSales.cs, Sales.Module/Services/SalesService.Checkout.cs, Sales.Module/Services/PettyCashService.cs, Sales.Module/Services/SalesReturnService.Execution.cs, Sales.Module/Services/CustomerCreditService.Advances.cs, Sales.Module/Interfaces/ISalesService.cs, Sales.Module/Interfaces/IPettyCashService.cs, Sales.Module/Interfaces/ISalesReturnService.cs, Sales.Module/Interfaces/ICustomerCreditService.cs, Sales.Module/DTOs/AuthorizationDtos.cs, Sales.Module/Data/SalesDbContext.cs, Sales.Module/Entities/, Sales.Module/Migrations/ (solo migraciones nuevas Lote 11), CommandCenter.Tests/Integration/Lote11*.cs, CommandCenter.Tests/Unit/Lote11*.cs, CommandCenter.Tests/Integration/AuthorizationEndToEndHelpers.cs, CommandCenter.Tests/Integration/AuthorizationsControllerTests.cs.
- Backend worker B (Lote 12) surfaces: Backend.API/Services/BcvScraperService.cs, Backend.API/Services/ExchangeRateWriteService.cs, Backend.API/Services/IExchangeRateWriteService.cs, Backend.API/Services/TodayExchangeRateProvider.cs, Backend.API/Services/ServiceRestartCoordinator.cs, Backend.API/Jobs/BcvExchangeRateJob.cs, Backend.API/Jobs/OutboxProcessorJob.cs, Backend.API/Jobs/StockMovementArchiverJob.cs, Backend.API/Jobs/IdempotencyCleanupJob.cs, Backend.API/Controllers/ExchangeRateController.cs, Sales.Module/Services/CreditService.Mora.cs, Sales.Module/Services/CreditService.cs, Sales.Module/Services/SalesService.Checkout.cs, Sales.Module/Services/SalesService.HoldOrders.cs, Sales.Module/Services/SalesService.cs, Sales.Module/Data/SalesDbContext.cs, Sales.Module/Entities/, Sales.Module/Migrations/ (solo migraciones nuevas Lote 12), Inventory.Module/Data/InventoryDbContext.cs, Inventory.Module/Entities/StockMovementArchive.cs, Inventory.Module/Migrations/, CommandCenter.Tests/Unit/ExchangeRateJobTests.cs, CommandCenter.Tests/Unit/CreditMoraTests.cs, CommandCenter.Tests/Unit/SystemRestartTests.cs, CommandCenter.Tests/Unit/OutboxProcessorJobTests.cs, CommandCenter.Tests/Integration/PostgresStockMovementArchiverTests.cs, CommandCenter.Tests/Integration/Lote12*.cs, CommandCenter.Tests/Unit/Lote12*.cs.
- Web worker (Lote 13A) surfaces: Web.Frontend/src/utils/idempotency.js, Web.Frontend/src/utils/shiftRecovery.js, Web.Frontend/src/services/ (salesApi.js, creditApi.js, customerCreditApi.js, pettyCashApi.js, salesReturnApi.js, shiftApi.js, api.js, salesReturnAuthorization.js), Web.Frontend/src/pages/PendingOrdersPage.jsx, Web.Frontend/src/pages/RegisterClosePage.jsx, Web.Frontend/src/components/checkout/CheckoutModal.jsx, Web.Frontend/src/components/pos/HoldSaleModal.jsx, Web.Frontend/src/components/register/CashDrawerOpenModal.jsx, Web.Frontend/src/components/register/CashDrawerCloseModal.jsx, Web.Frontend/src/components/returns/RegisterReturnModal.jsx, Web.Frontend/src/components/credit/CreditReturnModal.jsx, Web.Frontend/src/components/credit/CreditPaymentModal.jsx, Web.Frontend/src/components/authorization/AuthorizationProvider.jsx, Web.Frontend/src/components/authorization/AuthorizationWaitModal.jsx, y archivos `*.test.js` existentes/nuevos en esas carpetas.
- Desktop worker (Lote 13B) surfaces: Desktop.Client.Core/Helpers/IdempotentAttemptKey.cs (nuevo), Desktop.Client.Core/Services/ (CashDrawerService.cs, ICashDrawerService.cs, DailyClosureClientService.cs, IDailyClosureClientService.cs, SalesReturnClientService.cs, ISalesReturnClientService.cs, SalesService.cs, SalesService.Advances.cs, ISalesService.cs, ResilienceHandler.cs), Desktop.Client.Core/ViewModels/ (CheckoutViewModel*.cs, DailyClosureViewModel.cs, RegisterReturnViewModel.cs, CreditReturnDialogViewModel.cs, CreditPaymentDialogViewModel.cs, PosViewModel.Orders.cs, PosViewModel.cs), Desktop.Client/App.xaml.cs, CommandCenter.Tests/Unit/ClientHttpContractTests.cs, CommandCenter.Tests/Unit/SalesReturnWpfTests.cs, CommandCenter.Tests/Unit/CreditCheckoutUxTests.cs, CommandCenter.Tests/Unit/Lote13B*.cs, CommandCenter.Tests/Unit/DailyClosure*.cs, CommandCenter.Tests/Unit/Checkout*.cs, CommandCenter.Tests/Unit/Credit*.cs, CommandCenter.Tests/Unit/Phase5ClientResilienceTests.cs.

## Log

L1 (pedido original, verbatim): ver `docs/Lotes365.txt` líneas 373–568, reproducido en el objetivo del goal `b3de1659-61b5-45b6-b6b7-32050a46e36a` de esta sesión. El texto incluye los Lotes 11, 12, 13A y 13B completos, con sus listas de pruebas y comandos de verificación; cada `S#` de este documento reproduce sus requisitos y cadenas exactas.
L2 (2026-12-05): Lote 10 ya está cerrado en el árbol (commit `aa7382d`), el worktree está limpio en `V0.15` y PostgreSQL 18.1 responde en localhost con `postgres/123456`. Se usará el carril `TEST_POSTGRES_CONNECTION` con bases aisladas.
L3: Estrategia de ejecución: Lote 11 y 13A en paralelo (superficies disjuntas y toolchains distintas); Lote 12 después de 11 (comparten `SalesDbContext`/migraciones); 13B al final (comparte `dotnet build` con backend). Sin commits.
