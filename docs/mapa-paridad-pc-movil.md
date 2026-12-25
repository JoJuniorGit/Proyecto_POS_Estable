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
| Auth | Login usuario/contraseña | OK | Parcial | Tests de autenticación existentes | `session.test.ts` 5/5 (pairing, PIN, ventana, bloqueo) | Móvil: token cacheado + PIN; E2E en hardware pendiente |
| Auth | Roles/RBAC (Admin/Manager/Cashier/Driver) | OK | Parcial | `AuthorizationTests`, `ICurrentUserService` | `session.test.ts` (rol congelado; Chofer bloqueado) | Móvil congela RBAC al vincular |
| Auth | Cambio de contraseña / security stamp | OK | No aplica v1 | Endpoints existentes | — | Se resuelve online |
| Catálogo | Alta/edición de producto | OK | Parcial | `InventoryService.ProductCrud` + 04-C (`DesktopOfflineCatalogTests`, outbox/merge) | `store.test.ts` create/update/outbox; `sale.test.ts` | Móvil crea/edita offline sin costo; dedupe por SKU; E2E hardware pendiente |
| Catálogo | Variantes / productos padre-hijo | OK | Parcial | `ProductVariantsTests` | Snapshot + detalle leen variantes; no crea variantes | Móvil v1 solo lectura de variantes |
| Catálogo | Categorías y jerarquía | OK | Parcial | `CategoryServiceTests` | `store.test.ts` snapshot/categorías | Móvil v1 solo lectura |
| Catálogo | Import/export masivo | OK | No aplica v1 | `ProductsController.ImportExport` | — | Solo PC |
| Catálogo | Actualización masiva de precios | OK | No aplica v1 | `BulkPricesControllerTests` | — | Solo PC; crea versión/batch |
| Precios | Listas retail/wholesale | OK | Parcial | Checkout y `UpdatePriceList` | `sale.test.ts` retail/wholesale; `store.test.ts` snapshot | Snapshot completo offline; E2E hardware pendiente |
| Precios | Versionado append-only | OK | Parcial | Handoff 02 + `CatalogPush_Roundtrip_PreservesPricesForOtherDevices` (04-A) + 04-C (`PriceUpdateOffline_CreatesNewVersion_NoInPlaceMutation`) | `store.test.ts` updateProduct crea versión nueva | Versión nueva por cambio; nunca UPDATE in-place |
| Precios | Precio por factura de proveedor | OK | No aplica v1 | `SupplierInvoiceService` + 04-C (staging local + confirm diferido) | — | Móvil recibe versiones del hub; captura de factura queda en PC |
| Precios | Tasa BCV y snapshot por venta | OK | Parcial | `ExchangeRateHistory`, ventas; fallback local 04-A | `store.test.ts` pull ExchangeRate; `sale.test.ts` snapshot | Replicar tasa con `EffectiveAtUtc` |
| Inventario | Stock actual y movimientos | OK | Parcial (solo lectura + descuento local) | `StockMovement`, servicios | `store.test.ts` descuento local y movimientos de venta | Móvil muestra stock; no ajusta; hub reconcilia |
| Inventario | Stock negativo permitido | OK | Parcial | `AllowNegativeStock` | `store.test.ts` setting replicado; venta local permite negativo | Setting replicado |
| Proveedores | Facturas de proveedor | OK | No aplica v1 | `SupplierInvoicesController` + 04-C (`SupplierInvoiceOffline_ConfirmAndSync_LinksGlobalProduct`) | — | PC: staging local, OCR online, confirm diferido; móvil fuera de v1 |
| Clientes | Alta/edición y búsqueda | OK | No aplica v1 | Servicios existentes | — | Venta móvil usa cliente por defecto del hub |
| Ventas | Checkout y carrito | OK | Parcial | `SalesService.Checkout` | `sale.test.ts` carrito/totales; `store.test.ts` venta local | Reglas compartidas; E2E hardware pendiente |
| Ventas | Pago dual USD/BsS y mixto | OK | Parcial | `pos-financial-integrity`, tests | `sale.test.ts` mixto/vuelto/cobertura dual | Incluye vuelto y redondeo |
| Ventas | Descuentos y listas por venta | OK | Parcial | `UpdatePriceList` | `sale.test.ts` precio manual role-gated; listas | Precio manual Admin/Gerente enforce server-side (ANEXO CXVII); autenticidad de precio con versión (06-B); vigencia 06-C; cota inferior de `occurredAt` por último cierre (06-D, ANEXO CXX) |
| Ventas | Apartados / hold orders | Relevar | No aplica v1 | `SalesService.HoldOrders` | — | Confirmar alcance |
| Ventas | Anulaciones/devoluciones | Relevar | No aplica v1 | Servicios existentes | — | Fuera de v1 |
| Historial | Lista y búsqueda por fecha | OK | Parcial | `SalesHistoryService` | `store.test.ts` historial/BusinessDay/corrección | Móvil usa `BusinessDay`; E2E hardware pendiente |
| Historial | Búsqueda por texto | OK | Parcial | `SalesHistoryService` | `store.test.ts` búsqueda local (cliente/producto) | Cliente, cajero, comprobante |
| Caja | Turnos / shifts | OK | No aplica v1 | `ShiftsController` | — | Móvil no cierra caja en v1 |
| Caja | Cierre diario / Reporte Z | OK | No aplica v1 | `DailyClosureService` | — | Handoff 0 |
| Caja | Arqueo / cash drawer | OK | No aplica v1 | Tests de cash drawer | — | Solo PC |
| Caja | Caja chica | OK | No aplica v1 | `PettyCash` | — | Solo PC |
| Crédito | CxC, abonos, estados de cuenta | OK | OK | `CreditDebtCxcTests`, `CreditDebtWpfTests`, `CreditReceivablesDashboardTests`; Web `CreditReceivablesPage.mount.test.js`, `creditApi.test.js` | `CreditScreen.tsx`, `domain/credit.test.ts`, `DebtLineSheet.tsx`; `session.test.ts` (`canViewCredit`) | Móvil en línea (Admin/Manager/Cashier); Desktop PC principal y secundarias; Web; sin caché CxC offline |
| Crédito | Deudores frecuentes y nueva deuda desde CxC (productos con descuento de stock o monto manual + concepto) | OK | OK | `CreditDebtCxcTests` (alta, idempotencia, cupo, stock, sin factura/historial), `CreditDebtWpfTests`, Web `NewCreditDebtModal` + `creditApi.test.js` | `CreditScreen.tsx` (Nueva deuda, deudores frecuentes), `domain/credit.test.ts` | Sin factura ni historial hasta el cobro; elegibilidad crediticia server-side |
| Crédito | Línea cobrable de deuda en el carrito (total o parte; cada cobro entra como venta) | OK | OK | `CreditDebtCxcTests` (carrito, cierre, imputación, sin doble caja/cierre, imputación por venta), `CreditDebtWpfTests`; Desktop `PosView`/`AddReceivableLineDialog`; Web `AddReceivableLineModal` + `CartTable`; sin modo Crédito en checkout | `SaleScreen.tsx` + `DebtLineSheet.tsx` + `domain/sale.test.ts` (`previewPayments` con total extra) | Móvil: venta con deuda solo en línea; ventas offline siguen sin línea de deuda |
| Reportes | Reportes y exportaciones | OK | No aplica v1 | Controladores/servicios | — | Solo PC |
| Auditoría | Ventas de caja cerrada por Punto, Biopago y Transferencia / Pago Móvil | OK | OK | `SalesAuditServiceTests`, `SalesAuditControllerTests`, `SalesAuditViewModelTests`, `AuditNavigationTests`; Web `AuditPage.test.js` + `auditApi.test.js` | `src/domain/salesAudit.test.ts` (dominio + GET del HubApi) | Admin/Manager; Desktop (PC principal y secundarias), Web y Mobile; solo lectura, scroll sin paginación; requiere hub en línea (Mobile sin caché local) |
| Settings | Settings globales | OK | Parcial (lectura) | `SettingsController` | `store.test.ts` snapshot/pull settings | Móvil lee; no muta |
| Settings | Switch de facturación | OK | Parcial (lectura) | Handoff 0 + tests de facturación | `store.test.ts` pull `Invoicing.Enabled` | `Invoicing.Enabled`, default false |
| Vínculo | Pairing LAN + QR | OK | Parcial | `PairingController`, tests | `PairingScreen` + `client.ts` parse QR; sin E2E hardware | Token efímero single-use |
| Vínculo | Pairing por internet | OK | Parcial | Handoff 05: `f2643887` (backend), `79ed581b` (desktop); `PairingRemoteTests` | Login+claim móvil implementados; E2E internet/hardware pendiente | Código corto, TLS obligatorio, registro/revocación |
| Sync | Outbox / cursor / idempotencia | OK | Parcial | Handoff 01 + 01-B (`SyncJournalCommitOrderTests`) + 04-B (`DesktopOfflineSalesTests`, outbox real) | `engine.test.ts` push por fases, cursor, merge, replay | PC con push/pull real; móvil validado contra fake hub |
| Sync | Snapshot catálogo/precios | OK | Parcial | Handoff 02 + store local 04-A (`LocalStore_PersistsSnapshot_AfterRestart`, `Snapshot_Roundtrip_...`) | `engine.test.ts` snapshot paginado + checksum .NET fixture | Completo offline; E2E hub real pendiente |
| Sync | Ventas offline / historial | OK | Parcial | Handoff 03 (hub) + 04-B (`DesktopOfflineSalesTests` 9/9) | `store.test.ts` venta/outbox/confirmación; `engine.test.ts` resultado Sale | Móvil vende offline; E2E hardware pendiente |
| Offline | PC secundaria opera sin hub | OK | — | 04-A catálogo/tasa + 04-B ventas/outbox + 04-C catálogo editable/facturas (`DesktopOfflineCatalogTests`) | — | Límites de costo/factura documentados en ANEXO CXV |
| Offline | Móvil opera sin internet | — | Parcial | — | Catálogo/precios/ventas/historial locales; 32 tests móviles | Falta E2E en teléfono real y modo avión |
| Instalación | Instalador hub/desktop | Parcial | No aplica v1 | Handoff 07 + 07-B + 07-C: rol Hub/Cliente en `setup.iss`, PostgreSQL local por descarga (checkbox Hub-only, URL/SHA, `Ensure-Postgres.ps1`, `CommandCenterDb`), silencioso `/ROLE=client`+`/HUBURL`, `Configure-PosClient.ps1` con `ExecAsOriginalUser`, `restore-postgres.ps1` con stop protegido, `Test-InstallerIdempotency.ps1` | — | Release interno sin firmar; instalación limpia/upgrade multiusuario en VM pendiente de entorno |
| Instalación | Distribución/upgrade móvil | — | Pendiente | Handoff 07: `docs/MOBILE-DISTRIBUTION.md` (EAS/prebuild firmado, keystore fuera del repo) | — | APK no generado ni probado en dispositivo en esta sesión |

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
| 2026-12-09 | `e98c8bac`, `e440f31b`, `93ddb1a5`, `31471e59`, `c80be888`, `a19fd8e1` | Auth offline, Catálogo, Precios, Ventas, Historial, Sync, Vínculo, Offline móvil | Mobile 32/32 + typecheck + export; .NET build 0/0; suite 4866/4866 | — | Sesión 06 + revisión | App v1; hardware/APK pendiente; precio manual enforce server-side (ANEXO CXVII); autenticidad 06-B completada |
| 2026-12-09 | `b000b295` | Precio autenticado por versión, Ventas offline | Build 0/0; móvil 32/32; focused 28/28; suite 4872/4872 con PostgreSQL 16.4 | — | Sesión 06-B + revisión | Versión obligatoria y precio validado; vigencia 06-C completada; retrodatación cerrada 06-D |
| 2026-12-09 | `3b980d8f` | Precio vigente por occurredAt, Ventas offline | Build 0/0; focused 23/23; suite 4876/4876 con PostgreSQL 16.4 | — | Sesión 06-C + revisión | Versión futura/no vigente rechazada; retrodatación cerrada 06-D |
| 2026-12-09 | `a1664730`, `cfb5a69f`, `6b533e2c` | Cota inferior de occurredAt, Ventas offline | Build 0/0; focused 30/30; suite 4883/4883 con PostgreSQL 16.4; baseline 4882/4882 | — | Sesión 06-D + revisión | Retrodatada a día cerrado rechazada antes de precio/stock; fix último cierre por BusinessDay (cierre retroactivo); residual regularización/skew (ANEXO CXX) |
| 2026-12-09 | `feat(8.225)` (local) | Instalación hub/desktop, distribución móvil | `Test-InstallerIdempotency.ps1 -SkipLive` OK (sintaxis/estructura/contrato/guards); build 0/0; suite con fallos PG ambientales registrados | — | Sesión 07 | Rol Hub/Cliente, client_settings con merge, restore -Force, doc EAS; VM limpia, APK/dispositivo y restore real pendientes (ANEXO CXXI) |
| 2026-12-09 | `40a8643e`, `9ad7c468` + fixes 07-B | Instalación hub/desktop | Release sin -Fast OK; `/ROLE=client` silencioso sin backend/servicio; `client_settings` en perfil del operador; restore fallido reinicia el servicio; `-SkipLive` OK; build 0/0; suite 4816/4883 (67 PG-lane); npm audit 0 | — | Sesión 07-B | Artefacto interno NOTSIGNED (sin certificado, excepción documentada); VM multiusuario/upgrade, restore real y APK pendientes (ANEXO CXXI-F) |
| 2026-12-12 | `feat(8.229)` (local) | Instalación hub: PostgreSQL local por descarga | ISCC 7.1.1 0/0; `Test-InstallerIdempotency.ps1 -SkipLive` OK (07-C incluido); `Ensure-Postgres` validado con PG 16.6 extraído (SHA, DB, reintento por estado, puerto ocupado); publish Backend/Desktop con `-p:NuGetAudit=false` | — | Sesión 07-C | VM limpia con internet, instalación EDB real y uninstall en hub real pendientes; baseline `dotnet build` bloqueado por advisory NU1903 preexistente (ANEXO CXXIII) |

## 7. Criterio de cierre del mapa

- Ninguna fila comparable queda `Relevar` sin fecha.
- Toda fila `OK` de PC tiene evidencia; toda fila móvil `OK` tiene evidencia en dispositivo real.
- Los `No aplica v1` están justificados por el alcance D12 del plan maestro.
