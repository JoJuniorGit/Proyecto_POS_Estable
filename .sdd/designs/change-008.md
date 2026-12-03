# change-008 Design - Fase 1: Anticipos y Saldo a Favor del Cliente

## Architecture Overview

### 1. Core Contracts & Constants
- `Core/Constants/SettingKeys.cs`: `CustomerCredit.AdvanceExpirationDays = "CustomerCredit.AdvanceExpirationDays"`.
- `Core/Entities/AuthorizationEnums.cs`: añadir `CustomerAdvanceRefund = 5` en `AuthorizationActionType`.
- `Core/DTOs/CustomerCreditDtos.cs`: DTOs inmutables para consulta paginada, KPIs, detalle por cliente (bolsillos, lotes, movimientos), solicitud de registro (`RegisterCustomerAdvanceRequest`), anulación (`VoidCustomerAdvanceRequest`), retiro Admin (`RefundCustomerAdvanceRequest`), ticket/contexto y línea mixta CxC.

### 2. Data Model & PostgreSQL Migration (`Sales.Module`)
- Entidades nuevas en `Sales.Module/Entities/`:
  - `CustomerCreditEnums.cs`: `CustomerCreditCurrency` (almacenado normalizado `"Bs.S"` / `"USD"` o código canonizado ISO `"VES"`/`"USD"` — normalizamos en servicio entre `"VES"` y `"Bs.S"` y persistimos `"VES"`/`"USD"` o la moneda del perfil, con helper unificado), `CustomerCreditOriginType` (`CashAdvance = 0`, `ReturnCreditNote = 1`, `OrderAdjustment = 2`), `CustomerCreditLotStatus` (`Active = 0`, `Consumed = 1`, `Expired = 2`, `Voided = 3`, `Refunded = 4`), `CustomerCreditMovementType` (`AdvanceDeposit = 0`, `PosConsumption = 1`, `CxcConsumption = 2`, `AdvanceVoid = 3`, `AdminCashRefund = 4`, `ExpirationWriteOff = 5`, `ReturnCreditDeposit = 6`, `ConsumptionReversal = 7`).
  - `CustomerCreditLot.cs`: PK, `ReceiptNumber` único (`ANT-00001`), `CustomerId` (FK), `Currency` (`VES` | `USD` max 10), `OriginType`, `OriginReferenceId`, `PaymentMethodId` (FK nullable), `PaymentReference`, `ExchangeRateAtCreation` (`decimal(18,4)`), `OriginalAmount` (`decimal(18,4)`), `RemainingAmount` (`decimal(18,4)`), `Status`, `CreatedAtUtc`, `ExpiresAtUtc`, `CreatedByUserId`, `CashShiftId`, `CashTransactionId`, `Notes`, `VoidedAtUtc`, `VoidedByUserId`, `VoidReason`, `VoidCashShiftId`, `VoidAuthorizedByUserId`, `IdempotencyKey` (único filtrado).
  - `CustomerCreditMovement.cs`: PK, `CustomerId` (FK), `LotId` (FK), `Currency` (`VES` | `USD` max 10), `MovementType`, `AmountSigned` (`decimal(18,4)`), `BalanceBefore` (`decimal(18,4)`), `BalanceAfter` (`decimal(18,4)`), `ExchangeRateApplied` (`decimal(18,4)`), `RelatedSaleId`, `RelatedReceivablePaymentId`, `CashShiftId`, `CashTransactionId`, `UserId`, `AuthorizedByAdminId`, `Reason`, `ReversedMovementId`, `CreatedAtUtc`.
- Extensiones en entidades existentes:
  - `CashTransactionSource`: `CustomerAdvance = 11`, `CustomerAdvanceVoid = 12`, `CustomerAdvanceRefund = 13`.
  - `SalePayment`: `PaymentMethodId` pasa a `int?` nullable; se agrega `CustomerCreditMovementId` (`int?` nullable FK).
  - `ReceivablePayment`: se agrega `CustomerCreditMovementId` (`int?` nullable FK) y `BatchId` (`Guid?` nullable para abonos mixtos atómicos).
- `SalesDbContext` + Migración EF Core `AddCustomerCreditAdvancesPhase1`:
  - `CHECK ("RemainingAmount" >= 0)` y `CHECK ("OriginalAmount" > 0)` en `CustomerCreditLots`.
  - Índice único filtrado en `ReceiptNumber` e `IdempotencyKey` (`WHERE "IdempotencyKey" IS NOT NULL`).
  - Índices compuestos `(CustomerId, Currency, Status, ExpiresAtUtc, CreatedAtUtc)` para lecturas y bloqueo FEFO.

### 3. Domain Services (`Sales.Module`)
- `ICustomerCreditService` / `CustomerCreditService` (parcializado limpiamente para respetar el límite de 300-500 líneas por archivo):
  - `CustomerCreditService.cs`: constructor, lectura de balances/listados/KPIs/detalle por cliente, expiración en vivo (`ExpiresAtUtc < now`), filtro `Single`/`Dual`.
  - `CustomerCreditService.Advances.cs`: `RegisterAdvanceAsync`, `VoidAdvanceAsync`, `RefundAdvanceCashAsync` (con validación `Admin` / token de autorización `CustomerAdvanceRefund`, caja abierta obligatoria, locks canónicos, cálculo de vencimiento según `TimeZoneHelper`/`ITimeZoneProvider`).
  - `CustomerCreditService.Consumption.cs`: `ConsumeForSaleAsync`, `ConsumeForReceivableAsync`, `ReverseConsumptionAsync` (ejecutados dentro de la transacción activa del llamador usando `SELECT ... FOR UPDATE` sobre `CustomerCreditLots` activos en PostgreSQL o tracking transaccional en SQLite/InMemory, validando vencimiento y consumo FEFO/FIFO).
  - `CustomerCreditService.Settings.cs` / `Receipt`: generación de contexto de comprobante y lectura/validación de `AdvanceExpirationDays`.
