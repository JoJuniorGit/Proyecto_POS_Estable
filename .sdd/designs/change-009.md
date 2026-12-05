# change-009 Design - Fase 2: Devoluciones, Cambios por Mercancía y Notas de Crédito

## Backend & Core Architecture
1. **`Core`:**
   - `Constants/SettingKeys.cs`: agregar `Returns.ReturnWindowDays = "Returns.ReturnWindowDays"`.
   - `Entities/AuthorizationEnums.cs`: agregar `SalesReturn = 6`.
   - `Entities/StockMovement.cs` & `StockMovementArchive.cs`: agregar `public int? SalesReturnId { get; set; }`.
   - `Interfaces/IInventoryService.cs`: agregar `ReturnStockMovementItemRequest`, `ReturnStockMovementItemResult` y método `Task<IReadOnlyList<ReturnStockMovementItemResult>> ApplyReturnStockMovementsAsync(...)` para emitir movimientos individuales (incluyendo el Asiento Doble `+N / -N` por merma) preservando `UnitCostUsd` histórico y retornando sus IDs generados dentro de la transacción enrolada.
   - `DTOs/SalesReturnDtos.cs`: enums (`SalesReturnReasonCategory`, `SalesReturnResolutionType`), requests (`SalesReturnLineRequest`, `PreviewSalesReturnRequest`, `CreateSalesReturnRequest`, `ReturnExchangeCartRequest`, `ReturnWindowSettingDto`), y responses (`ReturnableSaleDto`, `ReturnableSaleItemDto`, `SalesReturnPreviewDto`, `SalesReturnResultDto`, `SalesReturnSummaryDto`, `SalesReturnTicketDto`).

2. **`Inventory.Module`:**
   - `InventoryDbContext`: mapear `SalesReturnId` (índice `IX_StockMovements_SalesReturnId` y `IX_StockMovements_Archive_SalesReturnId`).
   - Migración `Inventory.Module`: `AddStockMovementSalesReturnIdPhase2`.
   - `InventoryService.StockDeduction.cs`: implementar `ApplyReturnStockMovementsAsync` soportando productos simples y variantes con stock compartido (`ConversionFactor` -> padre), incrementando stock de forma atómica (`good + custody`), insertando los `StockMovement` enlazados a `SalesReturnId` y devolviendo sus `Id` para `SalesReturnItems`.

3. **`Sales.Module`:**
   - Nuevas entidades: `SalesReturn`, `SalesReturnItem` (incluyendo `xmin` concurrency token en `SalesReturn` cuando proveedor != SQLite, índices únicos en `ReturnNumber` e `IdempotencyKey`).
   - Extensiones de entidades existentes: `SaleItem.ReturnedFromCustodyQuantity` (`numeric(18,3)`), `SalePayment.SalesReturnId` (`int?` FK a `SalesReturns`).
   - Migración `Sales.Module`: `AddSalesReturnsPhase2`.
   - Servicio modular `ISalesReturnService` + parciales (`SalesReturnService.cs`, `SalesReturnService.Queries.cs`, `SalesReturnService.Execution.cs`, `SalesReturnService.Exchange.cs`, `SalesReturnService.Receipt.cs`).
   - Extensión `ICustomerCreditService`: método transaccional `CreditPocketInTransactionAsync(...)` reutilizando `CreditLockClass`, `GenerateNextReceiptNumberAsync` y creación de `CustomerCreditLot` (`OriginType = ReturnCreditNote`, `OriginReferenceId = salesReturnId`, `Currency = VES`) + `CustomerCreditMovement` (`ReturnCreditDeposit`) sobre la transacción activa.
   - Extensión `SalesService.Deliveries.cs` y `SalesHistoryService.cs`: restar `ReturnedFromCustodyQuantity` de cantidades pendientes y proyectar badge/conteo de devoluciones en `SaleHistoryDto` y `PendingPickupDto`.
   - Extensión `ProfitabilityService` (`Accrued`, `Realized`, `Breakdown`, `Products`, `Sellers`), `DailyClosureService`, `DailyClosureService.Receipts.cs`, `ClosurePdfGenerator.cs` y nuevo `SalesReturnReceiptPdfGenerator.cs`.

4. **`Backend.API`:**
   - `SalesReturnsController` (`api/sales-returns`):
     - `GET /api/sales-returns/sales/{saleId}/returnable` (consulta elegibilidad y cantidades disponibles por línea)
     - `POST /api/sales-returns/sales/{saleId}/preview` (simulación en servidor de valoración histórica, prelación CxC y crédito neto)
     - `POST /api/sales-returns/sales/{saleId}` (ejecución atómica + cambio por mercancía opcional + `Idempotency-Key` + `X-Authorization-Token` para `Cashier`)
     - `GET /api/sales-returns/sales/{saleId}` (lista de devoluciones de una factura)
     - `GET /api/sales-returns/{returnId:int}` / `GET /api/sales-returns/{returnId:int}/ticket` / `GET /api/sales-returns/{returnId:int}/receipt`
   - `SettingsController`: endpoints `GET`/`PUT /api/settings/return-window-days`.
   - `AuthorizationContracts` / `AuthorizationContextCanonicalizer` / `AuthorizationCoordinator` / `AuthorizationService`: soporte completo para `AuthorizationActionType.SalesReturn`.

## Desktop WPF & Web POS Architecture
- **Desktop WPF:** `ISalesReturnClientService` / `SalesReturnClientService`, `RegisterReturnViewModel` + `RegisterReturnDialog.xaml` (3 bandas siguiendo `EnterpriseTableSystem.xaml`), `ReturnReceiptViewModel` + `ReturnReceiptDialog.xaml`, integración de `Devolver` y trazabilidad `DEV-XXXXX` en `OrderDetailDrawerModel`, `SalesHistoryViewModel`/`View`, `PendingPickupsViewModel`/`View`, `CreditReceivablesViewModel`/`View`, soporte `PendingExchangeContext` en `MainViewModel`/`CheckoutViewModel`/`CheckoutDialog` (con `Cobro con Crédito de Devolución` bloqueado, pago de diferencia y asignación de cliente si sobra crédito con `CLIENTE GENERAL`), y `ReturnWindowDays` en `SettingsViewModel`/`SettingsView`.
- **Web POS:** `salesReturnApi.js`, `salesReturnAuthorization.js`, `RegisterReturnModal.jsx` (3 bandas + claro/oscuro), `ReturnTicketModal.jsx`, botón `Devolver` y trazabilidad en `OrderDetailModal.jsx`/`HistoryPage.jsx`/`PendingPickupsPage.jsx`/`CreditReceivablesPage.jsx`, integración de `Cambio por Mercancía` en `PosPage.jsx`/`CheckoutModal.jsx` + `SettingsPage.jsx`.
