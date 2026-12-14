# Inventario → Salud de inventario embebida (Enterprise)

Objective: convertir «Salud de inventario» de modal a subsección de Inventario y rediseñarla al estándar Enterprise en Desktop.Client, sin tocar cálculos ni contratos de negocio.
Branch: V0.15. Delivery: sin commit automático (orden explícita del mantenedor). Test runner: `scripts/Run-FocusedTests.ps1` + `dotnet build CommandCenter.slnx -c Release -m:1`.

## Specs

### S1 — Integración como subsección (Frente 1)

1. Inspeccionar cómo `InventoryView` / `InventoryViewModel` (y su navegación en `MainWindow`/`MainViewModel`) abren hoy el modal de Salud de inventario.
2. Convertir la vista de Salud de inventario en un `UserControl` / subsección embebida dentro de la pantalla de Inventario (en lugar de abrir un `Window` o overlay modal):
   - Barra de sub-navegación limpia en la parte superior de Inventario (tabs segmentados o barra de subsecciones) con **`Catálogo`** | **`Salud de inventario`**, respetando cualquier otra subsección existente en Inventario (hoy no existe ninguna otra).
   - Eliminar el botón cerrar `×` de modal y el chrome/overlay de ventana emergente; el usuario regresa al catálogo cambiando de subsección (o mediante el tab **`Catálogo`**).
   - Reemplazar el botón que antes abría el modal de Salud de inventario por la activación directa de la subsección (manteniendo carga perezosa/refresco al entrar a la subsección para no ralentizar la apertura inicial del catálogo).
   - Mantener `Aplicar promoción / descuento` funcionando exactamente igual desde esta subsección (abriendo su diálogo de confirmación/aplicación con el `Owner` correcto de `Application.Current.MainWindow` y refrescando los datos al cerrar si aplicó cambios).
3. Actualizar cualquier registro DI, test de navegación o código que instanciaba el modal anterior.

Decisiones de orquestación para S1 (obligatorias):
- El estado de subsección vive en `InventoryViewModel.Health.cs` (`IsHealthSectionActive`, `IsCatalogSectionActive`, propiedad `InventoryHealth`, comando de activación y comando `ShowCatalog`). No crear un ViewModel de navegación nuevo ni tocar `MainWindow.xaml`.
- `InventoryHealthViewModel` es singleton de facto porque `InventoryViewModel` está registrado como singleton; crearlo perezosamente en la primera activación, reutilizarlo y liberarlo en `InventoryViewModel.Dispose()`.
- Primera activación: `EnsureLoadedAsync()`. Activaciones posteriores: mostrar datos cacheados; el refresco explícito es el botón `Actualizar`.
- Al volver a `Catálogo`, si se aplicaron precios desde Salud, replicar el comportamiento del cierre del modal anterior: `ResetSelection()`, recarga del catálogo en la página actual y `CatalogUpdatedMessage`. Consumir el flag una sola vez (método `ConsumeAppliedPriceChanges()` en `InventoryHealthViewModel`), sin alterar `HasAppliedPriceChanges` ni las reglas de aplicación.
- Borrar `InventoryHealthDialog.xaml(.cs)` y `IDialogService.ShowInventoryHealthDialog` / su implementación en `WpfDialogService.Modals.cs`.
- La nueva vista NO dispara carga desde su code-behind; la activación la dispara el ViewModel (testeable).
- F5 con la subsección activa refresca Salud; F5 en Catálogo conserva el comportamiento actual.
- Conservar `AutomationProperties.AutomationId="Inventory_HealthButton"` en el nuevo disparador de la subsección.

### S2 — Cabecera integrada compacta (Frente 2)

`Padding="20,12"`, `Background="#FFFFFF"`, borde inferior `1px #E2E8F0`.

- Izquierda (`StackPanel` horizontal, gap `12px`):
  - Badge `34×34px` (`CornerRadius="8"`, `Background="#F5F3FF"`, `BorderBrush="#DDD6FE"`, `BorderThickness="1"`, ícono de pulso/analítica en `#6D28D9`).
  - Título **`Salud de inventario`** (`16.5px Bold #0F172A`) + subtítulo breve (`12px #64748B`): *"Rotación comercial, stock muerto y capital inmovilizado"*.
  - Pill estadio de contexto junto al título (`Height="24"`, `CornerRadius="12"`, `Padding="10,0"`, `Background="#F8FAFC"`, `BorderBrush="#CBD5E1"`, `BorderThickness="1"`, `11.5px SemiBold Tabular #475569`): **`Ventana 90 días · Stock muerto ≥ 60 días`** (enlazado dinámicamente a los filtros).
