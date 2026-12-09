# Mapa de paridad funcional — Sistema PC ↔ App móvil

**Fecha de creación:** 2026-12-03
**Rama:** `V0.20-mobile-remoto`
**Estado:** documento vivo; se actualiza en cada handoff que toque funcionalidad comparable.

---

## 1. Propósito

Comparar el sistema de PC (Backend + Desktop + Web) con la app móvil y verificar **con evidencia** si están al día funcionalmente. No alcanza con que compartan backend: cada fila debe tener prueba del comportamiento en ambos lados o una justificación explícita de “No aplica”.

## 2. Leyenda

| Estado | Significado |
|---|---|
| `OK` | Implementado y verificado con evidencia en ese lado |
| `Parcial` | Existe, pero faltan casos del alcance |
| `Pendiente` | No implementado |
| `No aplica v1` | Fuera del alcance de la app móvil v1 |
| `Relevar` | Requiere una sesión para confirmar el estado real |
| `Bloqueado` | Depende de una decisión o de otra fase |

Una fila está **“Al día”** solo si: (a) el estado PC es `OK`, (b) el estado móvil es `OK` o `No aplica v1` justificado, y (c) existe evidencia registrada de ambos lados o de la excepción.

## 3. Regla de actualización

- Cada handoff/PR que agregue o cambie una función comparable debe actualizar su fila en el mismo commit.
- Evidencia válida: test automatizado (nombre), caso E2E (ID), o verificación manual con fecha, commit y dispositivo.
- No marcar `OK` sin evidencia; no borrar filas: cambiar estado y nota.
- La app móvil v1 se cerró en: auth offline, catálogo/lista completa, alta de productos, precios, ventas, historial, sync y pairing (plan maestro D12).

## 4. Matriz

| Área | Función | PC | Móvil v1 | Evidencia PC | Evidencia móvil | Gap / nota |
|---|---|---|---|---|---|---|
| Auth | Login usuario/contraseña | OK | Pendiente | Tests de autenticación existentes | — | Móvil requiere auth offline (PIN + token cacheado) |
| Auth | Roles/RBAC (Admin/Manager/Cashier/Driver) | OK | Pendiente | `AuthorizationTests`, `ICurrentUserService` | — | Móvil congela RBAC al vincular |
| Auth | Cambio de contraseña / security stamp | OK | No aplica v1 | Endpoints existentes | — | Se resuelve online |
| Catálogo | Alta/edición de producto | OK | Pendiente | `InventoryService.ProductCrud` + 04-C (`DesktopOfflineCatalogTests`, outbox/merge) | — | PC secundaria crea/edita offline; dedupe por SKU al sincronizar |
| Catálogo | Variantes / productos padre-hijo | OK | Pendiente | `ProductVariantsTests` | — | Incluir en snapshot |
| Catálogo | Categorías y jerarquía | OK | Pendiente | `CategoryServiceTests` | — | Incluir en snapshot |
| Catálogo | Import/export masivo | OK | No aplica v1 | `ProductsController.ImportExport` | — | Solo PC |
| Catálogo | Actualización masiva de precios | OK | No aplica v1 | `BulkPricesControllerTests` | — | Solo PC; crea versión/batch |
| Precios | Listas retail/wholesale | OK | Pendiente | Checkout y `UpdatePriceList` | — | Snapshot completo offline |
| Precios | Versionado append-only | OK | Pendiente | Handoff 02 + `CatalogPush_Roundtrip_PreservesPricesForOtherDevices` (04-A) + 04-C (`PriceUpdateOffline_CreatesNewVersion_NoInPlaceMutation`) | — | Versión nueva por cambio; nunca UPDATE in-place; historial visible en Desktop |
| Precios | Precio por factura de proveedor | OK | Pendiente | `SupplierInvoiceService` + 04-C (staging local + confirm diferido) | — | PC captura offline y confirma al sincronizar; móvil pendiente (06) |
| Precios | Tasa BCV y snapshot por venta | OK | Pendiente | `ExchangeRateHistory`, ventas; fallback local 04-A | — | Replicar tasa con `EffectiveAtUtc` |
| Inventario | Stock actual y movimientos | OK | Pendiente (solo lectura) | `StockMovement`, servicios | — | Móvil v1 muestra stock; no ajusta |
| Inventario | Stock negativo permitido | OK | Pendiente | `AllowNegativeStock` | — | Setting replicado |
| Proveedores | Facturas de proveedor | OK | Pendiente | `SupplierInvoicesController` + 04-C (`SupplierInvoiceOffline_ConfirmAndSync_LinksGlobalProduct`) | — | PC: staging local, OCR online, confirm diferido; móvil pendiente (06) |
| Clientes | Alta/edición y búsqueda | OK | Relevar | Servicios existentes | — | Solo si la venta móvil lo necesita |
| Ventas | Checkout y carrito | OK | Pendiente | `SalesService.Checkout` | — | Móvil offline con reglas compartidas |
| Ventas | Pago dual USD/BsS y mixto | OK | Pendiente | `pos-financial-integrity`, tests | — | Incluye vuelto y redondeo |
| Ventas | Descuentos y listas por venta | OK | Pendiente | `UpdatePriceList` | — | Respetar permisos por rol |
| Ventas | Apartados / hold orders | Relevar | No aplica v1 | `SalesService.HoldOrders` | — | Confirmar alcance |
| Ventas | Anulaciones/devoluciones | Relevar | No aplica v1 | Servicios existentes | — | Fuera de v1 |
| Historial | Lista y búsqueda por fecha | OK | Pendiente | `SalesHistoryService` | — | Móvil usa `BusinessDay` |
| Historial | Búsqueda por texto | OK | Pendiente | `SalesHistoryService` | — | Cliente, cajero, comprobante |
| Caja | Turnos / shifts | OK | No aplica v1 | `ShiftsController` | — | Móvil no cierra caja en v1 |
| Caja | Cierre diario / Reporte Z | OK | No aplica v1 | `DailyClosureService` | — | Handoff 0 |
| Caja | Arqueo / cash drawer | OK | No aplica v1 | Tests de cash drawer | — | Solo PC |
| Caja | Caja chica | OK | No aplica v1 | `PettyCash` | — | Solo PC |
| Crédito | CxC, abonos, estados de cuenta | OK | No aplica v1 | `CreditClientDtos`, tests | — | Solo PC |
| Reportes | Reportes y exportaciones | OK | No aplica v1 | Controladores/servicios | — | Solo PC |
| Settings | Settings globales | OK | Pendiente (lectura) | `SettingsController` | — | Móvil lee; no muta |
| Settings | Switch de facturación | OK | Pendiente | Handoff 0 + tests de facturación | — | `Invoicing.Enabled`, default false |
| Vínculo | Pairing LAN + QR | OK | Pendiente | `PairingController`, tests | — | Token efímero single-use |
| Vínculo | Pairing por internet | OK | Pendiente | Handoff 05: `f2643887` (backend), `79ed581b` (desktop); `PairingRemoteTests` | — | Código corto, TLS obligatorio, registro/revocación; falta cliente móvil (06) |
| Sync | Outbox / cursor / idempotencia | OK | Pendiente | Handoff 01 + 01-B (`SyncJournalCommitOrderTests`) + 04-B (`DesktopOfflineSalesTests`, outbox real) | — | PC con push/pull real; móvil pendiente (06) |
| Sync | Snapshot catálogo/precios | OK | Pendiente | Handoff 02 + store local 04-A (`LocalStore_PersistsSnapshot_AfterRestart`, `Snapshot_Roundtrip_...`) | — | Completo offline en la PC secundaria |
| Sync | Ventas offline / historial | OK | Pendiente | Handoff 03 (hub) + 04-B (`DesktopOfflineSalesTests` 9/9) | — | PC vende offline; móvil pendiente (06) |
| Offline | PC secundaria opera sin hub | OK | — | 04-A catálogo/tasa + 04-B ventas/outbox + 04-C catálogo editable/facturas (`DesktopOfflineCatalogTests`) | — | Móvil pendiente (06); límites de costo/factura documentados en ANEXO CXV |
| Offline | Móvil opera sin internet | — | Pendiente | — | Handoff 06 | Catálogo/precios completos |
| Instalación | Instalador hub/desktop | Parcial | No aplica v1 | `installer/` existente | — | Handoff 07 |
| Instalación | Distribución/upgrade móvil | — | Pendiente | — | Handoff 07 | APK firmado |

