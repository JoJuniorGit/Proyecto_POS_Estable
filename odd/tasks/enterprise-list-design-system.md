# Enterprise list design system (7 vistas WPF)

Objetivo: unificar las vistas de listado/gestión WPF sobre el patrón visual de `PendingOrdersView` (Golden Master) mediante un `ResourceDictionary` compartido y aplicar mejoras puntuales de contraste/legibilidad sin tocar ViewModels, bindings, RBAC ni paginación.
Branch: `V0.15`. Delivery: work unit WPF local; push/PR a decisión del mantenedor.
Test runner: `dotnet build CommandCenter.slnx -c Release`; `dotnet test CommandCenter.Tests/CommandCenter.Tests.csproj -c Release`.

## Specs

S1. Crear `Desktop.Client/Styles/EnterpriseTableSystem.xaml` y fusionarlo en `App.xaml`: cabecera, badge, botón hamburguesa, tarjeta de toolbar, búsqueda, ComboBox/DatePicker, tarjeta de tabla, franja de cabeceras, filas/celdas, paginación integrada, botones primario/secundario/iconográfico, KPI, tabs, chips y estados vacíos. Sin `#000000`, sin sombras densas.
S2. Cabecera estándar: badge 40×40 `#EDE9FE`/`#6D28D9`, título 22 Bold `#0F172A` en formato oración, subtítulo 13.5 `#475569`, hamburguesa 40×40 al extremo derecho.
S3. Toolbar: tarjeta blanca `#CBD5E1` `CornerRadius=12`, búsqueda 42 px borde `#94A3B8`/foco `#6D28D9` 2, ComboBox/DatePicker con el mismo borde, texto `#0F172A`.
S4. Tabla: tarjeta `#CBD5E1`, cabecera `#F1F5F9` 44 px 12.5 Bold `#1E293B` con borde inferior 1.5, filas 56-60, separadores `#E2E8F0`, hover `#F8FAFC`, scrollbar 6 px.
S5. Paginación integrada en el pie de la tarjeta: `#F1F5F9`, borde superior 1.5, conteo 13 SemiBold `#334155`, botones `#94A3B8`/`#1E293B`, activo `#6D28D9`, go-to `#94A3B8`, flecha neutral `#E2E8F0` con hover violeta.
S6. Aplicar a: Historial de Ventas, Cuentas por Cobrar (pendientes + pagadas), Conteo Físico, Kardex, Facturas de Proveedores, Usuarios/Clientes y Tasa de Cambio. Mantener Single/Dual, decimales configurados y estructura master-detail.
S7. Mejoras puntuales: estado vacío de Historial, KPI/accent bar y paginación integrada de CxC, header/badge de Conteo/Kardex/Tasa, filtros Kardex, cabecera/config/table/footer de Facturas de Proveedores, tabs/ACCIONES de Usuarios, orden de botones y distribución de columnas de Tasa de Cambio.
S8. Verificación: build 0/0, suite completa al 100 %, smoke STA de carga XAML de las 10 vistas y renders 96/120 DPI de las vistas objetivo.

## Tasks

| ID | Specs | Estado | Evidencia |
| --- | --- | --- | --- |
| T1 | S1-S5 | hecho | `Styles/EnterpriseTableSystem.xaml` + `App.xaml` |
| T2 | S2-S6 Historial | hecho | `SalesHistoryView.xaml` + `ClearFilters/ClearSearch` |
| T3 | S2-S7 CxC/Paid | hecho | estilos, KPI, cabecera, tabla, footer integrado |
| T4 | S2-S6 Conteo | hecho | split toolbar/tabla, búsqueda, combo, tabla, empty state y pie integrado |
| T5 | S2-S7 Kardex | hecho | header, estilos, filtros, presets, tabla, footer |
| T6 | S2-S7 Proveedores | hecho | header/badge, config labels/combos, load bar en cabecera interna, tarjeta tabla, cabeceras, empty state y footer |
| T7 | S2-S7 Usuarios | hecho | estilos, header, tabs, ACCIONES, tabla, footer |
| T8 | S2-S7 Tasa | hecho | header/badge, botones, Modo Híbrido, input, sync, tabla proporcional, footer |
| T9 | S8 | hecho | build 0/0; suite 4705/4705; smoke STA 10/10 |
| T10 | S1-S8 Catálogo | hecho | InventoryView.xaml con header, toolbar, búsqueda, combos, tabla, empty state y footer estándar |

## Log

L1 (2026-11-28): Pedido del usuario: estandarizar visualmente las 7 vistas de listado/gestión WPF tomando `PendingOrdersView` como Golden Master, extrayendo estilos compartidos y aplicando mejoras de contraste/legibilidad sin cambios destructivos.

L2: Se creó `EnterpriseTableSystem.xaml` con los patrones del Golden Master (bordes `#94A3B8`/`#CBD5E1`, cabeceras `#F1F5F9`/`#1E293B`, paginación `#F1F5F9`, botones y KPI) y se fusionó en `App.xaml`. Las vistas adoptan los estilos mediante alias `BasedOn`, conservando claves locales y bindings. Se añadieron comandos aditivos `ClearSearchCommand`/`ClearFiltersCommand` en Historial y `ClearSessionSearchCommand` en Conteo Físico.

L3: Verificación: build `CommandCenter.slnx -c Release` 0 warnings/0 errors; suite completa con PostgreSQL aislado 4705/4705; smoke STA con recursos reales de App: las 10 vistas cargan/renderizan sin `StaticResource` faltantes; renders 96/120 DPI de las 7 vistas. Pendiente de revisión manual: split toolbar/tabla de Conteo, load bar dentro de la tarjeta de Proveedores y empty state de Proveedores.

L4 (2026-11-28): Pendientes cerrados. Conteo Físico usa dos tarjetas (toolbar + tabla) con búsqueda/clear, combo de estado, CTA, cabecera, empty states y pie integrado. Facturas de Proveedores mueve la barra de carga/chip a la cabecera interna de la tarjeta de tabla y agrega empty state data-driven (Lines.Count == 0 y !IsBusy). Evidencia: build 0/0; tests StockCount+SupplierInvoice 413/413 con PostgreSQL aislado; smoke STA 7/7.

L5 (2026-11-28): Catálogo (InventoryView.xaml) adoptó el sistema: header con badge/título/subtítulo y hamburguesa, toolbar EnterpriseToolbarCardStyle, búsqueda 340 con clear, combos estándar, acciones primaria/iconos, tabla EnterpriseTableCardStyle con cabeceras 44, filas 56, scrollbar fino, empty state data-driven (Products.Count == 0 + !IsSearching + !IsRefreshing) y footer de paginación fusionado. Evidencia: build 0/0; tests Inventory 117/117 con PostgreSQL aislado; smoke STA 8/8.

L6 (2026-11-28): Fix Historial de Ventas: el empty state estaba bindeado al converter sobre la instancia de Sales; el converter se evaluó una vez con la colección vacía y el overlay quedó Visible tapando las filas, aunque el paginador y el total mostraran 5 ventas. Se reemplazó por un MultiDataTrigger sobre Sales.Count == 0 e IsLoading == False, con IsHitTestVisible=False. Validado con render data-driven de 5 filas y tests de Historial 43/43; build 0/0.