- Derecha (gap 10px, SIN botón `×`, SIN sombras):
  - **`Actualizar`**: `Height="36"`, `Padding="14,0"`, `CornerRadius="8"`, `Background="#FFFFFF"`, `BorderBrush="#94A3B8"`, `BorderThickness="1"`, `Foreground="#334155"`, hover `#F1F5F9`.
  - **`Aplicar promoción / descuento`**: único CTA primario sólido: `Height="36"`, `Padding="16,0"`, `CornerRadius="8"`, `Background="#6D28D9"`, hover `#5B21B6`, `Foreground="#FFFFFF"`, `FontWeight="SemiBold"`.

### S3 — Barra de filtros sin recortes (Frente 2)

`Margin="20,12,20,10"`, `Background="#FFFFFF"`, `CornerRadius="10"`, `BorderBrush="#E2E8F0"`, `BorderThickness="1"`, `Padding="14,10"`.

- FIX CRÍTICO de `ComboBox` recortados: controles Enterprise limpios (sin overrides de padding de Material), `Height="36"`, `VerticalContentAlignment="Center"`, `Padding="10,0"`, `CornerRadius="8"`, `Background="#FFFFFF"`, `BorderBrush="#94A3B8"`, `BorderThickness="1.1"`, `Foreground="#0F172A"`, `FontSize="13"`, foco `2px #6D28D9`. `Todas`, `90 días`, `60 días` y `Todas las rotaciones` deben leerse completos con aire arriba y abajo.
- Etiquetas superiores con tildes (`11.5px SemiBold #475569`, `Margin="0,0,0,4"`):
  - **`Categoría`** (`1.1*`)
  - **`Ventana de ventas`** (`0.85*`)
  - **`Stock muerto desde`** (`0.85*`)
  - **`Producto o SKU`** (`1.5*`, lupa discreta `#94A3B8`, placeholder *"Buscar por nombre o SKU..."*)
  - **`Rotación`** (`1.1*`)
  - Botón **`Aplicar filtros`**: tonal violeta, `Height="36"`, `Padding="14,0"`, `CornerRadius="8"`, `Background="#F5F3FF"`, `BorderBrush="#7C3AED"`, `BorderThickness="1.2"`, `Foreground="#5B21B6"`, `FontWeight="SemiBold"`, hover `#EDE9FE`, alineado abajo con los inputs.

### S4 — Franja compacta de KPIs y distribución (Frente 2)

`Margin="20,0,20,10"`; ahorrar ~70–90 px de altura respecto al diseño actual.

- Grid 2 bloques (`2.1*` izquierda con 4 KPIs en `2×2` compacta o `4×1` si el ancho lo permite limpiamente; `1.15*` derecha para **Distribución del inventario**, separación `12px`).
- 4 tarjetas KPI (`Padding="14,10"`, `CornerRadius="10"`, `Background="#FFFFFF"`, `BorderBrush="#E2E8F0"`, `BorderThickness="1"`, `Typography.NumeralAlignment="Tabular"`):
  - **`ALTA ROTACIÓN`** (`10.5px Bold #64748B`): valor grande (`20px Bold #047857`) + pill `N,1%` (`#ECFDF5`/`#047857`) + barra `Height="5"`, `CornerRadius="3"`, pista `#ECFDF5`, relleno `#10B981`.
  - **`MEDIA ROTACIÓN`**: valor `20px Bold #B45309` + pill (`#FFFBEB`/`#B45309`) + barra (`#FEF3C7`/`#F59E0B`).
  - **`STOCK MUERTO`**: valor `20px Bold #B91C1C` + pill (`#FEF2F2`/`#B91C1C`) + barra (`#FEE2E2`/`#EF4444`).
  - **`CAPITAL INMOVILIZADO`**: valor `20px Bold #991B1B` + pill `N,1% del inventario` (`#FEF2F2`/`#B91C1C`) + barra (`#FEE2E2`/`#B91C1C`).
  - Todos los valores y porcentajes enlazados a `Summary.*`; los números de ejemplo del pedido (12, 0, 377, $46.931,84, 99,0%, 2,1%, 65,8%) NUNCA se hardcodean.
