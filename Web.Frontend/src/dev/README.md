# Galería dev de modales web

Permite montar cualquier modal de `Web.Frontend` de forma aislada, con datos de ejemplo y API
mockeada, para revisión visual o para regenerar las capturas de evidencia.

## Ver un modal en el navegador

```powershell
npm --prefix Web.Frontend run dev
```

Abrir:

```text
http://localhost:5173/modal-gallery.html?modal=checkout
```

Slugs disponibles: `Web.Frontend/src/dev/modalGalleryCatalog.js`.

## Regenerar todas las capturas

```powershell
pwsh scripts/Capture-WebModals.ps1
```

Salida por defecto: `artifacts/web-modales/` (PNG por modal + `README.md`).

Opciones:

```powershell
pwsh scripts/Capture-WebModals.ps1 -Filter credit
pwsh scripts/Capture-WebModals.ps1 -Output artifacts/web-modales-v2
pwsh scripts/Capture-WebModals.ps1 -KeepOutput
```

Equivalente manual:

```powershell
$env:CAPTURE_WEB_MODALS = '1'
npm --prefix Web.Frontend exec playwright test e2e/modal-gallery.capture.spec.js --project=chromium
```

El spec se salta en la suite E2E normal salvo que `CAPTURE_WEB_MODALS=1`.

## Agregar un modal nuevo

1. Agregar la entrada en `modalGalleryCatalog.js`.
2. Agregar el `case` en `ModalGallery.jsx` con las props de ejemplo.
3. Si consume endpoints nuevos, agregar la respuesta en `modalGalleryMocks.js`.
4. Regenerar las capturas.

## Cómo funciona

- `modalGalleryMain.jsx` monta los providers reales (auth, tasa, moneda, carrito,
  autorizaciones) y una sesión Admin fake.
- `modalGalleryMocks.js` intercepta `fetch` para `/api/**`; no requiere backend ni PostgreSQL.
- Playwright abre `?modal=<slug>`, expande el modal para evitar scroll interno y captura el
  contenedor del modal a 1.25x.

## Notas

- Las capturas usan el tema oscuro, que es el default actual del cliente web.
- Los datos son fixtures, no información productiva.
- `AuthorizationNotifications` (panel de solicitudes SignalR) no se captura: depende de eventos
  del hub en tiempo real.
