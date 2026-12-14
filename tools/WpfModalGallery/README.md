# WpfModalGallery

Harness de evidencia visual para los modales y submodales de `Desktop.Client` (WPF).

Renderiza los controles reales **fuera de pantalla** con `RenderTargetBitmap` a 120 DPI, usando el
modo `--e2e` (mocks HTTP, sin backend ni PostgreSQL). Genera un PNG por modal y un `README.md`
con el índice.

## Uso

Desde la raíz del repositorio:

```powershell
pwsh scripts/Capture-WpfModals.ps1
```

Salida por defecto: `artifacts/wpf-modales/`.

Parámetros útiles:

```powershell
# Solo un modal (coincidencia por substring del slug)
pwsh scripts/Capture-WpfModals.ps1 -Filter checkout

# Cambiar la carpeta de salida
pwsh scripts/Capture-WpfModals.ps1 -Output artifacts/wpf-modales-v2

# Limitar la cantidad de capturas
pwsh scripts/Capture-WpfModals.ps1 -MaxCaptures 10
```

También se puede ejecutar el proyecto directamente:

```powershell
dotnet run --project tools/WpfModalGallery -c Release -- artifacts/wpf-modales
```

## Vistas de sección (modo `--views`)

El mismo harness renderiza las vistas completas de `Desktop.Client` (secciones y tabs) con
`--views`. Cada vista se mide a 1366 DIP de ancho y alto automático, así que el PNG incluye todo
el contenido sin depender de la ventana ni de la resolución de pantalla.

```powershell
pwsh scripts/Capture-WpfViews.ps1
pwsh scripts/Capture-WpfViews.ps1 -Filter configuracion
```

Salida por defecto: `artifacts/vistas-wpf/`. La lista de secciones vive en `Gallery.RunViews()`;
si se agrega una sección nueva al shell, sumar su `ViewCapture` ahí.

## Cómo agregar un modal nuevo

1. Abrir `tools/WpfModalGallery/Gallery.cs`.
2. Agregar una entrada en `Run()`:
   - `WindowCapture("slug", "Título", () => new MiDialogo(...));` para `Window`.
   - `ControlCapture("slug", "Título", () => new MiModal { DataContext = vm });` para `UserControl`.
3. Si necesita datos, agregar un builder en la zona `Sample...` del mismo archivo.
4. Regenerar las capturas.

El orden de las entradas define el prefijo numérico (`01-`, `02-`, ...). El README se reescribe en
cada corrida.

## Notas

- Es una herramienta de evidencia, no forma parte de `CommandCenter.slnx` ni del build de producción.
- No usa la base de datos real. Los modales que dependen de datos del backend (devoluciones,
  variantes, cartera) muestran el estado vacío del mock.
- La composición final dibuja en DIPs (no en píxeles), así que cada PNG incluye el contenido
  completo incluso a 120 DPI.
- El proceso fuerza su salida al terminar; no deja `Desktop.Client` ni `testhost` colgados.