- Tarjeta **`Distribución del inventario`** (`Padding="14,10"`, `CornerRadius="10"`, `Background="#FFFFFF"`, `BorderBrush="#E2E8F0"`):
  - Cabecera en una línea: **`Distribución del inventario`** (`13px Bold #0F172A`) + badge `573 productos` (`11.5px #64748B Tabular`) enlazado a `Summary.TotalProducts`.
  - Grupo 1 (por cantidad de productos, suma ~100%): `Alta`, `Media`, `Baja`, `Stock muerto` con barras `Height="6"`, `CornerRadius="3"` y `%`.
  - Divisor sutil (`1px #F1F5F9`, `Margin="0,6"`) + fila dedicada a **`Capital inmovilizado`** (`N% del valor`), sin confundir porcentajes de conteo con dinero.
  - Pie compacto (`11.5px #475569 Tabular`): **`Valor total: $...`** (izquierda) + **`Actualizado dd/MM/yyyy HH:mm`** (`#64748B`, derecha).

### S5 — Tarjeta principal de tabla con pestañas integradas (Frente 2)

`Margin="20,0,20,14"`, `Background="#FFFFFF"`, `CornerRadius="10"`, `BorderBrush="#E2E8F0"`, `BorderThickness="1"`.

- Barra superior interna de pestañas (`Background="#F8FAFC"`, borde inferior `1px #E2E8F0`, `Padding="14,8"`):
  - Izquierda: selector segmentado limpio **`Productos`** | **`Categorías`** (`Height="32"`; pill activa `#FFFFFF` con borde `#CBD5E1` y texto `#5B21B6 Bold`; inactiva `#475569 SemiBold`). Implementación sugerida: `TabControl` con template propio (mantiene la selección nativa, sin VM nuevo); conservar `AutomationProperties.AutomationId="InventoryHealth_Tabs"`.
  - Derecha: micro-resumen discreto (`12px #64748B Tabular`) enlazado a `PageSummary` (p. ej. *"Página 1 de 12 (573 productos)"*).
- Tabla Enterprise (`DataGrid`, máxima altura disponible):
  - Encabezados con tildes y alineación idéntica a sus celdas (`Height="36"`, `Background="#F8FAFC"`, `11px Bold #475569`, borde inferior `1px #E2E8F0`):
    `PRODUCTO` (Izq) · `CATEGORÍA` (Izq) · `STOCK` (Der) · `VALOR USD` (Der) · `VENDIDOS` (Der) · `VEL./DÍA` (Der) · `DÍAS INV.` (Der) · `ÚLTIMA VENTA` (Centro) · `DÍAS SIN VENTA` (Der, `Padding="0,0,14,0"` para separarlo de `ESTADO`) · `ESTADO` (Centro, `MinWidth="104"`).
  - FIX CRÍTICO de fila seleccionada (cero azul `#0078D7`):
    - Normal `#FFFFFF` / zebra `#FAFBFD`, borde inferior `1px #F1F5F9`.
    - Hover `#F8FAFC`.
    - Seleccionada: `Background="#F5F3FF"`, borde indicador izquierdo `3px #6D28D9`, texto legible (`#0F172A` en nombre/cifras, `#5B21B6` sutil en detalles), sin invertir a blanco sobre azul. El fondo de `DataGridCell` debe quedar transparente para que el resaltado de fila sea el visible.
  - Tipografía/celdas (`MinHeight="44"`, `Typography.NumeralAlignment="Tabular"`):
    - `PRODUCTO`: nombre `13px SemiBold #0F172A` + SKU `11.5px #64748B Tabular`.
    - `ÚLTIMA VENTA` / `DÍAS INV.` vacíos: guion em `—` centrado `#94A3B8`.
    - `DÍAS SIN VENTA`: cifra tabular `12.5px SemiBold`; `#B91C1C` si supera el umbral de stock muerto (`IsDeadStock`), `#334155` normal; margen derecho claro antes de `ESTADO`.
  - Pill `ESTADO` (`Border` con `VerticalAlignment="Center"`, `HorizontalAlignment="Center"`, `Height="24"`, `MinWidth="68"`, `CornerRadius="12"`, `Padding="10,0"`, `BorderThickness="1"`, nunca estirada al alto completo):
    - `Alta`: `#ECFDF5` / borde `#A7F3D0` / `#047857 SemiBold`.
    - `Media`: `#FFFBEB` / borde `#FDE68A` / `#B45309 SemiBold`.
    - `Baja`: `#F1F5F9` / borde `#CBD5E1` / `#475569 SemiBold`.
    - `Muerto`: `#FEF2F2` / borde `#FECACA` / `#B91C1C SemiBold`.
  - Mismo acabado limpio y coherente en la pestaña **`Categorías`** (encabezados con tildes, fila seleccionada violeta, `MinHeight="44"`).
  - Pie de paginación dentro de la tarjeta (`Background="#F8FAFC"`, borde superior `1px #E2E8F0`, `Padding="14,8"`):
    - Izquierda: **`Página 1 de 12 (573 productos)`** (`12px SemiBold #475569 Tabular`) enlazado a `PageSummary`.
    - Derecha (gap 8): **`← Anterior`** y **`Siguiente →`** (`Height="32"`, `Padding="12,0"`, `CornerRadius="7"`, `Background="#FFFFFF"`, `BorderBrush="#CBD5E1"`, `Foreground="#334155"`, deshabilitado `#F1F5F9`/`#94A3B8`, sin bordes morados estridentes).
