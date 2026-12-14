# Order Detail: paridad visual Web en el slide-over compartido

Objetivo: rediseñar `OrderDetailSlideOverControl` (WPF) para igualar la densidad, jerarquía y pie compacto de `OrderDetailModal` (Web), manteniendo los 5 usos y sin tocar `Web.Frontend` ni `Backend.API`.
Branch: `V0.15` (rama actual; commit y push autorizados explícitamente por el usuario al cierre).
Delivery: 1 work unit de etiquetas de presentación y 1 work unit WPF (control + 4 vistas + pruebas + ANEXO).
Test runner: `dotnet build CommandCenter.slnx -c Release`; `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000`.

## Specs

S1. Consolidación: los 5 usos (`SalesHistoryView.xaml`, `PendingOrdersView.xaml`, `PendingPickupsView.xaml`, `CreditReceivablesView.xaml`, `CreditPaymentDialog.xaml`) siguen usando el `OrderDetailSlideOverControl` compartido con sus bindings y comandos actuales.
S2. Cabecera: badge de ícono redondeado, título, pills de estado (`Completada`, `En espera`, `Crédito`), subtítulo fecha/hora, navegación `<` `>` y cierre `×`; banda plana (sin sombra), borde inferior sutil y padding horizontal consistente.
S3. Metadatos: tarjeta `CLIENTE` / `CAJERO` (o `ATENDIDO POR`) con borde redondeado, divisor vertical y nombres truncados con `TextTrimming="CharacterEllipsis"` + `ToolTip`.
S4. Artículos: título `Artículos`, pill `1 ítem` / `{n} ítems`, tabla `PRODUCTO | CANT. | P. UNIT. | SUBTOTAL`, filas compactas, `tabular-nums`, formato `es-VE` y sufijo de unidad inline (`1 Kg`).
S5. Secciones opcionales: `Desglose de pagos` solo con registros; devoluciones y observaciones colapsan si están vacías.
S6. Pie compacto: una línea de total (`Total` / `Total Factura` a la izquierda; USD discreto inline y total principal violeta `#7C3AED` a la derecha, USD oculto en `Single`); `Tasa aplicada` / `Tasa vigente` como metadato inline; barra inferior con `Esc para cerrar` a la izquierda y acciones contextuales a la derecha; `Cerrar` único provisto por el control.
S7. Teclado y foco: `Esc` cierra, `<` `>` navegan, y al cerrar se restaura el foco al elemento que lo tenía antes de abrir.
S8. Modo claro/oscuro: paleta de tokens del control con contraste AA/AAA; `ThemeVariant` permite forzar Dark y, si no se fija, se detecta el tema del host.
S9. Alcance: solo `Desktop.Client`/`Desktop.Client.Core`/tests; sin paquetes NuGet nuevos, sin cambios de contrato API ni commit automático.

## Tasks

| ID | Specs | Route | Estado | Evidencia |
| --- | --- | --- | --- | --- |
| T1 | S4-S6 | inline | hecho | `ItemsCountLabel`/`FooterMetadataLabel`; commit `e5c07f3` |
| T2 | S2-S3,S6-S8 | inline | hecho | control con tokens `Odm*`, `ThemeVariant`, foco; commit `3a6e74b` |
| T3 | S1,S6 | inline | hecho | 4 footers con acciones contextuales; commit `3a6e74b` |
| T4 | S8 | inline tests | hecho | 22 focalizados + 108 relacionados; commit `3a6e74b` |
| T5 | S9 | build + suite | hecho | build 0/0; Lane NoDocker 5841/5841 |

## Log

L1 (2026-12-12): Pedido del usuario, verbatim:

