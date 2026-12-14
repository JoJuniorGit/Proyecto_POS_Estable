# Gestionar categorías: explorador a ancho completo + modales Crear/Editar

Objective: refactorizar «Gestionar categorías» en un explorador a ancho completo y dos modales dedicados (crear/editar), conservando contratos de categorías, validaciones y refresco del catálogo.
Branch: V0.15. Delivery: sin commit automático (orden del mantenedor). Test runner: `scripts/Run-FocusedTests.ps1`; build `dotnet build CommandCenter.slnx -c Release -m:1`.

## Specs

### S1 — Ventana principal «Gestionar categorías» a ancho completo (Frente 1)

Refactoriza la ventana actual eliminando el formulario lateral derecho y dejando el árbol como protagonista único:

1. **Cabecera fija (`Background="#FFFFFF"`, borde inferior `1px #E2E8F0`, `Padding="20,14"`):**
   - Izquierda: badge `36×36px` (`CornerRadius="9"`, `#F5F3FF` / borde `#DDD6FE`, ícono etiqueta `#6D28D9`) + título **`Gestionar categorías`** (`16.5px Bold #0F172A`) + subtítulo (`12px #64748B`): *"Organice la estructura de categorías del catálogo. Seleccione una categoría para editarla o crear subcategorías."*
   - Derecha (gap 10px):
     - Pill contador con pluralización correcta (`Height="28"`, `CornerRadius="14"`, `#F8FAFC` / borde `#CBD5E1`, `12px SemiBold #334155`): **`0 categorías`**, **`1 categoría`**, **`N categorías`** (nunca `categoría(s)`).
     - **Único CTA primario sólido:** **`+ Nueva categoría`** (`Height="36"`, `Padding="16,0"`, `CornerRadius="8"`, `Background="#6D28D9"`, hover `#5B21B6`, `Foreground="#FFFFFF"`, `SemiBold`) que abre `CreateCategoryDialog` sin padre preseleccionado.

2. **Tarjeta única de árbol a ancho completo (`Background="#F1F5F9"`, `Padding="20,16"`):**
   - Tarjeta blanca (`#FFFFFF`, `CornerRadius="10"`, `BorderBrush="#E2E8F0"`, `BorderThickness="1"`).
   - Cabecera interna (`Background="#F8FAFC"`, borde inferior `1px #E2E8F0`, `Padding="14,10"`): **`Estructura del catálogo`** (`13px Bold #0F172A`) a la izquierda; buscador rápido (`Width="240"`, `Height="32"`, `CornerRadius="7"`, `#FFFFFF`, borde `#CBD5E1`, placeholder *"Filtrar categoría..."*) a la derecha.
   - Filas (`MinHeight="42"`, `CornerRadius="8"`, `Padding="10,6"`, `Margin="0,2"`):
     - Izquierda: ícono carpeta (`#64748B` → `#6D28D9` al seleccionar) + nombre (`13.5px Medium #0F172A` → `SemiBold #5B21B6` al seleccionar). Pill de conteos solo si el DTO los expone (hoy `CategoryDto` no los expone: omitir).
     - Derecha, acciones rápidas (gap 6px):
       1. **`+ Subcategoría`** (`Height="28"`, `Padding="10,0"`, `CornerRadius="6"`, `#F5F3FF` / borde `#DDD6FE` / texto `#5B21B6`, tooltip "Crear subcategoría dentro de esta categoría"): `CreateCategoryDialog` con esa categoría preseleccionada.
       2. **`Editar`** (`Height="28"`, `Padding="10,0"`, `CornerRadius="6"`, `#FFFFFF` / borde `#CBD5E1` / texto `#334155`, hover `#F1F5F9`): `EditCategoryDialog`.
       3. **`Eliminar`** (ícono papelera `28×28`, `CornerRadius="6"`, tooltip dinámico): si es elegible, confirmación explícita y elimina; si tiene subcategorías se deshabilita con tooltip claro.
     - Doble clic, `F2` o `Enter` sobre el nodo seleccionado abren `EditCategoryDialog`.
   - Estado vacío centrado (sin categorías): círculo `52×52` (`#F5F3FF` / `#DDD6FE`), **`Sin categorías registradas`**, subtítulo y botón **`+ Crear primera categoría`** → `CreateCategoryDialog`.

3. **Barra de pie anclada (`Background="#FFFFFF"`, borde superior `1px #E2E8F0`, `Padding="20,12"`):**
   - Izquierda: estado con ícono semántico y pluralización correcta (*"3 categorías en el catálogo."*) o feedback verde temporal (*"Categoría «Bebidas» creada."* / *"Cambios guardados en «Alimentos para Animales»."* / *"Categoría eliminada."*).
   - Derecha: **`Cerrar`** (`Height="36"`, `Padding="20,0"`, `CornerRadius="8"`, `#FFFFFF`, borde `#94A3B8`, texto `#334155`, atajo `Esc`).