- Conservar el overlay de carga y el banner de error existentes, con el mismo acabado limpio.
- Conservar `AutomationProperties.AutomationId` existentes: `InventoryHealth_CategoryFilter`, `InventoryHealth_SalesWindow`, `InventoryHealth_DeadStockDays`, `InventoryHealth_Search`, `InventoryHealth_RotationClass`, `InventoryHealth_Tabs`, `InventoryHealth_ProductsGrid`, `InventoryHealth_CategoriesGrid`.

### S6 — Restricciones inviolables (todas las fases)

- Conservar intactos todos los cálculos, endpoints de API, paginación, filtros, pestañas `Productos`/`Categorías`, flujo de `Aplicar promoción / descuento` y reglas de negocio del ViewModel de Salud de Inventario.
- Cero librerías NuGet nuevas. Cero `DropShadowEffect`. `FocusVisualStyle="{x:Null}"` en todos los controles interactivos. Texto editable siempre `#0F172A`.
- Sin commit automático, sin `git checkout/restore/stash`, sin tocar los cambios preexistentes del árbol de trabajo.
- No recalcular métricas en la vista: todo sale de `Summary`, `Products`, `Categories` y comandos existentes.

### S7 — Verificación (Frente 3)

1. `dotnet build CommandCenter.slnx -c Release -m:1` → 0 warnings / 0 errors.
2. Tests focalizados con `scripts/Run-FocusedTests.ps1` (Inventario / Salud de inventario / nueva suite de layout). Prohibido `dotnet test` crudo sin `--blame-hang-timeout`.
3. Evidencia de layout a 100% y 125% DPI:
   - Salud de inventario abre embebida como subsección dentro de Inventario (sin modal ni botón `×`).
   - Los 4 `ComboBox` muestran su texto completo sin recorte vertical.
   - Fila seleccionada violeta suave `#F5F3FF` (cero azul `#0078D7`) y píldoras `ESTADO` cápsulas centradas de `24px` con separación respecto a `DÍAS SIN VENTA`.
   - Tildes correctas en español y más filas visibles en una sola pantalla.
   - La verificación programática usa el patrón STA/Measure/Arrange existente (`AdjustStockDialogLayoutUiTests`) midiendo el viewport lógico de 125% (1092×614 DIP) además del de 100%.

## Tasks

- [x] T1 — Integración modal → subsección embebida (S1). Route: delegated (`gentle-ai-worker`, Subagente 1). Evidencia: build Release 0/0, 7/7 tests de salud. Commit: none (orden del mantenedor).
- [x] T2 — Rediseño visual Enterprise completo + suites de layout/contrato (S2-S6). Route: delegated (`gentle-ai-worker`, Subagente 2), tras T1. Evidencia: build Release 0/0, 12/12 tests de salud. Commit: none.
- [x] T3 — Verificación build + tests + evidencia estructural/layout (S7). Route: delegated (`gentle-ai-verify`, Subagente 3). Evidencia: build 0/0, 12/12 salud, 22/22 regresión de catálogo. Commit: none.

## Log

### L1 — Pedido original del mantenedor (verbatim)

