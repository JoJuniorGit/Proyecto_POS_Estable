# Architecture — Web (React, Flujos de Eventos, Multi-Format)

> Cliente web React, flujos de eventos de dominio/SignalR y motor multi-formato monetario.

---

## 3.1 Web Frontend (React 19 + Vite 8)

Dependencias: Backend API (HTTP + SignalR)

| Categoría | Contenido |
|---|---|
| **Pages** (14 principales + 3 subpáginas de Settings) | LoginPage, PosPage, CatalogPage, HistoryPage, ProfitabilityPage, InventoryHealthPage, PendingOrdersPage, PendingPickupsPage, CreditReceivablesPage, RegisterPage, RegisterClosePage, StockCountPage, SettingsPage, ExchangeRatePage; SettingsCurrencyFormat, SettingsPairing, SettingsPaymentMethods |
| **Components** (67) | Organizados por dominio: authorization, checkout, credit, layout, pending, pos, register, returns, settings, stockcount, shared, ui |
| **Context** (8) | AuthContext, CartContext, CurrencyFormatContext, ExchangeRateContext, ExchangeReturnContext, MonetaryProfileContext, ThemeContext, TopbarContext |
| **Services** (25) | api.js, salesApi, creditApi, cashDrawerApi, salesReturnApi, paymentApi, customerCreditApi, signalr, etc. |

**Dependencias npm:**
- `@microsoft/signalr` ^10.0.5
- `@zxing/library` ^0.23.0
- `lucide-react` ^1.27.0
- `react` ^19.2.7

---

## 4. Flujos de Eventos

### 4.1 SaleMadeEvent (DomainEventDispatcher)

```
SalesService ──► IDomainEventDispatcher ──► InventorySaleMadeEventHandler
(venta completada, post-commit)              (deducción idempotente)
```

- La deducción normal ocurre dentro de la transacción de `CompleteSale`; el evento post-commit es una red de seguridad idempotente que verifica los movimientos por `SaleId` antes de deducir.
- Handler con 3 reintentos y backoff; ítems `IsCashAdvance` se excluyen de la deducción física.
- `Core.Events.DomainEventDispatcher` resuelve `IDomainEventHandler<TEvent>` por DI; no hay MediatR en el stack.

### 4.2 ExchangeRateHub (SignalR)

**Modelo Híbrido:**
- **Automático:** `BcvExchangeRateJob` cada 2 horas
- **Manual:** Admin sincroniza con `POST /api/exchange-rate/sync-bcv` o tecla F5
- **Fallback:** Si no hay cotización del día, usa último registro histórico válido

**Propagación:** Cambio → persiste en `ExchangeRateHistory` → invalida la caché de tasa BCV del inventario → recalcula ventas en espera → emite `ReceiveRateUpdate` + `OnHoldSalesUpdated` vía SignalR.

### 4.3 HealthPolling (Desktop)

```
HealthPollingService ──► GET /health cada 3s ──► ClientStateService
```

### 4.4 VersionCheck

```
VersionCheckService ──► GET /api/system/version-check ──► {serverVersion, minimumClientVersion, updateServerUrl, isClientCompatible}
    │ (si incompatible)
    ▼
VersionLockoutDialog → Shutdown()
```

### 4.5 Motor Multi-Formato Monetario

Dos estándares numéricos gobernados globalmente:

1. **Venezolano Contable:** separador miles `.`, decimal `,` → `172.786,94`
2. **Internacional:** separador miles `,`, decimal `.` → `172,786.94`

**Regla de Parseo Universal (`parseAmount`):**
- Un solo separador → decimal
- Dos+ separadores → último es decimal, precedentes son miles

**Utilidades:** `formatAmount`, `formatBsS`, `formatUSD`, `parseAmount` (Web) / `NumericCalculatorBehavior.ParseAmount` (WPF).