Decisiones de orquestación para S1:
- Geometría: `Width="1000" Height="580" MinWidth="900" MinHeight="520" ResizeMode="CanResize" WindowStartupLocation="CenterOwner"` (cabe en 1092×614 DIP = 125% de 1366×768).
- `CategoryOption` gana `CanDelete` y `DeleteToolTip` calculados al cargar (hijos detectables en cliente). La asignación de productos no la expone `CategoryDto` (contrato congelado): el botón queda habilitado y el 409 legible del servidor se muestra inline sin cerrar la ventana; el tooltip explica ambas reglas. Es la única forma de cubrir «productos asignados» sin cambiar el contrato.
- El buscador filtra la colección visible preservando la sangría y la selección por Id; el contador muestra el total real, no el filtrado.
- El contrato con `ProductDialog` se conserva: `ShowCategoryManagementDialog` devuelve `HasChanges` y el producto recarga su tarjeta.
- La ventana principal solo construye los VM de los modales y usa `IDialogService`; no contiene lógica de creación/edición.

### S2 — Modal «Crear categoría» (`CreateCategoryDialog`) (Frente 2)

1. **Ventana:** `Width="480"`, `SizeToContent="Height"`, `ResizeMode="NoResize"`, `WindowStartupLocation="CenterOwner"`, `ShowInTaskbar="False"`, `Owner` = ventana de Gestión. Sin eliminación ni estados de edición. Foco automático en `Nombre *`; `Esc` cancela; `Enter`/`Ctrl+Enter` crea cuando es válido.
2. **Cabecera fija (`#FFFFFF`, borde inferior `1px #E2E8F0`, `Padding="20,14"`):** badge `36×36` (`#F5F3FF` / `#DDD6FE`, ícono carpeta con `+` `#6D28D9`), título **`Crear categoría`** (`16px Bold #0F172A`), subtítulo *"Defina el nombre y la ubicación dentro del catálogo."*; si se abrió desde `+ Subcategoría`, pill **`Subcategoría`** (`#F5F3FF` / `#DDD6FE` / `#5B21B6`).
3. **Cuerpo (`#F1F5F9`, `Padding="20,16"`; tarjeta blanca `CornerRadius="10"`, borde `#E2E8F0`, `Padding="18,16"`):**
   - `Nombre *` (`Margin="0,0,0,14"`): fila etiqueta (`*,Auto`) con asterisco `#DC2626` + contador `X / 60` (`11px SemiBold #64748B`, ámbar `>=50`, rojo `=60`). TextBox `Height="38"`, `CornerRadius="8"`, `Padding="10,0"`, `BorderBrush="#94A3B8"`, `BorderThickness="1.2"`, `Foreground="#0F172A"`, foco `2px #6D28D9`, `MaxLength="60"`, placeholder *"Ej. Bebidas, Lácteos, Charcutería..."*. Validación en vivo: obligatorio (no solo espacios), máximo 60 y duplicado normalizado (trim + `ToUpperInvariant`) bajo el mismo padre; el duplicado local es pre-chequeo, el servidor sigue siendo la autoridad.
   - `Categoría padre`: fila etiqueta + **`Opcional`** (`11px #64748B`). ComboBox Enterprise (`Height="38"`, `CornerRadius="8"`, `Padding="10,0,32,0"`, `VerticalContentAlignment="Center"`, borde `#94A3B8`, foco `2px #6D28D9`) con **`Sin categoría padre (Principal)`** + rutas legibles. Si viene de `+ Subcategoría`, preseleccionar ese padre.
   - Vista previa en vivo (`#F8FAFC`, borde `#E2E8F0`, `CornerRadius="8"`, `Padding="12,8"`): `Ubicación: Categoría principal › [Nombre]` o `Ubicación: <Ruta padre> › [Nombre]`.
   - Banner de error inline (`#FEF2F2` / `#FECACA` / `#B91C1C`) sin cerrar ni borrar el texto.
4. **Pie fijo (`#FFFFFF`, borde superior `1px #E2E8F0`, `Padding="20,12"`):** hint `Esc cancelar · Enter crear`; **`Cancelar`** y **`Crear categoría`** (`Height="38"`, `Padding="16,0"` / `"18,0"`, `CornerRadius="8"`, primario `#6D28D9` hover `#5B21B6`; deshabilitado limpio; guardando `Creando...` y sin doble envío). Al crear, cierra con `DialogResult = true` y devuelve la categoría.

Contrato del VM (`Desktop.Client.Core/ViewModels/CreateCategoryDialogViewModel.cs`):
- ctor `(ICategoryService categoryService, IReadOnlyList<CategoryDto> categories, CategoryDto? preselectedParent = null)`.
- `Action<bool>? RequestClose`; `CategoryDto? CreatedCategory`; `Name`, `SelectedParent`, `ParentOptions`, `PreviewLocation`, `NameLength`, `IsNameNearLimit`, `IsNameAtLimit`, `IsNameValid`, `NameValidationMessage`, `ErrorMessage`, `IsSaving`, `SaveButtonText`, `CanSave`; comandos `CreateCommand`/`CancelCommand`. No toca `CategoryManagementDialogViewModel` ni archivos compartidos.