### REGLA INQUEBRANTABLE DE ORQUESTACIÓN (ORQUESTADOR PURO)
Actúas **exclusivamente como Orquestador y Coordinador**.
- **PROHIBIDO ejecutar tareas directamente:** NO edites archivos, NO corras builds ni tests por tu cuenta.
- **Delegación obligatoria:** Despacha subagentes de código en esfuerzo **`medium`** (usa `Hydrogen` si está disponible; en su defecto el subagente de implementación configurado).
- **Reglas estrictas:**
  * Conserva intactos todos los cálculos, endpoints de API, paginación, filtros, pestañas `Productos` / `Categorías`, flujo de `Aplicar promoción / descuento` y reglas de negocio del ViewModel de Salud de Inventario.
  * Cero librerías NuGet nuevas, cero sombras pesadas (`DropShadowEffect` prohibido), `FocusVisualStyle="{x:Null}"` en todos los controles, texto editable siempre en `#0F172A` y sin commit automático.
  * Usa `scripts/Run-FocusedTests.ps1` para verificación (nunca `dotnet test` crudo sin `--blame-hang-timeout`).

---

### OBJETIVO — CONVERTIR «SALUD DE INVENTARIO» EN SUBSECCIÓN DE INVENTARIO Y REDISEÑARLA AL ESTÁNDAR ENTERPRISE (`Desktop.Client`)

---

#### Frente 1 — Arquitectura: De Modal a Subsección Integrada dentro de Inventario (Subagente 1)
1. **Integración dentro del módulo de Inventario (eliminar formato modal):**
   - Inspecciona cómo `InventoryView` / `InventoryViewModel` (y su navegación en `MainWindow` / `MainViewModel`) abren hoy el diálogo/modal de **Salud de inventario**.
   - Convierte la vista de **Salud de inventario** en un `UserControl` / subsección embebida dentro de la pantalla de **Inventario** (en lugar de abrir un `Window` o overlay modal):
     * Implementa una barra de sub-navegación limpia en la parte superior de Inventario (tabs segmentados o barra de subsecciones con las vistas de Inventario, ej. **`Catálogo`** | **`Salud de inventario`**, respetando cualquier otra subsección que ya exista en Inventario).
     * **Elimina el botón cerrar `×` de modal** y el chrome/overlay de ventana emergente; el usuario regresa al catálogo cambiando de subsección (o mediante el tab **`Catálogo`**).
     * Reemplaza el botón que antes abría el modal de Salud de inventario por la activación directa de esta subsección (manteniendo carga perezosa/refresco al entrar a la subsección para no ralentizar la apertura inicial del catálogo).
     * Mantén `Aplicar promoción / descuento` funcionando exactamente igual desde esta subsección (abriendo su diálogo de confirmación/aplicación con el `Owner` correcto de `Application.Current.MainWindow` y refrescando los datos al cerrar si aplicó cambios).
   - Actualiza cualquier registro DI, test de navegación o código que instanciaba el modal anterior.

---

#### Frente 2 — Rediseño Visual Máximo de la Subsección «Salud de inventario» (Subagente 2, tras o en coordinación con Frente 1)
Aplica el estándar **Enterprise / Alta Visibilidad (WCAG AA/AAA)** y corrige **todos** los defectos detectados (ortografía completa con tildes, recorte de `ComboBox`, selección azul de tabla y densidad vertical):

1. **Cabecera Integrada Compacta (`Padding="20,12"`, `Background="#FFFFFF"`, borde inferior `1px #E2E8F0`):**
   - **Izquierda (`StackPanel` horizontal, gap `12px`):**
     * Badge `34×34px` (`CornerRadius="8"`, `Background="#F5F3FF"`, `BorderBrush="#DDD6FE"`, `BorderThickness="1"`, ícono de pulso/analítica en `#6D28D9`).
     * Título **`Salud de inventario`** (`16.5px Bold #0F172A`) + subtítulo breve (`12px #64748B`): *"Rotación comercial, stock muerto y capital inmovilizado"*.
     * **Pill estadio de contexto** junto al título (`Height="24"`, `CornerRadius="12"`, `Padding="10,0"`, `Background="#F8FAFC"`, `BorderBrush="#CBD5E1"`, `BorderThickness="1"`, `11.5px SemiBold Tabular #475569`): **`Ventana 90 días · Stock muerto ≥ 60 días`** (enlazado dinámicamente).
   - **Derecha (`Gap 10px`, SIN botón `×` de modal, SIN sombras pesadas):**
     * **`Actualizar`** (botón secundario limpio: `Height="36"`, `Padding="14,0"`, `CornerRadius="8"`, `Background="#FFFFFF"`, `BorderBrush="#94A3B8"`, `BorderThickness="1"`, `Foreground="#334155"`, hover `#F1F5F9`).
     * **`Aplicar promoción / descuento`** (único CTA primario sólido de toda la vista: `Height="36"`, `Padding="16,0"`, `CornerRadius="8"`, `Background="#6D28D9"`, hover `#5B21B6`, `Foreground="#FFFFFF"`, `FontWeight="SemiBold"`). Moverlo a la cabecera libera espacio vital en la barra de filtros para que los `ComboBox` respiren sin aplastarse.

