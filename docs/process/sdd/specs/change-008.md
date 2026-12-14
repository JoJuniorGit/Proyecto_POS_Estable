# change-008 Specification - Fase 1: Anticipos y Saldo a Favor del Cliente

## Requirements

### R1. Bolsillos Separados por Moneda y Régimen Single/Dual
- Cada cliente registrado mantiene dos bolsillos estrictamente independientes según la moneda de ingreso:
  - Bolsillo local (`VES` / `Bs.S` o la moneda local/primaria configurada): alimentado por métodos de pago locales.
  - Bolsillo secundario/divisa (`USD`): alimentado por métodos de pago en USD.
- Prohibida toda conversión cruzada automática entre bolsillos.
- En régimen `Single`, solo opera y se visualiza el bolsillo de la moneda primaria (`PrimaryCurrencyCode`) del `MonetaryProfile`; el bolsillo secundario permanece oculto en UI y comprobantes y bloqueado en backend.

### R2. Elegibilidad y Ledger Desacoplado para Fase 2
- Queda bloqueado registrar anticipos o mantener saldo a favor para `CLIENTE GENERAL` (`Customer.IsDefault` o `CedulaOrRif == "V-00000000"`, `400 Bad Request`).
- Entidades `CustomerCreditLots` (con `OriginType`: `CashAdvance`, reservado `ReturnCreditNote`, `OrderAdjustment`) y `CustomerCreditMovements` (ledger inmutable con `BalanceBefore`/`BalanceAfter`, `MovementType`, `ExchangeRateApplied`, referencias de origen y trazabilidad de usuario/autorizador).

### R3. Vigencia Configurable y Orden FEFO/FIFO
- Clave de ajuste `AdvanceExpirationDays` (entero `>= 0`, default `0`):
  - `0`: sin vencimiento (`ExpiresAt = null`).
  - `> 0`: `ExpiresAt` calculado al cierre del día local configurado (`CreatedAt + N días`).
- Inmutabilidad histórica: modificar el parámetro no afecta lotes existentes.
- Lotes vencidos (`ExpiresAt < Now`) con `RemainingAmount > 0` no suman al disponible ni pueden consumirse (`Expired`).
- Orden de consumo: `ExpiresAt ASC NULLS LAST, CreatedAt ASC, Id ASC` (FEFO/FIFO).

### R4. Consumo en POS y CxC (Parcial y Mixto)
- Habilitado en POS (`CompleteSale`, `CompleteCreditSale`, `HoldSale`, `AddPayment`/`AddPaymentsBatch`) y CxC (`RegisterCreditPayment` con soporte de pagos mixtos vía lista `Payments`).
- En POS: bolsillo local descuenta 1:1 en moneda local; bolsillo `USD` aplica `montoUsd * tasaVigente` guardando la tasa exacta.
- En CxC (deuda en USD): bolsillo `USD` abona 1:1; bolsillo local (`Bs.S`) abona `montoBsS / tasaDelDia` congelando monto local, USD y tasa.
- Validación server-side: nunca consumir más del saldo activo disponible del bolsillo.
- Reversión atómica: si se anula una venta o abono CxC que consumió Saldo a Favor, se restituyen atómicamente los lotes debitados con su movimiento compensatorio en el ledger.

### R5. Anulación de Anticipo y Retiro de Efectivo Admin
- **Anulación (`Void`):** Exclusiva para `Admin` o `Manager` ("Supervisor"), exige motivo obligatorio (`>= 5` caracteres) y solo procede si `RemainingAmount == OriginalAmount && Status == Active` (si hubo consumo parcial/total, rechaza con `409 Conflict`). Requiere caja abierta: si el turno original sigue abierto revierte dentro de ese turno; si ya cerró, **nunca modifica el cierre histórico** y registra egreso por corrección en la caja abierta actual.
- **Retiro / Devolución de Efectivo:** Exclusivo de `Admin` (si opera Cajero/Manager requiere autorización `AuthorizationActionType.CustomerAdvanceRefund` aprobada por `Admin`), exige motivo (`>= 5` caracteres), caja abierta actual y saldo físico suficiente en la moneda del bolsillo. Descuenta lotes FEFO/FIFO y genera egreso real en caja.

### R6. Integridad Contable (Caja, Cierre Diario y Rentabilidad)
- Registrar anticipo requiere caja abierta y suma al ingreso real en Caja/Cierre (físico si `IsCash`, bancario/electrónico en el método si `!IsCash`) sin tocar Ventas ni Rentabilidad.
- Consumir Saldo a Favor en POS o CxC **no** suma efectivo/banco a Caja; se reporta en líneas informativas de Cierre Diario (`Cobros con Saldo a Favor` / `Abonos CxC con Saldo a Favor`) y en POS reconoce venta/rentabilidad al 100%.
- Anulaciones y Retiros Admin generan egresos reales en la caja abierta actual sin afectar Rentabilidad.

### R7. Concurrencia PostgreSQL y RBAC
- Transacción PostgreSQL con orden canónico de locks (`Sale (2)` -> `Customer/Credit (3)` -> `SELECT ... FOR UPDATE` en `CustomerCreditLots` -> `CashDrawerSession`), `CHECK ("RemainingAmount" >= 0)` en DB y rechazo limpio (`409`/`400`) ante colisión concurrente.
- RBAC estricto (`Driver` bloqueado en todo; `Cashier` puede consultar/registrar/reimprimir/consumir; `Manager` puede anular con motivo; solo `Admin` puede retirar efectivo y configurar `AdvanceExpirationDays`).

### R8. Comprobante PDF/Ticket y Paridad UX (WPF + Web)
- Comprobante PDF de anticipo (`ANT-00001`) y formato ticket térmico con datos completos (comercio, correlativo, fecha/hora local, cajero, cliente, método/referencia, monto, saldo anterior, nuevo saldo, vencimiento y nota no fiscal).
- CxC con 3 pestañas (`Deudas Pendientes` | `Deudas Pagadas` | `Anticipos / Saldo a Favor`), tira KPI de 1 línea, tabla integrada paginada (25/pág), Slide-Over de detalle por cliente (bolsillos, lotes, kardex de movimientos, acciones), modal 3 bandas `Registrar Anticipo`, integración en `Finalizar Cobro` y `Registrar Abono CxC`, y parámetro en Ajustes (`AdvanceExpirationDays`).