### S3 — Modal «Editar categoría» (`EditCategoryDialog`) (Frente 3)

1. **Ventana:** `Width="480"`, `SizeToContent="Height"`, `ResizeMode="NoResize"`, `WindowStartupLocation="CenterOwner"`, `ShowInTaskbar="False"`, `Owner` = Gestión. Foco en `Nombre *` y cursor al final. `Esc` cancela.
2. **Cabecera fija:** badge `36×36` (`#EFF6FF` / `#BFDBFE`, lápiz `#1D4ED8`), título **`Editar categoría`** (`16px Bold`) + pill **`Editando`** (`#EFF6FF` / `#BFDBFE` / `#1D4ED8`), subtítulo *"Modificando «<nombre original>»"*.
3. **Cuerpo:**
   - Tarjeta 1: `Nombre *` (mismo acabado, contador, `MaxLength=60`, validación); `Categoría padre` que excluye a la propia categoría y a todos sus descendientes (anti-ciclos), con `Sin categoría padre (Principal)`; resumen de ubicación + indicador *"Sin cambios pendientes"* / *"Cambios sin guardar listos para aplicar"*; banner de error inline.
   - Tarjeta 2 «Zona destructiva» separada (`Margin="0,12,0,0"`, `CornerRadius="10"`, `Padding="16,12"`, borde `1`; eliminable `#FEF2F2`/`#FECACA`, bloqueada `#F8FAFC`/`#E2E8F0`): **`Zona destructiva`** + texto *"El borrado es permanente y se bloquea si la categoría tiene subcategorías o productos asignados."* + **`Eliminar categoría`** (`Height="34"`, `Padding="14,0"`, `CornerRadius="7"`, `#FFFFFF`, borde `#FCA5A5`, texto `#B91C1C SemiBold`, hover `#FEE2E2`; deshabilitado limpio). Confirmación explícita con el nombre; si la API acepta, cierra con `WasDeleted = true`.
   - `CanDeleteCategory` se deshabilita con hijos (detectables en cliente). Productos asignados: el servidor responde 409 y el banner inline lo muestra sin cerrar (contrato `CategoryDto` congelado).
4. **Pie fijo:** hint `Esc cancelar`; **`Cancelar`** y **`Guardar cambios`** (primario `#6D28D9`, hover `#5B21B6`; habilitado solo con formulario válido y `HasChanges == true`; deshabilitado limpio; guardando `Guardando...`).

Contrato del VM (`Desktop.Client.Core/ViewModels/EditCategoryDialogViewModel.cs`):
- ctor `(ICategoryService categoryService, IDialogService? dialogService, CategoryDto category, IReadOnlyList<CategoryDto> categories)`.
- `Action<bool>? RequestClose`; `SavedCategory`, `WasDeleted`; `Name`, `SelectedParent`, `ParentOptions`, `HasChanges`, `CanSave`, `SaveButtonText`, `PreviewLocation`, `ChangesSummary`, `NameLength`, límites, `NameValidationMessage`, `ErrorMessage`, `IsSaving`, `CanDeleteCategory`, `DeleteBlockedReason`; comandos `SaveCommand`, `DeleteCommand`, `CancelCommand`. No toca archivos compartidos.

### S4 — Cableado, pruebas y compuerta final (Frente 4)

1. **Pruebas focalizadas:**
   - `CreateCategoryDialogViewModelTests`: nombre vacío/espacios/longitud 60; preselección de padre desde `+ Subcategoría`; principal con `ParentCategoryId == null`; error de API mantiene diálogo y texto.
   - `EditCategoryDialogViewModelTests`: `HasChanges` inicia `false` y cambia solo con nombre/padre; anti-ciclos excluye propia + descendientes; eliminación respeta bloqueo por hijos y marca `WasDeleted = true` al confirmar; 409 por productos mantiene el modal y `WasDeleted=false`.
   - `CategoryManagementDialogViewModelTests`: recarga y mensaje con pluralización correcta tras crear/editar/eliminar (mock de `IDialogService` devolviendo `CategoryDto`/`CategoryEditResult`); filtro de búsqueda; cierre devuelve `HasChanges`.
   - `CategoryDialogsLayoutUiTests` (WpfUi, STA, patrón `AdjustStockDialogLayoutUiTests`): mide las tres ventanas a 1366×720 y 1092×614 DIP (proxy 100%/125%), sin recortes, `SizeToContent` del contenido de crear/editar dentro del viewport, sin `DropShadowEffect`, `FocusVisualStyle="{x:Null}"`, texto editable `#0F172A`, diferenciación violeta/azul.