2. **Barra de Filtros sin Recortes (`Margin="20,12,20,10"`, `Background="#FFFFFF"`, `CornerRadius="10"`, `BorderBrush="#E2E8F0"`, `BorderThickness="1"`, `Padding="14,10"`):**
   - **FIX CRÍTICO de `ComboBox` recortados:** Usa controles Enterprise limpios (sin overrides de padding de Material que aplasten el texto) con **`Height="36"`**, `VerticalContentAlignment="Center"`, `Padding="10,0"`, `CornerRadius="8"`, `Background="#FFFFFF"`, `BorderBrush="#94A3B8"`, `BorderThickness="1.1"`, `Foreground="#0F172A"`, `FontSize="13"`, foco `2px #6D28D9`. Verifica explícitamente que `Todas`, `90 días`, `60 días` y `Todas las rotaciones` se lean completos con aire arriba y abajo.
   - Etiquetas superiores limpias con tildes correctas (`11.5px SemiBold #475569`, `Margin="0,0,0,4"`):
     * **`Categoría`** (`1.1*`)
     * **`Ventana de ventas`** (`0.85*`)
     * **`Stock muerto desde`** (`0.85*`)
     * **`Producto o SKU`** (`1.5*`, con ícono lupa discreto `#94A3B8` y placeholder *"Buscar por nombre o SKU..."*)
     * **`Rotación`** (`1.1*`)
     * Botón **`Aplicar filtros`** (tonal violeta, sin competir con el CTA sólido de cabecera: `Height="36"`, `Padding="14,0"`, `CornerRadius="8"`, `Background="#F5F3FF"`, `BorderBrush="#7C3AED"`, `BorderThickness="1.2"`, `Foreground="#5B21B6"`, `FontWeight="SemiBold"`, hover `#EDE9FE`, alineado abajo con los inputs).

3. **Franja Compacta de KPIs y Distribución (`Margin="20,0,20,10"` — objetivo: ahorrar ~70–90 px de altura respecto al diseño actual):**
   - Grid de 2 bloques (`2.1*` izquierda para los 4 KPIs en cuadrícula `2×2` compacta o `4×1` si el ancho lo permite limpiamente; `1.15*` derecha para **Distribución del inventario**, separación `12px`).
   - **4 Tarjetas KPI compactas (`Padding="14,10"`, `CornerRadius="10"`, `Background="#FFFFFF"`, `BorderBrush="#E2E8F0"`, `BorderThickness="1"`, `Typography.NumeralAlignment="Tabular"`):**
     * **`ALTA ROTACIÓN`** (`10.5px Bold #64748B`): valor grande **`12`** (`20px Bold #047857`) + pill `2,1%` (`#ECFDF5` / `#047857`) + barra de progreso delgada (`Height="5"`, `CornerRadius="3"`, pista `#ECFDF5`, relleno `#10B981`).
     * **`MEDIA ROTACIÓN`**: valor **`0`** (`20px Bold #B45309`) + pill `0,0%` (`#FFFBEB` / `#B45309`) + barra (`#FEF3C7` / `#F59E0B`).
     * **`STOCK MUERTO`**: valor **`377`** (`20px Bold #B91C1C`) + pill `65,8%` (`#FEF2F2` / `#B91C1C`) + barra (`#FEE2E2` / `#EF4444`).
     * **`CAPITAL INMOVILIZADO`**: valor **`$46.931,84`** (`20px Bold #991B1B`) + pill `99,0% del inventario` (`#FEF2F2` / `#B91C1C`) + barra (`#FEE2E2` / `#B91C1C`).
   - **Tarjeta `Distribución del inventario` (`Padding="14,10"`, `CornerRadius="10"`, `Background="#FFFFFF"`, `BorderBrush="#E2E8F0"`):**
     * Cabecera en una línea: **`Distribución del inventario`** (`13px Bold #0F172A`) + badge `573 productos` (`11.5px #64748B Tabular`).
     * **Separación semántica clara:**
       - Grupo 1 (por cantidad de productos, sumando ~100%): `Alta`, `Media`, `Baja` (y `Stock muerto` si el ViewModel expone el porcentaje, o etiqueta clara `% productos`) con barras limpias (`Height="6"`, `CornerRadius="3"`).
       - Divisor sutil (`1px #F1F5F9`, `Margin="0,6"`) + fila dedicada a **`Capital inmovilizado`** (`99% del valor`) para que nunca se confundan porcentajes de conteo con porcentajes de dinero.
     * Pie compacto de tarjeta (`11.5px #475569 Tabular`): **`Valor total: $47.409,26`** a la izquierda + **`Actualizado 09/12/2026 18:57`** (`#64748B`) a la derecha.

