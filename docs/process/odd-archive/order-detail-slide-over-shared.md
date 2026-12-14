# Order Detail Slide-Over compartido (Historial + Pedidos Guardados)

Objetivo: extraer el inspector lateral de Historial de Ventas a un `UserControl` reutilizable con modelo de presentación propio y reemplazar el despliegue inline de productos de Pedidos Guardados por ese mismo componente.
Branch: `V0.15` (rama actual; push/PR a decisión del mantenedor).
Delivery: 1 work unit WPF (control compartido + 2 vistas + ViewModels) y 1 work unit de tests; commits locales en la rama.
Test runner: `dotnet build CommandCenter.slnx -c Release`; `dotnet test CommandCenter.Tests/CommandCenter.Tests.csproj -c Release`.

## Specs

S1. Crear `Desktop.Client/Views/Shared/OrderDetailSlideOverControl.xaml` con `IsOpen`, `Model`, `CloseCommand`, `PreviousCommand`, `NextCommand`, `CanGoPrevious`, `CanGoNext` y `FooterActions` como `DependencyProperty`. `Panel.ZIndex="50"`, backdrop `#4D0F172A` clickeable, panel derecho `Width=520`/`MaxWidth=560`, fondo `#FFFFFF`, borde izquierdo `1px #E2E8F0`, sombra `Direction=180`, `BlurRadius=24`, `Opacity=0.14`.

S2. Modelo de presentación en `Desktop.Client.Core` (`OrderDetailDrawerModel`, `OrderDetailLineItemModel`, `OrderDetailPaymentItemModel`, `OrderDetailStatusTone`): `Title`, `Subtitle`, `StatusLabel`, `StatusTone`, cliente/documento, operador, `Items`, `Payments`, `ShowPaymentsSection`, `IsDualCurrency`, etiquetas y montos formateados, `Notes`. Proyecciones `FromCompletedSale` y `FromPendingSale`.

S3. Cabecera fija `#F8FAFC`: badge `36x36` `#EDE9FE`/`#6D28D9`, título, píldora `CornerRadius=999`, subtítulo, botones `‹` `›` y `×` (30/32px). Cuerpo `ScrollViewer` con scrollbar delgado 6. Pie `#F8FAFC` con borde superior `#E2E8F0`: tasa y equivalente solo en Dual, total primario siempre, y `ContentPresenter` para `FooterActions`.

S4. Artículos: tarjeta `Artículos` con badge `N ítems` y columnas exactas `PRODUCTO` (`*`, wrap), `CANT.` (`56`, centro), `P. UNIT.` (`110`, derecha), `SUBTOTAL` (`115`, derecha, SemiBold). Pagos visibles solo si `ShowPaymentsSection == true && Payments.Count > 0`; `Ref:` solo con referencia no vacía. `Notes` colapsa si está vacío.

S5. Teclado: `Esc` cierra el panel; `‹`/`›` navegan sin cerrar. El cierre por backdrop ejecuta `CloseCommand`.

S6. Historial de Ventas conserva el 100% de su comportamiento: `ShowPaymentsSection = true`, `RateLabel = "Tasa aplicada"`, `PrimaryTotalLabel = "Total Factura"`, título `Factura N° 000288`, subtítulo `Emitida: ...`; `FooterActions` inyecta `Cerrar (Esc)`. Estados de carga y error actuales siguen visibles dentro del cuerpo.

S7. Pedidos Guardados elimina el `RowDetailsTemplate`/panel inline y deja la tabla al `100%` del alto útil. El drawer se abre con `Ver` (32x32, `#FFFFFF`, borde `#E2E8F0`, hover `#EDE9FE`/`#6D28D9`, `ToolTip="Ver productos del pedido"`) y con clic en fila; `Cobrar` y `⋯` no abren el drawer.

S8. Contexto Pedidos Guardados: `Title = "Pedido #2618"`, `StatusLabel = "En espera"` (`Info` violeta suave), `ShowPaymentsSection = false` salvo pagos parciales, `RateLabel = "Tasa vigente"`, `PrimaryTotalLabel = "Total estimado"`. `FooterActions`: `Cobrar` (cierra y ejecuta el cobro existente), `Editar` (blanco/borde `#CBD5E1`/texto `#334155`, ejecuta la edición existente), `Anular` (neutro con hover rojo suave) conservando confirmación y RBAC.

S9. `PreviousCommand`/`NextCommand` recorren la lista filtrada visible de pedidos sin cerrar el panel.

S10. Tests: mapeo venta completada vs. pedido guardado; navegación anterior/siguiente; cierre con `Esc`; cierre automático tras `Cobrar`/`Anular`; ocultamiento de tasa y equivalentes en `Single`.

S11. Cero paquetes nuevos, cero cambios de contratos API, cobro, edición, anulación o aritmética financiera. Paleta institucional y sombras suaves únicamente.