2. **Compuerta:** `dotnet build CommandCenter.slnx -c Release -m:1` 0/0; `scripts/Run-FocusedTests.ps1` sobre categorías/inventario en verde; cero sombras, cero recortes, sin commit.

### S5 — Restricciones inviolables

- Conservar contratos de servicio/API de categorías (`ICategoryService`, `CategoryDto`, requests), validaciones (máx. 60, unicidad normalizada por padre, anti-ciclos, borrado bloqueado por hijos/productos) y refresco inmediato del catálogo/árbol tras crear, editar o eliminar.
- Cero NuGet nuevos, cero `DropShadowEffect`, `FocusVisualStyle="{x:Null}"` en todos los controles, texto editable `#0F172A`, `Typography.NumeralAlignment="Tabular"` en contadores, sin commit automático.
- No tocar `MainWindow`, `ProductDialog` ni el backend salvo lo estrictamente indicado; preservar cambios preexistentes del árbol.

## Tasks

- [x] T1 — Modal Crear categoría (S2). Route: delegated (`gentle-ai-worker`, Subagente 2), en paralelo con T2. Evidencia: build Release 0/0, `CreateCategoryDialogViewModelTests` 10/10. Commit: none.
- [x] T2 — Modal Editar categoría (S3). Route: delegated (`gentle-ai-worker`, Subagente 3), en paralelo con T1. Evidencia: build Release 0/0, `EditCategoryDialogViewModelTests` 10/10. Commit: none.
- [x] T3 — Ventana principal a ancho completo + cableado de diálogos (S1). Route: delegated (`gentle-ai-worker`, Subagente 1), tras T1/T2. Evidencia: build Release 0/0, 12/12 tests del explorador, 122/122 filtro `~Categor`. Commit: none.
- [x] T4 — Pruebas nuevas, layout y compuerta final (S4). Route: delegated (`gentle-ai-worker`, Subagente 4), tras T1-T3. Evidencia: build Release 0/0; `~Categor` 148/148; `CategoryDialogsLayoutUiTests` 6/6; `~ProductDialog` 31/31. Commit: none.

## Log

### L1 — Pedido original del mantenedor (verbatim)

### REGLA INQUEBRANTABLE DE ORQUESTACIÓN (ORQUESTADOR PURO)
Actúas **exclusivamente como Orquestador y Coordinador**.
- **PROHIBIDO ejecutar tareas directamente:** NO edites archivos, NO corras builds ni tests por tu cuenta.
- **Delegación obligatoria:** Despacha subagentes de código en esfuerzo **`medium`** (usa `Hydrogen` si está disponible; en su defecto el subagente de implementación configurado).
- **Reglas estrictas:**
  * Conserva intactos los contratos de servicio/API de categorías, las validaciones de negocio (máx. 60 caracteres, prevención de ciclos en categoría padre, bloqueo de borrado cuando existan subcategorías o productos asignados) y el refresco inmediato del catálogo tras crear, editar o eliminar.
  * Cero librerías NuGet nuevas, cero sombras pesadas (`DropShadowEffect` prohibido), `FocusVisualStyle="{x:Null}"` en todos los controles, texto editable siempre en `#0F172A`, `Typography.NumeralAlignment="Tabular"` en contadores y sin commit automático.
  * Usa `scripts/Run-FocusedTests.ps1` para verificar pruebas (nunca `dotnet test` crudo sin `--blame-hang-timeout`).

---

### OBJETIVO — REFACTORIZAR «GESTIONAR CATEGORÍAS» CON DOS MODALES DEDICADOS SEPARADOS (`Desktop.Client`)
1. Convertir la ventana **Gestionar categorías** en un **explorador limpio a ancho completo** (eliminando el panel derecho embebido que recorta la zona de eliminación).
2. Crear un **modal dedicado exclusivamente a crear categorías** (`CreateCategoryDialog.xaml` + ViewModel/lógica propia).
3. Crear un **modal dedicado exclusivamente a editar categorías** (`EditCategoryDialog.xaml` + ViewModel/lógica propia).

---

#### Frente 1 — Ventana Principal «Gestionar categorías» a Ancho Completo (Subagente 1)
Refactoriza la ventana actual de gestión de categorías eliminando el formulario lateral derecho y dejando el árbol como protagonista único:

1. **Cabecera Fija (`Background="#FFFFFF"`, borde inferior `1px #E2E8F0`, `Padding="20,14"`):**
   - **Izquierda:** Badge `36×36px` (`CornerRadius="9"`, `#F5F3FF` / borde `#DDD6FE`, ícono etiqueta `#6D28D9`) + título **`Gestionar categorías`** (`16.5px Bold #0F172A`) + subtítulo (`12px #64748B`): *"Organice la estructura de categorías del catálogo. Seleccione una categoría para editarla o crear subcategorías."*
   - **Derecha (`Gap 10px`):**
     * Pill contador con pluralización correcta (`Height="28"`, `CornerRadius="14"`, `#F8FAFC` / borde `#CBD5E1`, `12px SemiBold #334155`): **`0 categorías`**, **`1 categoría`**, **`3 categorías`** (nunca `categoría(s)`).
     * **Único CTA primario sólido de esta ventana:** botón **`+ Nueva categoría`** (`Height="36"`, `Padding="16,0"`, `CornerRadius="8"`, `Background="#6D28D9"`, hover `#5B21B6`, `Foreground="#FFFFFF"`, `FontWeight="SemiBold"`), que abre el modal dedicado **`CreateCategoryDialog`** (sin padre preseleccionado).

