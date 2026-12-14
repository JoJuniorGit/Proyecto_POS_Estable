# change-009 Spec - Fase 2: Devoluciones, Cambios por Mercancía y Notas de Crédito

## 1. Requisitos Funcionales y Reglas de Negocio
- **Política estricta de cero efectivo:** Ninguna devolución genera egresos de caja ni movimientos `Expense` en `CashTransactions`.
- **Elegibilidad de ventas:** Solo facturas `Completed` de tipo `Merchandise` (excluye `Cancelled`, `Pending`, `OnHold`, `CashAdvance`).
- **Devoluciones parciales y acumuladas:** Un operador puede devolver en uno o varios días distintos mientras:
  - `CustodyReleasedQty <= PendingCustody` (`Quantity - DeliveredQuantity - ReturnedFromCustodyQuantity`).
  - `GoodConditionQty + DamagedMermaQty <= DeliveredQuantity - AlreadyReturnedDelivered`.
  - No se exceda el plazo `ReturnWindowDays` (`0` = sin límite; `> 0` = hasta el cierre del día local `FechaEmisionLocal + ReturnWindowDays`).
- **Valoración histórica e inmutable:** Se calcula desde `SaleItem.SubtotalBsS` y `Sale.AppliedRate` capturados en la venta original, prorrateando por `CantidadDevuelta / Quantity` (exacto cuando es la totalidad).
- **Prelación CxC:** Si existe obligación CxC no anulada con saldo abierto (`BalanceUSD > 0`):
  - `DebtReductionUsd = min(TotalReturnedUsd, OpenDebtUsd)`.
  - Reduce `Receivable.BalanceUSD`; si llega a `<= BalanceToleranceUsd`, `BalanceUSD = 0` y marca la obligación como `Pagada`.
  - Solo el excedente neto (`TotalReturnedUsd - DebtReductionUsd`) convertido a `Bs.S` mediante `Sale.AppliedRate` se habilita como `AvailableCreditBsS` para **Cambio por Mercancía** o **Saldo a Favor (`Bolsillo VES`)**.
- **Saldo a Favor exclusivamente en `VES` (`Bs.S`):** Toda nota de crédito (`StoreCredit` o sobrante de `MerchandiseExchange`) acredita un `CustomerCreditLot` (`OriginType = ReturnCreditNote`, `OriginReferenceId = salesReturn.Id`, `Currency = "VES"`, `ReceiptNumber = creditReceipt`, `ExpiresAtUtc = null`) y `CustomerCreditMovement` (`ReturnCreditDeposit`), nunca en `Bolsillo USD`.
- **Cambio por Mercancía (`MerchandiseExchange`):**
  - Nuevo carrito `==` Crédito disponible: emite nueva factura `MerchandiseExchange` cubierta 100% con `Cobro con Crédito de Devolución`; caja = `0`.
  - Nuevo carrito `>` Crédito disponible: la nueva factura incluye `Cobro con Crédito de Devolución` por el crédito disponible y pagos comerciales únicamente por la diferencia (`TotalNuevo - CréditoDisponble`); solo la diferencia en efectivo ingresa a Caja.
  - Nuevo carrito `<` Crédito disponible: nueva factura cubierta 100% con `Cobro con Crédito de Devolución` y el sobrante (`CréditoDisponble - TotalNuevo`) se acredita automáticamente al `Bolsillo VES` del cliente.
- **Regla `CLIENTE GENERAL`:** Permitido exclusivamente en `MerchandiseExchange` donde `TotalNuevo >= CréditoDisponble` (`Surplus == 0`). Rechaza con `400 Bad Request` para `StoreCredit` o cambio con sobrante salvo que se envíe `ReassignCustomerId` de un cliente registrado válido.
- **RBAC y Autorización:** `Driver` bloqueado (`403`). `Admin` y `Manager` ejecutan directo (`AuthorizedByUserId = actorUserId`). `Cashier` requiere `X-Authorization-Token` de `AuthorizationActionType.SalesReturn` aprobado por `Admin` o `Manager`, registrando `AuthorizedByUserId`.
- **Motivos:** Enum categorizado (`DefectiveOrDamaged`, `ProductExchange`, `CustomerPurchaseError`, `BillingError`, `ExpiredProduct`, `Other`); `Notes` obligatorio cuando `ReasonCategory == Other` o `TotalDamagedMermaQty > 0`.

## 2. Kardex, Rentabilidad y Cierre Diario
- **Buen estado:** `+GoodConditionQty` al stock vendible + 1 movimiento Kardex (`ReasonCode = StockMovementReason.Return`, `OriginType = System`, `SalesReturnId = salesReturn.Id`).
- **Dañado (Merma):** **Asiento Doble** en la misma transacción: `+N` (`Return`) y `-N` (`Damage`) con stock vendible neto `0`, ambos con `SalesReturnId = salesReturn.Id`, `AuthorizedByUserId`, `UnitCostUSD = UnitCostAtSale`.
- **Custodia:** `+CustodyReleasedQty` al stock vendible + incremento en `SaleItem.ReturnedFromCustodyQuantity` (`Custody` pasa a `Delivered` cuando no queda pendiente) + 1 movimiento Kardex (`Return`), prohibiendo merma sobre unidades aún en custodia.
- **Rentabilidad:** Incluye `SalesReturns`/`SalesReturnItems` en `Returns` y ajuste proporcional de ingresos/COGS, recuperando COGS únicamente para `GoodConditionQty + CustodyReleasedQty` y manteniendo absorbido el costo histórico de `DamagedMermaQty` como pérdida.
- **Cierre Diario:** Reporta línea informativa `Notas de Crédito Emitidas por Devolución` en `CustomerCreditSummary`, térmica y PDF Z sin alterar totales de caja.
- **Comprobante `DEV-00001`:** Endpoint JSON térmico y PDF 1.4 (`/api/sales-returns/{id}/ticket` y `/api/sales-returns/{id}/receipt`), reimprimible desde historial/detalle de factura e historial de Saldo a Favor.
