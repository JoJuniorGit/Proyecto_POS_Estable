# change-008 Tasks - Fase 1: Anticipos y Saldo a Favor del Cliente

## Review Workload Forecast
- Multi-layer feature (Core -> Sales.Module + Migration -> Backend.API -> Desktop WPF -> Web Frontend -> Tests).
- Chained execution by layer:
  1. Core + Entities + Migration + Domain Services + Backend Controllers.
  2. Backend Unit & PostgreSQL Integration Tests (`scripts/test-postgres-lane.ps1`).
  3. Desktop WPF (`Desktop.Client.Core` + `Desktop.Client` + STA Tests).
  4. Web Frontend (`Web.Frontend` + `npm test` + `npm run lint` + `npm run build`).

## Tasks

### Capa 1: Core, Modelo de Datos y Migración PostgreSQL
- [x] 8.1 Agregar `SettingKeys.CustomerCredit.AdvanceExpirationDays`, `AuthorizationActionType.CustomerAdvanceRefund` y DTOs en `Core`.
- [x] 8.2 Crear entidades `CustomerCreditLot`, `CustomerCreditMovement`, enums, y extender `CashTransactionSource`, `SalePayment` (`PaymentMethodId` nullable + `CustomerCreditMovementId`) y `ReceivablePayment` (`CustomerCreditMovementId`, `BatchId`).
- [x] 8.3 Configurar `SalesDbContext` (FKs, índices, `CHECK` constraints, defaults) y generar/verificar migración EF Core `AddCustomerCreditAdvancesPhase1`.

### Capa 2: Servicios de Dominio y Endpoints Backend
- [x] 8.4 Implementar `ICustomerCreditService` (`CustomerCreditService` + parciales de anticipos/anulación/retiro, consumo FEFO/FIFO con `FOR UPDATE`, reversión atómica, vencimientos, lectura paginada y KPIs).
- [x] 8.5 Integrar consumo y reversión de Saldo a Favor en `SalesService.Checkout`, `SalesService.HoldOrders`, `SalesService.Payments` y `SalesService.CreditPayments` (con pagos mixtos CxC).
- [x] 8.6 Integrar contabilidad en `CashDrawerService`, `DailyClosureService`, `ClosurePdfGenerator` y `ProfitabilityService`.
- [x] 8.7 Implementar `CustomerAdvanceReceiptPdfGenerator`, `CustomerCreditController`, `AuthorizationActionType.CustomerAdvanceRefund` (solo aprobador `Admin`), y endpoints de `AdvanceExpirationDays` en `SettingsController`.

### Capa 3: Pruebas Backend y PostgreSQL
- [x] 8.8 Crear suite unitaria e integración PostgreSQL (`CustomerCreditUnitTests`, `CustomerCreditPostgresTests`) y correr `scripts/test-postgres-lane.ps1` + `dotnet test`.

### Capa 4: Desktop WPF
- [x] 8.9 Extender servicios y ViewModels en `Desktop.Client.Core` (`CustomerCreditClientService`, `CreditReceivablesViewModel` 3ra pestaña, `RegisterCustomerAdvanceViewModel`, `CashRefundAdvanceViewModel`, `CheckoutViewModel.CustomerCredit`, `CreditPaymentDialogViewModel.CustomerCredit`, `SettingsViewModel.CustomerCredit`).
- [x] 8.10 Implementar vistas/modales WPF (`CreditReceivablesView`, Slide-Over detalle, `RegisterCustomerAdvanceDialog`, `CashRefundAdvanceDialog`, `CustomerAdvanceTicketDialog`, `CheckoutDialog`, `CreditPaymentDialog`, `SettingsView`) + `CustomerCreditWpfTests` y verificación `dotnet build -c Release`.

### Capa 5: Web POS y Regresión Final
- [x] 8.11 Implementar servicios y vistas Web (`customerCreditApi.js`, `customerAdvanceAuthorization.js`, 3ra pestaña en `CreditReceivablesPage`, Slide-Over/Modal billetera, `RegisterAdvanceModal`, `AdvanceCashRefundModal`, `AdvanceTicketModal`, `CheckoutModal`, `CreditPaymentModal`, `SettingsPage`).
- [x] 8.12 Correr `npm run lint`, `npm test`, `npm run build`, `dotnet build CommandCenter.slnx -c Release`, `dotnet test` y `scripts/test-postgres-lane.ps1`; registrar ANEXO en `docs/reporte.txt`.