2. **Tarjeta Única de Árbol a Ancho Completo (`Background="#F1F5F9"`, `Padding="20,16"`):**
   - Tarjeta blanca (`Background="#FFFFFF"`, `CornerRadius="10"`, `BorderBrush="#E2E8F0"`, `BorderThickness="1"`):
     * **Cabecera interna (`Background="#F8FAFC"`, borde inferior `1px #E2E8F0`, `Padding="14,10"`):**
       - Izquierda: **`Estructura del catálogo`** (`13px Bold #0F172A`).
       - Derecha: Buscador rápido compacto (`Width="240"`, `Height="32"`, `CornerRadius="7"`, `#FFFFFF`, borde `#CBD5E1`, placeholder *"Filtrar categoría..."*) para localizar categorías al instante cuando crezca el árbol.
     * **Filas del árbol (`MinHeight="42"`, `CornerRadius="8"`, `Padding="10,6"`, `Margin="0,2"`):**
       - Izquierda: ícono de carpeta (`#64748B`, cambia a `#6D28D9` al seleccionar) + nombre de la categoría (`13.5px Medium #0F172A`, `SemiBold #5B21B6` al seleccionar) + pill discreta con conteo de subcategorías/productos si el DTO ya lo expone.
       - **Derecha de cada fila — Acciones rápidas contextuales (`Gap 6px`):**
         1. **`+ Subcategoría`** (botón compacto `Height="28"`, `Padding="10,0"`, `CornerRadius="6"`, `#F5F3FF` / borde `#DDD6FE` / texto `#5B21B6`, `ToolTip="Crear subcategoría dentro de esta categoría"`): abre **`CreateCategoryDialog`** con esta categoría ya preseleccionada como padre.
         2. **`Editar`** (botón secundario compacto `Height="28"`, `Padding="10,0"`, `CornerRadius="6"`, `#FFFFFF` / borde `#CBD5E1` / texto `#334155`, hover `#F1F5F9`): abre **`EditCategoryDialog`** cargado con esta categoría.
         3. **`Eliminar`** (botón ícono papelera `28×28px`, `CornerRadius="6"`, `ToolTip` dinámico): si es elegible, abre confirmación explícita y elimina; si tiene subcategorías o productos asignados, se muestra deshabilitado con tooltip claro explicando el motivo.
       - **Interacción rápida:** doble clic sobre un nodo (o tecla `F2` / `Enter` con el nodo seleccionado) abre directamente **`EditCategoryDialog`** para esa categoría.
     * **Estado vacío centrado (cuando no hay categorías):**
       - Círculo `52×52px` (`#F5F3FF` / `#DDD6FE`), título **`Sin categorías registradas`**, subtítulo explicativo y botón directo **`+ Crear primera categoría`** que abre **`CreateCategoryDialog`**.

3. **Barra de Pie Anclada (`Background="#FFFFFF"`, borde superior `1px #E2E8F0`, `Padding="20,12"`):**
   - **Izquierda:** Estado actualizado con ícono semántico y pluralización correcta (ej. *"3 categorías en el catálogo."* en neutro, o feedback temporal verde tras volver de un modal: *"Categoría «Bebidas» creada."* / *"Cambios guardados en «Alimentos para Animales»."* / *"Categoría eliminada."*).
   - **Derecha:** Botón secundario **`Cerrar`** (`Height="36"`, `Padding="20,0"`, `CornerRadius="8"`, `#FFFFFF`, borde `#94A3B8`, texto `#334155`, atajo `Esc`).

---

#### Frente 2 — Modal Dedicado #1: «Crear categoría» (`CreateCategoryDialog`) (Subagente 2, paralelo con Frente 3)
Crea una ventana modal independiente exclusiva para creación (`CreateCategoryDialog.xaml` / `.xaml.cs` y su ViewModel dedicado en `Desktop.Client.Core`):

1. **Geometría y comportamiento de ventana:**
   - `Width="480"`, `SizeToContent="Height"`, `ResizeMode="NoResize"`, `WindowStartupLocation="CenterOwner"`, `ShowInTaskbar="False"`, `Owner` asignado a la ventana de Gestión de Categorías.
   - **Sin zona de eliminación ni estados de edición** (interfaz 100% enfocada en crear).
   - Al abrir, enfoca automáticamente el campo **`Nombre *`**.
   - Atajos: `Esc` cierra/cancela; `Enter` (o `Ctrl+Enter`) ejecuta **`Crear categoría`** cuando es válido.