4. **Tarjeta Principal de Tabla con Pestañas Integradas (`Margin="20,0,20,14"`, `Background="#FFFFFF"`, `CornerRadius="10"`, `BorderBrush="#E2E8F0"`, `BorderThickness="1"`):**
   - **Barra superior interna de pestañas (`Background="#F8FAFC"`, borde inferior `1px #E2E8F0`, `Padding="14,8"`):**
     * **Izquierda:** Selector segmentado limpio (reemplaza las tabs estiradas al 50%/50%): **`Productos`** | **`Categorías`** (`Height="32"`, pill activa `#FFFFFF` con borde `#CBD5E1` y texto `#5B21B6 Bold`; inactiva `#475569 SemiBold`).
     * **Derecha:** Micro-resumen discreto de la vista actual (ej. *"Mostrando 1–50 de 573 productos"*, `12px #64748B Tabular`).
   - **Tabla Enterprise (`DataGrid`, protagonista con máxima altura disponible):**
     * **Encabezados con tildes y alineación idéntica a sus celdas (`Height="36"`, `Background="#F8FAFC"`, `11px Bold #475569`, borde inferior `1px #E2E8F0`):**
       `PRODUCTO` (Izq) · `CATEGORÍA` (Izq) · `STOCK` (Der) · `VALOR USD` (Der) · `VENDIDOS` (Der) · `VEL./DÍA` (Der) · `DÍAS INV.` (Der) · `ÚLTIMA VENTA` (Centro) · `DÍAS SIN VENTA` (Der, con `Padding="0,0,14,0"` para separarlo claramente de `ESTADO`) · `ESTADO` (Centro, `MinWidth="104"`).
     * **FIX CRÍTICO de fila seleccionada (adiós azul `#0078D7`):**
       - Normal: `#FFFFFF` / zebra `#FAFBFD`, borde inferior `1px #F1F5F9`.
       - Hover: `#F8FAFC`.
       - **Seleccionada:** `Background="#F5F3FF"`, borde indicador izquierdo `3px #6D28D9`, manteniendo el texto legible (`#0F172A` para nombre y cifras, `#5B21B6` sutil en detalles) en lugar de invertir a blanco sobre azul Chillón.
     * **Tipografía y celdas (`MinHeight="44"`, `Typography.NumeralAlignment="Tabular"`):**
       - `PRODUCTO`: Nombre en `13px SemiBold #0F172A` + SKU debajo en `11.5px #64748B Tabular`.
       - `ÚLTIMA VENTA` / `DÍAS INV.` vacíos: guion em `—` centrado en `#94A3B8` (en lugar de `--` desalineado).
       - `DÍAS SIN VENTA`: cifra tabular en `12.5px SemiBold` (`#B91C1C` si supera el umbral de stock muerto, `#334155` normal) con margen derecho claro antes de `ESTADO`.
     * **FIX CRÍTICO de pill `ESTADO`:**
       - `Border` con `VerticalAlignment="Center"`, `HorizontalAlignment="Center"`, `Height="24"`, `MinWidth="68"`, `CornerRadius="12"`, `Padding="10,0"`, `BorderThickness="1"` (**nunca estirado al alto completo de la fila**):
         * `Alta`: `#ECFDF5` / borde `#A7F3D0` / `#047857 SemiBold`.
         * `Media`: `#FFFBEB` / borde `#FDE68A` / `#B45309 SemiBold`.
         * `Baja`: `#F1F5F9` / borde `#CBD5E1` / `#475569 SemiBold`.
         * `Muerto` / `Stock muerto`: `#FEF2F2` / borde `#FECACA` / `#B91C1C SemiBold`.
     * Aplica el mismo acabado limpio y coherente a la pestaña **`Categorías`**.
   - **Pie de paginación integrado en la tarjeta (`Background="#F8FAFC"`, borde superior `1px #E2E8F0`, `Padding="14,8"`):**
     * Izquierda: **`Página 1 de 12 (573 productos)`** (`12px SemiBold #475569 Tabular`).
     * Derecha (`Gap 8px`): botones secundarios limpios **`← Anterior`** y **`Siguiente →`** (`Height="32"`, `Padding="12,0"`, `CornerRadius="7"`, `Background="#FFFFFF"`, `BorderBrush="#CBD5E1"`, `Foreground="#334155"`, deshabilitado `#F1F5F9` / `#94A3B8`, sin bordes morados estridentes).

