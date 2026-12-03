# Switch de facturación, hora de cierre y día de negocio

Feature: `switch-facturacion-dia-negocio`
Branch: `V0.20-mobile-remoto`
Delivery: `ask-on-risk` (sin push/PR/merge sin autorización)
Runner: `dotnet build CommandCenter.slnx -c Release`; `dotnet test`; Web `npm test` + `npm run lint`

## Specs

- **S1** `Invoicing.Enabled` en `SystemSetting`, default efectivo **false**. `GET /api/settings/invoicing` devuelve `{ enabled: bool }` y lo puede leer cualquier usuario autenticado que opera caja. `PUT` solo Admin con `CanMutateSettings`; el cambio se audita.
- **S2** Con facturación OFF, Desktop y Web no muestran la etiqueta "Factura" en checkout, éxito, recibos, historial ni búsqueda. Se mantiene el consecutivo interno en `InvoiceNumber` y se rotula "Comprobante". Las ventas históricas conservan sus números.
- **S3** Con facturación OFF, Desktop y Web permiten elegir la hora de cierre. Con facturación ON se conserva el comportamiento actual (`now`, ventana hasta medianoche). La hora elegida se valida: no futuro (±5 min), no más de 24 h de retroceso, posterior al cierre previo. Se audita y se persiste en `DailyClosure.ClosureDate`.
- **S4** La ventana del cierre termina en la hora seleccionada; los esperados por método y el Reporte Z usan ese corte. Los cierres con facturación ON no cambian.
- **S5** `Sale.BusinessDay` y `DailyClosure.BusinessDay` (`DateOnly`) con backfill. Al crear una venta se asigna el día abierto (último cierre + 1; sin cierres, fecha local de la venta). Al cerrar con corte `C`, en la misma transacción las ventas `Date < C` quedan en el día cerrado y las `Date >= C` pasan al día siguiente; no se tocan días ya cerrados. `DailyClosure` guarda también si aplicó corte (`UsedCutoff`).
- **S6** Historial y búsqueda por fecha filtran por `BusinessDay` (fechas locales), no por `Date`. `SaleHistoryDto` expone `BusinessDay`; la UI muestra la fecha de ocurrencia y, si difiere, el día de negocio. El filtro se rotula "Día de negocio".
- **S7** Cierres con facturación ON conservan su comportamiento. No se modifica la app móvil, sync offline, OCR ni precios.
- **S8** Build 0/0, tests .NET/Web y lint; ANEXO en `docs/reporte.txt`. Los fallos ambientales de PostgreSQL se documentan, no se ocultan.

## Tasks

| ID | Specs | Route | Status | Evidence |
|---|---|---|---|---|
| T1 | S1 | inline | implemented | `InvoicingSettingsController`, `SettingKeys.Invoicing`, default false; `InvoicingSettingsTests` |
| T2 | S5 | inline | implemented | `Sale.BusinessDay`, `DailyClosure.BusinessDay/UsedCutoff`, `BusinessDayResolver`, migración `20261203120000` |
| T3 | S5 | inline | implemented | `ResolveOpenBusinessDayAsync` en StartSale/CompleteSale/CashAdvance |
| T4 | S3,S4,S5 | inline | implemented | corte en ambos cierres, `ClosureWindowResolver`, reasignación transaccional |
| T5 | S2,S6 | inline | implemented | historial por BusinessDay, DTO, recibos |
| T6 | S1,S2 | inline | implemented | Desktop toggle + etiquetas |
| T7 | S3,S4 | inline | implemented | Desktop selector fecha/hora |
| T8 | S6 | inline | implemented | Desktop historial/día de negocio |
| T9 | S1,S2 | inline | implemented | Web tarjeta + etiquetas |
| T10 | S3,S4 | inline | implemented | Web datetime-local + Z |
| T11 | S6 | inline | implemented | Web historial/día de negocio |
| T12 | S8 | inline | blocked | Build/tests no ejecutables: sin .NET SDK; Web sin node_modules |

## Log

- **L1** Solicitud original completa: `docs/handoffs/2026-11-30-switch-facturacion-cierre-hora-historial.md` (entregada verbatim en el repositorio). Decisión del mantenedor (2026-12-03): con facturación apagada, **Admin, Manager y Cashier** pueden fijar la hora de cierre, con validación y auditoría. Se mantiene el consecutivo interno en `InvoiceNumber`; solo cambia la presentación (decisión 3.1.1). Backfill conservador: `BusinessDay` = fecha local de la venta para filas existentes; cierres históricos se numeran secuencialmente para evitar duplicados. Default false en instalaciones existentes: documentar impacto.
- **L2** Restricción ambiental detectada: no hay .NET SDK instalado en esta máquina (`dotnet --list-sdks` vacío; solo runtime 8.0.22). No se puede ejecutar build, tests ni `dotnet ef`. La migración se escribirá a mano y el build/test queda pendiente de evidencia en un entorno con SDK .NET 10. No se afirmará un veredicto no ejecutado.
- **L3** Implementación completada en código para T1-T11. Backend: switch + endpoints, `BusinessDay`/`UsedCutoff`, resolver, migración/backfill conservador, corte en ambos cierres, reasignación transaccional, historial por día de negocio y etiqueta Factura/Comprobante en recibos. Desktop: toggle Admin, selector fecha/hora, etiquetas y día de negocio. Web: contexto de facturación, tarjeta de settings, datetime-local, etiquetas y día de negocio. Tests nuevos agregados. T12 bloqueada por ausencia de SDK .NET 10 y de `node_modules`; no se instalaron dependencias. Riesgo residual: la migración y los cambios C# no fueron compilados en este entorno.
- **L4** Commits: `d3eb1c17` backend/migración/tests; `184b3922` Desktop; `e6afff71` Web/docs; `59a5dc17` refresco del switch al navegar. Sin push ni PR.