2. **Cabecera Fija (`Background="#FFFFFF"`, borde inferior `1px #E2E8F0`, `Padding="20,14"`):**
   - Badge `36×36px` (`CornerRadius="9"`, `Background="#F5F3FF"`, `BorderBrush="#DDD6FE"`, `BorderThickness="1"`, ícono carpeta con `+` en `#6D28D9`).
   - Título **`Crear categoría`** (`16px Bold #0F172A`).
   - Subtítulo (`12px #64748B`): *"Defina el nombre y la ubicación dentro del catálogo."*
   - Si se abrió desde **`+ Subcategoría`**, muestra una pill discreta a la derecha: **`Subcategoría`** (`#F5F3FF` / `#DDD6FE` / `#5B21B6`).

3. **Cuerpo (`Background="#F1F5F9"`, `Padding="20,16"` → tarjeta blanca `CornerRadius="10"`, `BorderBrush="#E2E8F0"`, `Padding="18,16"`):**
   - **Campo 1 — `Nombre *` (`Margin="0,0,0,14"`):**
     * Fila de etiqueta (`*,Auto`): **`Nombre *`** (`12.5px SemiBold #334155`, asterisco `#DC2626`) + contador tabular **`0 / 60`** (`11px SemiBold #64748B`, cambia a `#B45309` en `>= 50` y `#DC2626` en `60`).
     * `TextBox` Enterprise (`Height="38"`, `CornerRadius="8"`, `Padding="10,0"`, `BorderBrush="#94A3B8"`, `BorderThickness="1.2"`, `Foreground="#0F172A"`, foco `2px #6D28D9`, `MaxLength="60"`), placeholder *"Ej. Bebidas, Lácteos, Charcutería..."*.
     * Validación en vivo: nombre obligatorio (no solo espacios) y aviso inmediato si ya existe otra categoría con el mismo nombre normalizado bajo el mismo nivel (si aplica la regla actual del servicio).
   - **Campo 2 — `Categoría padre` (`Margin="0,0,0,14"`):**
     * Fila de etiqueta (`*,Auto`): **`Categoría padre`** (`12.5px SemiBold #334155`) + **`Opcional`** (`11px #64748B`).
     * `ComboBox` Enterprise (`Height="38"`, `CornerRadius="8"`, `Padding="10,0"`, `VerticalContentAlignment="Center"`, `BorderBrush="#94A3B8"`, `Foreground="#0F172A"`, foco `2px #6D28D9`) con opción inicial **`Sin categoría padre (Principal)`** y las categorías existentes (mostrando sangría o ruta legible para distinguir niveles).
     * Si el modal se invocó desde `+ Subcategoría`, preselecciona automáticamente esa categoría padre (permitiendo cambiarla si el usuario desea).
   - **Vista previa de ubicación en vivo (`Background="#F8FAFC"`, `BorderBrush="#E2E8F0"`, `BorderThickness="1"`, `CornerRadius="8"`, `Padding="12,8"`):**
     * Muestra en tiempo real dónde quedará la nueva categoría:
       - Sin padre: `Ubicación: Categoría principal › [Nombre escrito]`
       - Con padre: `Ubicación: Bebidas › [Nombre escrito]`
   - **Banner de error inline (colapsado por defecto):**
     * Si la API rechaza la creación (duplicado, error de red), muestra banner compacto `#FEF2F2` / borde `#FECACA` / texto `#B91C1C` **sin cerrar el modal ni borrar lo que escribió el usuario**.

4. **Barra de Pie Anclada (`Background="#FFFFFF"`, borde superior `1px #E2E8F0`, `Padding="20,12"`):**
   - Izquierda: micro-hint `Esc cancelar · Enter crear` (`11.5px #64748B`).
   - Derecha (`Gap 10px`):
     * **`Cancelar`** (`Height="38"`, `Padding="16,0"`, `CornerRadius="8"`, `#FFFFFF`, borde `#94A3B8`, texto `#334155`).
     * **`Crear categoría`** (`Height="38"`, `Padding="18,0"`, `CornerRadius="8"`, `#6D28D9`, hover `#5B21B6`, texto `#FFFFFF`, `SemiBold`; deshabilitado `#E2E8F0` / `#CBD5E1` / `#94A3B8`; mientras guarda cambia a `Creando...` y bloquea doble envío).
   - Al completar con éxito, cierra con `DialogResult = true` devolviendo la categoría creada para que la ventana principal recargue el árbol, seleccione la nueva categoría y muestre el mensaje de confirmación.

---

#### Frente 3 — Modal Dedicado #2: «Editar categoría» (`EditCategoryDialog`) (Subagente 3, paralelo con Frente 2)
Crea una segunda ventana modal independiente exclusiva para edición (`EditCategoryDialog.xaml` / `.xaml.cs` y su ViewModel dedicado en `Desktop.Client.Core`):

