# change-009: Fase 2 - Devoluciones, Cambios por Mercancía y Notas de Crédito

## Status
IN_PROGRESS

## Description
Implementar el módulo integral de **Devoluciones de Ventas, Cambios por Mercancía y Notas de Crédito en Moneda Local (`Bs.S` / `VES`)** en toda la plataforma (**Backend .NET 10 + PostgreSQL**, **Desktop WPF** y **Web POS**), operando sobre la infraestructura de libro mayor de Saldo a Favor de la **Fase 1 (`CustomerCreditLots` / `CustomerCreditMovements`)**, los reclamos multi-caja (`ManagementClaimService`), el Kardex auditable y el mecanismo existente de autorización de Administrador/Supervisor.

## Architectural Decisions (Aligned with Specification)
1. **Cero reembolso físico en Caja:** Todo valor reconocido se aplica en orden estricto a: (1) reducción de deuda abierta en CxC de la factura original (`DebtReductionUsd = min(ReturnValueUsd, OpenDebtUsd)`), (2) cambio directo por mercancía (`MerchandiseExchange`), o (3) depósito al **Bolsillo `VES` (`Bs.S`)** (`OriginType = ReturnCreditNote`, `MovementType = ReturnCreditDeposit`), nunca al Bolsillo `USD`.
2. **Transacción atómica indivisible (`SalesReturn` + `MerchandiseExchange`):** El procesamiento completo —bloqueo `SELECT ... FOR UPDATE` + validación de reclamos multi-caja (`PendingPickup` / `CreditCustomer`) + kardex (reingreso y asiento doble de merma) + liberación de custodia + abono/saldo CxC + nota de crédito `VES` + emisión de factura de cambio (si aplica)— corre en una sola transacción serializada en PostgreSQL.
3. **Asiento Doble de Merma en Kardex con costo histórico:** Cada cantidad dañada (`DamagedMermaQty > 0`) registra `+N` (`Entrada por Devolución`, motivo `Return`) y `-N` (`Salida por Merma por Devolución`, motivo `Damage`) vinculados a `SalesReturnId`, preservando el costo unitario histórico de la factura original (`UnitCostAtSale`) para alimentar el KPI `MERMAS / SALIDAS` del Kardex y la absorción de pérdida en Rentabilidad.
4. **Trazabilidad explícita en Custodia:** Se añade `ReturnedFromCustodyQuantity` en `SaleItem` para separar unidades retiradas físicamente de unidades liberadas desde custodia (`PendingCustody = Quantity - DeliveredQuantity - ReturnedFromCustodyQuantity`), cerrando automáticamente Retiros Pendientes al llegar a `0`.
5. **Cobro con Crédito de Devolución sin inflación de caja:** `SalePayment.SalesReturnId` (`int?` nullable con `PaymentMethodId = null`) representa el tramo cubierto por cambio de mercancía, generando factura con etiqueta `"Cobro con Crédito de Devolución"` sin `CashTransaction` ni descuadres en el Cierre Z. Solo los medios de pago comerciales de la diferencia (`TotalNuevo > Crédito`) ingresan a Caja.
6. **Autorización jerárquica existente (`AuthorizationRequests`):** Se añade `AuthorizationActionType.SalesReturn = 6`; Administradores y Supervisores (`Admin`/`Manager`) ejecutan directo y Cajeros obtienen aprobación remota o local de `Admin`/`Manager` registrando `AuthorizedByUserId` en `SalesReturns` y Kardex/Ledger.
7. **Coexistencia limpia con `CreditReturn` legado (8.187):** Los endpoints previos de `CreditReturns` conservan compatibilidad con sus tests existentes; `SalesReturns` consolida todo el acumulado histórico de ambos orígenes para evitar sobre-devoluciones e integra Rentabilidad y Cierre Diario en forma unificada.

## Scope
- [ ] Core (SettingsKey `ReturnWindowDays`, `AuthorizationActionType.SalesReturn`, enums, `StockMovement.SalesReturnId`, DTOs de devoluciones y comprobante `DEV-XXXXX`)
- [ ] Inventory.Module (`InventoryDbContext` + migración `SalesReturnId` en `StockMovements`/`Archive`, método transaccional `ApplyReturnStockMovementsAsync` retornando IDs para Asiento Doble e histórico `UnitCostUSD`)
- [ ] Sales.Module (`SalesReturn`, `SalesReturnItem`, `SaleItem.ReturnedFromCustodyQuantity`, `SalePayment.SalesReturnId`, migración EF Core, `ISalesReturnService` / `SalesReturnService`, `SalesReturnReceiptPdfGenerator`, integración `SalesService.Deliveries`/`History`/`ProfitabilityService`/`DailyClosureService`/`ClosurePdfGenerator`)
- [ ] Backend.API (`SalesReturnsController`, `SettingsController`, `AuthorizationContextCanonicalizer`/`AuthorizationCoordinator`, SignalR notifiers)
- [ ] Desktop WPF (`Desktop.Client.Core` + `Desktop.Client`: botón `Devolver`, modal 3 bandas `RegisterReturnDialog`, flujo `Cambio por Mercancía` en POS/Checkout, `ReturnReceiptDialog`, badges/lista `DEV-XXXXX`, `ReturnWindowDays` en Ajustes, autorización supervisor)
- [ ] Web POS (`Web.Frontend`: `salesReturnApi.js`, `RegisterReturnModal`, `ReturnTicketModal`, flujo `Cambio por Mercancía` en `PosPage`/`CheckoutModal`, trazabilidad en `OrderDetailModal`/`HistoryPage`/`PendingPickupsPage`/`CreditReceivablesPage`, `ReturnWindowDays` en `SettingsPage`, CSS claro/oscuro)
- [ ] Tests + Cobertura + Reporte (`Unit`, `PostgreSQL Real` 9 criterios + concurrencia, `WPF STA`, `Web test/lint/build`, ANEXO en `docs/reporte.txt`)