---

#### Frente 3 — Verificación Obligatoria (Subagente 3, tras Frentes 1 y 2)
1. `dotnet build CommandCenter.slnx -c Release -m:1` (`0 warnings / 0 errors`).
2. Ejecuta los tests focalizados de Inventario / Salud de inventario / Navegación con `scripts/Run-FocusedTests.ps1`.
3. Comprueba visualmente a 100% y 125% DPI:
   - **Salud de inventario** abre embebida como subsección dentro de **Inventario** (sin modal ni botón `×`).
   - Los 4 `ComboBox` muestran su texto completo sin ningún recorte vertical.
   - La fila seleccionada usa resaltado violeta suave `#F5F3FF` (cero azul `#0078D7`) y las píldoras `ESTADO` son cápsulas centradas de `24px` con separación clara respecto a `DÍAS SIN VENTA`.
   - Todas las etiquetas muestran tildes correctas en español y la tabla muestra visiblemente más filas en una sola pantalla.

### L2 — Decisiones de orquestación (2026-12-09)

- `Hydrogen` no está configurado en `opencode.json`; se usa el subagente de implementación configurado `gentle-ai-worker` (Subagente 1 y 2) y `gentle-ai-verify` (Subagente 3).
- Frentes 1 y 2 son secuenciales porque comparten archivos (la vista nueva); Frente 2 arranca con la sesión de T1 cerrada.
- Sin commits ni push: orden explícita del mantenedor; la entrega queda en el working tree.
- El árbol de trabajo contiene cambios preexistentes ajenos (LOTE 21-22 y ajustes de UI); ningún worker debe revertirlos ni reformatearlos.

### L3 — Cierre verificado (2026-12-09)

- T1: subsección embebida con sub-nav `Catálogo | Salud de inventario`; modal, `InventoryHealthDialog` y `IDialogService.ShowInventoryHealthDialog` eliminados; carga perezosa, reuso cacheado y refresco único del catálogo tras promoción aplicada; F5 enruta a la sección activa. Sin cambios en cálculos, endpoints, paginación, filtros ni en el flujo de Aplicar promoción.
- T2: rediseño S2-S5 en `Desktop.Client/Views/InventoryHealthView.xaml` (cabecera compacta, filtros sin recorte, franja KPI/distribución, tabla con pestañas integradas, selección violeta `#F5F3FF`, pills `ESTADO` de 24 px, paginación interna). VM: solo textos con tildes y notificación de `FilterSummary`; suite STA `InventoryHealthViewLayoutUiTests` (1366×720 y 1092×614 DIP) y contrato de sección `InventoryHealthSectionContractTests` (flag consumido una vez + recarga del catálogo).
- T3: `dotnet build CommandCenter.slnx -c Release -m:1` → 0 warnings/0 errors; `Run-FocusedTests.ps1 -Filter "FullyQualifiedName~InventoryHealth"` → 12/12; regresión de catálogo (CommandPermission/CatalogRefresh/Pagination/CategoryFilter) → 22/22. Verificador: MET, sin bloqueantes; 3 observaciones cosméticas menores corregidas en un batch final.
- Límites declarados: la comprobación “visual” a 100%/125% es un proxy lógico DIP (Measure/Arrange + árbol visual), no un render real de DPI; los ahorros de altura (~70-90 px) y “más filas visibles” no se midieron programáticamente. Los cambios preexistentes del árbol se preservaron; no se hicieron commits ni push.

