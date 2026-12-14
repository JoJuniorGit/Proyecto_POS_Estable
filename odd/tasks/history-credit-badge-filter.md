# Historial de Ventas — distintivo Crédito y filtro por condición

Objetivo: marcar las ventas a crédito en el historial (lista y detalle) y filtrar por condición en Backend.API, Web.Frontend y Desktop.Client (WPF).
Branch: trabajo local sobre la rama actual; sin commit automático (pedido explícito del usuario).
Runner: `dotnet build CommandCenter.slnx -c Release`, `pwsh scripts/Run-FocusedTests.ps1`, `pwsh scripts/Run-DotNetTestsBatched.ps1`, `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint`, `npm --prefix Web.Frontend run build`.

## Specs

S1. Backend, identificación autoritativa: exponer en el DTO de listado y de detalle del historial si la venta se originó a crédito (`isCredit`) y su estado de cartera (`Pendiente`, `Parcial`, `Pagada`/`Saldada`), conservando la marca cuando la deuda ya fue saldada. Campos aditivos, sin romper llamadas existentes.

S2. Backend, filtro de servidor: parámetro de consulta opcional (`saleCondition`) con los valores `all` / `cash` / `credit`, aplicado en la consulta paginada y en el `totalCount`, combinable con búsqueda de texto, rango de fechas y alcance por cajero. Valores desconocidos o vacíos se comportan como `all`.

S3. Web, lista: pill compacta `Crédito` de alto contraste en modo claro y oscuro (WCAG AA), `shadow-none`, diferenciada de `Anulada`/`Devuelta`, sin desalinear columnas ni provocar saltos de línea.

S4. Web, detalle: la misma pill `Crédito` en la cabecera del modal, junto al N° de factura y estado, más el estado resumido de la obligación (`Pendiente`, `Parcial` o `Saldada`) con el saldo en formato `es-VE`, `tabular-nums` y respeto a modo `Single`/`Dual`.

S5. Web, filtro: control `Condición` (`Todas`, `Contado`, `Crédito`) integrado en la barra de filtros; al cambiar vuelve a la página 1, se combina con buscador y fechas, y `Limpiar` lo restablece a `Todas`.

S6. WPF, lista: pill `Crédito` en la grilla del historial y `ComboBox` homologado `Condición` (`Todas`, `Contado`, `Crédito`) en la barra de filtros; al cambiar vuelve a la página 1 y `Limpiar` lo restablece a `Todas`.

S7. WPF, detalle: pill `Crédito` en la cabecera del slide-over y estado resumido de la obligación con saldo (Single/Dual).

S8. Regresión cero: preservar paginación anclada, densidad de tabla, exportaciones/impresión, `data-testid`, contraste claro/oscuro y soporte `Single`/`Dual`. Sin librerías ni paquetes nuevos. Sin commit automático.

S9. Pruebas Backend: DTO de listado y detalle devuelve `IsCredit`/estado de cartera (pendiente y saldada) y el filtro devuelve solo crédito, solo contado o todas, respetando paginación y filtros combinados.

S10. Pruebas Web y WPF: badge `Crédito` visible en fila y detalle, filtro correcto por `Todas`/`Contado`/`Crédito` y reinicio a `Todas` al limpiar.

S11. Compuerta final: `dotnet build` y `dotnet test` (Backend + Desktop), `npm --prefix Web.Frontend test`, `lint` con `0 warnings / 0 errors`, `build` y `0` bytes `\r` en `Backend.API/wwwroot/index.html`.

S12. Reporte final: criterio usado para identificar ventas a crédito, cambios de contrato/DTO, archivos tocados y resultados de compuerta.

## Tasks

- T1 (S1, S2) Backend: DTO aditivo + mapeo en listado y detalle + parámetro `saleCondition` en controlador, interfaz y servicio — inline, completado (build Release limpio).
- T2 (S9) Backend: pruebas de marca y filtro — inline, completado (3/3 pass en `SalesHistoryCreditConditionTests`).
- T3 (S3, S4, S5) Web: filtro, pills en lista/detalle, CSS y API — inline, completado.
- T4 (S10) Web: pruebas — inline, completado (12/12 pass focalizados).
- T5 (S6, S7) WPF: DTO cliente, servicio, ViewModel, XAML y proyección del detalle — inline, completado.
- T6 (S10) WPF: pruebas de ViewModel y proyección — inline, completado (40/40 pass focalizados).
- T7 (S11, S12) Compuerta y reporte — inline, completado.

