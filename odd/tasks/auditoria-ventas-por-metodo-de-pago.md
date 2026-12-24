# Auditoría de ventas por medio de pago (reemplaza Kardex / Auditoría)

Objective: retirar la sección Kardex / Auditoría y crear «Auditoría» para revisar las ventas de la última caja cerrada (y cajas anteriores) separadas en tres listas: Punto, Biopago y Transferencia / Pago Móvil, sin paginación (solo scroll), visible en Desktop (PC principal y secundarias), Web y app móvil. Branch: V0.20-mobile-remoto. Delivery: inline; sin push, sin instalador/APK. Tests: `dotnet build CommandCenter.slnx -c Release -p:NuGetAudit=false`; `dotnet test CommandCenter.Tests/CommandCenter.Tests.csproj -c Release --filter ...`; `npm test` y `npm run lint` en `Web.Frontend`; `npm test` y `npm run typecheck` en `Mobile.Client`.

## Specs

S1. Se elimina la sección «Kardex / Auditoría» de inventario: en Desktop desaparecen el ítem «Kardex / Auditoría», `StockKardexView`, `StockKardexViewModel`, `IStockKardexClientService`/`StockKardexClientService` y su registro DI; en Backend desaparecen `StockMovementsController`, `IStockKardexService`, `StockKardexService` (incluida exportación), `StockKardexDtos` y su registro DI. No quedan referencias de navegación ni pruebas huérfanas. La acción «Auditoría» ocupa el lugar de la sección retirada en Desktop.

S2. Backend expone `GET /api/audit/sales?closureId={id?}` (solo lectura, `[Authorize(Roles = "Admin,Manager")]`, `[RequireSecurityStampValidation]`) con un único payload: `closures` (lista de cierres de caja = `DailyClosures`, más reciente primero; cada uno con `id`, `businessDay`, `closedAtUtc`, `cashierName`), `selectedClosure` (el `closureId` pedido o el último cierre si se omite; si `closureId` no existe responde 404) y `groups` con siempre tres listas en orden: «Punto», «Biopago», «Transferencia / Pago Móvil». Sin cierres devuelve `closures: []`, `selectedClosure: null`, `groups` con las tres listas vacías. Sin paginación: devuelve todas las filas del cierre seleccionado.

S3. Las ventas de una caja cerrada son las ventas `Completed` cuyo `BusinessDay` coincide con el `BusinessDay` del cierre seleccionado. Cada fila es un pago (`SalePayment`) de esas ventas, ordenado por fecha de pago descendente, con: `saleId`, `invoiceNumber` (nulo si no hay comprobante), `paymentDateUtc`, `customerName`, `paymentMethodName`, `referenceNumber`, `amountUsd`, `amountBsS`, `currencyCode`, `isCashAdvance` (`SaleType.CashAdvance`). Se excluyen ventas `Cancelled`, `OnHold`, `Pending` y `Quarantined`. Cada grupo incluye `key`, `label`, `count`, `totalAmountUsd`, `totalAmountBsS` e `items`.

S4. Clasificación de medios de pago por nombre normalizado (sin acentos, minúsculas): «Biopago» si contiene `biopago`; «Transferencia / Pago Móvil» si contiene `transferencia`, `pago movil` o `transfer`; «Punto» si contiene `punto`, `tarjeta`, `tdd` o `tdc` (incluye «Tarjeta (Punto de Venta)», «Tarjeta de Débito (TDD)» y «Tarjeta de Crédito (TDC)»). Cualquier otro medio (Efectivo, Divisas USD, Zelle, métodos personalizados sin esas marcas) no aparece en ninguna de las tres listas.

S5. Desktop WPF: vista «Auditoría» reemplaza a Kardex, visible para Admin/Manager (la misma app instalada en PC principal y PC secundarias). Muestra un selector de caja cerrada con la última cerrada por defecto y permite elegir cajas anteriores; debajo, las tres listas (Punto, Biopago, Transferencia / Pago Móvil) con scroll y sin paginación, cada una con su total y las filas (comprobante, fecha/hora, cliente, método, referencia, monto Bs.S y USD). Si el hub no está disponible muestra un mensaje de error legible y no rompe la UI. Incluye botón Actualizar.

S6. Web (React): nueva página «Auditoría» en el sidebar para Admin/Manager (`roleViews`), con selector de caja cerrada (última por defecto y anteriores seleccionables), las tres listas con scroll y sin paginación, totales por lista, estados de carga/vacío/error y recarga. Consume el endpoint de S2.

S7. App móvil (React Native): nueva sección «Auditoría» en el menú para Admin/Manager, con selector de caja cerrada (última por defecto y anteriores seleccionables), las tres listas en un `ScrollView` sin paginación, totales por lista y estados de carga/vacío/error. Requiere hub en línea: sin conexión muestra un aviso legible. Consume el endpoint de S2 vía `HubApi`.

S8. Pruebas: backend (servicio + controller + clasificador), Desktop (ViewModel de Auditoría y política de navegación), Web (servicio/página/roleViews) y Mobile (dominio/mapeo y API). Build Release 0 errores/0 advertencias, `npm test` y `npm run lint` Web limpios, `npm test` y `npm run typecheck` Mobile limpios. Documentar ANEXO en `docs/reporte.txt` y actualizar `docs/mapa-paridad-pc-movil.md` si aplica.

## Tasks

- [ ] T1. Backend: DTOs, `ISalesAuditService`/`SalesAuditService`, `SalesAuditController`, registro DI y pruebas (S2-S4, S8). Route: inline.
- [ ] T2. Desktop: quitar Kardex (vista, VM, cliente, navegación, DI) y agregar vista/VM/cliente de Auditoría + pruebas (S1, S5, S8). Route: inline.
- [ ] T3. Backend: eliminar el soporte de Kardex (controller, servicio, DTOs, interfaz, DI, pruebas) (S1). Route: inline.
- [ ] T4. Web: página/servicio/ruta/sidebar de Auditoría + pruebas (S6, S8). Route: inline.
- [ ] T5. Mobile: pantalla/servicio/API/demo/menú de Auditoría + pruebas (S7, S8). Route: inline.
- [ ] T6. Verificación integral, ANEXO, mapa de paridad y estado final (S8). Route: inline.

## Log

L1. (2026-12-24) Usuario: «vamos a quitarlo y hacer una seccion nueva llamada "auditoría" que va a mostrar tres listas separando las ventas de la ultima caja cerrada (y que se puedan seleccionar cajas anteriores) por punto, biopago, y transferencia/pago móvil para su revisión. no debe haber paginación, sino scroll. y agregala tambien para que sea visible a las pc secundarias y la app movil»
L2. (2026-12-24) Decisiones de alcance: «caja cerrada» = cierre de caja (`DailyClosure`, el flujo «CERRAR CAJA» que cierra el día de negocio) y «cajas anteriores» = cierres previos; ventas de la caja = ventas `Completed` con `BusinessDay` del cierre. «Punto» agrupa los métodos de tarjeta/punto de venta (incluye TDD y TDC); «Biopago» y «Transferencia / Pago Móvil» por nombre. Desktop es la app de PC principal y PC secundarias; además se agrega en Web y Mobile para cubrir las tres superficies. Acceso Admin/Manager como el Kardex retirado.
