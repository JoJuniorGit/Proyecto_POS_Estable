# Architecture — Backend (Módulos, Persistencia, Middleware, Seguridad)

> Módulos del backend, contextos de datos, pipeline de middleware y seguridad.

---

## 2. Módulos del Backend

### 2.1 `Core` — Librería Compartida

Dependencias: **Ninguna** (raíz del grafo).

| Componente | Contenido |
|---|---|
| `Entities/` | BaseEntity + entidades de catálogo, clientes, stock, proveedores y conteos. `StockReservation` queda como legacy sin flujo activo. |
| `DTOs/` | BulkImportRequestDto, CustomerDto, PagedResultDto, ProductDto, SaleDto, UserDto |
| `Interfaces/` | ICurrentUserService, IInventoryService, ISystemSettingsService |
| `Events/` | DomainEvents (IDomainEventHandler, IDomainEventDispatcher, DomainEventDispatcher) + SaleMadeEvent |
| `Helpers/` | PricingCalculator, TimeZoneHelper, DefaultCustomerMarkers, ManualPriceConsistency |

**Entidades principales:**
- `User` (Core) — Cédula, Username, PasswordHash, Role, MustChangePassword
- `Product` (Core/Inventory) — SKU, precios USD/Bs.S, stock, IsCashAdvance
- `Sale` (Sales.Module) — InvoiceNumber, TotalUSD, TotalBsS, AppliedRate, ClaimedByUserId/ClaimAction/ClaimedAtUtc
- `CashDrawerSession` (Sales.Module) — OpeningBalanceLocal, ClosingBalanceLocal, UserId
- `Receivable` / `CustomerCreditLot` / `SalesReturn` (Sales.Module) — cartera CxC, saldo a favor y devoluciones

### 2.2 `Sales.Module`

Dependencias: `Core`

| Componente | Contenido |
|---|---|
| `Services/` | SalesService (partials por caso de uso: Checkout, Pricing, Payments, HoldOrders, CreditSales, CreditPayments, CreditReturns, History, CashAdvance, Deliveries), CashDrawerService, DailyClosureService, CreditService, CustomerCreditService, SalesReturnService |
| `Data/` | SalesDbContext |
| `Migrations/` | Migraciones EF Core versionadas |

### 2.3 `Inventory.Module`

Dependencias: `Core`

| Componente | Contenido |
|---|---|
| `Services/` | InventoryService (partials: ExchangeRate, StockDeduction, CatalogQueries, Import, Export, ProductCrud, ProductUpdates, BulkPrices, VariantQueries, Returns) |
| `Data/` | InventoryDbContext |
| `EventHandlers/` | InventorySaleMadeEventHandler |

### 2.4 `Backend.API`

Dependencias: Core, Sales.Module, Inventory.Module

| Componente | Contenido |
|---|---|
| `Controllers/` | 31 controladores REST (42 archivos `.cs` con partials) |
| `Hubs/` | ExchangeRateHub y AuthorizationHub (SignalR) |
| `Jobs/` | 7 BackgroundServices: BCV, CreditMora, Outbox, Backups, IdempotencyCleanup, StockMovementArchiver, AuthorizationExpiry |
| `Middleware/` | GlobalExceptionHandler, VersionCheck, SecurityHeaders, SecurityStampValidation, MustChangePassword, StartupReadiness |

---

## 5. Contextos de Datos

### 5.1 InventoryDbContext

| DbSet | Descripción |
|---|---|
| `Products` | Catálogo |
| `StockMovements` | Historial de movimientos |
| `StockMovements_Archive` | Archivado histórico |
| `StockReservations` | Legacy sin flujo activo (pendiente de retiro) |
| `SystemSettings` | Config key-value |
| `ExchangeRateHistory` / `CurrencyPairRates` | Tasas BCV y pares manuales |
| `Supplier*`, `Categories`, `StockCount*`, `BackupExecutionLogs` | Proveedores, categorías, conteos y respaldos |

### 5.2 SalesDbContext

| DbSet | Descripción |
|---|---|
| `Users` | Usuarios (Admin, Cashier, Driver) |
| `Customers` | Clientes |
| `Sales` | Cabeceras de ventas |
| `SaleItems` | Detalle de ventas |
| `SalePayments` | Pagos |
| `CashDrawerSessions` | Sesiones de caja |
| `CashDrawerSessionMethodBalances` | Saldos físicos por método |
| `CashTransactions` | Movimientos de efectivo |
| `DailyClosures` | Cierres diarios |
| `Receivables` / `ReceivablePayments` | Cartera CxC y abonos |
| `CustomerCreditLots` / `CustomerCreditMovements` | Saldo a favor |
| `SalesReturns` / `SalesReturnItems` | Devoluciones y cambios |
| `PettyCashExpenses` | Caja chica |
| `ManagementClaims` / `ManagementClaimAudits` | Bloqueos de gestión |
| `PaymentMethods` / `PaymentMethodFeeRules` | Medios de pago y comisiones |
| `AuthorizationRequests` / `AuthorizationAudits` | Autorizaciones remotas |
| `OutboxMessages` | Mensajes SignalR |
| `IdempotentRequests` | Registro forense de idempotencia |

### 5.3 Relaciones

Ambos contextos apuntan a la misma BD (`CommandCenterDb`) y al schema por defecto; cada uno mapea su propio conjunto de tablas. `SaleItems.ProductId` es una referencia lógica indexada al catálogo de Inventory, sin FK cruzada de EF.

---

## 7. Pipeline de Middleware

```
Request
  │
  ▼
HostFiltering (AllowedHosts) → ForwardedHeaders (X-Forwarded-For/Proto)
  → RequestMetrics → GlobalExceptionHandler (RFC 7807) → SecurityHeaders
  → StartupReadiness (503 mientras inicializa la BD) → HTTPS redirect/HSTS
  → ResponseCompression → StaticFiles → CORS → RateLimiter
  → VersionCheck (X-Client-Version) → SecurityAudit
  → Authentication (JWT) → SecurityStampValidation → Authorization → MustChangePassword
  → MapControllers / MapHub (exchange-rate, authorization) / SPA fallback
```

### Manejo de Excepciones (RFC 7807)

| Excepción | HTTP | Error Code |
|---|---|---|
| `KeyNotFoundException` | 404 | NotFound |
| `ArgumentException` | 400 | BadRequest |
| `DbUpdateConcurrencyException` | 409 | ConcurrencyConflict |
| PostgreSQL `23505` | 409 | UniqueConstraintViolation |
| PostgreSQL `23502` | 400 | NotNullConstraintViolation |
| `Exception` | 500 | InternalServerError |

---

## 12. Seguridad

### Autenticación
- **JWT Bearer** con clave simétrica (`JWT_SETTINGS_KEY`)
- Tokens HMAC-SHA256, expiración configurable (ClockSkew = 0)
- `SecurityStamp` por usuario validado en cada request mutante; el logout cierra solo la sesión del dispositivo
- MustChangePassword para usuarios semilla

### Autorización
- Roles: `Cashier`, `Manager`, `Admin`, `Driver`
- Control por endpoint (Authorize attributes); `Driver` bloqueado en ventas, caja y cierres
- Identidad y rol se resuelven exclusivamente de los claims del JWT (`sub`/NameIdentifier, Role); no se confía en headers de usuario

### Contraseñas
- `PasswordHasher` PBKDF2-SHA256 con 600,000 iteraciones y rehash transparente
- Contraseña semilla desde variable de entorno
- Login obliga cambio para admin semilla