## Log

L1: "OBJETIVO GENERAL
Incorporar un distintivo visual claro para las ventas a crédito tanto en la lista de `Historial de Ventas` como en el detalle de la venta/pedido, y agregar un filtro de búsqueda por condición de venta (`Todas` / `Contado` / `Crédito`) con paridad en `Backend.API`, `Web.Frontend` y `Desktop.Client` (WPF). ... [detalle completo en la conversación del 2026-12-12] ... Sin librerías/paquetes nuevos ni commit automático."

L2: Criterio de identificación: `Receivable` es 1:1 con la venta a crédito (Paso 11/12); una venta es a crédito si existe `Receivables.SaleId = Sale.Id` con `Status != Anulada`. Ese criterio conserva la marca tras saldar la deuda y excluye obligaciones anuladas. Estado normalizado: `Pendiente` (Vigente/Vencida), `Parcial`, `Saldada` (Pagada).

L3: Evidencia de compuerta (2026-12-12): `dotnet build CommandCenter.slnx -c Release` → 0 warnings / 0 errores. `Run-DotNetTestsBatched.ps1 -Lane NoDocker` → 5830/5830 pass, 10/10 lotes. `npm --prefix Web.Frontend test` → 1475/1475 pass. `lint` → 0 warnings / 0 errors. `build` → OK. `Backend.API/wwwroot/index.html` → 0 bytes `\r`. Lane Postgres no ejecutada: sin Docker ni `TEST_POSTGRES_CONNECTION` en el entorno.

L4: Decisiones de contrato: parámetro `saleCondition=all|cash|credit` (vacío/desconocido = todas, tolerante); campos aditivos `isCredit`, `creditStatus`, `creditBalanceUSD`, `creditBalanceBsS` en listado y detalle. El saldo Bs.S se congela con `Receivable.HistoricalRate` (nunca la tasa del día). En WPF se agregó el parámetro antes del `CancellationToken`; los setups de Moq se actualizaron porque los árboles de expresión no admiten argumentos opcionales.

L5: Archivos tocados: Backend — `Sales.Module/DTOs/SaleHistoryDto.cs`, `Sales.Module/Interfaces/ISalesService.cs`, `Sales.Module/Services/SalesService.History.cs`, `Sales.Module/Services/SalesHistoryService.cs`, `Backend.API/Controllers/SalesController.History.cs`, `CommandCenter.Tests/Unit/SalesHistoryCreditConditionTests.cs`. Web — `src/services/historyApi.js` (+test), `src/pages/HistoryPage.jsx`, `src/pages/HistoryPage.css`, `src/pages/HistoryPage.test.js`, `src/components/shared/OrderDetailModal.jsx`, `src/components/shared/OrderDetailModal.css`, artefactos `wwwroot` regenerados por `npm run build`. WPF — `Desktop.Client.Core/Services/ISalesService.cs`, `Desktop.Client.Core/Services/SalesService.cs`, `Desktop.Client.Core/ViewModels/SalesHistoryViewModel.cs`, `Desktop.Client.Core/ViewModels/SalesHistoryViewModel.Filters.cs`, `Desktop.Client.Core/Presentation/OrderDetailDrawerModel.cs`, `Desktop.Client/Views/SalesHistoryView.xaml`, `Desktop.Client/Views/Shared/OrderDetailSlideOverControl.xaml`, `CommandCenter.Tests/Unit/SalesHistoryViewModelTests.cs`, `CommandCenter.Tests/Unit/OrderDetailProjectionTests.cs`.

L6: Corrección posterior (2026-12-12): el ComboBox `Condición` mostraba el `ToString()` del record (`SaleConditionOption`) porque el template propio de `EnterpriseComboBoxStyle` no propaga `DisplayMemberPath` al `SelectionBoxItemTemplate`. Se reemplazó por un `ItemTemplate` explícito con `Text="{Binding Label}"`. Build Release 0/0. Sin test automatizado: es markup, la verificación es visual.