> OBJETIVO GENERAL
> Rediseñar y unificar el modal de vista de detalles de venta/pedido en `Desktop.Client` (WPF) para igualar la estética, densidad y aprovechamiento vertical de la versión Web, consolidando sus 5 puntos de uso en las 4 secciones del menú. **Alcance exclusivo: `Desktop.Client` (sin cambios en `Web.Frontend` ni `Backend.API`).**
>
> 1. Consolidación de los 5 usos del modal (`Desktop.Client` / WPF)
> - Auditar e implementar un diseño unificado (idealmente mediante un `UserControl` reutilizable con propiedades/slots para subtítulos, badges, bloques opcionales y botones de pie) cubriendo exactamente los 5 puntos de uso sin romper bindings ni comandos existentes:
>   - `SalesHistoryView.xaml:732` (Historial de Ventas — acciones contextuales: `Devolver`, `Cerrar` + `Desglose de pagos` y tasa histórica si aplica).
>   - `PendingOrdersView.xaml:849` (Pedidos Pendientes — acciones contextuales: `Anular`, `Editar`, `Cobrar`, `Cerrar`).
>   - `PendingPickupsView.xaml:714` (Retiros Pendientes — acciones/estado de entrega y custodia propios de la vista).
>   - `CreditReceivablesView.xaml:1802` (Cuentas por Cobrar — detalle de factura/deuda y acciones de cartera).
>   - `CreditPaymentDialog.xaml:806` (Cuentas por Cobrar → Diálogo de Pago de Crédito — vista de consulta sin interferir con el flujo de abono).
>
> 2. Paridad visual y de layout con la versión Web
> - Margen y jerarquía limpia: aplicar padding horizontal consistente en todo el cuerpo del modal (eliminando tarjetas y encabezados pegados al borde lateral), estética plana Enterprise (`shadow-none`), bordes sutiles y soporte completo **Modo Claro y Modo Oscuro** con contraste WCAG AA/AAA.
> - Cabecera unificada: ícono en badge redondeado, título principal (`Factura N° ...` / `Pedido #...`), pills de estado contextuales (ej. `Completada`, `En espera`, `Crédito`), subtítulo de fecha/hora, botones de navegación `<` `>` y cierre `×` a la derecha, separados por una línea horizontal limpia.
> - Tarjeta de metadatos (`CLIENTE` / `CAJERO`): tarjeta con esquinas redondeadas, padding interno equilibrado, divisor vertical central y etiquetas consistentes en mayúsculas compactas (`CLIENTE` y `CAJERO` / `ATENDIDO POR`), truncando nombres largos con `TextTrimming="CharacterEllipsis"` y `ToolTip`.
> - Lista de `Artículos` priorizada: título `Artículos` + pill con pluralización exacta (`1 ítem` / `{n} ítems`), tabla dentro de tarjeta con borde redondeado, encabezado `PRODUCTO | CANT. | P. UNIT. | SUBTOTAL`, filas compactas con `tabular-nums`, formato `es-VE` (coma decimal), sufijo de unidad discreto en productos por peso (ej. `1 Kg`) y scroll fluido (`flex`/altura `*`) maximizando la cantidad de productos visibles.
> - Secciones opcionales compactas: renderizar `Desglose de pagos` (y detalles de custodia/crédito cuando aplique) únicamente si existen registros, con filas compactas de alto contraste y sin inflar el alto cuando está vacío.
> - Pie compacto estilo Web:
>   - Reemplazar el bloque alto de 3 filas por una línea de total compacta (`Total` / `Total Factura` a la izquierda; equivalente USD discreto inline junto al total principal en violeta `#7C3AED` a la derecha, ocultando USD en modo `Single`). Si la sección requiere mostrar `Tasa aplicada` / `Tasa vigente`, integrarla como metadato compacto de una sola línea discreta sin consumir altura extra.
>   - Barra inferior con leyenda sutil `Esc para cerrar` a la izquierda y botones contextuales alineados a la derecha con altura uniforme, íconos limpios y jerarquía clara (secundarios con borde neutro + CTA principal violeta cuando exista, como `Cobrar`).
> - Teclado, foco y regresión cero: mantener navegación `<` `>`, cierre limpio con `Esc` y restauración explícita del foco de teclado a la vista padre al cerrar (evitando que el foco salte a la barra superior). Sin paquetes NuGet nuevos ni commit automático.
>
> 3. Pruebas y Compuerta Final
> - Agregar/actualizar pruebas unitarias en `Desktop.Client` (`dotnet test`) verificando: pluralización (`1 ítem` vs `N ítems`), visibilidad condicional de `Desglose de pagos` y del equivalente USD (`Single`/`Dual`), acciones contextuales disponibles por sección y cierre con `Esc`.
> - Ejecutar compuerta completa: `dotnet build` y `dotnet test` sobre `Desktop.Client` con `0` errores y `0` regresiones.
> - Reportar si se consolidó en un `UserControl` compartido, verificación de los 5 puntos de uso (`SalesHistoryView`, `PendingOrdersView`, `PendingPickupsView`, `CreditReceivablesView`, `CreditPaymentDialog`), archivos tocados y resultados de compuerta.

L2 (2026-12-12): Decisión de implementación: el control ya existía desde el ANEXO XCIX. Se conserva su contrato (`Model`, `IsOpen`, navegación, slots) y se rediseña solo la capa visual. `Cerrar` pasa a ser un botón único del control; las vistas dejan de duplicarlo y aportan solo acciones contextuales. La pluralización y el metadato de pie se resuelven en el modelo de presentación para poder probarlos sin WPF. El modo oscuro se implementa con tokens `DynamicResource` y la DP `ThemeVariant` (Light/Dark), con detección del tema MaterialDesign del host al cargar.

L3 (2026-12-12): Verificación. `dotnet build CommandCenter.slnx -c Release` -> 0 advertencias / 0 errores. `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000` -> 5841/5841 en 10 lotes. Focalizados `OrderDetail` -> 22/22; superficies relacionadas (historial, pedidos, retiros, CxC, pago de crédito) -> 108/108. Los slots inline de `PendingPickupsView`/`CreditReceivablesView` resolvieron los tokens del control en STA y cambiaron a la paleta oscura en la prueba de UI. Sin commit automático.

L4 (2026-12-12): El usuario autorizó explícitamente commit y push de todos los cambios pendientes. Se crearon `e5c07f3` (etiquetas de presentación) y `3a6e74b` (rediseño + pruebas + ANEXO CLII) y se actualizó este documento.