1. **Geometría y comportamiento de ventana:**
   - `Width="480"`, `SizeToContent="Height"`, `ResizeMode="NoResize"`, `WindowStartupLocation="CenterOwner"`, `ShowInTaskbar="False"`, `Owner` asignado a la ventana de Gestión de Categorías.
   - `SizeToContent="Height"` garantiza que **ninguna sección ni la zona de eliminación vuelvan a recortarse jamás** en 100% o 125% DPI.
   - Al abrir, enfoca el campo **`Nombre *`** y posiciona el cursor al final del texto.

2. **Cabecera Fija (`Background="#FFFFFF"`, borde inferior `1px #E2E8F0`, `Padding="20,14"`):**
   - Badge `36×36px` (`CornerRadius="9"`, `Background="#EFF6FF"`, `BorderBrush="#BFDBFE"`, `BorderThickness="1"`, ícono lápiz/edición en `#1D4ED8`) — diferenciación visual inmediata frente al modal violeta de creación.
   - Título **`Editar categoría`** (`16px Bold #0F172A`) + pill azul suave a la derecha **`Editando`** (`#EFF6FF` / `#BFDBFE` / `#1D4ED8`).
   - Subtítulo (`12px #64748B`): muestra el nombre original de la categoría que se está modificando (ej. *"Modificando «Alimentos para Animales»"*).

3. **Cuerpo (`Background="#F1F5F9"`, `Padding="20,16"`):**
   - **Tarjeta 1 — Datos de la categoría (`Background="#FFFFFF"`, `CornerRadius="10"`, `BorderBrush="#E2E8F0"`, `Padding="18,16"`):**
     * **Campo `Nombre *`:** Igual acabado Enterprise + contador `X / 60` + `MaxLength="60"` + validación de no vacío.
     * **Campo `Categoría padre`:** `ComboBox` Enterprise que **excluye automáticamente a la propia categoría y a todos sus descendientes** para impedir ciclos, mostrando `Sin categoría padre (Principal)` como opción raíz.
     * **Resumen de cambios / ubicación (`Background="#F8FAFC"`, `BorderBrush="#E2E8F0"`, `CornerRadius="8"`, `Padding="12,8"`):**
       - Muestra la ruta resultante y un indicador claro cuando hay cambios pendientes por guardar (ej. *"Sin cambios pendientes"* vs. *"Cambios sin guardar listos para aplicar"*).
     * **Banner de error inline:** mantiene abierto el modal ante cualquier error de API.
   - **Tarjeta 2 — Zona de peligro separada y completa (`Margin="0,12,0,0"`, `CornerRadius="10"`, `Padding="16,12"`, `BorderThickness="1"`, `Background="#FEF2F2"`, `BorderBrush="#FECACA"` cuando es eliminable; `#F8FAFC` / `#E2E8F0` cuando está bloqueada):**
     * Cabecera interna: **`Zona destructiva`** (`12px Bold #991B1B` o `#475569` si bloqueada).
     * Grid `*,Auto` (texto explicativo a la izquierda con `TextWrapping="Wrap"`, botón a la derecha):
       - Texto claro sin recortes (`11.5px #64748B`): *"El borrado es permanente y se bloquea si la categoría tiene subcategorías o productos asignados."* (o motivo concreto de bloqueo si aplica).
       - Botón **`Eliminar categoría`** (`Height="34"`, `Padding="14,0"`, `CornerRadius="7"`, `#FFFFFF`, borde `#FCA5A5`, texto `#B91C1C SemiBold`, hover `#FEE2E2`; deshabilitado `#F1F5F9` / `#CBD5E1` / `#94A3B8`).
     * Al pulsar **`Eliminar categoría`**, solicita confirmación explícita con el nombre de la categoría; si confirma y la API responde OK, cierra el modal indicando `WasDeleted = true` para refrescar el árbol principal.

4. **Barra de Pie Anclada (`Background="#FFFFFF"`, borde superior `1px #E2E8F0`, `Padding="20,12"`):**
   - Izquierda: micro-hint `Esc cancelar` (`11.5px #64748B`).
   - Derecha (`Gap 10px`):
     * **`Cancelar`** (botón secundario `#FFFFFF`, borde `#94A3B8`, texto `#334155`).
     * **`Guardar cambios`** (único CTA primario sólido `#6D28D9`, hover `#5B21B6`, texto `#FFFFFF`): **habilitado solo cuando el formulario es válido Y existen cambios reales (`HasChanges == true`)**; deshabilitado limpio en `#E2E8F0` / `#CBD5E1` / `#94A3B8` mientras no haya modificaciones o esté guardando (`Guardando...`).

---