S12. Sección Caja WPF: quitar el scroll interno vertical de la grilla de movimientos (`CashDrawer_MovementsGrid`) y dejar un único scroll general de la sección. El encabezado, KPIs, pestañas, tarjetas, filas y paginador comparten el mismo desplazamiento vertical; el overlay de apertura de caja queda fuera del scroll.

## Tasks

| ID | Specs | Route | Estado | Evidencia |
| --- | --- | --- | --- | --- |
| T1 | S1-S5 | inline (contexto ya mapeado) | hecho | `Desktop.Client/Views/Shared/OrderDetailSlideOverControl.xaml(.cs)` |
| T2 | S6 | inline | hecho | `SalesHistoryView.xaml` + `SalesHistoryViewModel.DetailModel` |
| T3 | S7-S9 | inline | hecho | `PendingOrdersView.xaml(.cs)` + `PendingOrdersViewModel` |
| T4 | S10 | inline tests | hecho | `OrderDetailProjectionTests`, `PendingOrdersDrawerTests`, `OrderDetailSlideOverControlTests` |
| T5 | S11 | build + suite | hecho | build 0/0; suite 4697/4697 con PostgreSQL aislado |
| T6 | S12 | inline XAML | hecho | `CashDrawerView.xaml` con ScrollViewer general |

## Log

L1 (2026-11-27): Pedido del usuario, verbatim:

> Actúa como un Principal WPF UI/UX & MVVM Architect. Vamos a refactorizar el visualizador lateral (*Slide-Over Inspector*) de **Historial de Ventas** para convertirlo en un **componente WPF reutilizable compartido**, y usarlo para reemplazar por completo el despliegue actual de productos en **Pedidos Guardados (`Cuentas Abiertas / Pedidos en Espera`)**, logrando máxima reutilización de código y consistencia visual Enterprise.
>
> **Reglas inquebrantables:**
> - Respeta estrictamente la paleta institucional (`#F8FAFC`, `#FFFFFF`, `#E2E8F0`, `#CBD5E1`, `#6D28D9`, `#5B21B6`, `#EDE9FE`/`#F5F3FF`, `#0F172A`, `#64748B`).
> - **Cero librerías externas nuevas**, cero sombras negras pesadas (`DropShadowEffect` densos), cero duplicación de XAML del drawer y cero cambios destructivos en contratos de API o lógica de cobro/edición/anulación.
> - Soporta estrictamente régimen `Single` y `Dual` (ocultando tasa y equivalentes en divisa cuando el sistema opere en `Single`).
>
> 1. Extracción del componente reutilizable (`OrderDetailSlideOverControl`) con `OrderDetailDrawerModel`, `OrderDetailLineItemModel` y `OrderDetailPaymentItemModel`; DPs `IsOpen`, `Model`, `CloseCommand`, `PreviousCommand`, `NextCommand`, `CanGoPrevious`, `CanGoNext`, `FooterActions`; backdrop clickeable; `Esc`; panel 520; cabecera, cuerpo y pie descritos.
> 2. Adopción en Historial de Ventas sin regresión.
> 3. Reemplazo en Pedidos Guardados: quitar panel inline, instanciar el drawer, botón `Ver`, apertura por fila, navegación y footer `Cobrar`/`Editar`/`Anular`.
> 4. Pruebas unitarias y verificación final (build 0/0, suite completa, validación visual 100%/125% DPI).

L2 (2026-11-27): Decisión de implementación: el modelo de presentación vive en `Desktop.Client.Core/Presentation` para poder testear el mapeo sin WPF. `IsDualCurrency` se resuelve desde `CurrencyDisplay.IsSingle` al proyectar, igual que el resto de formateo monetario del cliente. `Editar` del drawer reutiliza el `EditarCommand` existente (diálogo de edición del pedido) para no alterar la lógica ni el contrato actual; el pedido no se reabre en el carrito porque ese flujo no existe en el código y crearlo sería un cambio destructivo.

L3 (2026-11-27): Pedido adicional del usuario, verbatim: "continue, y En la seccion de caja elimina el scroll interno de la lista de movimientos de caja para ser un scroll general de la seccion WPF". Implementado con un ScrollViewer vertical general alrededor del contenido de CashDrawerView; la grilla de movimientos pasa a alto automático y su scroll vertical interno queda deshabilitado.

L4 (2026-11-27): Nota de entorno: otra sesión/herramienta está editando en paralelo Sales.Module (interfaz/implementación de búsqueda de pedidos y pickups), CoverageConvergenceTests.cs y Web.Frontend. El build de solución queda transitoriamente bloqueado por esos archivos ajenos a este work unit; no se modifican ni se revierten.


L5 (2026-11-27): Verificacion. dotnet build CommandCenter.slnx -c Release 0 warnings / 0 errors. Suite .NET completa con PostgreSQL aislado (scripts/test-postgres-lane.ps1): 4697/4697. Carril Postgres filtrado: 48/48 + 19/19. Tests focalizados del drawer/historial/pedidos/caja: 197/197 (1 test de migracion Postgres requiere el carril, cubierto aparte). XAML del control cargado en STA y visibilidad Single/Dual validada.
