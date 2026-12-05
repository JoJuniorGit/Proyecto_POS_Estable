# change-008: Fase 1 - Anticipos y Saldo a Favor del Cliente (Bolsillos Multimonedas)

## Status
IN_PROGRESS

## Description
Implementar de extremo a extremo el motor contable, transaccional y de interfaz para **Anticipos y Saldo a Favor del Cliente** en Backend (.NET 10 + PostgreSQL), Desktop (WPF) y Web (React 19), usando bolsillos estrictamente separados por moneda (`Bs.S`/`VES` y `USD`), lotes con vencimiento configurable (`AdvanceExpirationDays`), consumo FEFO/FIFO en POS y CxC, anulación segura con preservación histórica de cierres, retiro de efectivo exclusivo de Administrador vía `AuthorizationRequests`, y libro mayor inmutable preparado para Fase 2 (Devoluciones).

## Architectural Decisions (Aligned with User)
1. **Despliegue SDD por capas:** Backend + PostgreSQL -> Desktop WPF -> Web POS.
2. **Representación virtual de consumo:** Sin duplicar filas en `PaymentMethods`; `SalePayment.PaymentMethodId` pasa a nullable (`int?`) y tanto `SalePayment` como `ReceivablePayment` enlazan opcionalmente con `CustomerCreditMovementId` (o `CustomerCreditCurrency` en contratos de entrada).
3. **Autorización de Retiro de Efectivo (Admin):** Reutiliza `AuthorizationRequests` / `X-Authorization-Token` con una nueva acción `CustomerAdvanceRefund` donde únicamente `UserRole.Admin` puede aprobar (remoto o credenciales locales), permitiendo ejecución directa si el actor autenticado ya es `Admin`.
4. **Pagos mixtos en CxC:** Se extiende `CreditPaymentRequest` con una lista opcional `Payments` manteniendo compatibilidad total con los campos únicos actuales (`AmountUSD`, `PaymentMethodId`).
5. **Reversión atómica en anulaciones:** Proveer reversión atómica de débitos hacia los lotes/bolsillos originales ante anulación de venta o abono CxC que haya consumido Saldo a Favor.

## Scope
- [ ] Core (Settings keys, Enums, DTOs)
- [ ] Sales.Module (Entities, SalesDbContext, EF Core Migration, CustomerCreditService, Checkout/CxC/Closure/Profitability/PDF Receipts)
- [ ] Backend.API (CustomerCreditController, Authorizations, Settings, Receipts, SignalR)
- [ ] Desktop.Client.Core & Desktop.Client (CxC 3rd tab, KPIs, SlideOver, Modals, Settings, STA tests)
- [ ] Web.Frontend (Topbar CxC tab, KPIs, SlideOver, Modals, Settings, Vitest/node:test + lint + build)
- [ ] Integration & Regression Tests (PostgreSQL concurrency/accounting + WPF + Web)