- Integración con servicios existentes:
  - `SalesService.Checkout.cs`, `SalesService.HoldOrders.cs`, `SalesService.Payments.cs`: aceptar `PaymentInfo` con `CustomerCreditCurrency` cuando `PaymentMethodId == 0/null`, debitar bolsillo en la misma transacción, crear `SalePayment` sin `CashTransaction` ni comisión.
  - `SalesService.CreditPayments.cs`: aceptar `Payments` mixtos (métodos comerciales + Saldo a Favor `VES`/`USD`), imputar secuencialmente a obligaciones en la misma transacción bajo lock `3` + reclamo CxC, generar `ReceivablePayment` por línea con `BatchId` compartido.
  - `CashDrawerService` / `CashDrawerBalanceService`: incluir `CustomerAdvance` (Income) y `CustomerAdvanceVoid`/`CustomerAdvanceRefund` (Expense) cuando `IsPhysicalCash == true` (que ya entra automáticamente en `LoadPhysicalMovementGroupsAsync`), y publicar resumen informativo de anticipos en cierre/sesión.
  - `DailyClosureService` & `ClosurePdfGenerator`: excluir `SalePayment`/`ReceivablePayment` de Saldo a Favor de `expectedByMethod`; sumar depósitos y anulaciones de anticipos de métodos electrónicos (`!IsCash`) en `expectedByMethod[methodId]`; agregar `CustomerCreditSummary` informativo al `DailyClosureResponseDto` (`Anticipos recibidos`, `Cobros POS con Saldo a Favor`, `Abonos CxC con Saldo a Favor`, `Anulaciones/Retiros de Anticipos`).
  - `ProfitabilityService`: garantizar que `SalePayments` con `PaymentMethodId == null` (`Saldo a Favor`) sigan contando como cobro realizado en `Realized` y tengan etiqueta limpia en `Breakdown.PaymentMethods` (`FeeConfigured = true`, `FeeAmount = 0`), sin que el registro/anulación/retiro de anticipos afecte nunca ventas ni márgenes.
  - `CustomerAdvanceReceiptPdfGenerator` + `ISalesReceiptService`: PDF de comprobante de anticipo (`ANT-00001`) + texto térmico/JSON para impresión rápida.

### 4. Backend API (`Backend.API`)
- `CustomerCreditController` (`api/customer-credit`):
  - `GET /api/customer-credit` (listado paginado 25/pág + KPIs).
  - `GET /api/customer-credit/customers/{customerId}` (detalle bolsillos, lotes y movimientos).
  - `GET /api/customer-credit/customers/{customerId}/balances` (consulta rápida de saldo disponible para POS/CxC).
  - `POST /api/customer-credit/advances` (`Admin,Manager,Cashier`, `Idempotency-Key`, emite `CreditReceivablesUpdated` + `CashDrawerChanged`).
  - `POST /api/customer-credit/advances/{lotId}/void` (`Admin,Manager`, motivo obligatorio, `Idempotency-Key`, emite SignalR).
  - `POST /api/customer-credit/customers/{customerId}/refund` (`Admin,Manager,Cashier` autenticado, si el actor no es `Admin` exige `X-Authorization-Token` de `AuthorizationActionType.CustomerAdvanceRefund` aprobado por un `Admin`; si el actor es `Admin` procede con motivo obligatorio y caja abierta).
  - `GET /api/customer-credit/advances/{lotId}/receipt` (PDF) y `/ticket` (datos térmicos).
- `SettingsController`: `GET/POST /api/settings/advance-expiration-days` (`POST` exclusivo `Admin`).
- `AuthorizationService` & `AuthorizationCoordinator` & `AuthorizationContextCanonicalizer`: soporte de `CustomerAdvanceRefund` restringido exclusivamente a aprobador `UserRole.Admin`.

### 5. Desktop WPF & Web Frontend
- **WPF (`Desktop.Client.Core` + `Desktop.Client`)**:
  - `CreditReceivablesView`: 3ra pestaña `Anticipos / Saldo a Favor (K)` en el segmented control, tira KPI compacta de 1 línea, tabla paginada a 25, filtros, Slide-Over de detalle (bolsillos, lotes, kardex, reimprimir, anular, registrar anticipo, retirar efectivo), modal `RegisterCustomerAdvanceDialog`, integración en `CheckoutViewModel`/`CheckoutDialog` y `CreditPaymentDialog`, campo `Vigencia de anticipos (días)` en `SettingsView`.
- **Web (`Web.Frontend`)**:
  - `CreditReceivablesPage`: pestaña `Anticipos / Saldo a Favor` en `Topbar`, tira KPI, tabla integrada paginada, drawer Slide-Over de detalle, modal `RegisterAdvanceModal`, integración en `CheckoutModal` y `CreditPaymentModal` (con pagos mixtos), sección comercial en `SettingsPage`, vista/descarga PDF y ticket imprimible, Modo Claro/Oscuro completo.