## 5. Procedimiento de verificación de paridad

Para cada fila marcada como comparable:

1. Identificar el caso de prueba (test existente o E2E del handoff 08).
2. Ejecutarlo en PC y registrar: comando, salida, commit, fecha.
3. Ejecutarlo en móvil y registrar lo mismo (dispositivo, versión de app, red).
4. Comparar resultados observables: misma regla de negocio, mismos totales, mismo día de negocio, mismos permisos.
5. Actualizar la fila: estado, evidencia y nota de diferencias aceptadas.
6. Si hay diferencia: abrir gap con handoff/ANEXO, no marcarlo `OK`.

## 6. Registro de verificaciones

| Fecha | Commit | Fila(s) | PC (resultado) | Móvil (resultado) | Verificador | Nota |
|---|---|---|---|---|---|---|
| 2026-12-08 | `51963395`, `f0e5a237`, `f9f5f0c5` | Sync snapshot/outbox, Precios versionado, Offline PC | Build 0/0; suite 4831/4831; 11 tests nuevos de store/sync/UI | — | Sesión 04-A | Catálogo/tasa/sesión offline; ventas y edición quedan 04-B/04-C |
| 2026-12-09 | `f2643887`, `79ed581b`, `7b48aa1a` | Pairing por internet | Build 0/0; suite 4847/4847; 16 tests nuevos | — | Sesión 05 | Claim remoto simulado con IP pública + TLS; sin proxy desplegado ni hardware físico |
| 2026-12-09 | `6b496d48` | Sync cursor | Build 0/0; `SyncJournalCommitOrderTests` 1/1; suite 4848/4848 | — | Sesión 01-B | Advisory lock transaccional; secuencia = orden de commit |
| 2026-12-09 | `8dde6764`, `95d9c03a`, `9c38be23`, `663a0477` | Ventas offline, Sync outbox, Offline PC | Build 0/0; suite 4858/4858; `DesktopOfflineSalesTests` 9/9 | — | Sesión 04-B + revisión | Venta local, outbox real, cuarentena, día de negocio; costo canónico corregido (ANEXO CXIV) |
| 2026-12-09 | `251215d0`, `0669b485`, `55f8e7d3`, `5bc68760` | Catálogo offline, Precios versionado, Facturas offline, Offline PC | Build 0/0; suite 4864/4864; `DesktopOfflineCatalogTests` 6/6 + regresión 27/27 | — | Sesión 04-C + revisión | Merge por SKU, precios append-only, facturas diferidas; costo offline no editable/sincronizado (ANEXO CXV) |

## 7. Criterio de cierre del mapa

- Ninguna fila comparable queda `Relevar` sin fecha.
- Toda fila `OK` de PC tiene evidencia; toda fila móvil `OK` tiene evidencia en dispositivo real.
- Los `No aplica v1` están justificados por el alcance D12 del plan maestro.