#### Frente 4 — Cableado, Pruebas Unitarias y Compuerta Final (Subagente 4, tras Frentes 1–3)
1. **Pruebas focalizadas en `CommandCenter.Tests`:**
   - **ViewModel de Creación (`CreateCategoryDialogViewModelTests`):**
     * Validación de nombre vacío / espacios / longitud máxima 60.
     * Preselección de padre cuando se abre desde `+ Subcategoría` y creación como principal cuando `ParentCategoryId == null`.
     * Error de API mantiene el diálogo abierto con el mensaje de error y preserva el texto ingresado.
   - **ViewModel de Edición (`EditCategoryDialogViewModelTests`):**
     * `HasChanges` inicia en `false` (`Guardar cambios` deshabilitado) y cambia a `true` solo al modificar nombre o padre.
     * Filtrado anti-ciclos: el listado de posibles padres excluye a la propia categoría y a sus subcategorías/descendientes.
     * Flujo de eliminación respeta bloqueo si tiene hijos/productos y marca `WasDeleted = true` al confirmar.
   - **Ventana principal (`CategoriesManagementViewModelTests` / pruebas existentes actualizadas):**
     * Recarga automática del árbol y mensaje de estado con pluralización correcta tras volver de crear, editar o eliminar.
2. **Compuerta de cierre:**
   - `dotnet build CommandCenter.slnx -c Release -m:1` (`0 warnings / 0 errors`).
   - `scripts/Run-FocusedTests.ps1` sobre todas las pruebas de categorías / inventario en verde.
   - Confirmación visual a 100% y 125% DPI de las 3 ventanas (**Gestionar categorías**, **Crear categoría** y **Editar categoría**): cero textos recortados, cero scroll innecesario, cero sombras pesadas y diferenciación clara entre crear (violeta) y editar (azul).

### L2 — Decisiones de orquestación (2026-12-09)

- `Hydrogen` no está configurado; se usan `gentle-ai-worker` (Subagentes 1-4) y `gentle-ai-verify` si hace falta una verificación adicional.
- Orden por dependencias: **Frente 2 ∥ Frente 3** (archivos nuevos e independientes) → **Frente 1** (construye los VM de los modales y cablea la ventana) → **Frente 4** (pruebas nuevas + layout + compuerta). Se respeta el paralelismo pedido entre crear y editar; la numeración del pedido no es el orden de ejecución.
- Contratos de diálogo: `IDialogService.ShowCreateCategoryDialog(vm)` devuelve `CategoryDto?`; `ShowEditCategoryDialog(vm)` devuelve `CategoryEditResult?` (`UpdatedCategory`, `WasDeleted`). `WpfDialogService` construye las ventanas, asigna `Owner` con `ResolveActiveOwnerWindow()` (la ventana de Gestión es la activa) y conserva `TrackModal`.
- Limitación declarada: `CategoryDto` no expone productos asignados; el borrado por productos se bloquea server-side (409 legible inline) y se explica en el tooltip. Los hijos sí se detectan en cliente y deshabilitan el botón.
- Los VM nuevos no editan archivos compartidos (evita colisión en paralelo). El `CategoryOption` compartido se toca solo en Frente 1.
- Sin commits ni push; se preservan los cambios preexistentes del árbol.

### L3 — Cierre verificado (2026-12-09)

- Orden ejecutado: **T1 (Crear) ∥ T2 (Editar)** → **T3 (explorador + cableado)** → **T4 (tests + layout + compuerta)**.
- T1/T2: modales dedicados de 480 px con `SizeToContent=Height`, foco inicial en Nombre, validación 60/normalizada por nivel, anti-ciclos, preview, banner inline y zona destructiva; contratos `CreatedCategory` / `SavedCategory` / `WasDeleted` integrados vía `IDialogService` y `WpfDialogService` con `Owner` = ventana de Gestión.
- T3: ventana principal 1000×580 a ancho completo, cabecera/pie fijos, contador pluralizado, buscador, árbol con acciones contextuales, doble clic/F2/Enter, estados vacío/sin coincidencias y recarga inmediata del árbol tras cada mutación. El contrato con `ProductDialog` (`HasChanges`) se conservó.
- T4: `dotnet build CommandCenter.slnx -c Release -m:1` → 0 warnings/0 errors; `~Categor` → 148/148; `CategoryDialogsLayoutUiTests` → 6/6; `~ProductDialog` → 31/31. Re-ejecución final tras los últimos guards de teclado: build 0/0, 148/148, 6/6.
- Correcciones puntuales: foco duplicado del modal Crear, `ToolTipService.ShowOnDisabled` en la papelera, estados vacíos sin flash durante la carga y guardas de Enter para no romper el picker de padre ni los botones enfocados.
- Limitaciones declaradas: `CategoryDto` no expone productos asignados, así que el borrado por productos se bloquea server-side (409 legible inline) y se explica en el tooltip; los hijos sí deshabilitan el botón en cliente. La evidencia de 100%/125% es un proxy lógico DIP (Measure/Arrange), no render real de DPI. El build Debug quedó bloqueado por un `Desktop.Client` en ejecución (PID ajeno); la compuerta usó Release + `-NoBuild` con el wrapper, nunca `dotnet test` crudo. Sin commits ni push.

