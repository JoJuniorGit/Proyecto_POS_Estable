# Retiros Pendientes: Tabla Full-Width + Slide-Over Compartido

Objetivo: eliminar el layout dividido Master-Detail de `PendingPickupsView` y migrarlo al estándar de Tabla Full-Width + `OrderDetailSlideOverControl` compartido con Historial de Ventas y Pedidos Guardados.
Branch: `V0.15`
Test runner: `dotnet build CommandCenter.slnx -c Release`; `dotnet test CommandCenter.Tests/CommandCenter.Tests.csproj`

## Specs

S1. `OrderDetailSlideOverControl.xaml(.cs)` se extiende de forma 100% retrocompatible con `DrawerWidth` (default `520`), `BodyContent` (opcional; si es `null` renderiza el cuerpo estándar de Ventas/Pedidos) y `OperatorActionContent` (slot opcional en la columna derecha de metadatos), más cápsula de estado `Height="24"`, `CornerRadius="12"`.

S2. `PendingPickupsView.xaml` reutiliza `EnterpriseTableSystem.xaml`: cabecera con badge `40×40px` `#EDE9FE`/`#6D28D9`, título `Retiros Pendientes (Mercancía en Custodia)`, subtítulo, `Refrescar` y `☰` (`AutomationProperties.AutomationId="Shell_OpenMenuButton"`). Tira KPI compacta unificada (`~60px`, 4 celdas con separadores `1px` `#E2E8F0` y acento `Width="3"`): `CUSTODIAS ACTIVAS`, `UNIDADES POR ENTREGAR`, `RETIROS PARCIALES`, `VALOR EN CUSTODIA` (equivalente oculto en `Single`).

S3. Tarjeta única (`CornerRadius="12"`, `#CBD5E1`) con 3 bandas pegadas: (1) búsqueda (`Height="38"`, `#94A3B8`, foco `#6D28D9` `2px`, botón `×`, placeholder), segmented control (`Todas (N)` | `Sin retirar (M)` | `Parciales (K)`) y `ComboBox` de orden; (2) `DataGrid` virtualizado (`RowHeight="60"`, cabecera `#F1F5F9` `Height="42"`) con 7 columnas (`N° FACTURA`, `FECHA PAGO`, `CLIENTE`, `PENDIENTE`, `VALOR`, `ESTADO`, `ACCIONES` con `👁`, `Entregar` y `⋯`) y estado vacío; (3) pie de paginación integrado `#F1F5F9` con `Ir a:` borde `#94A3B8` y flecha `→` neutra.

S4. `OrderDetailSlideOverControl` en `PendingPickupsView` (`Panel.ZIndex="50"`, `DrawerWidth="580"`): metadatos con `CLIENTE` y `TELÉFONO` + botón compacto `Copiar` (feedback `"Copiado"`), barra de progreso de entrega, tabla de 5 columnas (`PRODUCTO`, `COMP.`, `ENTREG.`, `PEND.`, `SUBTOTAL` con `P. Unit.` debajo si `Cantidad > 1`), y pie fijo con `Pendiente por entregar` (pluralización `1 producto · 1 unidad`), `Total equivalente` (oculto en `Single`), `Valor en Custodia`, `Cerrar (Esc)`, `Entrega Parcial` y `Entregar Todo (100%)`. Tras completar 100%, cierra el drawer y recarga tabla/KPIs.

S5. Pruebas unitarias y STA: cero regresión en `SalesHistoryView` / `PendingOrdersView` / `OrderDetailSlideOverControl`; apertura/cierre (`Esc`, backdrop), navegación `‹`/`›`, `Copiar teléfono`, `Entrega Parcial` / `Entregar Todo (100%)`, ocultamiento `Single`, build Release 0/0, suite completa `.NET` y verificación visual 100%/125% DPI.

## Tasks

| ID | Specs | Route | Estado | Commit |
| --- | --- | --- | --- | --- |
| T1 | S1 | inline (control compartido mapeado) | hecho | pendiente commit |
| T2 | S4 | inline (ViewModel + proyección mapeados) | hecho | pendiente commit |
| T3 | S2, S3, S4 | inline (XAML + code-behind mapeados) | hecho | pendiente commit |
| T4 | S5 | inline (tests + build + suite + DPI) | hecho | pendiente commit |

## Log

L1 (2026-11-28): Pedido del usuario, verbatim (resumido por referencia al prompt completo del turno): refactorizar `PendingPickupsView` / `PendingPickupsViewModel` eliminando Master-Detail, adoptando Tabla Full-Width (`EnterpriseTableSystem.xaml`) + `OrderDetailSlideOverControl` extendido (`DrawerWidth`, `BodyContent`, `OperatorActionContent`), con pruebas unitarias/STA, build Release 0/0, suite `.NET` completa y validación visual 100%/125% DPI.

L2 (2026-11-28): Verificación: `dotnet build CommandCenter.slnx -c Release` (0 warnings, 0 errors); tests focalizados `OrderDetailSlideOverControlTests` + `PendingPickupsViewModelTests` + `PendingOrdersDrawerTests` (47/47 pasados, incluyendo STA a 1280×820 y 1024×656); suite `CommandCenter.Tests` (4649/4711 pasados sin Postgres, los 62 fallos corresponden al carril `TEST_POSTGRES_CONNECTION`); carril aislado `scripts/test-postgres-lane.ps1` (48/48 pasados).

L3 (2026-11-28): Agregado test `RowDeliverAction_OpensSlideOverWithoutMutatingInventory_AndOverflowActionsKeepDrawerClosed` validando que `Entregar` abre el Slide-Over sin mutar inventario y que las acciones de `⋯` no alteran `IsDetailOpen`.
