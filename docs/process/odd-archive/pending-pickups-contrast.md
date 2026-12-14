# Retiros Pendientes: contraste de búsqueda y panel de despacho

Objetivo: elevar visibilidad, jerarquía y contraste WCAG AA/AAA de la barra de búsqueda y del panel derecho de detalle en `PendingPickupsView.xaml`, sin tocar el layout master-detail, los bindings, la paginación ni la paleta institucional.
Branch: `V0.15`. Delivery: work unit WPF local; push/PR a decisión del mantenedor.
Test runner: `dotnet build CommandCenter.slnx -c Release`; `dotnet test CommandCenter.Tests/CommandCenter.Tests.csproj -c Release`.

## Specs

S1. Búsqueda alineada al borde interno izquierdo de la tarjeta de herramientas, `MinWidth=400`, `Height=42`, `CornerRadius=8`, fondo blanco, borde `#94A3B8` `1.2`, foco `#6D28D9` `2`; ícono 16 `#334155`, texto 14 `#0F172A`, placeholder 13.5 `#475569` con el texto exacto `"Buscar por N° factura, cliente, cédula/RIF o producto..."` y botón `×` visible `#475569` (hover `#0F172A`).
S2. Tarjeta de herramientas con borde `#CBD5E1`; selector de orden con borde `#94A3B8` y texto `#334155` SemiBold; pestañas inactivas `#334155` SemiBold.
S3. Panel derecho: borde exterior `#CBD5E1` `1.2` `CornerRadius=12`; cabecera `#F1F5F9` con borde inferior `1.5` `#CBD5E1` y `Padding=22,18`. Título 20 Bold, píldora `Pendiente de Retiro` `CornerRadius=999`, `Padding=12,4`, `#FEF3C7`/`#F59E0B` con punto `#D97706` y texto 12.5 Bold `#92400E` (parcial `#DBEAFE`/`#3B82F6`/`#1D4ED8`), badge `Pagado` `#E2E8F0`/`#CBD5E1` con texto 12.5 SemiBold `#1E293B`, monto 20 Bold y equivalente 13.5 SemiBold `#475569` (solo Dual).
S4. Ficha de cliente: borde `#CBD5E1`, avatar 38 `#EDE9FE`/`#C4B5FD`/`#4C1D95`, nombre 14.5 Bold, chips `#F1F5F9`/`#CBD5E1` con valor 13 Bold, botón copiar 34×34 con borde `#94A3B8` y hover `#EDE9FE`/`#6D28D9`.
S5. Progreso: etiqueta 12.5 SemiBold `#334155`, conteo 13 Bold `#0F172A`, riel 8 `#E2E8F0` con borde `#CBD5E1` y avance `#16A34A`.
S6. Tabla: cabecera `#F1F5F9` Height 42, texto 12 Bold `#1E293B`, bordes superior/inferior 1.5 `#CBD5E1`; filas 56, separador `#E2E8F0`; producto 14 Bold, comprado 13.5 SemiBold `#1E293B`, entregado 13.5 (0 `#475569`; >0 `#15803D` Bold), pendiente en píldora 999 con borde, P. UNIT. 13.5 SemiBold `#334155`, SUBTOTAL 14 Bold. Encabezados sin repetir el código de moneda.
S7. Pie: `#F1F5F9`, borde superior `1.5` `#CBD5E1`, `Padding=22,14`; resumen 13.5 SemiBold `#1E293B`; `Entrega Parcial` secundario nítido y `Entregar Todo (100%)` primario `#6D28D9`.
S8. Pluralización: `1 producto · 1 unidad pendiente por entregar`; en plural `N productos · M unidades pendientes por entregar`.

## Tasks

| ID | Specs | Route | Estado | Evidencia |
| --- | --- | --- | --- | --- |
| T1 | S1-S2 | inline XAML | hecho | `PendingPickupsView.xaml` toolbar/search |
| T2 | S3-S5 | inline XAML | hecho | cabecera, cliente, progreso |
| T3 | S6-S7 | inline XAML | hecho | tabla y pie |
| T4 | S8 | inline DTO + test | hecho | `ISalesService.cs` + `PendingPickupsViewModelTests` |
| T5 | Verificación | build/tests/Dpi | hecho | build 0/0; suite 4705/4705; tests enfocados 54/54; renders 96/120 DPI |

## Log

L1 (2026-11-28): Pedido del usuario: aumentar visibilidad, jerarquía y contraste WCAG AA/AAA en la barra de búsqueda y el panel derecho de Retiros Pendientes (Mercancía en Custodia), manteniendo master-detail, paleta, bindings y paginación.

L2 (2026-11-28): Implementado en `PendingPickupsView.xaml` con estilos locales `PickupDetailStatusPillStyle`, `PickupDetailStatusTextStyle`, `PickupCopyButtonStyle` y `PickupDetailSecondaryButtonStyle`; footer con pluralización corregida en `PendingPickupClientDto.DispatchSummaryLabel`.

L3 (2026-11-28): Validación visual con harness STA offscreen (Application + recursos reales, DTO de 1 producto/1 unidad): `artifacts` temporales a 96 y 120 DPI; búsqueda alineada, panel legible, píldora ovalada, tabla de alto contraste y resumen `1 producto · 1 unidad pendiente por entregar`.
